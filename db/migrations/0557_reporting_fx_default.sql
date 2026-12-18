-- module: core
-- Each person's default reporting currency and FX table (D612), remembered so a
-- reporting form starts on it and says so. Nothing chooses a default for a
-- person who has saved none, and no report reads it: every report request still
-- names its own reporting currency and FX table revision. The default names the
-- table, not one of its revisions; a form is offered the newest revision known
-- in its own context. Changing the default replaces it.
-- Current consumer: FxWorkspaceStore, which states the default in the FX
-- workspace read and records it through POST /api/fx/reporting-default.
BEGIN;
SET LOCAL search_path=pg_catalog;
SET LOCAL lock_timeout='5s';
SELECT 1 FROM security.epoch WHERE id=true FOR UPDATE;
SELECT pg_advisory_xact_lock(730849102);

CREATE TABLE presentation.reporting_fx_choices(
 tenant_id uuid NOT NULL,workspace_id uuid NOT NULL,principal_id uuid NOT NULL,catalog_id uuid NOT NULL,
 currency_code ref_data.code NOT NULL,fx_table_id uuid NOT NULL,chosen_at ref_data.instant NOT NULL,
 PRIMARY KEY(tenant_id,workspace_id,principal_id,catalog_id),
 FOREIGN KEY(tenant_id,workspace_id,principal_id) REFERENCES security.workspace_memberships(tenant_id,workspace_id,principal_id),
 FOREIGN KEY(catalog_id,fx_table_id) REFERENCES market_data.fx_table_identities(catalog_id,id)
);
ALTER TABLE presentation.reporting_fx_choices OWNER TO openetrm_security_owner;
ALTER TABLE presentation.reporting_fx_choices ENABLE ROW LEVEL SECURITY;
ALTER TABLE presentation.reporting_fx_choices FORCE ROW LEVEL SECURITY;
CREATE POLICY owner_all ON presentation.reporting_fx_choices TO openetrm_security_owner USING(true) WITH CHECK(true);

-- The acting person's default for the catalog, or null when they have saved none. The row is the actor's own: an
-- agent is its own principal and can save none, so it reads none and states the selection of each report it asks for.
CREATE FUNCTION security.reporting_fx_choice(catalog uuid) RETURNS jsonb
LANGUAGE sql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
 SELECT jsonb_build_object('default',(SELECT jsonb_build_object('currency',x.currency_code,'tableId',x.fx_table_id)
  FROM security.request_contexts c JOIN presentation.reporting_fx_choices x
   ON(x.tenant_id,x.workspace_id,x.principal_id,x.catalog_id)=(c.tenant_id,c.workspace_id,c.actor_id,catalog)
  WHERE c.backend_pid=pg_backend_pid() AND c.transaction_id=pg_current_xact_id_if_assigned() AND c.runtime_login=session_user
   AND security.market_access(catalog,'ReadMarketData')));
$$;

-- Records, replaces or clears the default of a person acting for themselves. The table is one of the catalog with a
-- revision known now that the person can read, and the currency is one that the reference data of the newest such
-- revision defines. Saving the default already saved, or clearing when none is saved, changes nothing.
CREATE FUNCTION security.choose_reporting_fx(catalog uuid,currency text,fx_table uuid) RETURNS jsonb
LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE c security.request_contexts:=security.presentation_actor();
 deadline timestamptz:=security.fx_authority(catalog,ARRAY['ReadMarketData'],false);
 newest market_data.fx_tables;
BEGIN
 IF(currency IS NULL)<>(fx_table IS NULL) THEN RAISE EXCEPTION 'fx_reporting_default_input';END IF;
 IF currency IS NULL THEN
  DELETE FROM presentation.reporting_fx_choices x
   WHERE(x.tenant_id,x.workspace_id,x.principal_id,x.catalog_id)=(c.tenant_id,c.workspace_id,c.actor_id,catalog);
 ELSE
  SELECT t.* INTO newest FROM market_data.fx_tables t
   JOIN trading.knowledge_receipts k ON(k.catalog_id,k.publication_order)=(t.catalog_id,t.publication_order)
   JOIN ref_data.revisions r ON(r.catalog_id,r.id)=(t.reference_catalog_id,t.reference_revision_id)
   WHERE(t.catalog_id,t.table_id)=(catalog,fx_table) AND k.known_from<=clock_timestamp() AND r.state='sealed'
    AND security.reference_access(t.reference_catalog_id,'ReadMarketData')
   ORDER BY t.revision DESC LIMIT 1;
  IF NOT FOUND THEN RAISE EXCEPTION 'fx_reporting_default_table';END IF;
  IF NOT EXISTS(SELECT 1 FROM ref_data.currencies y
   WHERE(y.catalog_id,y.revision_id,y.code)=(newest.reference_catalog_id,newest.reference_revision_id,currency))
  THEN RAISE EXCEPTION 'fx_reporting_default_currency';END IF;
  INSERT INTO presentation.reporting_fx_choices AS x VALUES(c.tenant_id,c.workspace_id,c.actor_id,catalog,currency,fx_table,clock_timestamp())
  ON CONFLICT(tenant_id,workspace_id,principal_id,catalog_id) DO UPDATE
   SET currency_code=excluded.currency_code,fx_table_id=excluded.fx_table_id,chosen_at=excluded.chosen_at
   WHERE(x.currency_code,x.fx_table_id) IS DISTINCT FROM(excluded.currency_code,excluded.fx_table_id);
 END IF;
 IF clock_timestamp()>=deadline THEN RAISE EXCEPTION 'fx_denied' USING ERRCODE='42501';END IF;
 RETURN security.reporting_fx_choice(catalog);
END$$;

ALTER FUNCTION security.reporting_fx_choice(uuid) OWNER TO openetrm_security_owner;
ALTER FUNCTION security.choose_reporting_fx(uuid,text,uuid) OWNER TO openetrm_security_owner;
REVOKE ALL ON FUNCTION security.reporting_fx_choice(uuid),security.choose_reporting_fx(uuid,text,uuid) FROM PUBLIC;
GRANT EXECUTE ON FUNCTION security.reporting_fx_choice(uuid),security.choose_reporting_fx(uuid,text,uuid) TO openetrm_security_owner,openetrm_runtime;
COMMIT;
