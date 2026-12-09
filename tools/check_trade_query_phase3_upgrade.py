"""D541 populated-database upgrade qualification for migrations 0544 and 0545 (D580 Phase 3)."""

import hashlib
import json
from collections.abc import Callable, Mapping, Sequence
from pathlib import Path
from uuid import uuid4

from preview_client import PreviewClient, initial_frame, whole_scope_query


def _sql_literal(value: str) -> str:
    return "'" + value.replace("'", "''") + "'"


def _as_dict(value: object) -> dict[str, object]:
    if not isinstance(value, dict):
        raise TypeError(f"Expected dict, got {type(value).__name__}")
    return value


def _as_list(value: object) -> list[object]:
    if not isinstance(value, list):
        raise TypeError(f"Expected list, got {type(value).__name__}")
    return value


def _as_str(value: object) -> str:
    if not isinstance(value, str):
        raise TypeError(f"Expected str, got {type(value).__name__}")
    return value


def _runtime_sql(
    query: Callable[[str], str],
    manifest: Mapping[str, object],
    sql: str,
    actor: str = "risk",
) -> str:
    tenant = _as_str(manifest["tenantId"])
    workspace = _as_str(manifest["workspaceId"])
    token = query(
        "SET SESSION AUTHORIZATION preview_authenticator;"
        f"SELECT security.issue_context('https://preview.invalid','{actor}','human_interactive',"
        f"'{tenant}','{workspace}',NULL,'preview_runtime',120);"
    )
    return query(
        "SET SESSION AUTHORIZATION preview_runtime;BEGIN;"
        f"SELECT security.use_context('{token}');{sql};COMMIT;"
    )


def _snapshot_tables(query: Callable[[str], str]) -> dict[str, list[dict[str, object]]]:
    tables = (
        ("risk.jobs", ("query_json", "predicate_digest", "resolved_set_sha256")),
        ("risk.run_definitions", ()),
        ("risk.run_definition_versions", ("query_json",)),
        ("risk.run_definition_books", ()),
        ("risk.run_definition_sizes", ()),
        ("risk.run_definition_requests", ()),
    )
    out: dict[str, list[dict[str, object]]] = {}
    for table, drop in tables:
        expr = "to_jsonb(t)" + "".join(f"-'{col}'" for col in drop)
        raw = query(
            "SELECT coalesce(jsonb_agg(v ORDER BY v::text),'[]')::text FROM "
            f"(SELECT {expr} v FROM {table} t) q;"
        )
        out[table] = json.loads(raw)
    return out


def _assert_predecessor_guard_refuses(
    query: Callable[[str], str],
    migration_sql: str,
    *,
    label: str,
    drift_sql: str,
    expected_error: str,
) -> None:
    tampered = (
        "BEGIN;"
        + drift_sql
        + migration_sql.replace("BEGIN;", "").replace("COMMIT;", "")
        + "ROLLBACK;"
    )
    try:
        query(tampered)
    except RuntimeError as error:
        if expected_error not in str(error):
            raise AssertionError(
                f"Expected {expected_error} refusal for {label}, got: {error}"
            ) from error
    else:
        raise AssertionError(
            f"Migration {label} must refuse when a predecessor helper drifts."
        )
    print(
        f"PASS migration {label} refuses drifted predecessor helper definition/config atomically",
        flush=True,
    )


