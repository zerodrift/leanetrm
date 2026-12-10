-- module: power
-- Scheduled ISO auction result collection (D582). The fenced power collector finds
-- newly published PJM annual FTR round results and ERCOT monthly CRR auction
-- results, registers each auction and records clearing prices for pricing nodes
-- already present in an operator-chosen network model. Operators provision each
-- feed and its time-of-use mapping explicitly; nothing is seeded.
-- Current consumers: PowerAuctionCollection.
BEGIN;
SET LOCAL search_path=pg_catalog;
SET LOCAL lock_timeout='5s';
-- Collector admission takes its session fence before the publication fence.
SELECT pg_advisory_xact_lock(730849110);
SELECT pg_advisory_xact_lock(730849102);

-- Operator-provisioned auction result feed of one collector: where its auctions are
-- registered and which network model resolves provider node identities.
CREATE TABLE power_data.auction_feeds(
 id uuid PRIMARY KEY,
 catalog_id uuid NOT NULL,
 collector_login name NOT NULL,
 feed text NOT NULL CHECK(feed IN('pjm_annual_ftr','ercot_monthly_crr')),
 iso_reference_catalog_id uuid NOT NULL,
 iso_reference_revision_id uuid NOT NULL,
 iso_market_code ref_data.code NOT NULL,
 network_model_id uuid NOT NULL,
 CHECK((feed='pjm_annual_ftr' AND iso_market_code='pjm') OR (feed='ercot_monthly_crr' AND iso_market_code='ercot')),
 UNIQUE(id,catalog_id,iso_reference_catalog_id,iso_reference_revision_id,iso_market_code),
 FOREIGN KEY(collector_login,catalog_id) REFERENCES power_data.collectors(login,catalog_id),
 FOREIGN KEY(iso_reference_catalog_id,iso_reference_revision_id,iso_market_code)
  REFERENCES ref_data.iso_markets(catalog_id,revision_id,code),
 FOREIGN KEY(catalog_id,network_model_id,iso_market_code)
  REFERENCES market_data.iso_network_models(catalog_id,id,iso_market_code)
);

-- Explicit mapping of each provider time-of-use label to a registered ISO TOU class.
-- An unmapped label in a published file refuses the whole document.
CREATE TABLE power_data.auction_feed_tou_classes(
 feed_id uuid NOT NULL,
 catalog_id uuid NOT NULL,
 iso_reference_catalog_id uuid NOT NULL,
 iso_reference_revision_id uuid NOT NULL,
 iso_market_code ref_data.code NOT NULL,
 provider_tou text NOT NULL CHECK(provider_tou=btrim(provider_tou) AND length(provider_tou) BETWEEN 1 AND 40),
 tou_class_code ref_data.code NOT NULL,
 PRIMARY KEY(feed_id,provider_tou),
 FOREIGN KEY(feed_id,catalog_id,iso_reference_catalog_id,iso_reference_revision_id,iso_market_code)
  REFERENCES power_data.auction_feeds(id,catalog_id,iso_reference_catalog_id,iso_reference_revision_id,iso_market_code),
 FOREIGN KEY(catalog_id,iso_reference_catalog_id,iso_reference_revision_id,iso_market_code,tou_class_code)
  REFERENCES market_data.iso_market_tou_classes(catalog_id,iso_reference_catalog_id,iso_reference_revision_id,iso_market_code,tou_class_code)
);

-- Operator retirement of a feed: a retired feed is never collected again. A feed and its TOU
-- mapping are immutable; a correction is a new feed, provisioned after the old one is retired.
CREATE TABLE power_data.auction_feed_retirements(
 feed_id uuid PRIMARY KEY REFERENCES power_data.auction_feeds(id),
 retired_at timestamptz NOT NULL
);

-- One recorded provider document per feed and document key; the collector skips recorded keys.
CREATE TABLE power_data.auction_documents(
 feed_id uuid NOT NULL REFERENCES power_data.auction_feeds(id),
 catalog_id uuid NOT NULL,
 document_key text NOT NULL CHECK(document_key ~ '^[A-Za-z0-9._:-]{1,160}$'),
 document_sha256 text NOT NULL CHECK(document_sha256 ~ '^[0-9a-f]{64}$'),
 auction_id uuid NOT NULL,
 actor_id uuid NOT NULL REFERENCES security.principals(id),
 recorded_at timestamptz NOT NULL,
 summary jsonb NOT NULL CHECK(jsonb_typeof(summary)='object' AND pg_column_size(summary)<=65536),
 PRIMARY KEY(feed_id,document_key),
 FOREIGN KEY(catalog_id,auction_id) REFERENCES market_data.iso_auctions(catalog_id,id)
);

