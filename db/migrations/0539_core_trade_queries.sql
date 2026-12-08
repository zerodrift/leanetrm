-- module: core
-- D580: Account-owned saved trade queries (presentation.trade_queries, presentation.trade_query_requests),
-- human ReadTrades identity gate (security.trade_query_identity), core trade-query candidate projection
-- (future, financial_swap, heat_rate, futures_option, fx_forward, fx_swap) over official trading.* views (D542),
-- and lifting the 256-trade cap on security.fx_trade_position_scope to the D534 ceiling (100,000).
BEGIN;
SET LOCAL lock_timeout='5s';
SET LOCAL statement_timeout='15s';
SET LOCAL search_path=pg_catalog;
SELECT 1 FROM security.epoch WHERE id FOR UPDATE;

CREATE TABLE presentation.trade_queries (
 tenant_id uuid NOT NULL,
 workspace_id uuid NOT NULL,
 principal_id uuid NOT NULL REFERENCES security.principals(id),
 id uuid NOT NULL CHECK (id <> '00000000-0000-0000-0000-000000000000'::uuid),
 name text NOT NULL CHECK (length(name) BETWEEN 1 AND 60 AND btrim(name) = name AND name !~ '[[:cntrl:]]'),
 version uuid NOT NULL CHECK (version <> '00000000-0000-0000-0000-000000000000'::uuid),
 definition jsonb NOT NULL CHECK (
  jsonb_typeof(definition) = 'object'
  AND octet_length(definition::text) <= 24000
  AND definition -> 'version' = '1'::jsonb
  AND definition ->> 'name' = name
  AND jsonb_typeof(definition -> 'query') = 'object'
 ),
 PRIMARY KEY (tenant_id, workspace_id, principal_id, id),
 FOREIGN KEY (tenant_id, workspace_id) REFERENCES security.workspaces(tenant_id, id),
 FOREIGN KEY (tenant_id, workspace_id, principal_id) REFERENCES security.workspace_memberships(tenant_id, workspace_id, principal_id)
);
CREATE UNIQUE INDEX trade_queries_unique_name
 ON presentation.trade_queries (tenant_id, workspace_id, principal_id, lower(name));

CREATE TABLE presentation.trade_query_requests (
 tenant_id uuid NOT NULL,
 workspace_id uuid NOT NULL,
 principal_id uuid NOT NULL REFERENCES security.principals(id),
 request_id uuid NOT NULL CHECK (request_id <> '00000000-0000-0000-0000-000000000000'::uuid),
 operation text NOT NULL CHECK (operation IN ('save', 'delete')),
 body_hash bytea NOT NULL CHECK (octet_length(body_hash) = 32),
 response jsonb NOT NULL,
 PRIMARY KEY (tenant_id, workspace_id, principal_id, request_id),
 FOREIGN KEY (tenant_id, workspace_id) REFERENCES security.workspaces(tenant_id, id),
 FOREIGN KEY (tenant_id, workspace_id, principal_id) REFERENCES security.workspace_memberships(tenant_id, workspace_id, principal_id)
);
CREATE TRIGGER immutable_trade_query_requests
 BEFORE UPDATE OR DELETE ON presentation.trade_query_requests
 FOR EACH ROW EXECUTE FUNCTION market_data.guard_knowledge_receipt();

-- Strictly an active, unexpired interactive human workspace member holding ReadTrades.
-- Excludes agent delegations, programmatic API tokens, and automation pilot contexts.
CREATE FUNCTION security.trade_query_identity() RETURNS TABLE(tenant_id uuid, workspace_id uuid, principal_id uuid)
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
 WITH now_ts AS (SELECT clock_timestamp() AS t)
 SELECT c.tenant_id, c.workspace_id, c.actor_id
 FROM security.request_contexts c
 CROSS JOIN now_ts
 JOIN security.principals p ON p.id = c.actor_id AND p.enabled AND p.kind = 'human'
 JOIN security.workspace_memberships m
  ON (m.tenant_id, m.workspace_id, m.principal_id) = (c.tenant_id, c.workspace_id, c.actor_id)
  AND m.enabled
 WHERE c.backend_pid = pg_backend_pid()
  AND c.transaction_id = pg_current_xact_id_if_assigned()
  AND c.runtime_login = session_user
  AND c.expires_at > now_ts.t
  AND c.delegation_id IS NULL
  AND c.api_token_id IS NULL
  AND NOT EXISTS (SELECT 1 FROM automation.pilot_run_contexts b WHERE b.context_id = c.id)
  AND (
   (
    c.hosted_session_digest IS NULL
    AND NOT EXISTS (SELECT 1 FROM security.hosted_accounts ha WHERE ha.principal_id = c.actor_id)
   )
   OR EXISTS (
    SELECT 1 FROM security.hosted_session_info(c.hosted_session_digest) a
    WHERE (a.principal_id, a.issuer, a.subject, a.tenant_id, a.workspace_id)
        = (c.actor_id, c.identity_issuer, c.identity_subject, c.tenant_id, c.workspace_id)
   )
  )
  AND EXISTS (
   SELECT 1 FROM security.role_grants g
   JOIN security.role_permissions rp ON rp.role_id = g.role_id AND rp.permission = 'ReadTrades'
   WHERE (g.principal_id, g.tenant_id, g.workspace_id) = (c.actor_id, c.tenant_id, c.workspace_id)
    AND NOT g.revoked
    AND g.granted_from <= now_ts.t
    AND now_ts.t < g.granted_to
  );