def _assert_submit_portfolio_query_guards(
    query: Callable[[str], str],
    manifest: Mapping[str, object],
    context_id: str,
    valuation_at: str,
) -> None:
    catalog = _as_str(manifest["catalogId"])
    revision = _as_str(manifest["revisionId"])
    tid = str(uuid4())
    valid_digest = hashlib.sha256(f"{tid}:1".encode()).hexdigest()
    bad_digest = "0" * 64
    pred_digest = "trade_query_v1:" + "a" * 64
    # 1. Refuse 2D trade_ids array (array_ndims <> 1)
    try:
        _runtime_sql(
            query,
            manifest,
            "SELECT risk.submit_portfolio_query("
            f"'{catalog}'::uuid,'{uuid4()}'::uuid,'{context_id}'::uuid,'{revision}'::uuid,"
            f"'{valuation_at}'::timestamptz,'{{}}'::jsonb,'{{}}'::jsonb,'{{}}'::jsonb,"
            f"'{{\"version\":1,\"mode\":\"query\"}}'::jsonb,'{pred_digest}','{valid_digest}',"
            f"ARRAY[ARRAY['{tid}'::uuid]],ARRAY[1]);",
        )
    except RuntimeError as error:
        if "risk_job_input" not in str(error):
            raise AssertionError(
                f"Expected risk_job_input for 2D array, got: {error}"
            ) from error
    else:
        raise AssertionError(
            "risk.submit_portfolio_query must refuse 2D trade_ids arrays."
        )
    # 2. Refuse mismatched resolved_set_sha256
    try:
        _runtime_sql(
            query,
            manifest,
            "SELECT risk.submit_portfolio_query("
            f"'{catalog}'::uuid,'{uuid4()}'::uuid,'{context_id}'::uuid,'{revision}'::uuid,"
            f"'{valuation_at}'::timestamptz,'{{}}'::jsonb,'{{}}'::jsonb,'{{}}'::jsonb,"
            f"'{{\"version\":1,\"mode\":\"query\"}}'::jsonb,'{pred_digest}','{bad_digest}',"
            f"ARRAY['{tid}'::uuid],ARRAY[1]);",
        )
    except RuntimeError as error:
        if "risk_job_input" not in str(error):
            raise AssertionError(
                f"Expected risk_job_input for digest mismatch, got: {error}"
            ) from error
    else:
        raise AssertionError(
            "risk.submit_portfolio_query must refuse mismatched resolved_set_sha256."
        )
    print(
        "PASS risk.submit_portfolio_query refuses 2D trade_ids arrays and mismatched resolved_set_sha256",
        flush=True,
    )


def _insert_pre_cutover_definition(
    query: Callable[[str], str],
    manifest: Mapping[str, object],
    books: list[str],
    scenario_targets: list[dict[str, object]],
) -> tuple[str, str]:
    catalog = _as_str(manifest["catalogId"])
    tenant = _as_str(manifest["tenantId"])
    workspace = _as_str(manifest["workspaceId"])
    actor = query(
        "SELECT principal_id FROM security.workspace_memberships "
        f"WHERE tenant_id='{tenant}' AND workspace_id='{workspace}' AND login_handle='risk';"
    )
    definition_id = str(uuid4())
    request_id = str(uuid4())
    query(
        f"INSERT INTO risk.run_definitions VALUES('{catalog}','{definition_id}','{tenant}','{workspace}','{actor}');"
        "INSERT INTO risk.run_definition_versions"
        "(catalog_id,definition_id,version,name,preset,saved_at,volatility_dynamics,sizing_policy) "
        f"VALUES('{catalog}','{definition_id}',1,'Pre-cutover book shift','held_contracts',"
        "clock_timestamp(),'sticky_strike_v1','legacy_price_unit_v1');"
    )
    for book_id in books:
        query(
            f"INSERT INTO risk.run_definition_books VALUES('{catalog}','{definition_id}',1,'{book_id}');"
        )
    units = {
        json.dumps(t["priceUnit"], sort_keys=True): _as_dict(t["priceUnit"])
        for t in scenario_targets
    }
    for unit in units.values():
        curr = _as_dict(unit["currency"])
        qty = _as_dict(unit["quantity"])
        rev = _as_dict(curr["revision"])
        query(
            "INSERT INTO risk.run_definition_sizes VALUES("
            f"'{catalog}','{definition_id}',1,'{_as_str(rev['catalogId'])}','{_as_str(rev['revisionId'])}',"
            f"'{_as_str(curr['code'])}','{_as_str(qty['code'])}',{unit['multiplier']},0.1);"
        )
    body_hash = hashlib.sha256(f"pre-0544:{request_id}".encode()).hexdigest()
    receipt = json.dumps({"definitionId": definition_id, "version": 1})
    query(
        "INSERT INTO risk.run_definition_requests"
        "(tenant_id,workspace_id,principal_id,request_id,body_hash,response) "
        f"VALUES('{tenant}','{workspace}','{actor}','{request_id}','\\x{body_hash}',"
        f"{_sql_literal(receipt)}::jsonb);"
    )
    return definition_id, request_id


