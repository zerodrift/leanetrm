-- module: core
-- D580 Phase 3: Persist canonical trade_query_v1 predicate digests, resolved
-- trade-revision snapshots (risk.job_trades) for portfolio risk jobs,
-- portfolio references (risk.run_definition_portfolios), and convert
-- risk.run_definition_versions book scopes to canonical query_json (D541).
-- Pre-cutover retained risk.jobs remain untouched with NULL query columns so
-- read-only replay and pre-cutover evidence stay immutable.
BEGIN;
SET LOCAL search_path = pg_catalog;
SET LOCAL lock_timeout = '5s';
SELECT pg_advisory_xact_lock(730849102);
SELECT 1 FROM security.epoch FOR UPDATE;

-- ============================================================================
-- 0. D541 Predecessor Helper Upgrade Guards
-- ============================================================================
DO $guard$
DECLARE
  spec record;
  p pg_proc;
  actual_acl text[];
BEGIN
  FOR spec IN SELECT * FROM (VALUES
    ('risk.guard_inputs()',
     'f2f8f7cf892136854e2e04209dbb021bd6242a897780c7dbba3318d120520933',
     false, 'plpgsql',
     ARRAY['openetrm_security_owner=X/openetrm_security_owner']::text[]),
    ('risk.owned_attempt(uuid,uuid,boolean,boolean)',
     '965c52f6d9f3082d55be3b2152eb669e5cbc36bbc13dcfad310cf79f4cd81b20',
     true, 'plpgsql',
     ARRAY['openetrm_security_owner=X/openetrm_security_owner']::text[]),
    ('risk.owner(uuid)',
     '5dd0e1c4821c98268ece7b8d567bd59f30d95ede967158f96b158dd83c104a6a',
     true, 'plpgsql',
     ARRAY['openetrm_security_owner=X/openetrm_security_owner']::text[]),
    ('risk.replay_submission(uuid,uuid,jsonb)',
     'f41873afcb161623ea5a3b1d4e5c7e6a2c18fb3dc5d8e6b4b6163262315ef253',
     true, 'plpgsql',
     ARRAY[
       'openetrm_runtime=X/openetrm_security_owner',
       'openetrm_security_owner=X/openetrm_security_owner'
     ]::text[]),
    ('risk.submit_portfolio(uuid,uuid,uuid,uuid,timestamp with time zone,jsonb,jsonb,jsonb)',
     '678fa2971f8803c0cb4522f03a30e593913a8b0debb5a4b13a738fadfcdfa954',
     true, 'plpgsql',
     ARRAY[
       'openetrm_runtime=X/openetrm_security_owner',
       'openetrm_security_owner=X/openetrm_security_owner'
     ]::text[]),
    ('risk.summary(risk.jobs)',
     '94b71209b5916015a0bd65dcba8338452c79245c5d031c8a8a567f53df1666fa',
     false, 'plpgsql',
     ARRAY['openetrm_security_owner=X/openetrm_security_owner']::text[])
  ) v(signature, expected_sha, expected_secdef, expected_lang, expected_acl) LOOP
    SELECT * INTO STRICT p FROM pg_proc WHERE oid = to_regprocedure(spec.signature);
    SELECT array_agg(x::text ORDER BY x::text COLLATE "C") INTO actual_acl
    FROM unnest(coalesce(p.proacl, acldefault('f', p.proowner))) x;
    IF encode(sha256(convert_to(pg_get_functiondef(p.oid), 'UTF8')), 'hex') <> spec.expected_sha
       OR p.proowner <> 'openetrm_security_owner'::regrole
       OR p.prosecdef IS DISTINCT FROM spec.expected_secdef
       OR p.provolatile <> 'v' OR p.proisstrict OR p.proleakproof OR p.proparallel <> 'u'
       OR (SELECT lanname FROM pg_language WHERE oid = p.prolang) <> spec.expected_lang
       OR p.proconfig IS DISTINCT FROM ARRAY['search_path=pg_catalog']
       OR actual_acl IS DISTINCT FROM spec.expected_acl
    THEN
      RAISE EXCEPTION 'risk_trade_query_upgrade: unexpected helper %', spec.signature;
    END IF;
  END LOOP;
EXCEPTION
  WHEN no_data_found THEN
    RAISE EXCEPTION 'risk_trade_query_upgrade: missing predecessor helper';
END$guard$;

