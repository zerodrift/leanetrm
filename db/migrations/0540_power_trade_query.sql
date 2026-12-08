-- module: power
-- D580: Power module trade-query candidate projection (ppa, operating_right, rec_forward, heat_rate_call,
-- iso_ftr_obligation, iso_ftr_option, iso_arr, iso_virtual) over official trading.* views (D542) and lifting the
-- hardcoded 256-trade caps on Power scope functions to the D534 ceiling (100,000).
BEGIN;
SET LOCAL lock_timeout='5s';
SET LOCAL statement_timeout='15s';
SET LOCAL search_path=pg_catalog;
SELECT 1 FROM security.epoch WHERE id FOR UPDATE;

CREATE FUNCTION security.power_trade_query_candidates(catalog uuid, books uuid[], trades uuid[])
 RETURNS jsonb
 LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog SET "TimeZone"='UTC' AS $$
DECLARE
 context uuid;
 as_of timestamptz;
 can_physical boolean;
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

 can_physical := security.has_permission('ReadPhysical') IS TRUE;

 WITH visible_books AS (
  SELECT b.id
  FROM trading.books b
  JOIN trading.portfolios p ON (p.catalog_id, p.id) = (b.catalog_id, b.portfolio_id)
  WHERE b.catalog_id = catalog
   AND b.id = ANY(books)
   AND security.trading_visible(b.catalog_id, b.publication_order, b.effective_at)
   AND security.trading_visible(p.catalog_id, p.publication_order, p.effective_at)
 ),
 ppa_heads AS (
  SELECT DISTINCT ON (r.trade_id) r.*
  FROM trading.ppa_trade_revisions r
  WHERE r.catalog_id = catalog
   AND security.trading_visible(r.catalog_id, r.publication_order, r.effective_at)
  ORDER BY r.trade_id, r.revision DESC
 ),
 ppa_rows AS (
  SELECT
   h.trade_id, h.revision, h.book_id, 'ppa'::text AS product,
   tr.reference_number AS trade_reference,
   bf.trade_date,
   h.legal_entity_id, h.counterparty_id, NULL::uuid AS trader_id,
   coalesce(meta.commodities, fallback_meta.commodities, ARRAY[]::text[]) AS commodities,
   coalesce(meta.currencies, fallback_meta.currencies, ARRAY[]::text[]) AS currencies,
   meta.delivery_from, meta.delivery_to, meta.delivery_to AS maturity_date,
   CASE WHEN h.event_kind = 'terminated' THEN 'terminated'::text ELSE 'active'::text END AS lifecycle_status
  FROM ppa_heads h
  JOIN visible_books vb ON vb.id = h.book_id
  LEFT JOIN trading.trade_references tr ON (tr.catalog_id, tr.trade_id) = (h.catalog_id, h.trade_id)
  LEFT JOIN trading.booking_facts bf ON (bf.catalog_id, bf.trade_id) = (h.catalog_id, h.trade_id)
   AND security.trading_visible(bf.catalog_id, bf.publication_order, bf.effective_at)
  LEFT JOIN LATERAL (
   SELECT
    array_agg(DISTINCT qs.commodity_code::text ORDER BY qs.commodity_code::text) FILTER (WHERE qs.commodity_code IS NOT NULL) AS commodities,
    array_agg(DISTINCT i.currency_code::text ORDER BY i.currency_code::text)
     FILTER (WHERE i.currency_code IS NOT NULL
      AND security.reference_access(i.reference_catalog_id, 'ReadMarketData')
      AND security.reference_version_visible(i.reference_catalog_id, i.reference_revision_id)) AS currencies,
    min((b.coverage_from AT TIME ZONE 'UTC')::date) AS delivery_from,
    max(((b.coverage_to - interval '1 microsecond') AT TIME ZONE 'UTC')::date) AS delivery_to
   FROM trading.ppa_revision_bindings b
   LEFT JOIN trading.ppa_instruments i
    ON (i.catalog_id, i.instrument_id) = (b.catalog_id, b.instrument_id)
    AND security.trading_visible(i.catalog_id, i.publication_order, i.effective_at)
    AND security.market_fact_visible(i.catalog_id, i.definition_revision_id, NULL)
   LEFT JOIN ref_data.quantity_specifications qs
    ON (qs.catalog_id, qs.revision_id, qs.code) = (i.reference_catalog_id, i.reference_revision_id, i.unit_quantity_code)
    AND security.reference_access(i.reference_catalog_id, 'ReadMarketData')
    AND security.reference_version_visible(i.reference_catalog_id, i.reference_revision_id)
   WHERE b.catalog_id = h.catalog_id AND b.trade_id = h.trade_id AND b.revision = h.revision
    AND security.trading_visible(b.catalog_id, b.publication_order, b.effective_at)
  ) meta ON true
  LEFT JOIN LATERAL (
   SELECT
    array_agg(DISTINCT qs.commodity_code::text ORDER BY qs.commodity_code::text) FILTER (WHERE qs.commodity_code IS NOT NULL) AS commodities,
    array_agg(DISTINCT i.currency_code::text ORDER BY i.currency_code::text)
     FILTER (WHERE i.currency_code IS NOT NULL
      AND security.reference_access(i.reference_catalog_id, 'ReadMarketData')
      AND security.reference_version_visible(i.reference_catalog_id, i.reference_revision_id)) AS currencies
   FROM trading.ppa_revision_bindings b
   LEFT JOIN trading.ppa_instruments i
    ON (i.catalog_id, i.instrument_id) = (b.catalog_id, b.instrument_id)
    AND security.trading_visible(i.catalog_id, i.publication_order, i.effective_at)
    AND security.market_fact_visible(i.catalog_id, i.definition_revision_id, NULL)
   LEFT JOIN ref_data.quantity_specifications qs
    ON (qs.catalog_id, qs.revision_id, qs.code) = (i.reference_catalog_id, i.reference_revision_id, i.unit_quantity_code)
    AND security.reference_access(i.reference_catalog_id, 'ReadMarketData')
    AND security.reference_version_visible(i.reference_catalog_id, i.reference_revision_id)
   WHERE h.event_kind = 'terminated' AND meta.commodities IS NULL AND meta.currencies IS NULL
    AND b.catalog_id = h.catalog_id AND b.trade_id = h.trade_id AND b.revision = 1
    AND security.trading_visible(b.catalog_id, b.publication_order, b.effective_at)
  ) fallback_meta ON true
  WHERE security.reference_access(h.reference_catalog_id, 'ReadMarketData')
   AND (trades IS NULL OR h.trade_id = ANY(trades))
 ),
 operating_heads AS (
  SELECT DISTINCT ON (r.trade_id) r.*
  FROM trading.operating_trade_revisions r
  WHERE can_physical AND r.catalog_id = catalog
   AND security.trading_visible(r.catalog_id, r.publication_order, r.effective_at)
  ORDER BY r.trade_id, r.revision DESC
 ),
 operating_rows AS (
  SELECT
   h.trade_id, h.revision, h.book_id, 'operating_right'::text AS product,
   tr.reference_number AS trade_reference,
   bf.trade_date,
   h.legal_entity_id, h.counterparty_id, NULL::uuid AS trader_id,
   CASE WHEN qs.commodity_code IS NOT NULL THEN ARRAY[qs.commodity_code::text] ELSE ARRAY[]::text[] END AS commodities,
   CASE WHEN i.currency_code IS NOT NULL THEN ARRAY[i.currency_code::text] ELSE ARRAY[]::text[] END AS currencies,
   (i.delivery_from AT TIME ZONE 'UTC')::date AS delivery_from,
   ((i.delivery_to - interval '1 microsecond') AT TIME ZONE 'UTC')::date AS delivery_to,
   ((i.delivery_to - interval '1 microsecond') AT TIME ZONE 'UTC')::date AS maturity_date,
   'active'::text AS lifecycle_status
  FROM operating_heads h
  JOIN visible_books vb ON vb.id = h.book_id
  LEFT JOIN trading.trade_references tr ON (tr.catalog_id, tr.trade_id) = (h.catalog_id, h.trade_id)
  LEFT JOIN trading.booking_facts bf ON (bf.catalog_id, bf.trade_id) = (h.catalog_id, h.trade_id)
   AND security.trading_visible(bf.catalog_id, bf.publication_order, bf.effective_at)
  LEFT JOIN trading.power_operating_instruments i
   ON (i.catalog_id, i.instrument_id) = (h.catalog_id, h.instrument_id)
   AND security.trading_visible(i.catalog_id, i.publication_order, i.effective_at)
   AND security.market_fact_visible(i.catalog_id, i.definition_revision_id, NULL)
   AND security.reference_access(i.reference_catalog_id, 'ReadMarketData')
   AND security.reference_version_visible(i.reference_catalog_id, i.reference_revision_id)
  LEFT JOIN ref_data.quantity_specifications qs
   ON (qs.catalog_id, qs.revision_id, qs.code) = (i.reference_catalog_id, i.reference_revision_id, i.quantity_code)
  WHERE trades IS NULL OR h.trade_id = ANY(trades)
 ),
 rec_heads AS (
  SELECT DISTINCT ON (r.trade_id) r.*
  FROM trading.rec_forward_trade_revisions r
  WHERE r.catalog_id = catalog AND security.trading_visible(r.catalog_id, r.publication_order, r.effective_at)
  ORDER BY r.trade_id, r.revision DESC
 ),
 rec_rows AS (
  SELECT
   h.trade_id, h.revision, h.book_id, 'rec_forward'::text AS product,
   tr.reference_number AS trade_reference,
   coalesce(h.trade_date, bf.trade_date) AS trade_date,
   h.legal_entity_id, h.counterparty_id, NULL::uuid AS trader_id,
   (SELECT coalesce(array_agg(DISTINCT c ORDER BY c), ARRAY[]::text[])
    FROM unnest(ARRAY[rqs.commodity_code::text, q.commodity_code::text]) c WHERE c IS NOT NULL) AS commodities,
   CASE WHEN q.currency_code IS NOT NULL THEN ARRAY[q.currency_code::text] ELSE ARRAY[]::text[] END AS currencies,
   (i.delivery_from AT TIME ZONE 'UTC')::date AS delivery_from,
   ((i.delivery_to - interval '1 microsecond') AT TIME ZONE 'UTC')::date AS delivery_to,
   ((i.delivery_to - interval '1 microsecond') AT TIME ZONE 'UTC')::date AS maturity_date,
   'active'::text AS lifecycle_status
  FROM rec_heads h
  JOIN visible_books vb ON vb.id = h.book_id
  LEFT JOIN trading.trade_references tr ON (tr.catalog_id, tr.trade_id) = (h.catalog_id, h.trade_id)
  LEFT JOIN trading.booking_facts bf ON (bf.catalog_id, bf.trade_id) = (h.catalog_id, h.trade_id)
   AND security.trading_visible(bf.catalog_id, bf.publication_order, bf.effective_at)
  LEFT JOIN trading.rec_forward_instruments i
   ON (i.catalog_id, i.instrument_id) = (h.catalog_id, h.instrument_id)
   AND security.market_fact_visible(i.catalog_id, i.definition_revision_id, NULL)
   AND security.reference_access(i.reference_catalog_id, 'ReadMarketData')
   AND security.reference_version_visible(i.reference_catalog_id, i.reference_revision_id)
  LEFT JOIN ref_data.rec_products rp
   ON (rp.catalog_id, rp.revision_id, rp.code) = (i.reference_catalog_id, i.reference_revision_id, i.product_code)
  LEFT JOIN ref_data.quantity_specifications rqs
   ON (rqs.catalog_id, rqs.revision_id, rqs.code) = (rp.catalog_id, rp.revision_id, rp.quantity_code)
  LEFT JOIN ref_data.quote_specifications q
   ON (q.catalog_id, q.revision_id, q.code) = (i.reference_catalog_id, i.reference_revision_id, i.consideration_quote_code)
  WHERE trades IS NULL OR h.trade_id = ANY(trades)
 ),
 hrc_heads AS (
  SELECT DISTINCT ON (r.trade_id) r.*
  FROM trading.heat_rate_call_trade_revisions r
  WHERE r.catalog_id = catalog AND security.trading_visible(r.catalog_id, r.publication_order, r.effective_at)
  ORDER BY r.trade_id, r.revision DESC
 ),
 hrc_rows AS (
  SELECT
   h.trade_id, h.revision, h.book_id, 'heat_rate_call'::text AS product,
   tr.reference_number AS trade_reference,
   bf.trade_date,
   h.legal_entity_id, h.counterparty_id, NULL::uuid AS trader_id,
   (SELECT coalesce(array_agg(DISTINCT c ORDER BY c), ARRAY[]::text[])
    FROM unnest(ARRAY[pq.commodity_code::text, fq.commodity_code::text]) c WHERE c IS NOT NULL) AS commodities,
   CASE WHEN i.currency_code IS NOT NULL THEN ARRAY[i.currency_code::text] ELSE ARRAY[]::text[] END AS currencies,
   i.delivery_from,
   CASE WHEN i.delivery_to IS NOT NULL THEN i.delivery_to - 1 ELSE NULL END AS delivery_to,
   CASE WHEN i.delivery_to IS NOT NULL THEN i.delivery_to - 1 ELSE NULL END AS maturity_date,
   'active'::text AS lifecycle_status
  FROM hrc_heads h
  JOIN visible_books vb ON vb.id = h.book_id
  LEFT JOIN trading.trade_references tr ON (tr.catalog_id, tr.trade_id) = (h.catalog_id, h.trade_id)
  LEFT JOIN trading.booking_facts bf ON (bf.catalog_id, bf.trade_id) = (h.catalog_id, h.trade_id)
   AND security.trading_visible(bf.catalog_id, bf.publication_order, bf.effective_at)
  LEFT JOIN trading.heat_rate_call_instruments i
   ON (i.catalog_id, i.instrument_id) = (h.catalog_id, h.instrument_id)
   AND security.trading_visible(i.catalog_id, i.publication_order, i.effective_at)
   AND security.market_fact_visible(i.catalog_id, i.definition_revision_id, NULL)
   AND security.reference_access(i.reference_catalog_id, 'ReadMarketData')
   AND security.reference_version_visible(i.reference_catalog_id, i.reference_revision_id)
  LEFT JOIN ref_data.quote_specifications pq
   ON (pq.catalog_id, pq.revision_id, pq.code) = (i.reference_catalog_id, i.reference_revision_id, i.power_quote_code)
  LEFT JOIN ref_data.quote_specifications fq
   ON (fq.catalog_id, fq.revision_id, fq.code) = (i.reference_catalog_id, i.reference_revision_id, i.fuel_quote_code)
  WHERE trades IS NULL OR h.trade_id = ANY(trades)
 ),
 ftr_heads AS (
  SELECT DISTINCT ON (r.trade_id) r.*
  FROM trading.iso_ftr_trade_revisions r
  WHERE r.catalog_id = catalog AND r.official AND security.trading_visible(r.catalog_id, r.publication_order, r.effective_at)
  ORDER BY r.trade_id, r.revision DESC
 ),
 ftr_rows AS (
  SELECT
   h.trade_id, h.revision, h.book_id, 'iso_ftr_obligation'::text AS product,
   tr.reference_number AS trade_reference,
   coalesce(h.trade_date, bf.trade_date) AS trade_date,
   h.legal_entity_id, h.counterparty_id, NULL::uuid AS trader_id,
   CASE WHEN qs.commodity_code IS NOT NULL THEN ARRAY[qs.commodity_code::text] ELSE ARRAY[]::text[] END AS commodities,
   CASE WHEN i.currency_code IS NOT NULL THEN ARRAY[i.currency_code::text] ELSE ARRAY[]::text[] END AS currencies,
   i.delivery_from,
   CASE WHEN i.delivery_to IS NOT NULL THEN i.delivery_to - 1 ELSE NULL END AS delivery_to,
   CASE WHEN i.delivery_to IS NOT NULL THEN i.delivery_to - 1 ELSE NULL END AS maturity_date,
   'active'::text AS lifecycle_status
  FROM ftr_heads h
  JOIN visible_books vb ON vb.id = h.book_id
  LEFT JOIN trading.trade_references tr ON (tr.catalog_id, tr.trade_id) = (h.catalog_id, h.trade_id)
  LEFT JOIN trading.booking_facts bf ON (bf.catalog_id, bf.trade_id) = (h.catalog_id, h.trade_id)
   AND security.trading_visible(bf.catalog_id, bf.publication_order, bf.effective_at)
  LEFT JOIN trading.iso_ftr_instruments i
   ON (i.catalog_id, i.instrument_id) = (h.catalog_id, h.instrument_id)
   AND security.market_fact_visible(i.catalog_id, i.definition_revision_id, NULL)
   AND security.reference_access(i.iso_reference_catalog_id, 'ReadMarketData')
   AND security.reference_version_visible(i.iso_reference_catalog_id, i.iso_reference_revision_id)
  LEFT JOIN ref_data.iso_markets im
   ON (im.catalog_id, im.revision_id, im.code) = (i.iso_reference_catalog_id, i.iso_reference_revision_id, i.iso_market_code)
  LEFT JOIN ref_data.quantity_specifications qs
   ON (qs.catalog_id, qs.revision_id, qs.code) = (im.catalog_id, im.revision_id, im.energy_quantity_code)
  WHERE trades IS NULL OR h.trade_id = ANY(trades)
 ),
 ftr_opt_heads AS (
  SELECT DISTINCT ON (r.trade_id) r.*
  FROM trading.iso_ftr_option_trade_revisions r
  WHERE r.catalog_id = catalog AND r.official AND security.trading_visible(r.catalog_id, r.publication_order, r.effective_at)
  ORDER BY r.trade_id, r.revision DESC
 ),
 ftr_opt_rows AS (
  SELECT
   h.trade_id, h.revision, h.book_id, 'iso_ftr_option'::text AS product,
   tr.reference_number AS trade_reference,
   coalesce(h.trade_date, bf.trade_date) AS trade_date,
   h.legal_entity_id, h.counterparty_id, NULL::uuid AS trader_id,
   CASE WHEN qs.commodity_code IS NOT NULL THEN ARRAY[qs.commodity_code::text] ELSE ARRAY[]::text[] END AS commodities,
   CASE WHEN i.currency_code IS NOT NULL THEN ARRAY[i.currency_code::text] ELSE ARRAY[]::text[] END AS currencies,
   i.delivery_from,
   CASE WHEN i.delivery_to IS NOT NULL THEN i.delivery_to - 1 ELSE NULL END AS delivery_to,
   CASE WHEN i.delivery_to IS NOT NULL THEN i.delivery_to - 1 ELSE NULL END AS maturity_date,
   'active'::text AS lifecycle_status
  FROM ftr_opt_heads h
  JOIN visible_books vb ON vb.id = h.book_id
  LEFT JOIN trading.trade_references tr ON (tr.catalog_id, tr.trade_id) = (h.catalog_id, h.trade_id)
  LEFT JOIN trading.booking_facts bf ON (bf.catalog_id, bf.trade_id) = (h.catalog_id, h.trade_id)
   AND security.trading_visible(bf.catalog_id, bf.publication_order, bf.effective_at)
  LEFT JOIN trading.iso_ftr_option_instruments i
   ON (i.catalog_id, i.instrument_id) = (h.catalog_id, h.instrument_id)
   AND security.market_fact_visible(i.catalog_id, i.definition_revision_id, NULL)
   AND security.reference_access(i.iso_reference_catalog_id, 'ReadMarketData')
   AND security.reference_version_visible(i.iso_reference_catalog_id, i.iso_reference_revision_id)
  LEFT JOIN ref_data.iso_markets im
   ON (im.catalog_id, im.revision_id, im.code) = (i.iso_reference_catalog_id, i.iso_reference_revision_id, i.iso_market_code)
  LEFT JOIN ref_data.quantity_specifications qs
   ON (qs.catalog_id, qs.revision_id, qs.code) = (im.catalog_id, im.revision_id, im.energy_quantity_code)
  WHERE trades IS NULL OR h.trade_id = ANY(trades)
 ),
 arr_heads AS (
  SELECT DISTINCT ON (r.trade_id) r.*
  FROM trading.iso_arr_allocations r
  WHERE r.catalog_id = catalog AND r.official AND security.trading_visible(r.catalog_id, r.publication_order, r.effective_at)
  ORDER BY r.trade_id, r.revision DESC
 ),
 arr_rows AS (
  SELECT
   h.trade_id, h.revision, h.book_id, 'iso_arr'::text AS product,
   tr.reference_number AS trade_reference,
   coalesce(h.trade_date, bf.trade_date) AS trade_date,
   h.legal_entity_id, h.counterparty_id, NULL::uuid AS trader_id,
   CASE WHEN qs.commodity_code IS NOT NULL THEN ARRAY[qs.commodity_code::text] ELSE ARRAY[]::text[] END AS commodities,
   CASE WHEN i.currency_code IS NOT NULL THEN ARRAY[i.currency_code::text] ELSE ARRAY[]::text[] END AS currencies,
   i.delivery_from,
   CASE WHEN i.delivery_to IS NOT NULL THEN i.delivery_to - 1 ELSE NULL END AS delivery_to,
   CASE WHEN i.delivery_to IS NOT NULL THEN i.delivery_to - 1 ELSE NULL END AS maturity_date,
   'active'::text AS lifecycle_status
  FROM arr_heads h
  JOIN visible_books vb ON vb.id = h.book_id
  LEFT JOIN trading.trade_references tr ON (tr.catalog_id, tr.trade_id) = (h.catalog_id, h.trade_id)
  LEFT JOIN trading.booking_facts bf ON (bf.catalog_id, bf.trade_id) = (h.catalog_id, h.trade_id)
   AND security.trading_visible(bf.catalog_id, bf.publication_order, bf.effective_at)
  LEFT JOIN trading.iso_arr_instruments i
   ON (i.catalog_id, i.instrument_id) = (h.catalog_id, h.instrument_id)
   AND security.market_fact_visible(i.catalog_id, i.definition_revision_id, NULL)
   AND security.reference_access(i.iso_reference_catalog_id, 'ReadMarketData')
   AND security.reference_version_visible(i.iso_reference_catalog_id, i.iso_reference_revision_id)
  LEFT JOIN ref_data.iso_markets im
   ON (im.catalog_id, im.revision_id, im.code) = (i.iso_reference_catalog_id, i.iso_reference_revision_id, i.iso_market_code)
   LEFT JOIN ref_data.quantity_specifications qs
    ON (qs.catalog_id, qs.revision_id, qs.code) = (im.catalog_id, im.revision_id, im.energy_quantity_code)
   WHERE trades IS NULL OR h.trade_id = ANY(trades)
  ),
  virtual_heads AS (
   SELECT DISTINCT ON (r.trade_id) r.*
   FROM trading.iso_virtual_trade_revisions r
   WHERE r.catalog_id = catalog AND r.official AND security.trading_visible(r.catalog_id, r.publication_order, r.effective_at)
   ORDER BY r.trade_id, r.revision DESC
  ),
  virtual_rows AS (
   SELECT
    h.trade_id, h.revision, h.book_id, 'iso_virtual'::text AS product,
    tr.reference_number AS trade_reference,
    coalesce(h.trade_date, bf.trade_date) AS trade_date,
    h.legal_entity_id, h.counterparty_id, NULL::uuid AS trader_id,
    CASE WHEN qs.commodity_code IS NOT NULL THEN ARRAY[qs.commodity_code::text] ELSE ARRAY[]::text[] END AS commodities,
    CASE WHEN i.currency_code IS NOT NULL THEN ARRAY[i.currency_code::text] ELSE ARRAY[]::text[] END AS currencies,
    i.operating_date AS delivery_from,
    i.operating_date AS delivery_to,
    i.operating_date AS maturity_date,
    'active'::text AS lifecycle_status
   FROM virtual_heads h
   JOIN visible_books vb ON vb.id = h.book_id
   LEFT JOIN trading.trade_references tr ON (tr.catalog_id, tr.trade_id) = (h.catalog_id, h.trade_id)
   LEFT JOIN trading.booking_facts bf ON (bf.catalog_id, bf.trade_id) = (h.catalog_id, h.trade_id)
    AND security.trading_visible(bf.catalog_id, bf.publication_order, bf.effective_at)
   LEFT JOIN trading.iso_virtual_instruments i
    ON (i.catalog_id, i.instrument_id) = (h.catalog_id, h.instrument_id)
    AND security.market_fact_visible(i.catalog_id, i.definition_revision_id, NULL)
    AND security.reference_access(i.iso_reference_catalog_id, 'ReadMarketData')
    AND security.reference_version_visible(i.iso_reference_catalog_id, i.iso_reference_revision_id)
   LEFT JOIN ref_data.iso_markets im
    ON (im.catalog_id, im.revision_id, im.code) = (i.iso_reference_catalog_id, i.iso_reference_revision_id, i.iso_market_code)
   LEFT JOIN ref_data.quantity_specifications qs
    ON (qs.catalog_id, qs.revision_id, qs.code) = (im.catalog_id, im.revision_id, im.energy_quantity_code)
   WHERE trades IS NULL OR h.trade_id = ANY(trades)
  ),
  combined AS (
   SELECT * FROM ppa_rows
   UNION ALL SELECT * FROM operating_rows
   UNION ALL SELECT * FROM rec_rows
   UNION ALL SELECT * FROM hrc_rows
   UNION ALL SELECT * FROM ftr_rows
   UNION ALL SELECT * FROM ftr_opt_rows
   UNION ALL SELECT * FROM arr_rows
   UNION ALL SELECT * FROM virtual_rows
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
   OR (can_physical AND security.has_permission('ReadPhysical') IS NOT TRUE)
  THEN RAISE EXCEPTION 'trade_query_denied' USING ERRCODE='42501'; END IF;
  RETURN result;
 END$$;
 ALTER FUNCTION security.power_trade_query_candidates(uuid, uuid[], uuid[]) OWNER TO openetrm_security_owner;
 REVOKE ALL ON FUNCTION security.power_trade_query_candidates(uuid, uuid[], uuid[]) FROM PUBLIC;
 GRANT EXECUTE ON FUNCTION security.power_trade_query_candidates(uuid, uuid[], uuid[]) TO openetrm_runtime;

 -- Lift hardcoded 256-trade caps across Power scope functions to 100,000 (D534 ceiling).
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
    ('security.risk_ppa_trade_heads(uuid,uuid[],uuid[])', '03e17c8e4973f470dcbf62c403bc891f066eadecf7132cdb84bdc15fbf054f0d'),
    ('security.operating_position_scope(uuid,uuid[],uuid[],uuid[])', '88a2b0c5debefdeaf5de030bdb4d83912a5188d51c4d68ce730fdf460a3a1117'),
    ('security.rec_forward_position_scope(uuid,uuid[],uuid[],uuid[])', '065e358d22286df2b97e57f379fae3b34238eb93e13617733d8e96c0ce595045'),
    ('security.heat_rate_call_position_scope(uuid,uuid[],uuid[],uuid[])', '55a1965a1802a285475090b73af0b40afc0e898cfef84afd43c28c9653a79778'),
    ('security.iso_ftr_position_scope(uuid,uuid[],uuid[],uuid[])', '29cdfadfa4535c1e29d88a0ecb83337e34894bf111cf61b5b0ad909602b1345d'),
    ('security.iso_ftr_option_position_scope(uuid,uuid[],uuid[],uuid[])', 'da81895162fe5d18bad84f5a973a232de4fa9af97ecffac14d55b39ead30ec57'),
    ('security.iso_arr_position_scope(uuid,uuid[],uuid[],uuid[])', 'd5f216739ed115e0dc29adf1656cbc7834ea6c76155b93ab86bd9bfe6914c6ab'),
    ('security.iso_virtual_position_scope(uuid,uuid[],uuid[],uuid[])', '70d8e3d1606694258de3b453fdb499ec8cfb458f3532724e012f64930281e2ba')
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
