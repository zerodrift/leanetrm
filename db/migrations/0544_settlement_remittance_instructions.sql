-- Remittance instructions of one legal entity and currency, printed on every counterparty document it issues (D585,
-- P46 Phase B). One person proposes a revision and a second person approves it; a document prints the approved revision
-- in force at its effective time and pins it. Documents issued before this migration keep layout v1 without instructions.
BEGIN;
SET LOCAL search_path=pg_catalog;
SET LOCAL lock_timeout='5s';
SELECT pg_advisory_xact_lock(730849102);
SELECT 1 FROM security.epoch WHERE id=true FOR UPDATE;
INSERT INTO security.permissions VALUES('ManageRemittanceDetails');
INSERT INTO security.roles VALUES(gen_random_uuid(),'remittance_administrator','Remittance instructions');
-- Human trade readers retain the mixed-book read prerequisites selected by D444/D460.
INSERT INTO security.role_permissions SELECT id,p FROM security.roles
 CROSS JOIN unnest(ARRAY['ReadMarketData','ReadTrades','ReadTradeParties','ReadPhysical','ReadRecInventory','ReadGasOwnedHoldings','ManageRemittanceDetails'])p
 WHERE code='remittance_administrator';
-- The role is opt-in; no existing principal receives it.

-- One revision of the instructions, keyed by legal entity, reference catalog and currency code. The currency revision it
-- was proposed under is pinned. Revisions are effective-dated; only an approved revision prints.
CREATE FUNCTION desk.remittance_lines_valid(lines text[]) RETURNS boolean LANGUAGE sql IMMUTABLE SET search_path=pg_catalog AS $$
 SELECT cardinality(lines) BETWEEN 1 AND 8 AND NOT EXISTS(SELECT FROM unnest(lines) x
  WHERE x IS NULL OR x<>btrim(x) OR length(x) NOT BETWEEN 1 AND 100 OR x~'[[:cntrl:]]')
$$;
CREATE TABLE desk.remittance_instructions(
 catalog_id uuid NOT NULL,id uuid NOT NULL,legal_entity_id uuid NOT NULL,legal_entity_revision integer NOT NULL,
 reference_catalog_id uuid NOT NULL,reference_revision_id uuid NOT NULL,currency_code ref_data.code NOT NULL,
 revision integer NOT NULL CHECK(revision BETWEEN 1 AND 1000),effective_at ref_data.instant NOT NULL,
 lines text[] NOT NULL CHECK(desk.remittance_lines_valid(lines)),
 evidence text NOT NULL CHECK(evidence=btrim(evidence) AND length(evidence) BETWEEN 1 AND 500),
 actor_id uuid NOT NULL REFERENCES security.principals(id),publication_order integer NOT NULL,fact_hash bytea NOT NULL,
 PRIMARY KEY(catalog_id,id),UNIQUE(catalog_id,legal_entity_id,reference_catalog_id,currency_code,revision),
 UNIQUE(catalog_id,id,legal_entity_id,reference_catalog_id,currency_code),
 FOREIGN KEY(catalog_id,legal_entity_id,legal_entity_revision) REFERENCES trading.legal_entities(catalog_id,id,revision),
 FOREIGN KEY(reference_catalog_id,reference_revision_id,currency_code) REFERENCES ref_data.currencies(catalog_id,revision_id,code),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);
-- A proposal is decided once. The proposer may reject (withdraw) it; only another person may approve it.
CREATE TABLE desk.remittance_instruction_decisions(
 catalog_id uuid NOT NULL,instruction_id uuid NOT NULL,outcome text NOT NULL CHECK(outcome IN('approved','rejected')),
 evidence text NOT NULL CHECK(evidence=btrim(evidence) AND length(evidence) BETWEEN 1 AND 500),
 actor_id uuid NOT NULL REFERENCES security.principals(id),publication_order integer NOT NULL,fact_hash bytea NOT NULL,
 PRIMARY KEY(catalog_id,instruction_id),
 FOREIGN KEY(catalog_id,instruction_id) REFERENCES desk.remittance_instructions(catalog_id,id),
 FOREIGN KEY(catalog_id,publication_order) REFERENCES trading.publications(catalog_id,publication_order)
);
DO $$DECLARE t text;BEGIN
 FOREACH t IN ARRAY ARRAY['desk.remittance_instructions','desk.remittance_instruction_decisions'] LOOP
  EXECUTE format('ALTER TABLE %s OWNER TO openetrm_security_owner',t);
  EXECUTE format('ALTER TABLE %s ENABLE ROW LEVEL SECURITY',t);
  EXECUTE format('ALTER TABLE %s FORCE ROW LEVEL SECURITY',t);
  EXECUTE format('CREATE POLICY internal_content ON %s TO openetrm_security_owner USING(true) WITH CHECK(true)',t);
  EXECUTE format('CREATE TRIGGER immutable_record BEFORE UPDATE OR DELETE ON %s FOR EACH ROW EXECUTE FUNCTION market_data.guard_knowledge_receipt()',t);
 END LOOP;
END$$;
-- Whatever inserts it, an approval is a human's other than the human who proposed the revision.
CREATE FUNCTION desk.require_remittance_second_person() RETURNS trigger LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE proposer uuid;BEGIN
 SELECT i.actor_id INTO STRICT proposer FROM desk.remittance_instructions i WHERE(i.catalog_id,i.id)=(NEW.catalog_id,NEW.instruction_id);
 IF NOT EXISTS(SELECT FROM security.principals p WHERE p.id=NEW.actor_id AND p.kind='human')
  OR NEW.outcome='approved' AND(NEW.actor_id=proposer OR NOT EXISTS(SELECT FROM security.principals p WHERE p.id=proposer AND p.kind='human'))
  THEN RAISE EXCEPTION 'settlement_remittance_second_person';END IF;
 RETURN NEW;
END$$;
CREATE TRIGGER second_person BEFORE INSERT ON desk.remittance_instruction_decisions FOR EACH ROW EXECUTE FUNCTION desk.require_remittance_second_person();

-- Documents issued from now on print and pin approved instructions (layout v2). Earlier documents keep layout v1 unchanged.
ALTER TABLE settlement_data.counterparty_documents ADD COLUMN remittance_id uuid,
 DROP CONSTRAINT counterparty_documents_layout_version_check,
 ADD CHECK(layout_version IN('counterparty_document_layout_v1','counterparty_document_layout_v2')),
 ADD CHECK((layout_version='counterparty_document_layout_v2')=(remittance_id IS NOT NULL)),
 ADD FOREIGN KEY(catalog_id,remittance_id,legal_entity_id,reference_catalog_id,currency_code)
  REFERENCES desk.remittance_instructions(catalog_id,id,legal_entity_id,reference_catalog_id,currency_code);

-- Only a human request outside a scheduled run states or decides instructions; an agent's delegated request cannot.
CREATE FUNCTION desk.remittance_human() RETURNS boolean LANGUAGE sql VOLATILE SET search_path=pg_catalog AS $$
 SELECT EXISTS(SELECT FROM security.request_contexts q JOIN security.principals p ON p.id=q.actor_id AND p.enabled AND p.kind='human'
  WHERE q.backend_pid=pg_backend_pid() AND q.runtime_login=session_user AND q.transaction_id=pg_current_xact_id_if_assigned()
   AND q.expires_at>clock_timestamp() AND q.delegation_id IS NULL AND NOT EXISTS(SELECT FROM automation.pilot_run_contexts b WHERE b.context_id=q.id))