-- ============================================================================
-- 1. Additive Trade Query Provenance Columns on risk.jobs
-- ============================================================================
ALTER TABLE risk.jobs
  ADD COLUMN query_json jsonb,
  ADD COLUMN predicate_digest text,
  ADD COLUMN resolved_set_sha256 text,
  ADD CONSTRAINT risk_jobs_trade_query_coherence
    CHECK (
      (query_json IS NULL AND predicate_digest IS NULL AND resolved_set_sha256 IS NULL)
      OR (
        query_json IS NOT NULL
        AND jsonb_typeof(query_json) = 'object'
        AND (query_json->'version') = '1'::jsonb
        AND (query_json->>'mode') IN ('query', 'explicit_trades')
        AND predicate_digest ~ '^trade_query_v1:[0-9a-f]{64}$'
        AND resolved_set_sha256 ~ '^[0-9a-f]{64}$'
      )
    );

-- Preserve immutability of all prior columns while permitting the one-time
-- admission transition (NULL -> NOT NULL while remaining queued) of the new
-- trade-query provenance columns inside risk.submit_portfolio_query.
CREATE OR REPLACE FUNCTION risk.guard_inputs() RETURNS trigger
LANGUAGE plpgsql SET search_path = pg_catalog AS $$
BEGIN
 IF TG_OP = 'DELETE'
  OR OLD.http_submission IS NOT NULL AND NEW.http_submission IS DISTINCT FROM OLD.http_submission
  OR OLD.binary64_receipt IS NOT NULL AND NEW.binary64_receipt IS DISTINCT FROM OLD.binary64_receipt
  OR (OLD.query_json IS NOT NULL OR OLD.state <> 'queued' OR NEW.state <> 'queued') AND NEW.query_json IS DISTINCT FROM OLD.query_json
  OR (OLD.predicate_digest IS NOT NULL OR OLD.state <> 'queued' OR NEW.state <> 'queued') AND NEW.predicate_digest IS DISTINCT FROM OLD.predicate_digest
  OR (OLD.resolved_set_sha256 IS NOT NULL OR OLD.state <> 'queued' OR NEW.state <> 'queued') AND NEW.resolved_set_sha256 IS DISTINCT FROM OLD.resolved_set_sha256
  OR (to_jsonb(NEW) - ARRAY['state','attempt','worker_login','lease_token','lease_expires_at','attempt_security_generation','started_at','finished_at','result','error_code','http_submission','binary64_receipt','query_json','predicate_digest','resolved_set_sha256'])
   IS DISTINCT FROM (to_jsonb(OLD) - ARRAY['state','attempt','worker_login','lease_token','lease_expires_at','attempt_security_generation','started_at','finished_at','result','error_code','http_submission','binary64_receipt','query_json','predicate_digest','resolved_set_sha256'])
 THEN RAISE EXCEPTION 'risk_job_immutable' USING ERRCODE = '55000'; END IF;
 RETURN NEW;
END$$;
ALTER FUNCTION risk.guard_inputs() OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION risk.guard_inputs() FROM PUBLIC;

-- ============================================================================
-- 2. Immutable Pinned Trade-Revision Snapshot Table (risk.job_trades)
-- ============================================================================
CREATE TABLE risk.job_trades (
  job_id uuid NOT NULL REFERENCES risk.jobs(id),
  trade_id uuid NOT NULL CHECK (trade_id <> '00000000-0000-0000-0000-000000000000'::uuid),
  revision integer NOT NULL CHECK (revision >= 1),
  PRIMARY KEY (job_id, trade_id)
);
ALTER TABLE risk.job_trades OWNER TO openetrm_security_owner;
REVOKE ALL ON TABLE risk.job_trades FROM PUBLIC;
ALTER TABLE risk.job_trades ENABLE ROW LEVEL SECURITY;
ALTER TABLE risk.job_trades FORCE ROW LEVEL SECURITY;
GRANT SELECT, INSERT ON TABLE risk.job_trades TO openetrm_security_owner;
CREATE TRIGGER immutable_job_trades BEFORE UPDATE OR DELETE ON risk.job_trades
  FOR EACH ROW EXECUTE FUNCTION market_data.guard_knowledge_receipt();

