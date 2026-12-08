-- module: lng
-- D580: LNG module trade-query candidate projection (physical_lng) over official trading.* views (D542)
-- and lifting the hardcoded 256-trade cap on security.lng_position_scope to the D534 ceiling (100,000).
BEGIN;
SET LOCAL lock_timeout='5s';
SET LOCAL statement_timeout='15s';
SET LOCAL search_path=pg_catalog;
SELECT 1 FROM security.epoch WHERE id FOR UPDATE;

CREATE FUNCTION security.lng_trade_query_candidates(catalog uuid, books uuid[], trades uuid[])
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
 lng_heads AS (
  SELECT DISTINCT ON (r.trade_id) r.*
  FROM trading.lng_trade_revisions r
  WHERE r.catalog_id = catalog AND security.trading_visible(r.catalog_id, r.publication_order, r.effective_at)
  ORDER BY r.trade_id, r.revision DESC
 )
 SELECT coalesce(jsonb_agg(jsonb_build_object(
  'trade_id', h.trade_id,
  'revision', h.revision,
  'book_id', h.book_id,
  'product', 'physical_lng'::text,
  'trade_reference', tr.reference_number,
  'trade_date', to_char(bf.trade_date, 'YYYY-MM-DD'),
  'legal_entity_id', h.legal_entity_id,
  'counterparty_id', h.counterparty_id,
  'trader_id', NULL::uuid,
  'commodities', to_jsonb(CASE WHEN qs.commodity_code IS NOT NULL THEN ARRAY[qs.commodity_code::text] ELSE ARRAY[]::text[] END),
  'currencies', to_jsonb(CASE WHEN q.currency_code IS NOT NULL THEN ARRAY[q.currency_code::text] ELSE ARRAY[]::text[] END),
  'delivery_from', to_char(least((i.load_from AT TIME ZONE 'UTC')::date, (i.discharge_from AT TIME ZONE 'UTC')::date), 'YYYY-MM-DD'),
  'delivery_to', to_char(greatest(((i.load_to - interval '1 microsecond') AT TIME ZONE 'UTC')::date, ((i.discharge_to - interval '1 microsecond') AT TIME ZONE 'UTC')::date), 'YYYY-MM-DD'),
  'maturity_date', to_char(coalesce((i.payment_at AT TIME ZONE 'UTC')::date, greatest(((i.load_to - interval '1 microsecond') AT TIME ZONE 'UTC')::date, ((i.discharge_to - interval '1 microsecond') AT TIME ZONE 'UTC')::date)), 'YYYY-MM-DD'),
  'lifecycle_status', 'active'::text
 ) ORDER BY tr.reference_number NULLS LAST, h.trade_id), '[]'::jsonb)
 INTO result
 FROM lng_heads h
 JOIN visible_books vb ON vb.id = h.book_id
 LEFT JOIN trading.trade_references tr ON (tr.catalog_id, tr.trade_id) = (h.catalog_id, h.trade_id)
 LEFT JOIN trading.booking_facts bf ON (bf.catalog_id, bf.trade_id) = (h.catalog_id, h.trade_id)
  AND security.trading_visible(bf.catalog_id, bf.publication_order, bf.effective_at)
 LEFT JOIN trading.lng_instruments i
  ON (i.catalog_id, i.instrument_id) = (h.catalog_id, h.instrument_id)
  AND security.trading_visible(i.catalog_id, i.publication_order, i.effective_at)
 LEFT JOIN ref_data.quantity_specifications qs
  ON (qs.catalog_id, qs.revision_id, qs.code) = (h.reference_catalog_id, h.reference_revision_id, h.energy_quantity_code)
  AND security.reference_access(h.reference_catalog_id, 'ReadMarketData')
  AND security.reference_version_visible(h.reference_catalog_id, h.reference_revision_id)
 LEFT JOIN market_data.lng_valuation_assignments a
  ON (a.catalog_id, a.revision_id, a.code) = (i.catalog_id, i.definition_revision_id, i.assignment_code)
  AND security.market_fact_visible(a.catalog_id, a.revision_id, NULL)
  AND security.reference_access(a.reference_catalog_id, 'ReadMarketData')
  AND security.reference_version_visible(a.reference_catalog_id, a.reference_revision_id)
 LEFT JOIN market_data.curves c
  ON (c.catalog_id, c.revision_id, c.code) = (a.catalog_id, a.revision_id, a.curve_code)
 LEFT JOIN ref_data.quote_specifications q
  ON (q.catalog_id, q.revision_id, q.code) = (c.reference_catalog_id, c.reference_revision_id, c.quote_code)
  AND security.reference_access(c.reference_catalog_id, 'ReadMarketData')
  AND security.reference_version_visible(c.reference_catalog_id, c.reference_revision_id)
 WHERE trades IS NULL OR h.trade_id = ANY(trades);

 IF pg_has_role(session_user, 'openetrm_risk_worker', 'MEMBER')
  OR security.trading_access(catalog, 'ReadTrades') IS NOT TRUE
  OR security.market_access(catalog, 'ReadMarketData') IS NOT TRUE
 THEN RAISE EXCEPTION 'trade_query_denied' USING ERRCODE='42501'; END IF;
 RETURN result;
END$$;
ALTER FUNCTION security.lng_trade_query_candidates(uuid, uuid[], uuid[]) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION security.lng_trade_query_candidates(uuid, uuid[], uuid[]) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION security.lng_trade_query_candidates(uuid, uuid[], uuid[]) TO openetrm_runtime;

-- Lift hardcoded 256-trade cap on security.lng_position_scope to 100,000 (D534 ceiling).
DO $$
DECLARE
 signature constant text := 'security.lng_position_scope(uuid,uuid[],uuid[],uuid[])';
 expected_hash constant text := '8e1f57884095647b42783bdce35fbe24ec64d63b64d5c0ed15813c359b4e21e9';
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