$$;
ALTER FUNCTION security.trade_query_identity() OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION security.trade_query_identity() FROM PUBLIC;
GRANT EXECUTE ON FUNCTION security.trade_query_identity() TO openetrm_runtime;

DO $$ DECLARE t text; BEGIN
 FOREACH t IN ARRAY ARRAY['trade_queries', 'trade_query_requests'] LOOP
  EXECUTE format('REVOKE ALL ON TABLE presentation.%I FROM PUBLIC', t);
  EXECUTE format('ALTER TABLE presentation.%I ENABLE ROW LEVEL SECURITY', t);
  EXECUTE format('ALTER TABLE presentation.%I FORCE ROW LEVEL SECURITY', t);
  EXECUTE format('CREATE POLICY own_trade_query ON presentation.%1$I TO openetrm_runtime
   USING (EXISTS (SELECT 1 FROM security.trade_query_identity() i WHERE (i.tenant_id, i.workspace_id, i.principal_id) = (%1$I.tenant_id, %1$I.workspace_id, %1$I.principal_id)))
   WITH CHECK (EXISTS (SELECT 1 FROM security.trade_query_identity() i WHERE (i.tenant_id, i.workspace_id, i.principal_id) = (%1$I.tenant_id, %1$I.workspace_id, %1$I.principal_id)))', t);
 END LOOP;
END $$;

GRANT SELECT, INSERT, UPDATE, DELETE ON presentation.trade_queries TO openetrm_runtime;
GRANT SELECT, INSERT ON presentation.trade_query_requests TO openetrm_runtime;

-- Core trade-query candidate projection: future, financial_swap, heat_rate, futures_option, fx_forward, fx_swap.
-- Resolves bi-temporal official heads before book/trade filtering under the bound TradingView (D375, D542).
-- Normalizes half-open [delivery_from, delivery_to) bounds to inclusive last delivery dates.
-- Runtime-only in Phase 1 (openetrm_risk_worker is excluded until Phase 3 job-scoped verification).
CREATE FUNCTION security.core_trade_query_candidates(catalog uuid, books uuid[], trades uuid[])
 RETURNS jsonb
 LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET "TimeZone"='UTC' AS $$
DECLARE
 context uuid;
 as_of timestamptz;
 result jsonb;
BEGIN
 IF pg_has_role(session_user, 'openetrm_risk_worker', 'MEMBER')
  OR security.trading_access(catalog, 'ReadTrades') IS NOT TRUE
  OR security.market_access(catalog, 'ReadMarketData') IS NOT TRUE
 THEN RAISE EXCEPTION 'trade_query_denied' USING ERRCODE='42501'; END IF;

 IF books IS NULL OR cardinality(books) NOT BETWEEN 1 AND 128 OR array_position(books, NULL) IS NOT NULL
  OR '00000000-0000-0000-0000-000000000000'::uuid = ANY(books)
  OR (SELECT count(DISTINCT x) FROM unnest(books) x) <> cardinality(books)
  OR (trades IS NOT NULL AND (cardinality(trades) NOT BETWEEN 1 AND 100000 OR array_position(trades, NULL) IS NOT NULL
   OR '00000000-0000-0000-0000-000000000000'::uuid = ANY(trades)
   OR (SELECT count(DISTINCT x) FROM unnest(trades) x) <> cardinality(trades)))
 THEN RAISE EXCEPTION 'trade_query_scope'; END IF;

 SELECT c.market_context_id, c.trading_as_of INTO context, as_of
 FROM security.request_contexts c
 WHERE c.market_catalog_id = catalog
  AND c.backend_pid = pg_backend_pid()
  AND c.transaction_id = pg_current_xact_id_if_assigned()
  AND c.runtime_login = session_user;
 IF context IS NULL OR as_of IS NULL THEN RAISE EXCEPTION 'knowledge_coverage'; END IF;
 PERFORM security.require_trading_history(catalog, context);

 WITH visible_books AS (
  SELECT b.id
  FROM trading.books b
  JOIN trading.portfolios p ON (p.catalog_id, p.id) = (b.catalog_id, b.portfolio_id)
  WHERE b.catalog_id = catalog
   AND b.id = ANY(books)
   AND security.trading_visible(b.catalog_id, b.publication_order, b.effective_at)
   AND security.trading_visible(p.catalog_id, p.publication_order, p.effective_at)
 ),
 future_heads AS (
  SELECT DISTINCT ON (r.trade_id) r.*
  FROM trading.trade_revisions r
  WHERE r.catalog_id = catalog AND security.trading_visible(r.catalog_id, r.publication_order, r.effective_at)
  ORDER BY r.trade_id, r.revision DESC
 ),
 future_rows AS (
  SELECT
   h.trade_id, h.revision, h.book_id, 'future'::text AS product,
   tr.reference_number AS trade_reference,
   coalesce(h.trade_date, bf.trade_date) AS trade_date,
   h.legal_entity_id, h.counterparty_id, h.trader_id,
   CASE WHEN fp.commodity_code IS NOT NULL THEN ARRAY[fp.commodity_code::text] ELSE ARRAY[]::text[] END AS commodities,
   CASE WHEN fp.quote_currency_code IS NOT NULL THEN ARRAY[fp.quote_currency_code::text] ELSE ARRAY[]::text[] END AS currencies,
   s.delivery_from,
   CASE WHEN s.delivery_to IS NOT NULL THEN s.delivery_to - 1 ELSE NULL END AS delivery_to,
   CASE WHEN s.delivery_to IS NOT NULL THEN s.delivery_to - 1 ELSE NULL END AS maturity_date,
   CASE WHEN h.event_kind = 'terminated' THEN 'terminated'::text ELSE 'active'::text END AS lifecycle_status
  FROM future_heads h
  JOIN visible_books vb ON vb.id = h.book_id
  LEFT JOIN trading.trade_references tr ON (tr.catalog_id, tr.trade_id) = (h.catalog_id, h.trade_id)
  LEFT JOIN trading.booking_facts bf ON (bf.catalog_id, bf.trade_id) = (h.catalog_id, h.trade_id)
   AND security.trading_visible(bf.catalog_id, bf.publication_order, bf.effective_at)
  LEFT JOIN trading.futures_revision_markets m
   ON (m.catalog_id, m.trade_id, m.revision, m.instrument_id) = (h.catalog_id, h.trade_id, h.revision, h.instrument_id)
   AND security.trading_visible(m.catalog_id, m.publication_order, m.effective_at)
  LEFT JOIN ref_data.futures_series s
   ON (s.catalog_id, s.revision_id, s.code) = (m.reference_catalog_id, m.reference_revision_id, m.series_code)
   AND security.reference_access(m.reference_catalog_id, 'ReadMarketData')
   AND security.reference_version_visible(m.reference_catalog_id, m.reference_revision_id)
  LEFT JOIN ref_data.futures_products fp
   ON (fp.catalog_id, fp.revision_id, fp.code) = (s.catalog_id, s.revision_id, s.product_code)
  WHERE trades IS NULL OR h.trade_id = ANY(trades)
 ),
 swap_heads AS (
  SELECT DISTINCT ON (r.trade_id) r.*
  FROM trading.swap_trade_revisions r
  WHERE r.catalog_id = catalog AND security.trading_visible(r.catalog_id, r.publication_order, r.effective_at)
  ORDER BY r.trade_id, r.revision DESC
 ),
 swap_rows AS (
  SELECT
   h.trade_id, h.revision, h.book_id,
   CASE WHEN i.implementation = 'factor_scheduled_financial_swap_v1' THEN 'heat_rate'::text ELSE 'financial_swap'::text END AS product,
   tr.reference_number AS trade_reference,
   coalesce(h.trade_date, bf.trade_date) AS trade_date,
   h.legal_entity_id, h.counterparty_id, h.trader_id,
   coalesce(meta.commodities, ARRAY[]::text[]) AS commodities,
   coalesce(meta.currencies, ARRAY[]::text[]) AS currencies,
   meta.delivery_from, meta.delivery_to, coalesce(meta.maturity_date, meta.delivery_to) AS maturity_date,
   CASE WHEN h.event_kind = 'terminated' THEN 'terminated'::text ELSE 'active'::text END AS lifecycle_status
  FROM swap_heads h
  JOIN visible_books vb ON vb.id = h.book_id
  LEFT JOIN trading.trade_references tr ON (tr.catalog_id, tr.trade_id) = (h.catalog_id, h.trade_id)
  LEFT JOIN trading.booking_facts bf ON (bf.catalog_id, bf.trade_id) = (h.catalog_id, h.trade_id)
   AND security.trading_visible(bf.catalog_id, bf.publication_order, bf.effective_at)
  LEFT JOIN trading.swap_instruments i ON (i.catalog_id, i.instrument_id) = (h.catalog_id, h.instrument_id)
   AND security.trading_visible(i.catalog_id, i.publication_order, i.effective_at)
  LEFT JOIN LATERAL (
   SELECT
    array_agg(DISTINCT q.commodity_code::text ORDER BY q.commodity_code::text) FILTER (WHERE q.commodity_code IS NOT NULL) AS commodities,
    array_agg(DISTINCT q.currency_code::text ORDER BY q.currency_code::text) FILTER (WHERE q.currency_code IS NOT NULL) AS currencies,
    min(p.delivery_from) AS delivery_from,
    max(p.delivery_to - 1) AS delivery_to,
    max((p.payment_at AT TIME ZONE 'UTC')::date) AS maturity_date
   FROM (
    SELECT s.reference_catalog_id, s.reference_revision_id, s.quote_code, s.delivery_from, s.delivery_to, s.payment_at
    FROM trading.swap_fixed_sides s WHERE (s.catalog_id, s.id) = (i.catalog_id, i.fixed_side_id)
    UNION ALL
    SELECT s.reference_catalog_id, s.reference_revision_id, s.quote_code, s.delivery_from, s.delivery_to, s.payment_at
    FROM trading.swap_floating_sides s WHERE (s.catalog_id, s.id) = (i.catalog_id, i.first_floating_side_id)
    UNION ALL
    SELECT s.reference_catalog_id, s.reference_revision_id, s.quote_code, s.delivery_from, s.delivery_to, s.payment_at
    FROM trading.swap_floating_sides s WHERE (s.catalog_id, s.id) = (i.catalog_id, i.floating_side_id)
    UNION ALL
    SELECT sp.reference_catalog_id, sp.reference_revision_id, sp.quote_code, sp.delivery_from, sp.delivery_to, sp.payment_at
    FROM (VALUES (i.scheduled_first_id), (i.scheduled_second_id)) member(side_id)
    JOIN trading.swap_whole_term_sides sw ON (sw.catalog_id, sw.id) = (i.catalog_id, member.side_id)
    JOIN trading.swap_side_periods sp ON (sp.catalog_id, sp.side_id) = (sw.catalog_id, sw.id)
   ) p
   LEFT JOIN ref_data.quote_specifications q
    ON (q.catalog_id, q.revision_id, q.code) = (p.reference_catalog_id, p.reference_revision_id, p.quote_code)
    AND security.reference_access(p.reference_catalog_id, 'ReadMarketData')
    AND security.reference_version_visible(p.reference_catalog_id, p.reference_revision_id)
  ) meta ON true
  WHERE trades IS NULL OR h.trade_id = ANY(trades)
 ),
 option_heads AS (
  SELECT DISTINCT ON (r.trade_id) r.*
  FROM trading.futures_option_trade_revisions r
  WHERE r.catalog_id = catalog AND security.trading_visible(r.catalog_id, r.publication_order, r.effective_at)
  ORDER BY r.trade_id, r.revision DESC
 ),
 option_rows AS (
  SELECT
   h.trade_id, h.revision, h.book_id, 'futures_option'::text AS product,
   tr.reference_number AS trade_reference,
   coalesce(h.trade_date, bf.trade_date) AS trade_date,
   h.legal_entity_id, h.counterparty_id, h.trader_id,
   CASE WHEN oq.commodity_code IS NOT NULL THEN ARRAY[oq.commodity_code::text] ELSE ARRAY[]::text[] END AS commodities,
   CASE WHEN oq.currency_code IS NOT NULL THEN ARRAY[oq.currency_code::text] ELSE ARRAY[]::text[] END AS currencies,
   us.delivery_from,
   CASE WHEN us.delivery_to IS NOT NULL THEN us.delivery_to - 1 ELSE NULL END AS delivery_to,
   os.last_trading_date AS maturity_date,
   CASE
    WHEN coalesce(ev.has_expiry, false) THEN 'expired'::text
    WHEN coalesce(ev.disposed_lots, 0) >= abs(h.lots) THEN 'expired'::text
    WHEN os.expiry_at IS NOT NULL AND os.expiry_at <= as_of THEN 'expired'::text
    ELSE 'active'::text
   END AS lifecycle_status
  FROM option_heads h
  JOIN visible_books vb ON vb.id = h.book_id
  LEFT JOIN trading.trade_references tr ON (tr.catalog_id, tr.trade_id) = (h.catalog_id, h.trade_id)
  LEFT JOIN trading.booking_facts bf ON (bf.catalog_id, bf.trade_id) = (h.catalog_id, h.trade_id)
   AND security.trading_visible(bf.catalog_id, bf.publication_order, bf.effective_at)
  LEFT JOIN trading.futures_option_references oref
   ON (oref.catalog_id, oref.instrument_id) = (h.catalog_id, h.option_instrument_id)
   AND security.trading_visible(oref.catalog_id, oref.publication_order, oref.effective_at)
  LEFT JOIN ref_data.futures_option_series os
   ON (os.catalog_id, os.revision_id, os.code) = (oref.reference_catalog_id, oref.reference_revision_id, oref.series_code)
   AND security.reference_access(oref.reference_catalog_id, 'ReadMarketData')
   AND security.reference_version_visible(oref.reference_catalog_id, oref.reference_revision_id)
  LEFT JOIN ref_data.futures_option_products op
   ON (op.catalog_id, op.revision_id, op.code) = (os.catalog_id, os.revision_id, os.product_code)
  LEFT JOIN ref_data.futures_series us
   ON (us.catalog_id, us.revision_id, us.code) = (os.catalog_id, os.revision_id, os.underlying_series_code)
  LEFT JOIN ref_data.quote_specifications oq
   ON (oq.catalog_id, oq.revision_id, oq.code) = (op.catalog_id, op.revision_id, op.quote_code)
  LEFT JOIN LATERAL (
   SELECT
    bool_or(e.kind = 'expiry') AS has_expiry,
    coalesce(sum(e.lots) FILTER (WHERE e.kind IN ('exercise', 'assignment', 'expiry')), 0) AS disposed_lots
   FROM trading.futures_option_events e
   WHERE e.catalog_id = h.catalog_id AND e.trade_id = h.trade_id
    AND security.trading_visible(e.catalog_id, e.publication_order, e.effective_at)
  ) ev ON true
  WHERE trades IS NULL OR h.trade_id = ANY(trades)
 ),
 fx_heads AS (
  SELECT DISTINCT ON (r.trade_id) r.*
  FROM trading.fx_trade_revisions r
  WHERE r.catalog_id = catalog AND security.trading_visible(r.catalog_id, r.publication_order, r.effective_at)
  ORDER BY r.trade_id, r.revision DESC
 ),
 fx_rows AS (
  SELECT
   h.trade_id, h.revision, h.book_id, i.instrument_kind::text AS product,
   tr.reference_number AS trade_reference,
   coalesce(h.trade_date, bf.trade_date) AS trade_date,
   h.legal_entity_id, h.counterparty_id, NULL::uuid AS trader_id,
   ARRAY[]::text[] AS commodities,
   CASE WHEN security.reference_access(i.reference_catalog_id, 'ReadMarketData')
     AND security.reference_version_visible(i.reference_catalog_id, i.reference_revision_id)
    THEN (SELECT coalesce(array_agg(DISTINCT c ORDER BY c), ARRAY[]::text[])
     FROM unnest(ARRAY[i.base_currency_code::text, i.quote_currency_code::text, i.valuation_currency_code::text]) c
     WHERE c IS NOT NULL)
    ELSE ARRAY[]::text[]
   END AS currencies,
   i.near_value_date AS delivery_from,
   coalesce(i.far_value_date, i.near_value_date) AS delivery_to,
   coalesce(i.far_value_date, i.near_value_date) AS maturity_date,
   'active'::text AS lifecycle_status
  FROM fx_heads h
  JOIN visible_books vb ON vb.id = h.book_id
  JOIN trading.fx_instruments i ON (i.catalog_id, i.instrument_id) = (h.catalog_id, h.instrument_id)
  LEFT JOIN trading.trade_references tr ON (tr.catalog_id, tr.trade_id) = (h.catalog_id, h.trade_id)
  LEFT JOIN trading.booking_facts bf ON (bf.catalog_id, bf.trade_id) = (h.catalog_id, h.trade_id)
   AND security.trading_visible(bf.catalog_id, bf.publication_order, bf.effective_at)
  WHERE trades IS NULL OR h.trade_id = ANY(trades)
 ),
 combined AS (
  SELECT * FROM future_rows
  UNION ALL SELECT * FROM swap_rows
  UNION ALL SELECT * FROM option_rows
  UNION ALL SELECT * FROM fx_rows
 )
 SELECT coalesce(jsonb_agg(jsonb_build_object(
  'trade_id', c.trade_id,
  'revision', c.revision,
  'book_id', c.book_id,
  'product', c.product,
  'trade_reference', c.trade_reference,
  'trade_date', to_char(c.trade_date, 'YYYY-MM-DD'),
  'legal_entity_id', c.legal_entity_id,
  'counterparty_id', c.counterparty_id,
  'trader_id', c.trader_id,
  'commodities', to_jsonb(c.commodities),
  'currencies', to_jsonb(c.currencies),
  'delivery_from', to_char(c.delivery_from, 'YYYY-MM-DD'),
  'delivery_to', to_char(c.delivery_to, 'YYYY-MM-DD'),
  'maturity_date', to_char(c.maturity_date, 'YYYY-MM-DD'),
  'lifecycle_status', c.lifecycle_status
 ) ORDER BY c.trade_reference NULLS LAST, c.trade_id), '[]'::jsonb)
 INTO result
 FROM combined c;

 IF pg_has_role(session_user, 'openetrm_risk_worker', 'MEMBER')
  OR security.trading_access(catalog, 'ReadTrades') IS NOT TRUE
  OR security.market_access(catalog, 'ReadMarketData') IS NOT TRUE
 THEN RAISE EXCEPTION 'trade_query_denied' USING ERRCODE='42501'; END IF;
 RETURN result;
END$$;
ALTER FUNCTION security.core_trade_query_candidates(uuid, uuid[], uuid[]) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION security.core_trade_query_candidates(uuid, uuid[], uuid[]) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION security.core_trade_query_candidates(uuid, uuid[], uuid[]) TO openetrm_runtime;

-- Lift the 256-trade cap on security.fx_trade_position_scope to 100,000 (D534 ceiling).
DO $$
DECLARE
 signature constant text := 'security.fx_trade_position_scope(uuid,uuid[],uuid[],uuid[])';
 expected_hash constant text := 'a82798e483f8af4344945a57d953f1c6e5f6cf28f36f68547d9bd292c8bcd23a';
 helper pg_proc;
 definition text;
 updated text;
BEGIN
 SELECT * INTO helper FROM pg_proc WHERE oid = to_regprocedure(signature);
 IF helper.oid IS NULL THEN RAISE EXCEPTION 'trade_query_cap_upgrade: missing %', signature; END IF;
 definition := pg_get_functiondef(helper.oid);
 IF encode(sha256(convert_to(definition, 'UTF8')), 'hex') IS DISTINCT FROM expected_hash
  OR pg_get_userbyid(helper.proowner) IS DISTINCT FROM 'openetrm_security_owner'
  OR (SELECT array_agg(x::text ORDER BY x::text COLLATE "C") FROM unnest(coalesce(helper.proacl, acldefault('f', helper.proowner))) x)
   IS DISTINCT FROM ARRAY[
    'openetrm_risk_worker=X/openetrm_security_owner',
    'openetrm_runtime=X/openetrm_security_owner',
    'openetrm_security_owner=X/openetrm_security_owner'
   ]
 THEN RAISE EXCEPTION 'trade_query_cap_upgrade: unexpected helper %', signature; END IF;
 updated := replace(definition, 'cardinality(trades) NOT BETWEEN 1 AND 256', 'cardinality(trades) NOT BETWEEN 1 AND 100000');
 IF updated = definition THEN RAISE EXCEPTION 'trade_query_cap_upgrade: unchanged helper %', signature; END IF;
 EXECUTE updated;
END$$;

COMMIT;