-- ============================================================================
-- 3. Runtime Submission, Worker Lease-Fenced Read & Owner Query Read Helpers
-- ============================================================================
CREATE FUNCTION risk.submit_portfolio_query(
  catalog uuid,
  operation uuid,
  context uuid,
  revision uuid,
  valuation_at timestamptz,
  request jsonb,
  frame jsonb,
  submission jsonb,
  query_json jsonb,
  predicate_digest text,
  resolved_set_sha256 text,
  trade_ids uuid[],
  revisions integer[]
) RETURNS jsonb
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE
  existing uuid;
  existing_job risk.jobs;
  receipt jsonb;
  new_job_id uuid;
  trade_count integer;
  revision_count integer;
  bad_rows boolean;
  computed_digest text;
BEGIN
  IF query_json IS NULL
     OR jsonb_typeof(query_json) IS DISTINCT FROM 'object'
     OR (query_json->'version') IS DISTINCT FROM '1'::jsonb
     OR (query_json->>'mode') NOT IN ('query', 'explicit_trades')
     OR pg_column_size(query_json) > 4194304
     OR predicate_digest IS NULL OR predicate_digest !~ '^trade_query_v1:[0-9a-f]{64}$'
     OR resolved_set_sha256 IS NULL OR resolved_set_sha256 !~ '^[0-9a-f]{64}$'
  THEN
    RAISE EXCEPTION 'risk_job_input' USING ERRCODE = 'P0001';
  END IF;

  IF (trade_ids IS NOT NULL AND coalesce(array_ndims(trade_ids), 1) <> 1)
     OR (revisions IS NOT NULL AND coalesce(array_ndims(revisions), 1) <> 1)
  THEN
    RAISE EXCEPTION 'risk_job_input' USING ERRCODE = 'P0001';
  END IF;

  trade_count := coalesce(cardinality(trade_ids), 0);
  revision_count := coalesce(cardinality(revisions), 0);
  IF trade_count <> revision_count OR trade_count > 100000 THEN
    RAISE EXCEPTION 'risk_job_input' USING ERRCODE = 'P0001';
  END IF;

  IF trade_count > 0 THEN
    SELECT EXISTS (
      SELECT 1
      FROM unnest(trade_ids, revisions) AS t(trade_id, revision)
      WHERE t.trade_id IS NULL
         OR t.trade_id = '00000000-0000-0000-0000-000000000000'::uuid
         OR t.revision IS NULL
         OR t.revision < 1
    ) INTO bad_rows;
    IF bad_rows
       OR (SELECT count(DISTINCT t.trade_id) FROM unnest(trade_ids) AS t(trade_id)) <> trade_count
    THEN
      RAISE EXCEPTION 'risk_job_input' USING ERRCODE = 'P0001';
    END IF;
  END IF;

  SELECT encode(
    sha256(
      convert_to(
        coalesce(
          (SELECT string_agg(t.trade_id::text || ':' || t.revision::text, E'\n' ORDER BY t.trade_id::text COLLATE "C", t.revision)
           FROM unnest(trade_ids, revisions) AS t(trade_id, revision)),
          ''
        ),
        'UTF8'
      )
    ),
    'hex'
  ) INTO computed_digest;
  IF computed_digest IS DISTINCT FROM resolved_set_sha256 THEN
    RAISE EXCEPTION 'risk_job_input' USING ERRCODE = 'P0001';
  END IF;

  existing := risk.replay_submission(catalog, operation, submission);
  IF existing IS NOT NULL THEN
    existing_job := risk.owner(existing);
    IF existing_job.query_json IS DISTINCT FROM submit_portfolio_query.query_json
       OR existing_job.predicate_digest IS DISTINCT FROM submit_portfolio_query.predicate_digest
       OR existing_job.resolved_set_sha256 IS DISTINCT FROM submit_portfolio_query.resolved_set_sha256
    THEN
      RAISE EXCEPTION 'risk_job_conflict' USING ERRCODE = 'P0001';
    END IF;
    RETURN risk.summary(existing_job);
  END IF;

  receipt := risk.submit_portfolio(catalog, operation, context, revision, valuation_at, request, frame, submission);
  new_job_id := (receipt->>'jobId')::uuid;

  UPDATE risk.jobs AS j
     SET query_json = submit_portfolio_query.query_json,
         predicate_digest = submit_portfolio_query.predicate_digest,
         resolved_set_sha256 = submit_portfolio_query.resolved_set_sha256
   WHERE j.id = new_job_id
     AND j.query_json IS NULL
     AND j.state = 'queued';
  IF NOT FOUND THEN
    IF EXISTS (
      SELECT 1
      FROM risk.jobs j
      WHERE j.id = new_job_id
        AND j.query_json = submit_portfolio_query.query_json
        AND j.predicate_digest = submit_portfolio_query.predicate_digest
        AND j.resolved_set_sha256 = submit_portfolio_query.resolved_set_sha256
    ) THEN
      RETURN receipt;
    END IF;
    RAISE EXCEPTION 'risk_job_conflict' USING ERRCODE = 'P0001';
  END IF;

  IF trade_count > 0 THEN
    BEGIN
      INSERT INTO risk.job_trades(job_id, trade_id, revision)
      SELECT new_job_id, t.trade_id, t.revision
      FROM unnest(trade_ids, revisions) AS t(trade_id, revision);
    EXCEPTION
      WHEN unique_violation THEN
        RAISE EXCEPTION 'risk_job_input' USING ERRCODE = 'P0001';
    END;
  END IF;

  RETURN receipt;