def _seed_pre_cutover_job(
    query: Callable[[str], str],
    manifest: Mapping[str, object],
    *,
    effective_on: str,
    known_at: str,
    expected_context_id: str,
    valuation_at: str,
    request_payload: dict[str, object],
    frame_payload: dict[str, object],
    submission_payload: dict[str, object],
) -> str:
    catalog = _as_str(manifest["catalogId"])
    revision = _as_str(manifest["revisionId"])
    operation_id = _as_str(submission_payload["requestId"])
    sql = (
        "CREATE TEMP TABLE _pre0544_job(res jsonb) ON COMMIT DROP;"
        "DO $sub$ DECLARE ctx uuid; r jsonb; BEGIN "
        f"ctx:=security.resolve_operation_context('{catalog}','{effective_on}'::date,'{known_at}'::timestamptz);"
        f"IF ctx IS DISTINCT FROM '{expected_context_id}'::uuid THEN RAISE EXCEPTION 'unexpected_context_id: %', ctx; END IF;"
        f"PERFORM security.use_market_context('{catalog}',ctx);"
        f"PERFORM security.use_trading_context('{catalog}','{valuation_at}');"
        f"r:=risk.submit_portfolio('{catalog}','{operation_id}',ctx,'{revision}','{valuation_at}',"
        f"{_sql_literal(json.dumps(request_payload))}::jsonb,"
        f"{_sql_literal(json.dumps(frame_payload))}::jsonb,"
        f"{_sql_literal(json.dumps(submission_payload))}::jsonb);"
        "PERFORM security.finish_operation_read();"
        "INSERT INTO _pre0544_job VALUES(r);"
        "END $sub$;"
        "SELECT res::text FROM _pre0544_job;"
    )
    submitted = json.loads(_runtime_sql(query, manifest, sql))
    return _as_str(submitted["jobId"])