DO $$DECLARE t text; BEGIN
 FOREACH t IN ARRAY ARRAY['auction_feeds','auction_feed_tou_classes','auction_feed_retirements','auction_documents'] LOOP
  EXECUTE format('ALTER TABLE power_data.%I OWNER TO openetrm_security_owner',t);
  EXECUTE format('ALTER TABLE power_data.%I ENABLE ROW LEVEL SECURITY',t);
  EXECUTE format('ALTER TABLE power_data.%I FORCE ROW LEVEL SECURITY',t);
  EXECUTE format('CREATE POLICY owner_access ON power_data.%I TO openetrm_security_owner USING(true) WITH CHECK(true)',t);
  EXECUTE format('REVOKE ALL ON power_data.%I FROM PUBLIC',t);
  EXECUTE format('GRANT ALL ON power_data.%I TO openetrm_security_owner',t);
  EXECUTE format('CREATE TRIGGER immutable_fact BEFORE UPDATE OR DELETE ON power_data.%I FOR EACH ROW EXECUTE FUNCTION market_data.guard_knowledge_receipt()',t);
 END LOOP;
END$$;

-- Owner-only: admit one of this worker's feeds under current grants and scopes.
CREATE FUNCTION power_data.admit_auction_feed(target uuid) RETURNS power_data.auction_feeds
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE catalog uuid;actor power_data.collectors;selected power_data.auction_feeds;
BEGIN
 catalog=power_data.worker_catalog();
 SELECT * INTO actor FROM power_data.collectors WHERE login=session_user;
 SELECT f.* INTO selected FROM power_data.auction_feeds f
  JOIN ref_data.revisions r ON(r.catalog_id,r.id,r.state)=(f.iso_reference_catalog_id,f.iso_reference_revision_id,'sealed')
  JOIN security.reference_catalog_scopes scope ON(scope.catalog_id,scope.tenant_id,scope.workspace_id)=(f.iso_reference_catalog_id,actor.tenant_id,actor.workspace_id)
  WHERE f.id=target AND f.catalog_id=catalog AND f.collector_login=session_user
   AND NOT EXISTS(SELECT 1 FROM power_data.auction_feed_retirements r WHERE r.feed_id=f.id);
 IF selected.id IS NULL THEN RAISE EXCEPTION 'collection_reference_scope' USING ERRCODE='42501';END IF;
 -- Registering auctions is a market definition, not only an observation import.
 IF NOT security.principal_has_permission(actor.principal_id,actor.tenant_id,actor.workspace_id,'WriteMarketDefinitions',clock_timestamp())
  THEN RAISE EXCEPTION 'collection_denied' USING ERRCODE='42501';END IF;
 RETURN selected;
END$$;

-- Collector-only: this worker's admitted feeds, their TOU mapping and the recorded document keys.
CREATE FUNCTION power_data.auction_feed_config() RETURNS jsonb
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp AS $$
DECLARE catalog uuid;f power_data.auction_feeds;result jsonb='[]'::jsonb;
BEGIN
 catalog=power_data.worker_catalog();PERFORM power_data.require_lock();
 FOR f IN SELECT * FROM power_data.auction_feeds a WHERE catalog_id=catalog AND collector_login=session_user
  AND NOT EXISTS(SELECT 1 FROM power_data.auction_feed_retirements r WHERE r.feed_id=a.id) ORDER BY feed,id LOOP
  PERFORM power_data.admit_auction_feed(f.id);
  result=result||jsonb_build_array(jsonb_build_object('id',f.id,'feed',f.feed,'isoMarketCode',f.iso_market_code,
   'touClasses',coalesce((SELECT jsonb_object_agg(t.provider_tou,t.tou_class_code) FROM power_data.auction_feed_tou_classes t WHERE t.feed_id=f.id),'{}'::jsonb),
   'recordedDocuments',coalesce((SELECT jsonb_agg(d.document_key ORDER BY d.document_key) FROM power_data.auction_documents d WHERE d.feed_id=f.id),'[]'::jsonb)));
 END LOOP;
 RETURN result;