END$$;
ALTER FUNCTION risk.submit_portfolio_query(uuid,uuid,uuid,uuid,timestamptz,jsonb,jsonb,jsonb,jsonb,text,text,uuid[],integer[]) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION risk.submit_portfolio_query(uuid,uuid,uuid,uuid,timestamptz,jsonb,jsonb,jsonb,jsonb,text,text,uuid[],integer[]) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION risk.submit_portfolio_query(uuid,uuid,uuid,uuid,timestamptz,jsonb,jsonb,jsonb,jsonb,text,text,uuid[],integer[]) TO openetrm_runtime;

CREATE FUNCTION risk.worker_job_trades(job_id uuid, token uuid) RETURNS jsonb
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE
  job risk.jobs;
BEGIN
  job := risk.owned_attempt(job_id, token, false, false);
  IF job.request->>'convention' IS DISTINCT FROM 'portfolio_instrument_repricing_v1' THEN
    RAISE EXCEPTION 'risk_job_input' USING ERRCODE = 'P0001';
  END IF;
  IF job.query_json IS NULL THEN
    RETURN NULL;
  END IF;
  RETURN jsonb_build_object(
    'query', job.query_json,
    'predicateDigest', job.predicate_digest,
    'resolvedSetSha256', job.resolved_set_sha256,
    'trades', coalesce(
      (SELECT jsonb_agg(jsonb_build_object('tradeId', t.trade_id, 'revision', t.revision) ORDER BY t.trade_id)
       FROM risk.job_trades t
       WHERE t.job_id = job.id),
      '[]'::jsonb
    )
  );
