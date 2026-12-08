-- module: gas
-- D580: Gas module trade-query candidate projection (physical_gas, gas_storage, physical_gas_park_loan,
-- physical_gas_park_custody, physical_gas_transport) over official trading.* views (D542), enforcing
-- ReadGasOwnedHoldings / ReadGasOperations guards inside the definer function, handling both legacy and
-- composition/running-amended gas instruments, and lifting the hardcoded 256-trade caps to 100,000.
BEGIN;
SET LOCAL lock_timeout='5s';
SET LOCAL statement_timeout='15s';
SET LOCAL search_path=pg_catalog;
SELECT 1 FROM security.epoch WHERE id FOR UPDATE;

CREATE FUNCTION security.gas_trade_query_candidates(catalog uuid, books uuid[], trades uuid[])
 RETURNS jsonb
 LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET "TimeZone"='UTC' AS $$
DECLARE
 context uuid;
 as_of timestamptz;
 can_owned boolean;
 can_ops boolean;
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

 can_owned := security.trading_access(catalog, 'ReadGasOwnedHoldings') IS TRUE;
 can_ops := security.trading_access(catalog, 'ReadGasOperations') IS TRUE;

 WITH visible_books AS (
  SELECT b.id
  FROM trading.books b
  JOIN trading.portfolios p ON (p.catalog_id, p.id) = (b.catalog_id, b.portfolio_id)
  WHERE b.catalog_id = catalog
   AND b.id = ANY(books)
   AND security.trading_visible(b.catalog_id, b.publication_order, b.effective_at)
   AND security.trading_visible(p.catalog_id, p.publication_order, p.effective_at)
 ),
 gas_heads AS (
  SELECT DISTINCT ON (r.trade_id) r.*
  FROM trading.gas_trade_revisions r
  WHERE r.catalog_id = catalog AND security.trading_visible(r.catalog_id, r.publication_order, r.effective_at)
  ORDER BY r.trade_id, r.revision DESC
 ),
 gas_rows AS (
  SELECT
   h.trade_id, h.revision, h.book_id, 'physical_gas'::text AS product,
   tr.reference_number AS trade_reference,
   bf.trade_date,
   h.legal_entity_id, h.counterparty_id, NULL::uuid AS trader_id,
   coalesce(meta.commodities, ARRAY[]::text[]) AS commodities,
   coalesce(meta.currencies, ARRAY[]::text[]) AS currencies,
   meta.delivery_from, meta.delivery_to, coalesce(meta.maturity_date, meta.delivery_to) AS maturity_date,
   'active'::text AS lifecycle_status
  FROM gas_heads h
  JOIN visible_books vb ON vb.id = h.book_id
  LEFT JOIN trading.trade_references tr ON (tr.catalog_id, tr.trade_id) = (h.catalog_id, h.trade_id)
  LEFT JOIN trading.booking_facts bf ON (bf.catalog_id, bf.trade_id) = (h.catalog_id, h.trade_id)
   AND security.trading_visible(bf.catalog_id, bf.publication_order, bf.effective_at)
  LEFT JOIN LATERAL (
   WITH rev_bindings AS (
    SELECT gb.instrument_id, gb.coverage_from, gb.coverage_to
    FROM trading.gas_revision_bindings gb
    WHERE gb.catalog_id = h.catalog_id AND gb.trade_id = h.trade_id AND gb.revision = h.revision
    UNION ALL
    SELECT h.instrument_id, NULL::date AS coverage_from, NULL::date AS coverage_to
    WHERE NOT EXISTS (
     SELECT 1 FROM trading.gas_revision_bindings gb
     WHERE gb.catalog_id = h.catalog_id AND gb.trade_id = h.trade_id AND gb.revision = h.revision
    )
   ),
   raw_terms AS (
    -- Non-composition legacy gas instrument.
    SELECT
     gi.catalog_id, gi.definition_revision_id, gi.assignment_code,
     CASE WHEN gi.delivery_from IS NOT NULL AND gi.delivery_to IS NOT NULL
      THEN greatest(gi.delivery_from, coalesce(rb.coverage_from, gi.delivery_from))
      ELSE NULL END AS clip_from,
     CASE WHEN gi.delivery_from IS NOT NULL AND gi.delivery_to IS NOT NULL
      THEN least(gi.delivery_to, coalesce(rb.coverage_to, gi.delivery_to))
      ELSE NULL END AS clip_to,
     gi.payment_at
    FROM rev_bindings rb
    JOIN trading.gas_instruments gi
     ON (gi.catalog_id, gi.instrument_id) = (h.catalog_id, rb.instrument_id)
     AND NOT gi.composition
     AND security.trading_visible(gi.catalog_id, gi.publication_order, gi.effective_at)
    UNION ALL
    -- Composition gas instrument (physical spans + consideration/fee payment dates).
    SELECT
     m.catalog_id, m.definition_revision_id, m.assignment_code,
     CASE WHEN m.role = 'physical' AND m.delivery_from IS NOT NULL AND m.delivery_to IS NOT NULL
      THEN greatest(m.delivery_from, coalesce(rb.coverage_from, m.delivery_from))
      ELSE NULL END AS clip_from,
     CASE WHEN m.role = 'physical' AND m.delivery_from IS NOT NULL AND m.delivery_to IS NOT NULL
      THEN least(m.delivery_to, coalesce(rb.coverage_to, m.delivery_to))
      ELSE NULL END AS clip_to,
     m.payment_at
    FROM rev_bindings rb
    JOIN trading.gas_instruments gi
     ON (gi.catalog_id, gi.instrument_id) = (h.catalog_id, rb.instrument_id)
     AND gi.composition
     AND security.trading_visible(gi.catalog_id, gi.publication_order, gi.effective_at)
     AND security.gas_component_sources_visible(gi.catalog_id, gi.instrument_id)
    JOIN trading.gas_component_terms m
     ON (m.catalog_id, m.instrument_id) = (gi.catalog_id, gi.instrument_id)
   )
   SELECT
    array_agg(DISTINCT a.product_code::text ORDER BY a.product_code::text) FILTER (WHERE a.product_code IS NOT NULL) AS commodities,
    array_agg(DISTINCT q.currency_code::text ORDER BY q.currency_code::text) FILTER (WHERE q.currency_code IS NOT NULL) AS currencies,
    min(t.clip_from) FILTER (WHERE t.clip_from IS NOT NULL AND t.clip_to IS NOT NULL AND t.clip_from < t.clip_to) AS delivery_from,
    max(t.clip_to - 1) FILTER (WHERE t.clip_from IS NOT NULL AND t.clip_to IS NOT NULL AND t.clip_from < t.clip_to) AS delivery_to,
    max((t.payment_at AT TIME ZONE 'UTC')::date) AS maturity_date
   FROM raw_terms t
   LEFT JOIN market_data.gas_valuation_assignments a
    ON (a.catalog_id, a.revision_id, a.code) = (t.catalog_id, t.definition_revision_id, t.assignment_code)
    AND security.market_fact_visible(a.catalog_id, a.revision_id, NULL)
    AND security.reference_access(a.reference_catalog_id, 'ReadMarketData')
    AND security.reference_version_visible(a.reference_catalog_id, a.reference_revision_id)
    AND security.gas_setup_visible(a.catalog_id, a.setup_id)
   LEFT JOIN market_data.curves c
    ON (c.catalog_id, c.revision_id, c.code) = (a.catalog_id, a.revision_id, a.curve_code)
   LEFT JOIN ref_data.quote_specifications q
    ON (q.catalog_id, q.revision_id, q.code) = (c.reference_catalog_id, c.reference_revision_id, c.quote_code)
    AND security.reference_access(c.reference_catalog_id, 'ReadMarketData')
    AND security.reference_version_visible(c.reference_catalog_id, c.reference_revision_id)
  ) meta ON true
  WHERE trades IS NULL OR h.trade_id = ANY(trades)
 ),
 storage_heads AS (
  SELECT DISTINCT ON (r.trade_id) r.*
  FROM trading.gas_storage_trade_revisions r
  WHERE r.catalog_id = catalog AND security.trading_visible(r.catalog_id, r.publication_order, r.effective_at)
  ORDER BY r.trade_id, r.revision DESC
 ),
 storage_rows AS (
  SELECT
   h.trade_id, h.revision, h.book_id, 'gas_storage'::text AS product,
   tr.reference_number AS trade_reference,
   bf.trade_date,
   h.legal_entity_id, h.counterparty_id, NULL::uuid AS trader_id,
   CASE WHEN qs.commodity_code IS NOT NULL THEN ARRAY[qs.commodity_code::text] ELSE ARRAY[]::text[] END AS commodities,
   CASE WHEN i.currency_code IS NOT NULL THEN ARRAY[i.currency_code::text] ELSE ARRAY[]::text[] END AS currencies,
   i.term_from AS delivery_from,
   CASE WHEN i.term_to IS NOT NULL THEN i.term_to - 1 ELSE NULL END AS delivery_to,
   CASE WHEN i.term_to IS NOT NULL THEN i.term_to - 1 ELSE NULL END AS maturity_date,
   'active'::text AS lifecycle_status
  FROM storage_heads h
  JOIN visible_books vb ON vb.id = h.book_id
  LEFT JOIN trading.trade_references tr ON (tr.catalog_id, tr.trade_id) = (h.catalog_id, h.trade_id)
  LEFT JOIN trading.booking_facts bf ON (bf.catalog_id, bf.trade_id) = (h.catalog_id, h.trade_id)
   AND security.trading_visible(bf.catalog_id, bf.publication_order, bf.effective_at)
  LEFT JOIN trading.gas_storage_contracts i
   ON (i.catalog_id, i.instrument_id) = (h.catalog_id, h.instrument_id)
   AND security.trading_visible(i.catalog_id, i.publication_order, i.effective_at)
   AND security.market_fact_visible(i.catalog_id, i.definition_revision_id, NULL)
   AND security.reference_access(i.reference_catalog_id, 'ReadMarketData')
   AND security.reference_version_visible(i.reference_catalog_id, i.reference_revision_id)
  LEFT JOIN ref_data.quantity_specifications qs
   ON (qs.catalog_id, qs.revision_id, qs.code) = (i.reference_catalog_id, i.reference_revision_id, i.quantity_code)
  WHERE trades IS NULL OR h.trade_id = ANY(trades)
 ),
 park_loan_heads AS (
  SELECT DISTINCT ON (r.trade_id) r.*
  FROM trading.gas_park_loan_trades r
  WHERE can_owned AND r.catalog_id = catalog
   AND trading.gas_owned_visible(r.catalog_id, r.publication_order, r.effective_at, context, as_of)
  ORDER BY r.trade_id, r.revision DESC
 ),
 park_loan_rows AS (
  SELECT
   h.trade_id, h.revision, h.book_id, 'physical_gas_park_loan'::text AS product,
   tr.reference_number AS trade_reference,
   bf.trade_date,
   h.legal_entity_id, h.counterparty_id, NULL::uuid AS trader_id,
   CASE WHEN qs.commodity_code IS NOT NULL THEN ARRAY[qs.commodity_code::text] ELSE ARRAY[]::text[] END AS commodities,
   CASE WHEN i.currency_code IS NOT NULL THEN ARRAY[i.currency_code::text] ELSE ARRAY[]::text[] END AS currencies,
   (i.advance_at AT TIME ZONE 'UTC')::date AS delivery_from,
   (i.return_at AT TIME ZONE 'UTC')::date AS delivery_to,
   (i.return_at AT TIME ZONE 'UTC')::date AS maturity_date,
   'active'::text AS lifecycle_status
  FROM park_loan_heads h
  JOIN visible_books vb ON vb.id = h.book_id
  LEFT JOIN trading.trade_references tr ON (tr.catalog_id, tr.trade_id) = (h.catalog_id, h.trade_id)
  LEFT JOIN trading.booking_facts bf ON (bf.catalog_id, bf.trade_id) = (h.catalog_id, h.trade_id)
   AND security.trading_visible(bf.catalog_id, bf.publication_order, bf.effective_at)
  LEFT JOIN trading.gas_park_loan_instruments i
   ON (i.catalog_id, i.instrument_id) = (h.catalog_id, h.instrument_id)
   AND trading.gas_owned_visible(i.catalog_id, i.publication_order, i.effective_at, context, as_of)
   AND security.market_fact_visible(i.catalog_id, i.definition_revision_id, NULL)
   AND security.reference_access(i.reference_catalog_id, 'ReadMarketData')
   AND security.reference_version_visible(i.reference_catalog_id, i.reference_revision_id)
  LEFT JOIN ref_data.quantity_specifications qs
   ON (qs.catalog_id, qs.revision_id, qs.code) = (i.reference_catalog_id, i.reference_revision_id, i.quantity_code)
  WHERE trades IS NULL OR h.trade_id = ANY(trades)
 ),
 custody_heads AS (
  SELECT DISTINCT ON (r.trade_id) r.*
  FROM trading.gas_park_custody_trades r
  WHERE can_owned AND can_ops AND r.catalog_id = catalog
   AND trading.gas_owned_visible(r.catalog_id, r.publication_order, r.effective_at, context, as_of)
  ORDER BY r.trade_id, r.revision DESC
 ),
 custody_rows AS (
  SELECT
   h.trade_id, h.revision, h.book_id, 'physical_gas_park_custody'::text AS product,
   tr.reference_number AS trade_reference,
   bf.trade_date,
   h.legal_entity_id, h.counterparty_id, NULL::uuid AS trader_id,
   CASE WHEN i.commodity_code IS NOT NULL THEN ARRAY[i.commodity_code::text] ELSE ARRAY[]::text[] END AS commodities,
   CASE WHEN i.currency_code IS NOT NULL THEN ARRAY[i.currency_code::text] ELSE ARRAY[]::text[] END AS currencies,
   (i.park_at AT TIME ZONE 'UTC')::date AS delivery_from,
   (i.return_at AT TIME ZONE 'UTC')::date AS delivery_to,
   (i.return_at AT TIME ZONE 'UTC')::date AS maturity_date,
   'active'::text AS lifecycle_status
  FROM custody_heads h
  JOIN visible_books vb ON vb.id = h.book_id
  LEFT JOIN trading.trade_references tr ON (tr.catalog_id, tr.trade_id) = (h.catalog_id, h.trade_id)
  LEFT JOIN trading.booking_facts bf ON (bf.catalog_id, bf.trade_id) = (h.catalog_id, h.trade_id)
   AND security.trading_visible(bf.catalog_id, bf.publication_order, bf.effective_at)
  LEFT JOIN trading.gas_park_custody_instruments i
   ON (i.catalog_id, i.instrument_id) = (h.catalog_id, h.instrument_id)
   AND trading.gas_owned_visible(i.catalog_id, i.publication_order, i.effective_at, context, as_of)
   AND security.market_fact_visible(i.catalog_id, i.definition_revision_id, NULL)
   AND security.reference_access(i.reference_catalog_id, 'ReadMarketData')
   AND security.reference_version_visible(i.reference_catalog_id, i.reference_revision_id)
  WHERE trades IS NULL OR h.trade_id = ANY(trades)
 ),
 transport_rows AS (
  SELECT
   h.trade_id, 1::integer AS revision, h.book_id, 'physical_gas_transport'::text AS product,
   tr.reference_number AS trade_reference,
   bf.trade_date,
   h.legal_entity_id, h.counterparty_id, NULL::uuid AS trader_id,
   CASE WHEN ent.product_code IS NOT NULL THEN ARRAY[ent.product_code::text] ELSE ARRAY[]::text[] END AS commodities,
   CASE WHEN i.currency_code IS NOT NULL THEN ARRAY[i.currency_code::text] ELSE ARRAY[]::text[] END AS currencies,
   (ent.from_at AT TIME ZONE 'UTC')::date AS delivery_from,
   ((ent.through_at - interval '1 microsecond') AT TIME ZONE 'UTC')::date AS delivery_to,
   ((ent.through_at - interval '1 microsecond') AT TIME ZONE 'UTC')::date AS maturity_date,
   CASE WHEN st.status = 'closed' THEN 'closed'::text ELSE 'active'::text END AS lifecycle_status
  FROM trading.gas_transport_financial_trades h
  JOIN visible_books vb ON vb.id = h.book_id
  LEFT JOIN trading.trade_references tr ON (tr.catalog_id, tr.trade_id) = (h.catalog_id, h.trade_id)
  LEFT JOIN trading.booking_facts bf ON (bf.catalog_id, bf.trade_id) = (h.catalog_id, h.trade_id)
   AND security.trading_visible(bf.catalog_id, bf.publication_order, bf.effective_at)
  LEFT JOIN trading.gas_transport_financial_instruments i
   ON (i.catalog_id, i.instrument_id) = (h.catalog_id, h.instrument_id)
   AND security.trading_visible(i.catalog_id, i.publication_order, i.effective_at)
   AND security.market_fact_visible(i.catalog_id, i.definition_revision_id, NULL)
   AND security.reference_access(i.valuation_reference_catalog_id, 'ReadMarketData')
   AND security.reference_version_visible(i.valuation_reference_catalog_id, i.valuation_reference_revision_id)
  LEFT JOIN trading.gas_transport_capacity_entitlements ent
   ON (ent.catalog_id, ent.id) = (h.catalog_id, h.entitlement_id)
   AND security.trading_visible(ent.catalog_id, ent.publication_order, ent.effective_at)
   AND security.reference_access(ent.reference_catalog_id, 'ReadMarketData')
   AND security.reference_version_visible(ent.reference_catalog_id, ent.reference_revision_id)
  LEFT JOIN LATERAL (
   SELECT s.status
   FROM trading.gas_transport_financial_states s
   WHERE s.catalog_id = h.catalog_id AND s.trade_id = h.trade_id
    AND security.trading_visible(s.catalog_id, s.publication_order, s.effective_at)
   ORDER BY s.revision DESC
   LIMIT 1
  ) st ON true
  WHERE h.catalog_id = catalog
   AND security.trading_visible(h.catalog_id, h.publication_order, h.effective_at)
   AND (trades IS NULL OR h.trade_id = ANY(trades))
 ),
 combined AS (
  SELECT * FROM gas_rows
  UNION ALL SELECT * FROM storage_rows
  UNION ALL SELECT * FROM park_loan_rows
  UNION ALL SELECT * FROM custody_rows
  UNION ALL SELECT * FROM transport_rows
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
  OR (can_owned AND security.trading_access(catalog, 'ReadGasOwnedHoldings') IS NOT TRUE)
  OR (can_ops AND security.trading_access(catalog, 'ReadGasOperations') IS NOT TRUE)
 THEN RAISE EXCEPTION 'trade_query_denied' USING ERRCODE='42501'; END IF;
 RETURN result;
END$$;
ALTER FUNCTION security.gas_trade_query_candidates(uuid, uuid[], uuid[]) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION security.gas_trade_query_candidates(uuid, uuid[], uuid[]) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION security.gas_trade_query_candidates(uuid, uuid[], uuid[]) TO openetrm_runtime;

-- Lift hardcoded 256-trade caps across Gas scope functions to 100,000 (D534 ceiling).
DO $$
DECLARE
 item record;
 helper pg_proc;
 definition text;
 updated text;
 expected_acl constant text[] := ARRAY[
  'openetrm_risk_worker=X/openetrm_security_owner',
  'openetrm_runtime=X/openetrm_security_owner',
  'openetrm_security_owner=X/openetrm_security_owner'
 ];
BEGIN
 FOR item IN
  SELECT * FROM (VALUES
   ('security.gas_position_scope(uuid,uuid[],uuid[],uuid[])', 'c4a0fbd087eea0d4c9eb03793770c9b75fedfe8acc040e868001a229d12b07ff'),
   ('security.gas_storage_position_scope(uuid,uuid[],uuid[],uuid[])', '595e1a8f4d3918441ce2f32292b4bec82f62fb3a72455449fc3b159aa19a55a6'),
   ('security.risk_gas_park_loan_trade_heads(uuid,uuid[],uuid[])', 'abc1ed09c924317029f736403880b1e6bf34efe57f179a355f73a79860273e29'),
   ('security.risk_gas_park_custody_trade_heads(uuid,uuid[],uuid[])', '49a378e1a61205f8cf8c1453c05c3d38484bc055f71750f42ad55d5f73f49db5')
  ) t(sig, expected_hash)
 LOOP
  SELECT * INTO helper FROM pg_proc WHERE oid = to_regprocedure(item.sig);
  IF helper.oid IS NULL THEN RAISE EXCEPTION 'trade_query_cap_upgrade: missing %', item.sig; END IF;
  definition := pg_get_functiondef(helper.oid);
  IF encode(sha256(convert_to(definition, 'UTF8')), 'hex') IS DISTINCT FROM item.expected_hash
   OR pg_get_userbyid(helper.proowner) IS DISTINCT FROM 'openetrm_security_owner'
   OR (SELECT array_agg(x::text ORDER BY x::text COLLATE "C") FROM unnest(coalesce(helper.proacl, acldefault('f', helper.proowner))) x)
    IS DISTINCT FROM expected_acl
  THEN RAISE EXCEPTION 'trade_query_cap_upgrade: unexpected helper %', item.sig; END IF;
  updated := replace(definition, 'cardinality(trades) NOT BETWEEN 1 AND 256', 'cardinality(trades) NOT BETWEEN 1 AND 100000');
  IF updated = definition THEN RAISE EXCEPTION 'trade_query_cap_upgrade: unchanged helper %', item.sig; END IF;
  EXECUTE updated;
 END LOOP;
END$$;

COMMIT;