END$$;

-- Collector-only: register one published auction document's auction and record its clearing
-- prices in one publication. Body:
-- {documentKey, documentSha256, auctionCode, roundNumber, deliveryFrom, deliveryTo, clearingKnownAtUtc,
--  nodal:[{tou, node, price}], options:[{tou, source, sink, price}]}
-- Nodes are provider identities (iso_pricing_nodes.external_node_id) in the feed's network model,
-- active during delivery. Rows for other nodes are counted, never stored. The feed fixes the auction
-- kind, round range, delivery period and price unit basis. A recorded document key returns its
-- recorded summary for the same file and is refused for a different file (D238).
-- Row estimates for jsonb rows are fixed and small; nested loops over whole documents are refused.
CREATE FUNCTION power_data.record_auction_document(target uuid,body jsonb) RETURNS jsonb
LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog,pg_temp SET TimeZone='UTC' SET enable_nestloop=off AS $$
DECLARE
 catalog uuid;worker power_data.collectors;f power_data.auction_feeds;mkt ref_data.iso_markets;
 prior power_data.auction_documents;existing market_data.iso_auctions;
 d_key text;d_sha text;a_code text;a_kind text;r_num integer;d_from date;d_to date;known_raw text;known_at timestamptz;
 unit_basis text;a_hash bytea;auction uuid;ordinal integer;
 nodal_count integer;option_count integer;bad integer;
 nodal_matched integer;option_matched integer;inserted_nodal integer;inserted_options integer;changed jsonb;summary jsonb;