END$$;
ALTER FUNCTION risk.worker_job_trades(uuid,uuid) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION risk.worker_job_trades(uuid,uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION risk.worker_job_trades(uuid,uuid) TO openetrm_risk_worker;

CREATE FUNCTION risk.read_job_query(job_id uuid) RETURNS jsonb
LANGUAGE plpgsql SECURITY DEFINER SET search_path = pg_catalog AS $$
DECLARE
  job risk.jobs;
BEGIN
  job := risk.owner(job_id);
  IF job.query_json IS NULL THEN
    RETURN NULL;
  END IF;
  RETURN jsonb_build_object(
    'query', job.query_json,
    'predicateDigest', job.predicate_digest,
    'resolvedSetSha256', job.resolved_set_sha256,
    'matchedTradeCount', (SELECT count(*) FROM risk.job_trades t WHERE t.job_id = job.id)
  );
END$$;
ALTER FUNCTION risk.read_job_query(uuid) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION risk.read_job_query(uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION risk.read_job_query(uuid) TO openetrm_runtime;

-- ============================================================================
-- 4. Exact-FK Portfolio References & D541 Conversion on risk.run_definition_versions
--    Convert stored book scopes into canonical trade_query_v1 without altering
--    business terms, identities, versions, or saved timestamps.
-- ============================================================================
CREATE TABLE risk.run_definition_portfolios (
  catalog_id uuid NOT NULL,
  definition_id uuid NOT NULL,
  version integer NOT NULL,
  portfolio_id uuid NOT NULL,
  PRIMARY KEY (catalog_id, definition_id, version, portfolio_id),
  FOREIGN KEY (catalog_id, definition_id, version) REFERENCES risk.run_definition_versions(catalog_id, definition_id, version),
  FOREIGN KEY (catalog_id, portfolio_id) REFERENCES trading.portfolios(catalog_id, id)
);
REVOKE ALL ON TABLE risk.run_definition_portfolios FROM PUBLIC;
ALTER TABLE risk.run_definition_portfolios ENABLE ROW LEVEL SECURITY;
ALTER TABLE risk.run_definition_portfolios FORCE ROW LEVEL SECURITY;
GRANT SELECT, INSERT ON TABLE risk.run_definition_portfolios TO openetrm_runtime;
CREATE TRIGGER immutable_record BEFORE UPDATE OR DELETE ON risk.run_definition_portfolios
  FOR EACH ROW EXECUTE FUNCTION market_data.guard_knowledge_receipt();
CREATE POLICY own_version ON risk.run_definition_portfolios TO openetrm_runtime
  USING (EXISTS (SELECT 1 FROM risk.run_definitions d WHERE (d.catalog_id, d.id) = (run_definition_portfolios.catalog_id, run_definition_portfolios.definition_id)))
  WITH CHECK (EXISTS (SELECT 1 FROM risk.run_definitions d WHERE (d.catalog_id, d.id) = (run_definition_portfolios.catalog_id, run_definition_portfolios.definition_id)));

ALTER TABLE risk.run_definition_versions
  ADD COLUMN query_json jsonb;

DO $precheck$
DECLARE
  offending record;
BEGIN
  SELECT v.catalog_id, v.definition_id, v.version, count(b.book_id) AS book_count
    INTO offending
  FROM risk.run_definition_versions v
  LEFT JOIN risk.run_definition_books b
    ON (b.catalog_id, b.definition_id, b.version) = (v.catalog_id, v.definition_id, v.version)
  WHERE v.query_json IS NULL
  GROUP BY v.catalog_id, v.definition_id, v.version
  HAVING count(b.book_id) > 128
  ORDER BY v.catalog_id, v.definition_id, v.version
  LIMIT 1;
  IF FOUND THEN
    RAISE EXCEPTION 'risk_trade_query_upgrade: run definition version (catalog=%, definition=%, version=%) references % books, exceeding the 128-book trade_query_v1 selector limit; narrow or supersede that definition before applying 0544',
      offending.catalog_id, offending.definition_id, offending.version, offending.book_count;
  END IF;
END$precheck$;

ALTER TABLE risk.run_definition_versions DISABLE TRIGGER immutable_record;

UPDATE risk.run_definition_versions v
   SET query_json = CASE
     WHEN EXISTS (
       SELECT 1
       FROM risk.run_definition_books b
       WHERE (b.catalog_id, b.definition_id, b.version) = (v.catalog_id, v.definition_id, v.version)
     ) THEN jsonb_build_object(
       'version', 1,
       'mode', 'query',
       'scope', jsonb_build_object(
         'bookIds', (
           SELECT jsonb_agg(b.book_id::text ORDER BY b.book_id::text COLLATE "C")
           FROM risk.run_definition_books b
           WHERE (b.catalog_id, b.definition_id, b.version) = (v.catalog_id, v.definition_id, v.version)
         )
       )
     )
     ELSE jsonb_build_object('version', 1, 'mode', 'query')
   END
 WHERE v.query_json IS NULL;

ALTER TABLE risk.run_definition_versions ENABLE TRIGGER immutable_record;

DO $postcheck$
DECLARE
  oversized record;
BEGIN
  SELECT v.catalog_id, v.definition_id, v.version, octet_length(v.query_json::text) AS byte_length
    INTO oversized
  FROM risk.run_definition_versions v
  WHERE octet_length(v.query_json::text) > 24000
  ORDER BY v.catalog_id, v.definition_id, v.version
  LIMIT 1;
  IF FOUND THEN
    RAISE EXCEPTION 'risk_trade_query_upgrade: run definition version (catalog=%, definition=%, version=%) canonical query_json is % bytes, exceeding the 24000-byte saved query limit; narrow or supersede that definition before applying 0544',
      oversized.catalog_id, oversized.definition_id, oversized.version, oversized.byte_length;
  END IF;
END$postcheck$;

ALTER TABLE risk.run_definition_versions
  ALTER COLUMN query_json SET NOT NULL,
  ADD CONSTRAINT risk_run_definition_versions_query_json_check
    CHECK (
      jsonb_typeof(query_json) = 'object'
      AND (query_json->'version') = '1'::jsonb
      AND (query_json->>'mode') IN ('query', 'explicit_trades')
      AND octet_length(query_json::text) <= 24000
    );

COMMIT;
