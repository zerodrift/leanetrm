-- module: core
-- The volatility surface read's input-revision probe is planned without
-- estimates for one catalog's value. security.vol_surface_inputs_revised (0187,
-- sources from 0235) joins a surface's input observations to later revisions of
-- the same source fact. Planned for the requested catalog, when the market data
-- statistics list other catalogs' values but not this catalog's (after a bulk
-- load into analyzed tables until autovacuum analyzes them again, or for a small
-- new catalog in a large table), every join is estimated at one row, nested
-- loops scan the whole catalog for every outer row, and the read exceeds its
-- deadline. A generic plan estimates a catalog from the table's catalog count;
-- under the measured statistics it planned every join on its index keys. 0227
-- does the same for selected correction history. The function body, results,
-- refusals and authority checks are unchanged; no stored data changes. Current
-- consumer: VolSurfaceStore (POST /api/vol-surfaces/read).
BEGIN;
SET LOCAL search_path=pg_catalog;
SET LOCAL lock_timeout='5s';
SELECT 1 FROM security.epoch WHERE id=true FOR UPDATE;
SELECT pg_advisory_xact_lock(730849102);

-- Change only the exact function 0235 installed.
DO $upgrade$
DECLARE p record;acl_sorted text[];BEGIN
 SELECT f.*,l.lanname INTO p FROM pg_proc f JOIN pg_language l ON l.oid=f.prolang
  WHERE f.oid=to_regprocedure('security.vol_surface_inputs_revised(uuid,uuid)');
 IF NOT FOUND THEN RAISE EXCEPTION 'vol_surface_revision_plan_upgrade: unexpected helper %','security.vol_surface_inputs_revised(uuid,uuid)';END IF;
 SELECT array_agg(a::text ORDER BY a::text COLLATE "C") INTO acl_sorted FROM unnest(coalesce(p.proacl,acldefault('f',p.proowner))) a;
 IF md5(p.prosrc) IS DISTINCT FROM '30345e2746c9b215da6119a57b883343' OR p.lanname IS DISTINCT FROM 'plpgsql'
  OR p.proowner<>'openetrm_security_owner'::regrole OR NOT p.prosecdef
  OR p.prorettype<>'boolean'::regtype OR p.prokind<>'f' OR p.proretset OR p.proisstrict OR p.proleakproof
  OR p.provolatile<>'v' OR p.proparallel<>'u'
  OR p.proconfig IS DISTINCT FROM ARRAY['search_path=pg_catalog']
  OR p.proargnames IS DISTINCT FROM ARRAY['catalog','revision'] OR p.proargmodes IS NOT NULL OR p.proallargtypes IS NOT NULL
  OR p.provariadic<>0 OR p.pronargs<>2 OR p.pronargdefaults<>0 OR p.proargdefaults IS NOT NULL
  OR p.probin IS NOT NULL OR p.prosqlbody IS NOT NULL OR p.procost<>100 OR p.prorows<>0
  OR p.prosupport<>0 OR p.protrftypes IS NOT NULL
  OR acl_sorted IS DISTINCT FROM ARRAY['openetrm_runtime=X/openetrm_security_owner','openetrm_security_owner=X/openetrm_security_owner']
 THEN RAISE EXCEPTION 'vol_surface_revision_plan_upgrade: unexpected helper %','security.vol_surface_inputs_revised(uuid,uuid)';END IF;
END$upgrade$;

ALTER FUNCTION security.vol_surface_inputs_revised(uuid,uuid) SET plan_cache_mode=force_generic_plan;
COMMIT;
