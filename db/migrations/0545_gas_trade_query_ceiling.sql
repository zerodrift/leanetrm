-- module: gas
-- D580 Phase 3: Lift remaining 4,096-trade selector array ceilings on Gas
-- park-loan, park-custody, and financial transport helpers to the D534
-- trade-query ceiling (100,000) so filtered portfolio risk runs spanning
-- >4,096 trades do not fail when Gas helpers check job trade_ids.
BEGIN;
SET LOCAL search_path = pg_catalog;
SET LOCAL lock_timeout = '5s';
SELECT pg_advisory_xact_lock(730849102);
SELECT 1 FROM security.epoch FOR UPDATE;

DO $upgrade$
DECLARE
  spec record;
  helper pg_proc;
  actual_acl text[];
  definition text;
  updated text;
BEGIN
  FOR spec IN
    SELECT * FROM (VALUES
      ('security.gas_park_custody_directory(uuid,uuid,timestamp with time zone,uuid[],uuid[],uuid[])',
       '5243f9ad0914647eab04b663c5524bff5058e113becf15be2e74d2dfc2357099',
       true, 'v', 'plpgsql',
       ARRAY[
         'openetrm_risk_worker=X/openetrm_security_owner',
         'openetrm_runtime=X/openetrm_security_owner',
         'openetrm_security_owner=X/openetrm_security_owner'
       ]::text[],
       'cardinality(trades)>4096',
       'cardinality(trades)>100000'),
      ('security.gas_park_loan_directory(uuid,uuid,timestamp with time zone,uuid[],uuid[],uuid[])',
       '39b2ebffbf5865b484f73e90b3d9f8471f5364d44fdcd5ead21ec5d9d4989878',
       true, 'v', 'plpgsql',
       ARRAY[
         'openetrm_risk_worker=X/openetrm_security_owner',
         'openetrm_runtime=X/openetrm_security_owner',
         'openetrm_security_owner=X/openetrm_security_owner'
       ]::text[],
       'cardinality(trades)>4096',
       'cardinality(trades)>100000'),
      ('security.gas_park_loan_projection_fence(uuid,uuid,timestamp with time zone,timestamp with time zone,uuid[],uuid[])',
       '86e4965dccda7f493e5df25c29c6c40cfd4c97eca7007dcf8cb7af87311bd5ac',
       true, 'v', 'plpgsql',
       ARRAY[
         'openetrm_risk_worker=X/openetrm_security_owner',
         'openetrm_runtime=X/openetrm_security_owner',
         'openetrm_security_owner=X/openetrm_security_owner'
       ]::text[],
       'cardinality(trades)>4096',
       'cardinality(trades)>100000'),
      ('security.require_gas_park_loan_presence(uuid,uuid,timestamp with time zone,uuid[],uuid[],timestamp with time zone)',
       '902315af5dcf06ab72e0acd1a35eff3be7f776ae611c0e930e4daeae0578676c',
       true, 'v', 'plpgsql',
       ARRAY[
         'openetrm_risk_worker=X/openetrm_security_owner',
         'openetrm_runtime=X/openetrm_security_owner',
         'openetrm_security_owner=X/openetrm_security_owner'
       ]::text[],
       'cardinality(trades)>4096',
       'cardinality(trades)>100000'),
      ('security.require_gas_park_loan_scope(uuid,uuid,timestamp with time zone,uuid[],uuid[])',
       '5b294c913ef82f0cf8a9197e42e4f70a99f9dc343206f8d74cd2ac0cb11e2532',
       true, 'v', 'plpgsql',
       ARRAY[
         'openetrm_risk_worker=X/openetrm_security_owner',
         'openetrm_runtime=X/openetrm_security_owner',
         'openetrm_security_owner=X/openetrm_security_owner'
       ]::text[],
       'cardinality(trades)>4096',
       'cardinality(trades)>100000'),
      ('trading.gas_transport_financial_selectors(uuid[],uuid[])',
       'ec9f88bd40208b1ad4da06923a5a1d53c3eea1d824eaa23ce56fd47f5e03e52d',
       false, 'i', 'plpgsql',
       ARRAY['openetrm_security_owner=X/openetrm_security_owner']::text[],
       'coalesce(cardinality(trades),0)>4096',
       'coalesce(cardinality(trades),0)>100000')
    ) t(signature, expected_sha, expected_secdef, expected_vol, expected_lang, expected_acl, old_clause, new_clause)
  LOOP
    SELECT * INTO STRICT helper FROM pg_proc WHERE oid = to_regprocedure(spec.signature);
    SELECT array_agg(x::text ORDER BY x::text COLLATE "C") INTO actual_acl
    FROM unnest(coalesce(helper.proacl, acldefault('f', helper.proowner))) x;
    definition := pg_get_functiondef(helper.oid);
    IF encode(sha256(convert_to(definition, 'UTF8')), 'hex') IS DISTINCT FROM spec.expected_sha
       OR helper.proowner <> 'openetrm_security_owner'::regrole
       OR helper.prosecdef IS DISTINCT FROM spec.expected_secdef
       OR helper.provolatile <> spec.expected_vol
       OR helper.proisstrict
       OR helper.proleakproof
       OR helper.proparallel <> 'u'
       OR (SELECT lanname FROM pg_language WHERE oid = helper.prolang) <> spec.expected_lang
       OR helper.proconfig IS DISTINCT FROM ARRAY['search_path=pg_catalog']
       OR actual_acl IS DISTINCT FROM spec.expected_acl
    THEN
      RAISE EXCEPTION 'gas_trade_query_ceiling_upgrade: unexpected helper %', spec.signature;
    END IF;
    updated := replace(definition, spec.old_clause, spec.new_clause);
    IF updated = definition THEN
      RAISE EXCEPTION 'gas_trade_query_ceiling_upgrade: unchanged helper %', spec.signature;
    END IF;
    EXECUTE updated;
  END LOOP;
EXCEPTION
  WHEN no_data_found THEN
    RAISE EXCEPTION 'gas_trade_query_ceiling_upgrade: missing predecessor helper';
END$upgrade$;

COMMIT;