BEGIN
 catalog=power_data.worker_catalog();PERFORM power_data.require_lock();
 SELECT * INTO worker FROM power_data.collectors WHERE login=session_user;
 f=power_data.admit_auction_feed(target);
 IF body IS NULL OR jsonb_typeof(body)<>'object' OR pg_column_size(body)>64000000
  OR body-ARRAY['documentKey','documentSha256','auctionCode','roundNumber','deliveryFrom','deliveryTo','clearingKnownAtUtc','nodal','options']<>'{}'::jsonb
  OR NOT(body ?& ARRAY['documentKey','documentSha256','auctionCode','roundNumber','deliveryFrom','deliveryTo','clearingKnownAtUtc','nodal','options'])
  OR jsonb_typeof(body->'nodal')<>'array' OR jsonb_typeof(body->'options')<>'array'
  OR jsonb_typeof(body->'roundNumber')<>'number' THEN RAISE EXCEPTION 'collection_input';END IF;
 d_key=body->>'documentKey';d_sha=body->>'documentSha256';a_code=body->>'auctionCode';
 known_raw=body->>'clearingKnownAtUtc';
 IF d_key IS NULL OR d_key !~ '^[A-Za-z0-9._:-]{1,160}$' OR d_sha IS NULL OR d_sha !~ '^[0-9a-f]{64}$'
  OR a_code IS NULL OR known_raw IS NULL OR known_raw !~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}:[0-9]{2}Z$'
  OR body->>'deliveryFrom' !~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}$' OR body->>'deliveryTo' !~ '^[0-9]{4}-[0-9]{2}-[0-9]{2}$'
  THEN RAISE EXCEPTION 'collection_input';END IF;
 r_num=(body->>'roundNumber')::integer;d_from=(body->>'deliveryFrom')::date;d_to=(body->>'deliveryTo')::date;known_at=known_raw::timestamptz;
 -- The feed fixes the auction's shape.
 IF f.feed='pjm_annual_ftr' THEN
  a_kind='annual';unit_basis='per_mw_period';
  IF a_code !~ '^PJM-ANNUAL-[0-9]{4}-[0-9]{4}$' OR r_num NOT BETWEEN 1 AND 4
   OR d_from<>make_date(substr(a_code,12,4)::integer,6,1) OR d_to<>(d_from+interval '1 year')::date
   OR substr(a_code,17,4)::integer<>extract(year FROM d_to)::integer THEN RAISE EXCEPTION 'collection_input';END IF;
 ELSE
  a_kind='monthly';unit_basis='per_mw_hour';
  IF a_code !~ '^ERCOT-MONTHLY-[0-9]{4}-[0-9]{2}$' OR r_num<>1
   OR d_from<>make_date(substr(a_code,15,4)::integer,substr(a_code,20,2)::integer,1) OR d_to<>(d_from+interval '1 month')::date
   THEN RAISE EXCEPTION 'collection_input';END IF;
 END IF;
 IF NOT isfinite(known_at) OR known_at>clock_timestamp()+interval '1 hour' THEN RAISE EXCEPTION 'collection_input';END IF;
 SELECT * INTO STRICT mkt FROM ref_data.iso_markets WHERE(catalog_id,revision_id,code)=(f.iso_reference_catalog_id,f.iso_reference_revision_id,f.iso_market_code);

 -- Pass 1: validate every row before anything is published. No temporary tables: a caller's
 -- session could pre-create one under the same name.
 nodal_count=jsonb_array_length(body->'nodal');option_count=jsonb_array_length(body->'options');
 IF nodal_count+option_count NOT BETWEEN 1 AND 400000 OR (option_count>0 AND NOT mkt.ftr_supports_options)
  THEN RAISE EXCEPTION 'collection_input';END IF;
 SELECT count(*) INTO bad FROM jsonb_array_elements(body->'nodal') e
  WHERE jsonb_typeof(e.value)<>'object' OR e.value-ARRAY['tou','node','price']<>'{}'::jsonb OR NOT(e.value ?& ARRAY['tou','node','price'])
   OR jsonb_typeof(e.value->'tou')<>'string' OR jsonb_typeof(e.value->'node')<>'string' OR jsonb_typeof(e.value->'price')<>'string'
   OR e.value->>'price' !~ '^-?[0-9]{1,9}(\.[0-9]{1,12})?$' OR length(e.value->>'node') NOT BETWEEN 1 AND 80;
 IF bad>0 THEN RAISE EXCEPTION 'collection_input';END IF;
 SELECT count(*) INTO bad FROM jsonb_array_elements(body->'options') e
  WHERE jsonb_typeof(e.value)<>'object' OR e.value-ARRAY['tou','source','sink','price']<>'{}'::jsonb OR NOT(e.value ?& ARRAY['tou','source','sink','price'])
   OR jsonb_typeof(e.value->'tou')<>'string' OR jsonb_typeof(e.value->'source')<>'string' OR jsonb_typeof(e.value->'sink')<>'string'
   OR jsonb_typeof(e.value->'price')<>'string' OR e.value->>'price' !~ '^-?[0-9]{1,9}(\.[0-9]{1,12})?$'
   OR length(e.value->>'source') NOT BETWEEN 1 AND 80 OR length(e.value->>'sink') NOT BETWEEN 1 AND 80 OR e.value->>'source'=e.value->>'sink';
 IF bad>0 THEN RAISE EXCEPTION 'collection_input';END IF;
 IF EXISTS(SELECT 1 FROM jsonb_to_recordset(body->'nodal') i(tou text,node text) GROUP BY tou,node HAVING count(*)>1)
  OR EXISTS(SELECT 1 FROM jsonb_to_recordset(body->'options') i(tou text,source text,sink text) GROUP BY tou,source,sink HAVING count(*)>1)
  THEN RAISE EXCEPTION 'iso_auction_duplicate_row' USING ERRCODE='22023';END IF;
 IF EXISTS(SELECT 1 FROM(SELECT i.tou FROM jsonb_to_recordset(body->'nodal') i(tou text) UNION SELECT i.tou FROM jsonb_to_recordset(body->'options') i(tou text))u
  WHERE NOT EXISTS(SELECT 1 FROM power_data.auction_feed_tou_classes t WHERE(t.feed_id,t.provider_tou)=(f.id,u.tou)))
  THEN RAISE EXCEPTION 'iso_auction_tou_unmapped' USING ERRCODE='22023';END IF;

 -- Publication fence, then the document's first outcome (D238).
 PERFORM pg_advisory_xact_lock(730849102);
 SELECT * INTO prior FROM power_data.auction_documents WHERE(feed_id,document_key)=(f.id,d_key);
 IF FOUND THEN
  IF prior.document_sha256<>d_sha THEN RAISE EXCEPTION 'iso_auction_document_conflict' USING ERRCODE='40001';END IF;
  RETURN prior.summary;
 END IF;

 -- Register the auction, or reuse the same registered auction.
 SELECT * INTO existing FROM market_data.iso_auctions a
  WHERE(a.catalog_id,a.iso_market_code,a.auction_code,a.round_number)=(catalog,f.iso_market_code,a_code,r_num);
 IF existing.id IS NOT NULL THEN
  IF(existing.iso_reference_catalog_id,existing.iso_reference_revision_id,existing.auction_kind,existing.delivery_from,existing.delivery_to)
   IS DISTINCT FROM(f.iso_reference_catalog_id,f.iso_reference_revision_id,a_kind,d_from,d_to)
   OR existing.status NOT IN('cleared','finalized') THEN RAISE EXCEPTION 'iso_auction_conflict' USING ERRCODE='40001';END IF;
  auction=existing.id;
 ELSE
  SELECT coalesce(max(publication_order),0)+1 INTO ordinal FROM trading.publications WHERE catalog_id=catalog;
  INSERT INTO trading.publications VALUES(catalog,ordinal,pg_current_xact_id());
  -- Same fact identity as market_data.iso_save_auction.
  a_hash=sha256(convert_to(jsonb_build_object(
   'isoReferenceCatalogId',f.iso_reference_catalog_id,'isoReferenceRevisionId',f.iso_reference_revision_id,'isoMarketCode',f.iso_market_code,
   'auctionKind',a_kind,'auctionCode',a_code,'roundNumber',r_num,
   'deliveryFrom',to_char(d_from,'YYYY-MM-DD'),'deliveryTo',to_char(d_to,'YYYY-MM-DD'),
   'clearingKnownAtUtc',to_char(known_at,'YYYY-MM-DD"T"HH24:MI:SS.US"Z"'),'status','cleared')::text,'UTF8'));
  auction=gen_random_uuid();
  INSERT INTO market_data.iso_auctions VALUES(catalog,auction,f.iso_reference_catalog_id,f.iso_reference_revision_id,f.iso_market_code,
   a_kind,a_code,r_num,d_from,d_to,known_at,'cleared',worker.principal_id,ordinal,a_hash);
 END IF;

 -- Resolve provider node identities in the feed's network model during delivery, then keep only
 -- prices whose latest recorded fact differs.
 WITH nodes AS(
  SELECT n.id,n.external_node_id FROM market_data.iso_pricing_nodes n
  WHERE(n.catalog_id,n.network_model_id)=(catalog,f.network_model_id) AND n.active_from<d_to AND(n.active_to IS NULL OR n.active_to>d_from)),
 tou AS(SELECT provider_tou,tou_class_code::text AS code FROM power_data.auction_feed_tou_classes WHERE feed_id=f.id),
 matched AS(
  SELECT t.code AS tou_class_code,'obligation'::text AS right_type,n.id AS node_id,NULL::uuid AS source_node_id,NULL::uuid AS sink_node_id,trim_scale(i.price::numeric) AS price
  FROM jsonb_to_recordset(body->'nodal') i(tou text,node text,price text) JOIN tou t ON t.provider_tou=i.tou JOIN nodes n ON n.external_node_id=i.node
  UNION ALL
  SELECT t.code,'option',NULL,a.id,b.id,trim_scale(i.price::numeric)
  FROM jsonb_to_recordset(body->'options') i(tou text,source text,sink text,price text) JOIN tou t ON t.provider_tou=i.tou
  JOIN nodes a ON a.external_node_id=i.source JOIN nodes b ON b.external_node_id=i.sink),
 hashed AS(
  -- Same fact identity as market_data.iso_record_auction_clearing_prices.
  SELECT m.*,sha256(convert_to(jsonb_build_object(
   'auctionId',auction,'touClassCode',m.tou_class_code,'rightType',m.right_type,'nodeId',m.node_id,
   'sourceNodeId',m.source_node_id,'sinkNodeId',m.sink_node_id,'clearingPrice',m.price::text,
   'priceUnitBasis',unit_basis,'currencyCode',mkt.currency_code)::text,'UTF8')) AS fact_hash FROM matched m),
 latest AS(
  SELECT DISTINCT ON(p.tou_class_code,p.right_type,node_key,source_key,sink_key) p.tou_class_code::text AS tou_class_code,p.right_type,
   coalesce(p.node_id,'00000000-0000-0000-0000-000000000000') AS node_key,coalesce(p.source_node_id,'00000000-0000-0000-0000-000000000000') AS source_key,
   coalesce(p.sink_node_id,'00000000-0000-0000-0000-000000000000') AS sink_key,p.fact_hash
  FROM market_data.iso_auction_clearing_prices p WHERE(p.catalog_id,p.auction_id)=(catalog,auction)
  ORDER BY p.tou_class_code,p.right_type,node_key,source_key,sink_key,p.publication_order DESC)
 SELECT count(*) FILTER(WHERE h.right_type='obligation'),count(*) FILTER(WHERE h.right_type='option'),
  (SELECT count(*) FROM(SELECT 1 FROM matched GROUP BY tou_class_code,right_type,node_id,source_node_id,sink_node_id HAVING count(*)>1)c),
  coalesce(jsonb_agg(to_jsonb(h)-'fact_hash'||jsonb_build_object('fact_hash',encode(h.fact_hash,'hex')))
   FILTER(WHERE l.fact_hash IS DISTINCT FROM h.fact_hash),'[]'::jsonb)
 INTO nodal_matched,option_matched,bad,changed FROM hashed h LEFT JOIN latest l
  ON(l.tou_class_code,l.right_type,l.node_key,l.source_key,l.sink_key)=(h.tou_class_code,h.right_type,
   coalesce(h.node_id,'00000000-0000-0000-0000-000000000000'),coalesce(h.source_node_id,'00000000-0000-0000-0000-000000000000'),
   coalesce(h.sink_node_id,'00000000-0000-0000-0000-000000000000'));
 -- Two provider labels mapped to one class must not collide on a node or path.
 IF bad>0 THEN RAISE EXCEPTION 'iso_auction_duplicate_row' USING ERRCODE='22023';END IF;
 -- A document that matches no node of the feed's model points at a wrong model: nothing is recorded.
 IF nodal_matched+option_matched=0 THEN RAISE EXCEPTION 'iso_auction_no_matching_nodes' USING ERRCODE='22023';END IF;
 SELECT count(*) FILTER(WHERE c.right_type='obligation'),count(*) FILTER(WHERE c.right_type='option') INTO inserted_nodal,inserted_options
  FROM jsonb_to_recordset(changed) c(right_type text);
 IF jsonb_array_length(changed)>0 AND ordinal IS NULL THEN
  SELECT coalesce(max(publication_order),0)+1 INTO ordinal FROM trading.publications WHERE catalog_id=catalog;
  INSERT INTO trading.publications VALUES(catalog,ordinal,pg_current_xact_id());
 END IF;
 INSERT INTO market_data.iso_auction_clearing_prices
  SELECT catalog,gen_random_uuid(),auction,f.iso_reference_catalog_id,f.iso_reference_revision_id,f.iso_market_code,
   c.tou_class_code,c.right_type,c.node_id,c.source_node_id,c.sink_node_id,c.price,unit_basis,mkt.currency_code,
   'OfficialIsoApi',d_sha,worker.principal_id,ordinal,decode(c.fact_hash,'hex')
  FROM jsonb_to_recordset(changed) c(tou_class_code text,right_type text,node_id uuid,source_node_id uuid,sink_node_id uuid,price numeric,fact_hash text);
 summary=jsonb_build_object('documentKey',d_key,'auctionId',auction,'auctionCode',a_code,'roundNumber',r_num,
  'nodalRows',nodal_count,'optionRows',option_count,'unmatchedNodalRows',nodal_count-nodal_matched,'unmatchedOptionRows',option_count-option_matched,
  'recordedNodalPrices',inserted_nodal,'recordedOptionPrices',inserted_options,
  'unchangedPrices',nodal_matched+option_matched-inserted_nodal-inserted_options,'publicationOrder',ordinal);
 INSERT INTO power_data.auction_documents VALUES(f.id,catalog,d_key,d_sha,auction,worker.principal_id,clock_timestamp(),summary);
 -- Grant expiry is a clock boundary as well as a control-plane mutation.
 PERFORM power_data.admit_auction_feed(target);
 RETURN summary;
END$$;

ALTER FUNCTION power_data.admit_auction_feed(uuid) OWNER TO openetrm_security_owner;
ALTER FUNCTION power_data.auction_feed_config() OWNER TO openetrm_security_owner;
ALTER FUNCTION power_data.record_auction_document(uuid,jsonb) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION power_data.admit_auction_feed(uuid),power_data.auction_feed_config(),
 power_data.record_auction_document(uuid,jsonb) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION power_data.auction_feed_config(),power_data.record_auction_document(uuid,jsonb) TO openetrm_collector;
COMMIT;