def run_checks(
    url: str,
    query: Callable[[str], str],
    manifest: Mapping[str, object],
    migrations: Sequence[Path],
    run_worker: Callable[[], None],
) -> None:
    """Verify D541 populated-database upgrade for migrations 0544 and 0545 with read-only replay and RiskWorker reconciliation."""
    risk = PreviewClient(url)
    risk.bootstrap()
    risk.call("profile", {"profile": "risk"})
    workspace = risk.call("workspace")
    frame = initial_frame(workspace, "2020-12-18")
    current_ctx = {
        "snapshotId": frame["id"],
        "convention": "trading_workspace_v1",
        "knowledgeMode": "current",
    }
    catalog = risk.call(
        "portfolio/risk/catalog",
        {"context": current_ctx, "query": whole_scope_query()},
    )
    retained_ctx = {
        **current_ctx,
        "knowledgeMode": "retained",
        "contextId": catalog["context"]["contextId"],
    }
    books = sorted(b["bookId"] for b in catalog["books"])
    factor = catalog["factors"][0]
    bump = {
        "factor": factor["factor"],
        "size": "0.1",
        "convention": catalog["bumpConvention"],
    }
    sync_request = {
        "context": retained_ctx,
        "query": whole_scope_query(book_ids=books),
        "detail": "books",
        "convention": catalog["convention"],
        "numericalPolicy": catalog["numericalPolicy"],
        "pricingPolicy": catalog["pricingPolicy"],
        "bumps": [bump],
        "stress": [],
    }
    expected = risk.call("portfolio/risk", sync_request)
    engine_version = _as_str(expected["engineVersion"])
    context_id = _as_str(retained_ctx["contextId"])
    effective_on = _as_str(catalog["context"]["effectiveOn"])
    known_at = _as_str(catalog["context"]["knownAt"])
    valuation_at = _as_str(frame["at"])

    # 1. Seed a genuine pre-0544 completed risk.jobs row via risk.submit_portfolio + worker claim/complete.
    completed_req_id = str(uuid4())
    legacy_request: dict[str, object] = {
        "context": retained_ctx,
        "bookIds": books,
        "portfolioIds": [],
        "detail": "books",
        "convention": catalog["convention"],
        "numericalPolicy": catalog["numericalPolicy"],
        "pricingPolicy": catalog["pricingPolicy"],
        "bumps": [bump],
        "stress": [],
        "engineVersion": engine_version,
    }
    legacy_submission: dict[str, object] = {
        "requestId": completed_req_id,
        "request": {k: v for k, v in legacy_request.items() if k != "engineVersion"},
    }
    def_rev = _as_str(manifest["revisionId"])
    ref_cat = _as_str(manifest["referenceCatalogId"])
    ref_rev = _as_str(manifest["referenceRevisionId"])
    axis = {
        "id": "a" * 64,
        "marketRevisionId": def_rev,
        "factor": factor["factor"],
        "points": [
            {
                "curve": factor["factor"]["target"]["curve"],
                "pointId": str(uuid4()),
            }
        ],
    }
    legacy_completed_frame: dict[str, object] = {
        "id": frame["id"],
        "contextId": context_id,
        "at": valuation_at,
        "businessDate": effective_on,
        "observationIds": frame.get("observationIds", []),
        "curveContracts": frame.get("curveContracts", {}),
        "frozenObservationIds": [],
        "source": {
            "definitionRevisionId": def_rev,
            "referenceCatalogId": ref_cat,
            "referenceRevisionId": ref_rev,
        },
        "sourceInputs": None,
        "originCloseId": None,
        "close": frame.get("close"),
        "swapMarketSelections": {},
        "resolvesLatestCorrection": True,
        "supplementalMarkets": {},
        "connectedMarkets": [
            {
                "revisionId": def_rev,
                "manifestId": "b" * 64,
                "sourceExecutionConvention": "contract_lot_execution_pnl_v2",
                "recipes": [],
                "samples": [],
            }
        ],
        "scenarioAxes": [axis],
        "excludedPositions": [],
        "optionCalibrations": [],
        "ppaReadContexts": [],
        "scope": {"bookIds": books, "portfolioIds": []},
    }
    completed_job_id = _seed_pre_cutover_job(
        query,
        manifest,
        effective_on=effective_on,
        known_at=known_at,
        expected_context_id=context_id,
        valuation_at=valuation_at,
        request_payload=legacy_request,
        frame_payload=legacy_completed_frame,
        submission_payload=legacy_submission,
    )
    # Mark the pre-cutover job completed using the exact worker complete protocol before 0544.
    worker_login = "trade_query_upgrade_worker"
    claimed = json.loads(
        query(
            f"SET SESSION AUTHORIZATION {worker_login};"
            f"SELECT risk.claim(60, {_sql_literal(engine_version)})::text;"
        )
    )
    assert claimed and claimed["jobId"] == completed_job_id, claimed
    pre_completed_result = {k: v for k, v in expected.items() if k != "queryCoverage"}
    query(
        f"SET SESSION AUTHORIZATION {worker_login};"
        f"SELECT risk.finish('{completed_job_id}'::uuid,'{claimed['leaseToken']}'::uuid,"
        f"{_sql_literal(json.dumps(pre_completed_result))}::jsonb,NULL);"
    )

    # 2. Seed a pre-0544 saved risk run definition without query_json.
    definition_id, _ = _insert_pre_cutover_definition(
        query,
        manifest,
        books,
        [_as_dict(t) for t in _as_list(catalog["scenarioTargets"])],
    )

    # 3. Verify 0544 and 0545 each refuse a drifted predecessor helper atomically.
    by_prefix = {p.name[:4]: p for p in migrations}
    migration_0544 = by_prefix["0544"].read_text()
    _assert_predecessor_guard_refuses(
        query,
        migration_0544,
        label="0544",
        drift_sql="ALTER FUNCTION risk.guard_inputs() SET search_path = pg_catalog, public;",
        expected_error="risk_trade_query_upgrade",
    )
    migration_0545 = by_prefix["0545"].read_text()
    _assert_predecessor_guard_refuses(
        query,
        migration_0545,
        label="0545",
        drift_sql="ALTER FUNCTION trading.gas_transport_financial_selectors(uuid[],uuid[]) SET search_path = pg_catalog, public;",
        expected_error="gas_trade_query_ceiling_upgrade",
    )

    # 4. Snapshot pre-cutover rows, apply 0544 and 0545, and assert zero drift on retained facts.
    before = _snapshot_tables(query)
    for migration_file in migrations:
        query(migration_file.read_text())
    after = _snapshot_tables(query)
    assert after == before, (
        "Migrations 0544/0545 altered retained risk job or definition facts."
    )
    null_check = query(
        "SELECT (query_json IS NULL AND predicate_digest IS NULL AND resolved_set_sha256 IS NULL)::text "
        f"FROM risk.jobs WHERE id='{completed_job_id}';"
    )
    job_trades_count = query(
        f"SELECT count(*) FROM risk.job_trades WHERE job_id='{completed_job_id}';"
    )
    assert null_check == "true" and job_trades_count == "0", (
        null_check,
        job_trades_count,
    )

    backfilled_query = json.loads(
        query(
            f"SELECT query_json::text FROM risk.run_definition_versions WHERE definition_id='{definition_id}' AND version=1;"
        )
    )
    version_count = query(
        f"SELECT count(*) FROM risk.run_definition_versions WHERE definition_id='{definition_id}';"
    )
    assert (
        backfilled_query == whole_scope_query(book_ids=books) and version_count == "1"
    ), (backfilled_query, version_count)
    print(
        "PASS migrations 0544 and 0545 preserve pre-cutover risk.jobs unchanged (NULL query columns) and backfill run_definition_versions.query_json deterministically with zero added revision",
        flush=True,
    )

    # 4b. Verify H1 SQL guards on risk.submit_portfolio_query (2D array & digest mismatch refusal).
    _assert_submit_portfolio_query_guards(query, manifest, context_id, valuation_at)

    # 5. Pre-cutover completed job replays cleanly over HTTP with exact retained factors/inputs.
    replayed_completed = risk.call("portfolio/risk/jobs/" + completed_job_id)
    assert (
        replayed_completed["state"] == "completed"
        and replayed_completed["queryCoverage"] is None
        and replayed_completed["scope"] == {"bookIds": books, "portfolioIds": []}
        and replayed_completed["result"]["factors"] == expected["factors"]
        and replayed_completed["result"]["inputs"] == expected["inputs"]
    ), replayed_completed
    print(
        "PASS pre-cutover completed risk job replays read-only over HTTP with unchanged valuations and cash",
        flush=True,
    )

    # 6. Backfilled saved definition lists canonically and runs cleanly post-cutover via HTTP + RiskWorker.
    listed_defs = risk.call("risk/definitions")
    upgraded_def = next(d for d in listed_defs if d["definitionId"] == definition_id)
    assert upgraded_def["query"] == whole_scope_query(book_ids=books), upgraded_def
    def_run = risk.call(
        f"risk/definitions/{definition_id}/run",
        {"requestId": str(uuid4()), "version": 1, "context": retained_ctx},
    )
    for part in def_run["jobs"]:
        run_worker()
        done_part = risk.call("portfolio/risk/jobs/" + part["jobId"])
        assert done_part["state"] == "completed", done_part
        assert done_part["queryCoverage"] is not None, done_part
    print(
        "PASS backfilled pre-cutover saved risk definition lists canonical trade_query_v1 and executes via RiskWorker",
        flush=True,
    )

    # 7. Seed a pre-cutover queued risk.jobs row (query_json IS NULL, legacy bookIds/portfolioIds, authentic pinned frame)
    #    and verify RiskWorker executes it via D541 read-only legacy fallback reconciling exact positions and valuations.
    post_job = risk.call(
        "portfolio/risk/jobs",
        {"requestId": str(uuid4()), "request": sync_request},
    )
    post_job_id = _as_str(post_job["id"])
    authentic_frame = json.loads(
        query(f"SELECT frame::text FROM risk.jobs WHERE id='{post_job_id}';")
    )
    run_worker()
    post_done = risk.call("portfolio/risk/jobs/" + post_job_id)
    assert post_done["state"] == "completed", post_done

    pre_queued_frame = {
        **authentic_frame,
        "scope": {"bookIds": books, "portfolioIds": []},
    }
    queued_req_id = str(uuid4())
    queued_submission: dict[str, object] = {
        "requestId": queued_req_id,
        "request": {k: v for k, v in legacy_request.items() if k != "engineVersion"},
    }
    queued_job_id = _seed_pre_cutover_job(
        query,
        manifest,
        effective_on=effective_on,
        known_at=known_at,
        expected_context_id=context_id,
        valuation_at=valuation_at,
        request_payload=legacy_request,
        frame_payload=pre_queued_frame,
        submission_payload=queued_submission,
    )
    run_worker()
    queued_done = risk.call("portfolio/risk/jobs/" + queued_job_id)
    still_null = query(
        "SELECT (query_json IS NULL AND predicate_digest IS NULL AND resolved_set_sha256 IS NULL)::text "
        f"FROM risk.jobs WHERE id='{queued_job_id}';"
    )
    assert (
        queued_done["state"] == "completed"
        and queued_done["queryCoverage"] is None
        and queued_done["result"].get("queryCoverage") is None
        and still_null == "true"
        and queued_done["result"]["factors"] == expected["factors"]
        and queued_done["result"]["inputs"] == expected["inputs"]
    ), (queued_done.get("state"), queued_done.get("error"), still_null)
    print(
        "PASS RiskWorker executes pre-cutover queued risk job (NULL query columns and NULL result queryCoverage) reconciling exact positions, cash and valuations against independent sync calculation",
        flush=True,
    )