$$;
CREATE FUNCTION desk.remittance_actor(catalog uuid) RETURNS uuid LANGUAGE plpgsql VOLATILE SET search_path=pg_catalog AS $$
DECLARE actor uuid=desk.authority(catalog,'ManageRemittanceDetails',true);BEGIN
 IF NOT desk.remittance_human() THEN RAISE EXCEPTION 'desk_denied' USING ERRCODE='42501';END IF;
 RETURN actor;
END$$;

-- A revision of one key's instructions. The current head stated again returns it unless it was rejected; anything else is
-- the next revision against the expected head, and none is proposed while the head awaits its decision.
CREATE FUNCTION desk.propose_remittance_instruction(catalog uuid,operation uuid,body jsonb) RETURNS jsonb
 LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE uuid_pattern constant text='^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$';actor uuid;original_until timestamptz;
 entity_ref uuid;ref_catalog uuid;ref_revision uuid;ref_code text;effective timestamptz;printed text[];reason text;expected integer;entity_revision integer;
 fact jsonb;fingerprint bytea;request_hash bytea;receipt desk.requests;head desk.remittance_instructions;head_outcome text;
 identifier uuid;next_revision integer;state text;result jsonb;
BEGIN
 IF operation IS NULL OR operation='00000000-0000-0000-0000-000000000000' THEN RAISE EXCEPTION 'settlement_remittance_input';END IF;
 actor=desk.remittance_actor(catalog);original_until=security.authority_until('ManageRemittanceDetails');
 IF NOT trading.rec_keys(body,ARRAY['legalEntityId','currency','effectiveAt','lines','evidence','expectedRevision'])
  OR jsonb_typeof(body->'legalEntityId') IS DISTINCT FROM 'string' OR body->>'legalEntityId'!~*uuid_pattern
  OR jsonb_typeof(body->'currency') IS DISTINCT FROM 'object' OR NOT trading.rec_keys(body->'currency',ARRAY['catalogId','revisionId','code'])
  OR jsonb_typeof(body#>'{currency,catalogId}') IS DISTINCT FROM 'string' OR body#>>'{currency,catalogId}'!~*uuid_pattern
  OR jsonb_typeof(body#>'{currency,revisionId}') IS DISTINCT FROM 'string' OR body#>>'{currency,revisionId}'!~*uuid_pattern
  OR jsonb_typeof(body#>'{currency,code}') IS DISTINCT FROM 'string' OR jsonb_typeof(body->'effectiveAt') IS DISTINCT FROM 'string'
  OR body->>'effectiveAt'!~'^[0-9]{4}-[0-9]{2}-[0-9]{2}T[0-9]{2}:[0-9]{2}(:[0-9]{2}([.][0-9]{1,6})?)?(Z|[+-][0-9]{2}:[0-9]{2})$'
  OR jsonb_typeof(body->'lines') IS DISTINCT FROM 'array' OR EXISTS(SELECT FROM jsonb_array_elements(body->'lines') x WHERE jsonb_typeof(x)<>'string')
  OR jsonb_typeof(body->'evidence') IS DISTINCT FROM 'string'
  OR jsonb_typeof(body->'expectedRevision') IS DISTINCT FROM 'number' OR body->>'expectedRevision'!~'^[0-9]{1,4}$'
  THEN RAISE EXCEPTION 'settlement_remittance_input';END IF;
 entity_ref=(body->>'legalEntityId')::uuid;ref_catalog=(body#>>'{currency,catalogId}')::uuid;ref_revision=(body#>>'{currency,revisionId}')::uuid;
 ref_code=body#>>'{currency,code}';effective=(body->>'effectiveAt')::timestamptz;reason=btrim(body->>'evidence');expected=(body->>'expectedRevision')::integer;
 SELECT array_agg(btrim(x) ORDER BY n) INTO printed FROM jsonb_array_elements_text(body->'lines') WITH ORDINALITY e(x,n);
 IF printed IS NULL OR NOT desk.remittance_lines_valid(printed) OR length(reason) NOT BETWEEN 1 AND 500
  OR NOT isfinite(effective) OR effective<'0001-01-01T00:00:00Z' OR effective>='9999-12-31T00:00:00Z' THEN RAISE EXCEPTION 'settlement_remittance_input';END IF;
 IF NOT EXISTS(SELECT FROM ref_data.currencies c JOIN ref_data.revisions r ON(r.catalog_id,r.id,r.state)=(c.catalog_id,c.revision_id,'sealed')
   WHERE(c.catalog_id,c.revision_id,c.code::text)=(ref_catalog,ref_revision,ref_code))
  OR NOT security.reference_access(ref_catalog,'ReadMarketData') OR NOT security.reference_version_visible(ref_catalog,ref_revision)
  THEN RAISE EXCEPTION 'settlement_remittance_currency';END IF;
 fact=jsonb_build_object('operation','remittance_instruction_v1','legalEntityId',entity_ref,'currency',jsonb_build_array(ref_catalog,ref_revision,ref_code),
  'effectiveAt',settlement_data.instant_text(effective),'lines',to_jsonb(printed),'evidence',reason);
 fingerprint=sha256(convert_to(fact::text,'UTF8'));request_hash=sha256(fingerprint||int4send(expected));
 PERFORM pg_advisory_xact_lock(730849102);
 PERFORM desk.remittance_actor(catalog);
 PERFORM desk.require_authority(catalog,'ManageRemittanceDetails',original_until);
 SELECT * INTO receipt FROM desk.requests WHERE(catalog_id,actor_id,operation_id)=(catalog,actor,operation);
 IF FOUND THEN
  IF receipt.command_hash<>request_hash THEN RAISE EXCEPTION 'desk_request_conflict';END IF;
  RETURN receipt.outcome;
 END IF;
 -- The entity's evidence is its current revision under the lock, so no revision published meanwhile is passed over.
 SELECT e.revision INTO entity_revision FROM trading.legal_entities e WHERE(e.catalog_id,e.id)=(catalog,entity_ref)
  AND desk.visible(catalog,e.publication_order,e.effective_at) ORDER BY e.revision DESC LIMIT 1;
 IF entity_revision IS NULL THEN RAISE EXCEPTION 'settlement_remittance_entity';END IF;
 SELECT * INTO head FROM desk.remittance_instructions i WHERE(i.catalog_id,i.legal_entity_id,i.reference_catalog_id,i.currency_code)=(catalog,entity_ref,ref_catalog,ref_code)
 ORDER BY i.revision DESC LIMIT 1;
 SELECT a.outcome INTO head_outcome FROM desk.remittance_instruction_decisions a WHERE(a.catalog_id,a.instruction_id)=(catalog,head.id);
 IF head.fact_hash=fingerprint AND head_outcome IS DISTINCT FROM 'rejected' THEN
  identifier=head.id;next_revision=head.revision;state=coalesce(head_outcome,'pending');
 ELSE
  IF head.id IS NOT NULL AND head_outcome IS NULL THEN RAISE EXCEPTION 'settlement_remittance_pending';END IF;
  IF expected<>coalesce(head.revision,0) THEN RAISE EXCEPTION 'desk_stale';END IF;
  identifier=gen_random_uuid();next_revision=expected+1;state='pending';
  INSERT INTO desk.remittance_instructions VALUES(catalog,identifier,entity_ref,entity_revision,ref_catalog,ref_revision,ref_code,next_revision,effective,
   printed,reason,actor,desk.publication(catalog),fingerprint);
 END IF;
 result=jsonb_build_object('id',identifier,'legalEntityId',entity_ref,'currency',jsonb_build_object('catalogId',ref_catalog,'revisionId',ref_revision,'code',ref_code),
  'revision',next_revision,'state',state);
 INSERT INTO desk.requests VALUES(catalog,actor,operation,request_hash,result);
 PERFORM desk.require_authority(catalog,'ManageRemittanceDetails',original_until);
 RETURN result;
END$$;

-- The one decision on a proposal. The same decision stated again returns it; a different one is refused.
CREATE FUNCTION desk.decide_remittance_instruction(catalog uuid,operation uuid,body jsonb) RETURNS jsonb
 LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE actor uuid;original_until timestamptz;reason text;fact jsonb;fingerprint bytea;receipt desk.requests;proposal desk.remittance_instructions;
 decision desk.remittance_instruction_decisions;result jsonb;
BEGIN
 IF operation IS NULL OR operation='00000000-0000-0000-0000-000000000000' THEN RAISE EXCEPTION 'settlement_remittance_input';END IF;
 actor=desk.remittance_actor(catalog);original_until=security.authority_until('ManageRemittanceDetails');
 IF NOT trading.rec_keys(body,ARRAY['proposalId','outcome','evidence'])
  OR jsonb_typeof(body->'proposalId') IS DISTINCT FROM 'string' OR body->>'proposalId'!~*'^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$'
  OR jsonb_typeof(body->'outcome') IS DISTINCT FROM 'string' OR body->>'outcome' NOT IN('approved','rejected')
  OR jsonb_typeof(body->'evidence') IS DISTINCT FROM 'string' OR length(btrim(body->>'evidence')) NOT BETWEEN 1 AND 500
  THEN RAISE EXCEPTION 'settlement_remittance_input';END IF;
 reason=btrim(body->>'evidence');
 fact=jsonb_build_object('operation','remittance_decision_v1','proposalId',(body->>'proposalId')::uuid,'outcome',body->>'outcome','evidence',reason);
 fingerprint=sha256(convert_to(fact::text,'UTF8'));
 PERFORM pg_advisory_xact_lock(730849102);
 PERFORM desk.remittance_actor(catalog);
 PERFORM desk.require_authority(catalog,'ManageRemittanceDetails',original_until);
 SELECT * INTO receipt FROM desk.requests WHERE(catalog_id,actor_id,operation_id)=(catalog,actor,operation);
 IF FOUND THEN
  IF receipt.command_hash<>fingerprint THEN RAISE EXCEPTION 'desk_request_conflict';END IF;
  RETURN receipt.outcome;
 END IF;
 SELECT * INTO proposal FROM desk.remittance_instructions i WHERE(i.catalog_id,i.id)=(catalog,(body->>'proposalId')::uuid);
 IF proposal.id IS NULL THEN RAISE EXCEPTION 'settlement_remittance_input';END IF;
 SELECT * INTO decision FROM desk.remittance_instruction_decisions a WHERE(a.catalog_id,a.instruction_id)=(catalog,proposal.id);
 IF decision.instruction_id IS NOT NULL THEN
  IF decision.fact_hash<>fingerprint THEN RAISE EXCEPTION 'settlement_remittance_decided';END IF;
 ELSE
  IF body->>'outcome'='approved' AND proposal.actor_id=actor THEN RAISE EXCEPTION 'settlement_remittance_second_person';END IF;
  INSERT INTO desk.remittance_instruction_decisions VALUES(catalog,proposal.id,body->>'outcome',reason,actor,desk.publication(catalog),fingerprint);
 END IF;
 result=jsonb_build_object('proposalId',proposal.id,'revision',proposal.revision,'outcome',body->>'outcome');
 INSERT INTO desk.requests VALUES(catalog,actor,operation,fingerprint,result);
 PERFORM desk.require_authority(catalog,'ManageRemittanceDetails',original_until);
 RETURN result;
END$$;

-- Every revision with its state, who proposed and decided it, and what the reader may do; with the entities and currencies
-- a proposal may name. Working data only, like the billing details directory.
CREATE FUNCTION desk.remittance_instructions_directory(catalog uuid) RETURNS jsonb
 LANGUAGE plpgsql VOLATILE SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE actor uuid=desk.authority(catalog,'ReadTradeParties',false);reader security.request_contexts;editing boolean;
BEGIN
 SELECT * INTO reader FROM security.request_contexts q WHERE q.backend_pid=pg_backend_pid() AND q.runtime_login=session_user
  AND q.transaction_id=pg_current_xact_id_if_assigned();
 editing=security.trading_access(catalog,'ManageRemittanceDetails') IS TRUE AND security.current_write_context() IS TRUE AND desk.remittance_human();
 RETURN jsonb_build_object('working',security.current_write_context(),'canEdit',editing,
  'instructions',(SELECT coalesce(jsonb_agg(jsonb_build_object('id',i.id,'revision',i.revision,
    'legalEntity',(SELECT jsonb_build_object('id',e.id,'code',e.code,'name',e.name,'revision',e.revision) FROM trading.legal_entities e
     WHERE(e.catalog_id,e.id)=(i.catalog_id,i.legal_entity_id) AND desk.visible(catalog,e.publication_order,e.effective_at) ORDER BY e.revision DESC LIMIT 1),
    'currency',jsonb_build_object('catalogId',i.reference_catalog_id,'revisionId',i.reference_revision_id,'code',i.currency_code),
    'effectiveAt',settlement_data.instant_text(i.effective_at),'lines',to_jsonb(i.lines),'evidence',i.evidence,'state',coalesce(a.outcome,'pending'),
    'proposedBy',proposer.display_name,'proposedByMe',i.actor_id=actor,'decidedBy',decider.display_name,'decisionEvidence',a.evidence,
    'canApprove',editing AND a.outcome IS NULL AND i.actor_id<>actor,'canReject',editing AND a.outcome IS NULL)
    ORDER BY i.legal_entity_id,i.reference_catalog_id,i.currency_code,i.revision DESC),'[]')
   FROM desk.remittance_instructions i
   LEFT JOIN desk.remittance_instruction_decisions a ON(a.catalog_id,a.instruction_id)=(i.catalog_id,i.id) AND desk.visible(catalog,a.publication_order,'-infinity')
   LEFT JOIN security.workspace_memberships proposer ON(proposer.tenant_id,proposer.workspace_id,proposer.principal_id)=(reader.tenant_id,reader.workspace_id,i.actor_id)
   LEFT JOIN security.workspace_memberships decider ON(decider.tenant_id,decider.workspace_id,decider.principal_id)=(reader.tenant_id,reader.workspace_id,a.actor_id)
   WHERE i.catalog_id=catalog AND desk.visible(catalog,i.publication_order,'-infinity')),
  'entities',(SELECT coalesce(jsonb_agg(jsonb_build_object('id',x.id,'code',x.code,'name',x.name,'revision',x.revision) ORDER BY x.name),'[]') FROM(
   SELECT DISTINCT ON(e.id) e.* FROM trading.legal_entities e WHERE e.catalog_id=catalog AND desk.visible(catalog,e.publication_order,e.effective_at)
   ORDER BY e.id,e.revision DESC)x),
  'currencies',(SELECT coalesce(jsonb_agg(jsonb_build_object('catalogId',c.catalog_id,'revisionId',c.revision_id,'code',c.code,'displayCode',c.display_code,
    'name',c.name) ORDER BY c.code,c.revision_id),'[]')
   FROM ref_data.currencies c JOIN ref_data.revisions r ON(r.catalog_id,r.id,r.state)=(c.catalog_id,c.revision_id,'sealed')
   WHERE security.reference_access(c.catalog_id,'ReadMarketData') AND security.reference_version_visible(c.catalog_id,c.revision_id)));
END$$;

-- The instructions a document prints.
CREATE FUNCTION settlement_data.document_remittance_view(catalog uuid,instruction uuid) RETURNS jsonb LANGUAGE sql STABLE SET search_path=pg_catalog AS $$
 SELECT jsonb_build_object('id',i.id,'revision',i.revision,'effectiveAt',settlement_data.instant_text(i.effective_at),'lines',to_jsonb(i.lines))
 FROM desk.remittance_instructions i WHERE(i.catalog_id,i.id)=(catalog,instruction)
$$;
-- The digest of layout v2 binds the printed instructions. Only new documents compute a digest, so layout v1's is retired.
DROP FUNCTION settlement_data.counterparty_document_digest(text,uuid,date,uuid,uuid,text,uuid,uuid,date,uuid,integer,uuid,uuid,integer,uuid,text[],text[]);
CREATE FUNCTION settlement_data.counterparty_document_digest(kind text,agreement uuid,month date,reference_catalog uuid,reference_revision uuid,currency text,
 terms uuid,series uuid,document_date date,entity uuid,entity_revision integer,entity_details uuid,party uuid,party_revision integer,party_details uuid,
 remittance uuid,bills text[],exclusions text[]) RETURNS text LANGUAGE sql IMMUTABLE SET search_path=pg_catalog AS $$
 SELECT encode(sha256(convert_to(concat_ws(E'\n','counterparty_document_layout_v2','kind='||kind,'agreement='||agreement,'month='||to_char(month,'YYYY-MM-DD'),
  'currency='||reference_catalog||'/'||reference_revision||'/'||currency,'terms='||terms,'series='||series,'date='||to_char(document_date,'YYYY-MM-DD'),
  'entity='||entity||'/'||entity_revision||'/'||entity_details,'counterparty='||party||'/'||party_revision||'/'||party_details,'remittance='||remittance,
  (SELECT string_agg('bill='||x,E'\n' ORDER BY x) FROM unnest(bills)x),(SELECT string_agg('excluded='||x,E'\n' ORDER BY x) FROM unnest(exclusions)x)),'UTF8')),'hex')
$$;

-- An issued document as every read returns it; a layout v1 document has no instructions.
CREATE OR REPLACE FUNCTION settlement_data.counterparty_document_view(d settlement_data.counterparty_documents) RETURNS jsonb
 LANGUAGE sql STABLE SET search_path=pg_catalog AS $$
 SELECT jsonb_build_object('id',d.id,'number',d.display_number,'kind',d.kind,'label',d.label,'ordinal',d.ordinal,'previousId',d.previous_id,
  'month',to_char(d.month,'YYYY-MM-DD'),'documentDate',to_char(d.document_date,'YYYY-MM-DD'),'issuedAfterDue',d.issued_after_due,
  'layoutVersion',d.layout_version,'contentDigest',d.content_digest,'evidence',d.evidence,'effectiveAt',settlement_data.instant_text(d.effective_at),
  'agreement',(SELECT jsonb_build_object('id',a.id,'code',a.code,'name',a.name,'revision',a.revision) FROM desk.agreements a WHERE(a.catalog_id,a.id)=(d.catalog_id,d.agreement_id)),
  'currency',jsonb_build_object('catalogId',d.reference_catalog_id,'revisionId',d.reference_revision_id,'code',d.currency_code),
  'terms',(SELECT settlement_data.document_terms_view(t) FROM desk.settlement_terms t WHERE(t.catalog_id,t.id)=(d.catalog_id,d.terms_id)),
  'series',(SELECT jsonb_build_object('id',s.id,'code',s.code) FROM settlement_data.document_series s WHERE(s.catalog_id,s.id)=(d.catalog_id,d.series_id)),
  'legalEntity',settlement_data.document_party_view(d.catalog_id,'legal_entity',d.legal_entity_id,d.legal_entity_revision,d.legal_entity_details_id),
  'counterparty',settlement_data.document_party_view(d.catalog_id,'counterparty',d.counterparty_id,d.counterparty_revision,d.counterparty_details_id),
  'remittance',settlement_data.document_remittance_view(d.catalog_id,d.remittance_id))
 ||settlement_data.document_body_view(
  (SELECT coalesce(jsonb_agg(jsonb_build_object('trade_id',b.trade_id,'bill_id',l.bill_id,'bill_ordinal',b.ordinal,'direction',l.direction,'due_at',l.due_at,
    'due_group',l.due_group,'amount',l.amount)),'[]') FROM settlement_data.counterparty_document_gas_lines l
    JOIN trading.gas_bills b ON(b.catalog_id,b.id)=(l.catalog_id,l.bill_id) WHERE(l.catalog_id,l.document_id)=(d.catalog_id,d.id)),
  (SELECT coalesce(jsonb_agg(to_jsonb(r)),'[]') FROM settlement_data.counterparty_document_due_rows r WHERE(r.catalog_id,r.document_id)=(d.catalog_id,d.id)),
  (SELECT coalesce(jsonb_agg(to_jsonb(x)),'[]') FROM settlement_data.counterparty_document_exclusions x WHERE(x.catalog_id,x.document_id)=(d.catalog_id,d.id)),
  d.receive_total,d.pay_total,d.net_total)
$$;

-- The next document now prints the approved instructions in force; otherwise unchanged from 0474.
CREATE OR REPLACE FUNCTION settlement_data.assemble_counterparty_document(catalog uuid,context uuid,as_of timestamptz,p jsonb) RETURNS jsonb
 LANGUAGE plpgsql SET search_path=pg_catalog AS $$
DECLARE scope_code text=p->>'agreementCode';scope_month date=(p->>'month')::date;
 entity_ref uuid=(p->>'legalEntityId')::uuid;party_ref uuid=(p->>'counterpartyId')::uuid;series_ref uuid=(p->>'seriesId')::uuid;
 ref_catalog uuid=(p#>>'{currency,catalogId}')::uuid;ref_revision uuid=(p#>>'{currency,revisionId}')::uuid;ref_code text=p#>>'{currency,code}';
 agreement desk.agreements;terms desk.settlement_terms;doc_kind text;prior settlement_data.counterparty_documents;series settlement_data.document_series;
 entity_revision integer;party_revision integer;entity_details uuid;party_details uuid;remittance uuid;doc_date date;next_number bigint;
 heads jsonb;members jsonb;facts jsonb;lines jsonb;due jsonb;excluded jsonb;receive numeric;pay numeric;net numeric;doc_label text;late boolean;digest text;
BEGIN
 SELECT * INTO agreement FROM desk.agreements a WHERE(a.catalog_id,a.code)=(catalog,scope_code)
  AND security.ppa_visible_at(catalog,a.publication_order,a.effective_at,context,as_of) ORDER BY a.revision DESC LIMIT 1;
 IF agreement.id IS NULL OR(agreement.legal_entity_id,agreement.counterparty_id) IS DISTINCT FROM(entity_ref,party_ref) THEN RAISE EXCEPTION 'settlement_document_input';END IF;
 SELECT * INTO terms FROM desk.settlement_terms t WHERE(t.catalog_id,t.agreement_code)=(catalog,scope_code) AND t.effective_month<=scope_month
  AND security.ppa_visible_at(catalog,t.publication_order,as_of,context,as_of) ORDER BY t.effective_month DESC,t.revision DESC LIMIT 1;
 IF terms.id IS NULL OR NOT 'physical_gas'=ANY(terms.products) THEN RAISE EXCEPTION 'settlement_terms_required';END IF;
 doc_kind=CASE terms.procedure WHEN 'gross_each_payee_invoices_v1' THEN 'invoice' WHEN 'net_we_issue_v1' THEN 'net_statement' END;
 IF doc_kind IS NULL THEN RAISE EXCEPTION 'settlement_document_procedure';END IF;
 -- A view older than a document of the scope cannot document it, and a scope's documents keep one election.
 IF EXISTS(SELECT FROM settlement_data.counterparty_documents d WHERE(d.catalog_id,d.agreement_code,d.month)=(catalog,scope_code,scope_month) AND d.effective_at>as_of)
  THEN RAISE EXCEPTION 'settlement_statement_later_document';END IF;
 IF EXISTS(SELECT FROM settlement_data.counterparty_documents d JOIN desk.settlement_terms t ON(t.catalog_id,t.id)=(d.catalog_id,d.terms_id)
  WHERE(d.catalog_id,d.agreement_code,d.month)=(catalog,scope_code,scope_month) AND NOT settlement_data.same_election(t,terms))
  THEN RAISE EXCEPTION 'settlement_terms_changed_after_issue';END IF;
 SELECT * INTO prior FROM settlement_data.counterparty_documents d WHERE(d.catalog_id,d.agreement_code,d.month,d.reference_catalog_id,d.reference_revision_id,d.currency_code,d.kind)
  =(catalog,scope_code,scope_month,ref_catalog,ref_revision,ref_code,doc_kind) ORDER BY d.ordinal DESC LIMIT 1;

 -- The parties' gas trades of the month exactly as the statement read selects them: each latest visible revision, with the
 -- agreement it was admitted under and the instrument whose payments the document lists as not included.
 SELECT coalesce(jsonb_agg(jsonb_build_object('trade_id',r.trade_id,'instrument_id',r.instrument_id,'code',t->>'agreement_code')),'[]') INTO heads
 FROM jsonb_array_elements(security.read_settlement_gas_trades(catalog,context,as_of,scope_month,entity_ref,party_ref)->'trades') t
 JOIN trading.gas_trade_revisions r ON(r.catalog_id,r.trade_id,r.revision)=(catalog,(t->>'trade_id')::uuid,(t->>'revision')::integer);
 SELECT coalesce(jsonb_agg(h),'[]') INTO members FROM jsonb_array_elements(heads) h WHERE h->>'code'=scope_code;
 -- The original needs every trade's issued monthly bill.
 IF prior.id IS NULL AND EXISTS(SELECT FROM jsonb_to_recordset(members) h(trade_id uuid) WHERE NOT EXISTS(
   SELECT FROM trading.gas_bills b WHERE(b.catalog_id,b.trade_id,b.month)=(catalog,h.trade_id,scope_month)
    AND security.ppa_visible_at(catalog,b.publication_order,b.effective_at,context,as_of))) THEN RAISE EXCEPTION 'settlement_statement_incomplete';END IF;
 -- Every determination line of the parties' visible bills of the month, with the agreement its own trade revision was admitted under.
 SELECT coalesce(jsonb_agg(jsonb_build_object('bill_id',b.id,'trade_id',b.trade_id,'bill_ordinal',b.ordinal,'direction',m.direction,'due_at',d.due_at,
   'amount',l.amount,'reference_catalog_id',d.reference_catalog_id,'reference_revision_id',d.reference_revision_id,'currency_code',d.currency_code,
   'code',security.settlement_agreement_code(catalog,d.trade_id,d.trade_revision,context,as_of))),'[]') INTO facts
 FROM trading.gas_bills b JOIN trading.gas_bill_lines l ON(l.catalog_id,l.bill_id)=(b.catalog_id,b.id)
 JOIN trading.gas_cash_determinations d ON(d.catalog_id,d.id)=(l.catalog_id,l.determination_id)
 JOIN trading.gas_component_terms m ON(m.catalog_id,m.instrument_id,m.slot)=(d.catalog_id,d.instrument_id,d.cash_slot)
 WHERE b.catalog_id=catalog AND b.month=scope_month AND b.trade_id IN(SELECT h.trade_id FROM jsonb_to_recordset(heads) h(trade_id uuid))
  AND security.ppa_visible_at(catalog,b.publication_order,b.effective_at,context,as_of);
 -- Only an admitted revision places a trade or a determination under an agreement, and a trade's determinations stay under
 -- the agreement of its latest revision.
 IF EXISTS(SELECT FROM jsonb_to_recordset(heads) h(code text) WHERE h.code IS NULL) OR EXISTS(SELECT FROM jsonb_to_recordset(facts) f(code text) WHERE f.code IS NULL)
  THEN RAISE EXCEPTION 'agreement_unresolved';END IF;
 IF EXISTS(SELECT FROM jsonb_to_recordset(facts) f(trade_id uuid,code text) JOIN jsonb_to_recordset(heads) h(trade_id uuid,code text) USING(trade_id)
  WHERE scope_code IN(f.code,h.code) AND f.code<>h.code) THEN RAISE EXCEPTION 'bill_spans_agreements';END IF;
 IF EXISTS(SELECT FROM jsonb_to_recordset(facts) f(code text,reference_catalog_id uuid,reference_revision_id uuid,currency_code text)
  WHERE f.code=scope_code AND f.currency_code=ref_code AND(f.reference_catalog_id,f.reference_revision_id)<>(ref_catalog,ref_revision))
  THEN RAISE EXCEPTION 'currency_revision_mismatch';END IF;
 -- The lines no document covers yet: receive lines for our invoice, both directions for a net statement.
 SELECT coalesce(jsonb_agg(jsonb_build_object('trade_id',x.trade_id,'bill_id',x.bill_id,'bill_ordinal',x.bill_ordinal,'direction',x.direction,'due_at',x.due_at,
   'due_group',settlement_data.counterparty_due_group(terms,x.due_at),'amount',x.amount)),'[]') INTO lines FROM(
  SELECT f.trade_id,f.bill_id,f.bill_ordinal,f.direction,f.due_at,sum(f.amount) amount
  FROM jsonb_to_recordset(facts) f(bill_id uuid,trade_id uuid,bill_ordinal integer,direction integer,due_at timestamptz,amount numeric,
   reference_catalog_id uuid,reference_revision_id uuid,currency_code text,code text)
  WHERE f.code=scope_code AND(f.reference_catalog_id,f.reference_revision_id,f.currency_code)=(ref_catalog,ref_revision,ref_code)
   AND(doc_kind='net_statement' OR f.direction=1)
   AND NOT EXISTS(SELECT FROM settlement_data.counterparty_document_gas_bills g WHERE(g.catalog_id,g.bill_id,g.direction)=(catalog,f.bill_id,f.direction))
  GROUP BY f.trade_id,f.bill_id,f.bill_ordinal,f.direction,f.due_at)x;
 IF jsonb_array_length(lines)=0 THEN RAISE EXCEPTION 'settlement_document_empty';END IF;
 IF EXISTS(SELECT FROM jsonb_array_elements(lines) l WHERE l->>'due_group' IS NULL) THEN RAISE EXCEPTION 'settlement_clock_coverage';END IF;
 SELECT coalesce(jsonb_agg(jsonb_build_object('due_group',r.due_group,'receive',r.receive,'pay',r.pay,'net',CASE WHEN doc_kind='net_statement' THEN r.receive+r.pay END)),'[]'),
  coalesce(sum(r.receive),0),coalesce(sum(r.pay),0) INTO due,receive,pay FROM(
  SELECT l.due_group,coalesce(sum(l.amount) FILTER(WHERE l.direction=1),0) receive,coalesce(sum(l.amount) FILTER(WHERE l.direction=-1),0) pay
  FROM jsonb_to_recordset(lines) l(due_group text,direction integer,amount numeric) GROUP BY l.due_group)r;
 net=CASE WHEN doc_kind='net_statement' THEN receive+pay END;
 doc_label=CASE WHEN doc_kind='net_statement' THEN 'net_statement' WHEN receive>0 THEN 'invoice' WHEN receive<0 THEN 'credit_note' ELSE 'nil_statement' END;
 SELECT EXISTS(SELECT FROM jsonb_to_recordset(lines) l(due_at timestamptz) WHERE l.due_at<as_of) INTO late;
 SELECT coalesce(jsonb_agg(jsonb_build_object('trade_id',h.trade_id,'cash_slot',x.slot,'code',x.code,'reason',x.reason)),'[]') INTO excluded
 FROM jsonb_to_recordset(members) h(trade_id uuid,instrument_id uuid) CROSS JOIN LATERAL security.gas_bill_payments(catalog,h.instrument_id) x WHERE x.reason IS NOT NULL;

 -- The parties and billing details printed: the revisions in force at the document's effective time.
 SELECT e.revision INTO entity_revision FROM trading.legal_entities e WHERE(e.catalog_id,e.id)=(catalog,entity_ref)
  AND security.ppa_visible_at(catalog,e.publication_order,e.effective_at,context,as_of) ORDER BY e.revision DESC LIMIT 1;
 SELECT e.revision INTO party_revision FROM trading.counterparties e WHERE(e.catalog_id,e.id)=(catalog,party_ref)
  AND security.ppa_visible_at(catalog,e.publication_order,e.effective_at,context,as_of) ORDER BY e.revision DESC LIMIT 1;
 SELECT d.id INTO entity_details FROM desk.legal_entity_billing_details d WHERE(d.catalog_id,d.party_id)=(catalog,entity_ref)
  AND security.ppa_visible_at(catalog,d.publication_order,d.effective_at,context,as_of) ORDER BY d.effective_at DESC,d.revision DESC LIMIT 1;
 SELECT d.id INTO party_details FROM desk.counterparty_billing_details d WHERE(d.catalog_id,d.party_id)=(catalog,party_ref)
  AND security.ppa_visible_at(catalog,d.publication_order,d.effective_at,context,as_of) ORDER BY d.effective_at DESC,d.revision DESC LIMIT 1;
 IF entity_revision IS NULL OR party_revision IS NULL THEN RAISE EXCEPTION 'settlement_document_input';END IF;
 IF entity_details IS NULL OR party_details IS NULL THEN RAISE EXCEPTION 'settlement_billing_details_required';END IF;
 -- The legal entity's approved remittance instructions for the currency in force at the document's effective time.
 SELECT i.id INTO remittance FROM desk.remittance_instructions i JOIN desk.remittance_instruction_decisions a ON(a.catalog_id,a.instruction_id)=(i.catalog_id,i.id)
 WHERE(i.catalog_id,i.legal_entity_id,i.reference_catalog_id,i.currency_code)=(catalog,entity_ref,ref_catalog,ref_code) AND a.outcome='approved'
  AND security.ppa_visible_at(catalog,i.publication_order,i.effective_at,context,as_of) AND security.ppa_visible_at(catalog,a.publication_order,as_of,context,as_of)
 ORDER BY i.effective_at DESC,i.revision DESC LIMIT 1;
 IF remittance IS NULL THEN RAISE EXCEPTION 'settlement_remittance_required';END IF;
 -- The series names its own legal entity, dates the document and allocates the next number of its gapless chronology.
 SELECT * INTO series FROM settlement_data.document_series s WHERE(s.catalog_id,s.id)=(catalog,series_ref)
  AND security.ppa_visible_at(catalog,s.publication_order,as_of,context,as_of);
 IF series.id IS NULL THEN RAISE EXCEPTION 'settlement_document_input';END IF;
 IF series.legal_entity_id<>entity_ref THEN RAISE EXCEPTION 'settlement_series_entity';END IF;
 doc_date=settlement_data.clock_local_date(series.clock_catalog_id,series.clock_revision_id,series.clock_code,as_of);
 IF doc_date IS NULL THEN RAISE EXCEPTION 'settlement_clock_coverage';END IF;
 IF EXISTS(SELECT FROM settlement_data.counterparty_documents d WHERE(d.catalog_id,d.series_id)=(catalog,series.id) AND d.document_date>doc_date)
  THEN RAISE EXCEPTION 'settlement_document_date_out_of_order';END IF;
 SELECT coalesce(max(d.number)+1,series.first_number) INTO next_number FROM settlement_data.counterparty_documents d WHERE(d.catalog_id,d.series_id)=(catalog,series.id);
 IF next_number>=10::numeric^series.width THEN RAISE EXCEPTION 'settlement_series_exhausted';END IF;
 digest=settlement_data.counterparty_document_digest(doc_kind,agreement.id,scope_month,ref_catalog,ref_revision,ref_code,terms.id,series.id,doc_date,
  entity_ref,entity_revision,entity_details,party_ref,party_revision,party_details,remittance,
  ARRAY(SELECT DISTINCT l.bill_id||'/'||l.direction FROM jsonb_to_recordset(lines) l(bill_id uuid,direction integer)),
  ARRAY(SELECT x.trade_id||'/'||x.cash_slot||'/'||x.reason||'/'||x.code FROM jsonb_to_recordset(excluded) x(trade_id uuid,cash_slot integer,reason text,code text)));
 RETURN jsonb_build_object('digest',digest,'number',next_number,'nextNumber',series.prefix||lpad(next_number::text,series.width,'0'),
  'model',jsonb_build_object('kind',doc_kind,'label',doc_label,'ordinal',coalesce(prior.ordinal,0)+1,'previousId',prior.id,
   'month',to_char(scope_month,'YYYY-MM-DD'),'documentDate',to_char(doc_date,'YYYY-MM-DD'),'issuedAfterDue',late,'layoutVersion','counterparty_document_layout_v2',
   'agreement',jsonb_build_object('id',agreement.id,'code',agreement.code,'name',agreement.name,'revision',agreement.revision),
   'currency',jsonb_build_object('catalogId',ref_catalog,'revisionId',ref_revision,'code',ref_code),
   'terms',settlement_data.document_terms_view(terms),'series',jsonb_build_object('id',series.id,'code',series.code),
   'legalEntity',settlement_data.document_party_view(catalog,'legal_entity',entity_ref,entity_revision,entity_details),
   'counterparty',settlement_data.document_party_view(catalog,'counterparty',party_ref,party_revision,party_details),
   'remittance',settlement_data.document_remittance_view(catalog,remittance))
   ||settlement_data.document_body_view(lines,due,excluded,receive,pay,net),
  'record',jsonb_build_object('kind',doc_kind,'label',doc_label,'agreement_id',agreement.id,'terms_id',terms.id,'series_id',series.id,
   'prefix',series.prefix,'width',series.width,'prior_id',prior.id,'ordinal',coalesce(prior.ordinal,0)+1,'document_date',doc_date,
   'entity_revision',entity_revision,'party_revision',party_revision,'entity_details',entity_details,'party_details',party_details,'remittance_id',remittance,
   'receive',receive,'pay',pay,'net',net,'late',late,'lines',lines,'due',due,'excluded',excluded));
END$$;

-- The writer stores layout v2 with the instructions it assembled.
CREATE OR REPLACE FUNCTION security.issue_counterparty_document(catalog uuid,body jsonb,as_of timestamptz,context uuid) RETURNS jsonb
 LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE until_at timestamptz;p jsonb=body->'preview';operation uuid=(body->>'operationId')::uuid;old jsonb;draft jsonb;r jsonb;actor uuid;
 identity uuid=gen_random_uuid();result jsonb;BEGIN
 old=security.replay_counterparty_document(catalog,operation,body);IF old IS NOT NULL THEN RETURN old;END IF;
 IF as_of IS NULL OR NOT isfinite(as_of) OR context IS NULL THEN RAISE EXCEPTION 'settlement_document_input';END IF;
 until_at=settlement_data.document_authority(catalog);
 draft=settlement_data.assemble_counterparty_document(catalog,context,as_of,p);r=draft->'record';
 IF draft->>'digest' IS DISTINCT FROM body->>'contentDigest' THEN RAISE EXCEPTION 'settlement_document_stale_preview';END IF;
 IF(r->>'prior_id')::uuid IS DISTINCT FROM(body->>'expectedPreviousId')::uuid THEN RAISE EXCEPTION 'settlement_document_conflict';END IF;
 SELECT q.actor_id INTO actor FROM security.request_contexts q WHERE q.backend_pid=pg_backend_pid() AND q.transaction_id=pg_current_xact_id_if_assigned()
  AND q.runtime_login=session_user;
 INSERT INTO settlement_data.counterparty_documents VALUES(catalog,identity,p->>'agreementCode',(r->>'agreement_id')::uuid,(p->>'month')::date,
  (p#>>'{currency,catalogId}')::uuid,(p#>>'{currency,revisionId}')::uuid,p#>>'{currency,code}',r->>'kind',(r->>'ordinal')::integer,(r->>'prior_id')::uuid,
  (r->>'terms_id')::uuid,(r->>'series_id')::uuid,(p->>'legalEntityId')::uuid,(r->>'entity_revision')::integer,(p->>'counterpartyId')::uuid,
  (r->>'party_revision')::integer,(r->>'entity_details')::uuid,(r->>'party_details')::uuid,(draft->>'number')::bigint,draft->>'nextNumber',
  (r->>'document_date')::date,r->>'label',(r->>'receive')::numeric,(r->>'pay')::numeric,(r->>'net')::numeric,(r->>'late')::boolean,
  'counterparty_document_layout_v2',draft->>'digest',btrim(body->>'evidence'),actor,desk.publication(catalog),as_of,(r->>'remittance_id')::uuid);
 INSERT INTO settlement_data.counterparty_document_gas_bills SELECT DISTINCT catalog,identity,l.bill_id,l.direction
  FROM jsonb_to_recordset(r->'lines') l(bill_id uuid,direction integer);
 INSERT INTO settlement_data.counterparty_document_due_rows SELECT catalog,identity,x.due_group,x.receive,x.pay,x.net
  FROM jsonb_to_recordset(r->'due') x(due_group text,receive numeric,pay numeric,net numeric);
 INSERT INTO settlement_data.counterparty_document_gas_lines SELECT catalog,identity,l.bill_id,l.direction,l.due_at,l.due_group,l.amount
  FROM jsonb_to_recordset(r->'lines') l(bill_id uuid,direction integer,due_at timestamptz,due_group text,amount numeric);
 INSERT INTO settlement_data.counterparty_document_exclusions SELECT catalog,identity,x.trade_id,x.cash_slot,x.code,x.reason
  FROM jsonb_to_recordset(r->'excluded') x(trade_id uuid,cash_slot integer,code text,reason text);
 result=jsonb_build_object('operationId',operation,'documentId',identity,'number',draft->>'nextNumber','kind',r->>'kind','label',r->>'label',
  'ordinal',(r->>'ordinal')::integer,'previousId',(r->>'prior_id')::uuid);
 INSERT INTO settlement_data.counterparty_document_commands VALUES(catalog,operation,actor,identity,body,result);
 PERFORM settlement_data.require_document_issuer(catalog,until_at);
 RETURN result;
END$$;

-- A new document also prints approved instructions of its own entity and currency, as its digest states.
CREATE OR REPLACE FUNCTION settlement_data.require_conserved_counterparty_document() RETURNS trigger
 LANGUAGE plpgsql SECURITY DEFINER SET search_path=pg_catalog AS $$
DECLARE terms desk.settlement_terms;series settlement_data.document_series;receive numeric;pay numeric;BEGIN
 SELECT * INTO STRICT terms FROM desk.settlement_terms t WHERE(t.catalog_id,t.id)=(NEW.catalog_id,NEW.terms_id);
 SELECT * INTO STRICT series FROM settlement_data.document_series s WHERE(s.catalog_id,s.id)=(NEW.catalog_id,NEW.series_id);
 SELECT coalesce(sum(r.receive),0),coalesce(sum(r.pay),0) INTO receive,pay FROM settlement_data.counterparty_document_due_rows r
  WHERE(r.catalog_id,r.document_id)=(NEW.catalog_id,NEW.id);
 IF NOT EXISTS(SELECT FROM settlement_data.counterparty_document_gas_bills g WHERE(g.catalog_id,g.document_id)=(NEW.catalog_id,NEW.id))
  OR NEW.kind='invoice' AND EXISTS(SELECT FROM settlement_data.counterparty_document_gas_bills g WHERE(g.catalog_id,g.document_id)=(NEW.catalog_id,NEW.id) AND g.direction<>1)
  -- each covered bill direction: its determination lines summed per due instant, nothing more or less
  OR EXISTS(SELECT FROM(
    SELECT g.bill_id,g.direction,d.due_at,sum(l.amount) amount FROM settlement_data.counterparty_document_gas_bills g
    JOIN trading.gas_bills b ON(b.catalog_id,b.id)=(g.catalog_id,g.bill_id)
    JOIN trading.gas_bill_lines l ON(l.catalog_id,l.bill_id)=(b.catalog_id,b.id)
    JOIN trading.gas_cash_determinations d ON(d.catalog_id,d.id)=(l.catalog_id,l.determination_id)
    JOIN trading.gas_component_terms m ON(m.catalog_id,m.instrument_id,m.slot)=(d.catalog_id,d.instrument_id,d.cash_slot) AND m.direction=g.direction
    WHERE(g.catalog_id,g.document_id)=(NEW.catalog_id,NEW.id) AND b.month=NEW.month
     AND(d.reference_catalog_id,d.reference_revision_id,d.currency_code)=(NEW.reference_catalog_id,NEW.reference_revision_id,NEW.currency_code)
    GROUP BY g.bill_id,g.direction,d.due_at)want
   FULL JOIN(SELECT l.bill_id,l.direction,l.due_at,l.amount FROM settlement_data.counterparty_document_gas_lines l
    WHERE(l.catalog_id,l.document_id)=(NEW.catalog_id,NEW.id))have USING(bill_id,direction,due_at)
   WHERE want.amount IS DISTINCT FROM have.amount)
  OR EXISTS(SELECT FROM settlement_data.counterparty_document_gas_bills g WHERE(g.catalog_id,g.document_id)=(NEW.catalog_id,NEW.id)
   AND NOT EXISTS(SELECT FROM settlement_data.counterparty_document_gas_lines l WHERE(l.catalog_id,l.document_id,l.bill_id,l.direction)=(g.catalog_id,g.document_id,g.bill_id,g.direction)))
  OR EXISTS(SELECT FROM settlement_data.counterparty_document_gas_lines l WHERE(l.catalog_id,l.document_id)=(NEW.catalog_id,NEW.id)
   AND l.due_group IS DISTINCT FROM settlement_data.counterparty_due_group(terms,l.due_at))
  -- due rows total their lines by direction; a net appears only on a net statement
  OR EXISTS(SELECT FROM(SELECT l.due_group,coalesce(sum(l.amount) FILTER(WHERE l.direction=1),0) receive,coalesce(sum(l.amount) FILTER(WHERE l.direction=-1),0) pay
    FROM settlement_data.counterparty_document_gas_lines l WHERE(l.catalog_id,l.document_id)=(NEW.catalog_id,NEW.id) GROUP BY l.due_group)want
   FULL JOIN(SELECT r.due_group,r.receive,r.pay,r.net FROM settlement_data.counterparty_document_due_rows r WHERE(r.catalog_id,r.document_id)=(NEW.catalog_id,NEW.id))have
    USING(due_group)
   WHERE(want.receive,want.pay) IS DISTINCT FROM(have.receive,have.pay) OR have.net IS DISTINCT FROM CASE WHEN NEW.kind='net_statement' THEN want.receive+want.pay END)
  OR(NEW.receive_total,NEW.pay_total,NEW.net_total) IS DISTINCT FROM(receive,pay,CASE WHEN NEW.kind='net_statement' THEN receive+pay END)
  OR NEW.label IS DISTINCT FROM(CASE WHEN NEW.kind='net_statement' THEN 'net_statement' WHEN receive>0 THEN 'invoice' WHEN receive<0 THEN 'credit_note' ELSE 'nil_statement' END)
  OR NEW.issued_after_due IS DISTINCT FROM EXISTS(SELECT FROM settlement_data.counterparty_document_gas_lines l
   WHERE(l.catalog_id,l.document_id)=(NEW.catalog_id,NEW.id) AND l.due_at<NEW.effective_at)
  OR NEW.kind IS DISTINCT FROM(CASE terms.procedure WHEN 'gross_each_payee_invoices_v1' THEN 'invoice' WHEN 'net_we_issue_v1' THEN 'net_statement' END)
  OR NEW.display_number IS DISTINCT FROM series.prefix||lpad(NEW.number::text,series.width,'0') OR NEW.number>=10::numeric^series.width
  OR NEW.document_date IS DISTINCT FROM settlement_data.clock_local_date(series.clock_catalog_id,series.clock_revision_id,series.clock_code,NEW.effective_at)
  OR NEW.previous_id IS NOT NULL AND NOT EXISTS(SELECT FROM settlement_data.counterparty_documents d WHERE(d.catalog_id,d.id)=(NEW.catalog_id,NEW.previous_id)
   AND d.ordinal=NEW.ordinal-1 AND d.effective_at<=NEW.effective_at)
  -- a new document prints approved remittance instructions of its entity and currency in force at its effective time
  OR NEW.layout_version IS DISTINCT FROM 'counterparty_document_layout_v2'
  OR NOT EXISTS(SELECT FROM desk.remittance_instructions i JOIN desk.remittance_instruction_decisions a ON(a.catalog_id,a.instruction_id)=(i.catalog_id,i.id)
   WHERE(i.catalog_id,i.id)=(NEW.catalog_id,NEW.remittance_id) AND a.outcome='approved' AND i.effective_at<=NEW.effective_at
    AND a.publication_order<=NEW.publication_order)
  OR NEW.content_digest IS DISTINCT FROM settlement_data.counterparty_document_digest(NEW.kind,NEW.agreement_id,NEW.month,NEW.reference_catalog_id,
   NEW.reference_revision_id,NEW.currency_code,NEW.terms_id,NEW.series_id,NEW.document_date,NEW.legal_entity_id,NEW.legal_entity_revision,
   NEW.legal_entity_details_id,NEW.counterparty_id,NEW.counterparty_revision,NEW.counterparty_details_id,NEW.remittance_id,
   ARRAY(SELECT g.bill_id||'/'||g.direction FROM settlement_data.counterparty_document_gas_bills g WHERE(g.catalog_id,g.document_id)=(NEW.catalog_id,NEW.id)),
   ARRAY(SELECT x.trade_id||'/'||x.cash_slot||'/'||x.reason||'/'||x.code FROM settlement_data.counterparty_document_exclusions x
    WHERE(x.catalog_id,x.document_id)=(NEW.catalog_id,NEW.id)))
  THEN RAISE EXCEPTION 'settlement_document_integrity';END IF;
 RETURN NEW;
END$$;

DO $$DECLARE f regprocedure;BEGIN
 FOREACH f IN ARRAY ARRAY['desk.remittance_lines_valid(text[])','desk.require_remittance_second_person()','desk.remittance_human()',
  'desk.remittance_actor(uuid)','desk.propose_remittance_instruction(uuid,uuid,jsonb)','desk.decide_remittance_instruction(uuid,uuid,jsonb)',
  'desk.remittance_instructions_directory(uuid)','settlement_data.document_remittance_view(uuid,uuid)',
  'settlement_data.counterparty_document_digest(text,uuid,date,uuid,uuid,text,uuid,uuid,date,uuid,integer,uuid,uuid,integer,uuid,uuid,text[],text[])']::regprocedure[] LOOP
  EXECUTE format('ALTER FUNCTION %s OWNER TO openetrm_security_owner',f);EXECUTE format('REVOKE ALL ON FUNCTION %s FROM PUBLIC',f);
 END LOOP;
END$$;
GRANT EXECUTE ON FUNCTION desk.propose_remittance_instruction(uuid,uuid,jsonb),desk.decide_remittance_instruction(uuid,uuid,jsonb),
 desk.remittance_instructions_directory(uuid) TO openetrm_runtime;
-- The table constraint uses this immutable helper.
GRANT EXECUTE ON FUNCTION desk.remittance_lines_valid(text[]) TO openetrm_security_owner;
COMMIT;
