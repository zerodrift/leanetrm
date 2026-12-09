#!/usr/bin/env python3
"""End-to-end PostgreSQL 19, HTTP API, and RiskWorker qualification for P48A/P48B.

Verifies:
1. Migration 0524_binary64_risk_receipts_and_policy.sql:
   - D541 predecessor upgrade guards (drift & missing-helper refusals on all 5 guarded helpers),
   - D541 populated-database upgrade (0523 -> 0524) preserving pre-existing exact-rational
     risk.jobs rows with numerical_policy='exact_rational_portfolio_repricing_v1' and NULL
     binary64_receipt,
   - Table CHECK constraints and risk.guard_inputs() immutability on numerical_policy and
     write-once binary64_receipt,
   - SQL-layer refusal of invalid/missing policies and malformed receipts on risk.submit
     and risk.finish.
2. Synchronous POST /api/portfolio/risk and queued POST /api/portfolio/risk/jobs + RiskWorker:
   - Explicit opt-in numericalPolicy='deterministic_binary64_v1' on supported swap holdings
     matches exact_rational_portfolio_repricing_v1 within tight binary64 tolerance and
     persists numerical_policy + binary64_receipt (all 6 required keys),
   - D238 exact retry returns the original job; reusing requestId with a different
     numericalPolicy refuses with HTTP 409 risk_job_conflict,
   - Missing/unknown numericalPolicy, holdings detail, and unsupported instruments
     (FuturesContract) refuse with HTTP 422 unsupported_numerical_policy (zero silent
     default or fallback).
3. CurveGridSlabRoutes HTTP API (/api/market-data/curve-grids* & /api/market-data/curve-grid-slabs*):
   - RBAC enforcement (viewer/editor refused 403 on PublishMarketData writes; viewer allowed
     ReadMarketData reads),
   - D238 idempotent grid definition and slab publication + conflict (409) + SHA-256 and
     transposed-dimension validation (422),
   - D375 commit-certified historical cutoff isolation on /headers and /{slabId},
   - Strictly bounded paged header listing and bounded node-slice reads (refusing partial or
     oversized slices; preserving explicit null for absent bitmask slots vs quoted '0'),
   - Historical-view write refusal (422 curve_grid_historical).
4. Live PreviewDatabase.Read + SealedCurveModelCache verification on PostgreSQL 19.
"""

from __future__ import annotations

import argparse
import base64
import hashlib
import json
import os
import secrets
import shlex
import shutil
import socket
import struct
import subprocess
import sys
import tempfile
import time
from fractions import Fraction
from pathlib import Path
from typing import Any
from urllib.parse import quote
from urllib.request import urlopen
from uuid import uuid4

ROOT = Path(__file__).resolve().parents[1]
sys.path.insert(0, str(ROOT / "tools"))

from assistant_context import migration_body
from check_fact_anchor_upgrade import run_checks as check_upgrade_guard
from check_risk_jobs_db import provision_worker
from lifecycle_swap_client import SYNTHETIC_SWAP_REVIEW, LifecycleSwapClient
from preview_client import PreviewClient, whole_scope_query
from preview_fixture import (
    catalogue_fixture,
    futures_brokers,
    trade_booking,
    trading_fixture,
)
from preview_fixture import (
    fixture as baseline_fixture,
)
from seed_fixture_market import load_market
from seed_session_closes import seed as seed_session_closes
from synthetic_side_calendars import all_dates_policy

MIGRATION = "0524_binary64_risk_receipts_and_policy.sql"
EXACT_POLICY = "exact_rational_portfolio_repricing_v1"
BINARY64_POLICY = "deterministic_binary64_v1"
REDUCTION_POLICY = "canonical_pairwise_tree_v1"
TRANSCENDENTAL_POLICY = "ieee754_pure_chebyshev_laplace_v1"
SWAP_CONVENTION = "independent_side_financial_swap_v2"


def sql_literal(value: object) -> str:
    """Encode a scalar value as a single-quoted PostgreSQL literal."""
    return "'" + str(value).replace("'", "''") + "'"


def json_literal(value: object) -> str:
    """Encode a Python value as a PostgreSQL jsonb literal."""
    return sql_literal(json.dumps(value)) + "::jsonb"


def reserve_port() -> int:
    """Reserve an unused ephemeral localhost TCP port."""
    with socket.socket(socket.AF_INET, socket.SOCK_STREAM) as sock:
        sock.bind(("127.0.0.1", 0))
        return int(sock.getsockname()[1])


def wait_ready(proc: subprocess.Popen[str], health_url: str, log_path: Path) -> None:
    """Wait until the preview API process answers /api/health."""
    deadline = time.monotonic() + 30.0
    while time.monotonic() < deadline:
        if proc.poll() is not None:
            log = log_path.read_text() if log_path.exists() else ""
            raise RuntimeError(f"Preview API exited early ({proc.returncode}):\n{log}")
        try:
            with urlopen(health_url, timeout=1.0) as resp:
                if resp.status == 200:
                    return
        except OSError:
            time.sleep(0.1)
    log = log_path.read_text() if log_path.exists() else ""
    raise RuntimeError(f"Preview API did not become ready in time:\n{log}")


def encode_slab_i64e6_v1(
    node_count: int,
    tenor_count: int,
    grid_hash: bytes,
    values: list[int | None],
) -> tuple[bytes, bytes]:
    """Encode a synthetic ftr_slab_i64e6_v1 binary slab and return (payload, sha256)."""
    point_count = node_count * tenor_count
    assert len(grid_hash) == 32
    assert len(values) == point_count
    mask = bytearray((point_count + 7) // 8)
    raw_values = bytearray(point_count * 8)
    for idx, val in enumerate(values):
        if val is None:
            continue
        mask[idx >> 3] |= 1 << (idx & 7)
        struct.pack_into("<q", raw_values, idx * 8, val)
    header = struct.pack(
        "<8sIIIi32s8s",
        b"OETRMG01",
        0,
        node_count,
        tenor_count,
        -6,
        grid_hash,
        b"\x00" * 8,
    )
    payload = header + bytes(mask) + bytes(raw_values)
    return payload, hashlib.sha256(payload).digest()


def resolve_dll(
    dotnet: Path,
    explicit: Path | None,
    project_rel: str,
    dll_name: str,
    no_build: bool,
    env: dict[str, str],
) -> Path:
    """Locate or build a managed .NET assembly."""
    if explicit is not None:
        resolved = explicit.resolve()
        assert resolved.is_file(), f"Missing assembly: {resolved}"
        return resolved
    if not no_build:
        subprocess.run(
            [str(dotnet), "build", project_rel, "--no-restore"],
            cwd=ROOT,
            env=env,
            check=True,
        )
    for config in ("Release", "Debug"):
        candidate = (
            ROOT / Path(project_rel).parent / "bin" / config / "net10.0" / dll_name
        )
        if candidate.is_file():
            return candidate
    raise FileNotFoundError(f"Could not find {dll_name} under bin/Release or bin/Debug")


def main() -> None:
    """Run all PostgreSQL 19, HTTP API, worker, and sealed-cache checks."""
    parser = argparse.ArgumentParser(description=__doc__)
    parser.add_argument(
        "--pg-bin", type=Path, required=True, help="PostgreSQL 19 bin directory"
    )
    parser.add_argument("--dotnet", type=Path, required=True, help="dotnet executable")
    parser.add_argument(
        "--api-dll", type=Path, default=None, help="Prebuilt OpenEtrm.Api.dll"
    )
    parser.add_argument(
        "--api-checks-dll",
        type=Path,
        default=None,
        help="Prebuilt OpenEtrm.Api.Checks.dll",
    )
    parser.add_argument("--no-build", action="store_true", help="Skip dotnet build")
    args = parser.parse_args()

    pg_bin = args.pg_bin.resolve()
    dotnet = args.dotnet.resolve()
    env = {k: v for k, v in os.environ.items() if not k.startswith("PG")}
    env["PGTZ"] = "UTC"

    api_dll = resolve_dll(
        dotnet,
        args.api_dll,
        "src/OpenEtrm.Api/OpenEtrm.Api.csproj",
        "OpenEtrm.Api.dll",
        args.no_build,
        env,
    )
    checks_dll = resolve_dll(
        dotnet,
        args.api_checks_dll,
        "tests/OpenEtrm.Api.Checks/OpenEtrm.Api.Checks.csproj",
        "OpenEtrm.Api.Checks.dll",
        args.no_build,
        env,
    )

    owned = Path(tempfile.mkdtemp(prefix="openetrm-p48ab-", dir="/tmp")).resolve()
    os.chmod(owned, 0o700)
    data_dir = owned / "data"
    pg_port = str(reserve_port())
    passed = 0

    def check(name: str, condition: bool = True, detail: object = None) -> None:
        nonlocal passed
        if not condition:
            raise AssertionError(f"{name}: {detail}")
        passed += 1
        print(f"PASS p48ab: {name}", flush=True)

    psql = [
        str(pg_bin / "psql"),
        "-X",
        "-h",
        str(owned),
        "-p",
        pg_port,
        "-U",
        "preview_owner",
        "-d",
        "postgres",
        "-qAt",
        "-v",
        "ON_ERROR_STOP=1",
    ]

    def run_sql(
        sql: str,
        *,
        checked: bool = True,
        timeout: int = 90,
        user: str | None = None,
    ) -> subprocess.CompletedProcess[str]:
        cmd = list(psql)
        if user is not None:
            cmd[cmd.index("-U") + 1] = user
        result = subprocess.run(
            cmd,
            input=sql,
            text=True,
            capture_output=True,
            env=env,
            timeout=timeout,
            cwd=ROOT,
            check=False,
        )
        if checked and result.returncode != 0:
            raise RuntimeError(result.stderr)
        return result

    def query(sql: str, *, user: str | None = None) -> str:
        return run_sql(sql, checked=True, user=user).stdout.strip()

    api_proc: subprocess.Popen[str] | None = None
    log_handle: Any = None
    started_pg = False
    try:
        subprocess.run(
            [
                str(pg_bin / "initdb"),
                "-D",
                str(data_dir),
                "--auth-local=trust",
                "--auth-host=reject",
                "--encoding=UTF8",
                # Linux en_US sorts underscores differently from C; upgrade
                # identity guards must not inherit the database collation.
                "--locale=en_US.UTF-8",
                "--no-instructions",
                "--username=preview_owner",
            ],
            check=True,
            capture_output=True,
            env=env,
            cwd=ROOT,
        )
        started_pg = True
        subprocess.run(
            [
                str(pg_bin / "pg_ctl"),
                "-D",
                str(data_dir),
                "-w",
                "-t",
                "15",
                "-l",
                str(owned / "postgres.log"),
                "-o",
                shlex.join(
                    [
                        "-k",
                        str(owned),
                        "-h",
                        "",
                        "-p",
                        pg_port,
                        "-c",
                        "track_commit_timestamp=on",
                    ]
                ),
                "start",
            ],
            check=True,
            capture_output=True,
            env=env,
            cwd=ROOT,
        )
        assert Path(query("SHOW data_directory;")).resolve() == data_dir

        # =====================================================================
        # 1. Apply 0001..0523 and verify D541 upgrade guards for 0524
        # =====================================================================
        all_migrations = sorted(
            (ROOT / "db/migrations").glob("[0-9][0-9][0-9][0-9]_*.sql")
        )
        mig_0524 = next((p for p in all_migrations if p.name == MIGRATION), None)
        assert mig_0524 is not None, f"Missing {MIGRATION}"
        pre_migs = [p for p in all_migrations if p.name < MIGRATION]
        post_migs = [p for p in all_migrations if p.name > MIGRATION]

        query(
            (ROOT / "db/bootstrap.sql").read_text()
            + "\n"
            + "\n".join(p.read_text() for p in pre_migs)
        )

        guarded_signatures = (
            "risk.guard_inputs()",
            "risk.submit(uuid,uuid,uuid,uuid,timestamptz,jsonb,jsonb)",
            "risk.finish_inline_report(uuid,uuid,jsonb,text)",
            "risk.summary_inline_report(risk.jobs)",
            "risk.read(uuid)",
        )
        check_upgrade_guard(
            query,
            mig_0524,
            number="0524",
            guard="p48a_receipt_upgrade",
            signatures=guarded_signatures,
        )
        for sig in guarded_signatures:
            res = run_sql(
                f"BEGIN; ALTER FUNCTION {sig} RENAME TO synthetic_missing_0524_helper;"
                + migration_body(mig_0524.read_text())
                + "ROLLBACK;",
                checked=False,
            )
            assert res.returncode != 0 and "p48a_receipt_upgrade" in res.stderr, (
                sig,
                res.stderr,
            )
        check(
            "migration 0524 D541 upgrade guards refuse drifted or missing predecessor helpers (all 5 helpers)"
        )

        # =====================================================================
        # 2. Seed pre-0524 populated database including existing risk.jobs rows
        # =====================================================================
        reference_sql, market_sql, security_sql, manifest = baseline_fixture(ROOT)
        query(reference_sql)
        security_sql = load_market(query, market_sql, security_sql, manifest)
        if security_sql:
            query(security_sql)
        query(
            f"SELECT security.initialize_operating_policies('{manifest['tenantId']}','{manifest['workspaceId']}');"
        )
        query(trading_fixture(manifest["catalogId"]))
        query(catalogue_fixture(manifest, "https://preview.invalid"))
        seed_session_closes(query, manifest)
        provision_worker(query, manifest, "preview_risk_worker")

        catalog = manifest["catalogId"]
        revision = manifest["revisionId"]
        tenant = manifest["tenantId"]
        workspace = manifest["workspaceId"]
        frame_seed = manifest["frames"][0]
        at = frame_seed["at"]

        def issue_token(profile: str = "risk") -> str:
            return query(
                f"SET SESSION AUTHORIZATION preview_authenticator;"
                f"SELECT security.issue_context('https://preview.invalid','{profile}','human_interactive',"
                f"'{tenant}','{workspace}',NULL,'preview_runtime',60);"
            )

        def as_user(sql: str, profile: str = "risk") -> str:
            tok = issue_token(profile)
            out = query(
                f"SET SESSION AUTHORIZATION preview_runtime;BEGIN;"
                f"SELECT security.use_context('{tok}');{sql};"
                f"SELECT security.finish_operation_read();COMMIT;"
            )
            lines = [line for line in out.splitlines() if line.strip()]
            return lines[-1] if lines else ""

        def submit_sql_raw(
            req_obj: dict[str, Any],
            frame_obj: dict[str, Any],
            *,
            checked: bool = True,
        ) -> subprocess.CompletedProcess[str]:
            tok = issue_token("risk")
            sql = (
                f"SET SESSION AUTHORIZATION preview_runtime;BEGIN;\n"
                f"SELECT security.use_context('{tok}');\n"
                f"SELECT security.resolve_operation_context('{catalog}','{at[:10]}',NULL) AS ctx \\gset\n"
                f"SELECT security.use_market_context('{catalog}',:'ctx');\n"
                f"SELECT security.use_trading_context('{catalog}','{at}');\n"
                f"SELECT risk.submit('{catalog}','{uuid4()}',:'ctx','{revision}','{at}',"
                f"jsonb_set({json_literal(req_obj)},'{{context,contextId}}',to_jsonb(:'ctx'::uuid)),"
                f"jsonb_set({json_literal(frame_obj)},'{{contextId}}',to_jsonb(:'ctx'::uuid)));\n"
                f"SELECT security.finish_operation_read();\n"
                f"COMMIT;\n"
            )
            return run_sql(sql, checked=checked)

        def submit_sql(
            req_obj: dict[str, Any], frame_obj: dict[str, Any]
        ) -> dict[str, Any]:
            res = submit_sql_raw(req_obj, frame_obj, checked=True)
            lines = [line for line in res.stdout.splitlines() if line.strip()]
            return json.loads(lines[-1])

        books = json.loads(
            as_user(
                f"SELECT security.use_market_context('{catalog}',"
                f"security.resolve_operation_context('{catalog}','{at[:10]}',NULL));"
                f"SELECT security.use_trading_context('{catalog}','{at}');"
                f"SELECT coalesce(jsonb_agg(id ORDER BY id),'[]'::jsonb) FROM trading.books WHERE catalog_id='{catalog}'"
            )
        )
        curve = {
            "revision": {"catalogId": catalog, "revisionId": revision},
            "code": next(iter(frame_seed["curveContracts"])),
        }
        factor = {
            "coordinate": "market_quote",
            "target": {"kind": "parallel", "curve": curve},
        }
        axis = {
            "id": "a" * 64,
            "marketRevisionId": revision,
            "factor": factor,
            "points": [{"curve": curve, "pointId": str(uuid4())}],
        }
        pre_frame = {
            "id": str(uuid4()),
            "name": "Synthetic pre-0524 retained inputs",
            "at": at,
            "contextId": None,
            "observationIds": frame_seed["observationIds"],
            "curveContracts": frame_seed["curveContracts"],
            "frozenObservationIds": [],
            "businessDate": at[:10],
            "sourceInputs": None,
            "resolvesLatestCorrection": False,
            "source": {
                "definitionRevisionId": revision,
                "referenceCatalogId": manifest["referenceCatalogId"],
                "referenceRevisionId": manifest["referenceRevisionId"],
            },
            "supplementalMarkets": {},
            "swapMarketSelections": {},
            "scenarioAxes": [axis],
            "connectedMarkets": [
                {
                    "revisionId": revision,
                    "manifestId": "b" * 64,
                    "sourceExecutionConvention": "contract_lot_execution_pnl_v2",
                    "recipes": [],
                    "samples": [],
                }
            ],
        }
        pre_request = {"context": {
                "snapshotId": pre_frame["id"],
                "contextId": None,
                "knowledgeMode": "retained",
                "convention": "trading_workspace_v1",
            }, "query": whole_scope_query(book_ids=books), "bumps": [
                {
                    "factor": factor,
                    "size": "0.01",
                    "convention": "absolute_curve_coordinate_symmetric_v1",
                }
            ], "convention": "portfolio_instrument_repricing_v1", "numericalPolicy": EXACT_POLICY, "detail": "books", "stress": [], "engineVersion": "synthetic_pre0524_engine_v1", "pricingPolicy": {
                "curveNumericalPolicy": "exact_18_fractional_abs_lt_1e24_v1",
                "riskNumericalPolicy": EXACT_POLICY,
                "futuresConvention": "contract_lot_execution_pnl_v2",
                "swapConvention": SWAP_CONVENTION,
                "rateNumericalPolicy": "rate_curve_lattice30_to_even_18_v1",
                "discountInterpolationPolicy": "log_discount_geometric_root_to_even_18_v1",
                "bumpConvention": "absolute_quote_v1",
                "bumpBasis": "trading_tick",
                "bumpTicks": 1,
            }}
        pre_completed = submit_sql(pre_request, pre_frame)
        pre_queued = submit_sql(pre_request, pre_frame)
        claimed_pre = json.loads(
            query(
                "SET SESSION AUTHORIZATION preview_risk_worker;"
                "SELECT risk.claim(30,'synthetic_pre0524_engine_v1');"
            )
        )
        assert claimed_pre["jobId"] == pre_completed["jobId"]
        pre_result_payload = {
            "numericalPolicy": EXACT_POLICY,
            "syntheticPreUpgrade": True,
            "retainedMarker": "unchanged_exact_v1",
        }
        finish_state = query(
            f"SET SESSION AUTHORIZATION preview_risk_worker;"
            f"SELECT risk.finish('{pre_completed['jobId']}','{claimed_pre['leaseToken']}',"
            f"{json_literal(pre_result_payload)},NULL);"
        )
        assert finish_state == "completed"

        # Apply 0524 (+ any later migrations) onto populated DB.
        query(mig_0524.read_text() + "\n" + "\n".join(p.read_text() for p in post_migs))

        upgraded_completed = json.loads(
            as_user(f"SELECT risk.read('{pre_completed['jobId']}')")
        )
        upgraded_queued = json.loads(
            as_user(f"SELECT risk.read('{pre_queued['jobId']}')")
        )
        check(
            "populated 0523 -> 0524 upgrade preserves pre-existing completed & queued exact-rational risk.jobs rows",
            upgraded_completed["state"] == "completed"
            and upgraded_completed["numericalPolicy"] == EXACT_POLICY
            and upgraded_completed["binary64Receipt"] is None
            and upgraded_completed["result"] == pre_result_payload
            and upgraded_queued["state"] == "queued"
            and upgraded_queued["numericalPolicy"] == EXACT_POLICY
            and upgraded_queued["binary64Receipt"] is None,
            (upgraded_completed, upgraded_queued),
        )

        # =====================================================================
        # 3. Direct SQL CHECK constraints, immutability, and risk.submit/finish guards
        # =====================================================================
        # numerical_policy is immutable after INSERT.
        immut_policy = run_sql(
            f"BEGIN; UPDATE risk.jobs SET numerical_policy='{BINARY64_POLICY}' "
            f"WHERE id='{pre_queued['jobId']}'; ROLLBACK;",
            checked=False,
        )
        assert (
            immut_policy.returncode != 0 and "risk_job_immutable" in immut_policy.stderr
        ), immut_policy.stderr

        # Invalid numerical_policy refused by CHECK constraint.
        bad_policy_chk = run_sql(
            f"BEGIN; ALTER TABLE risk.jobs DISABLE TRIGGER immutable_job_inputs; "
            f"UPDATE risk.jobs SET numerical_policy='invalid_policy' WHERE id='{pre_queued['jobId']}'; ROLLBACK;",
            checked=False,
        )
        assert (
            bad_policy_chk.returncode != 0
            and "violates check constraint" in bad_policy_chk.stderr
            and (
                "risk_jobs_numerical_policy_check" in bad_policy_chk.stderr
                or "risk_jobs_binary64_receipt_policy_check" in bad_policy_chk.stderr
            )
        ), bad_policy_chk.stderr

        # Exact-rational row cannot receive a non-null binary64_receipt.
        valid_receipt = {
            "policyId": BINARY64_POLICY,
            "reductionPolicy": REDUCTION_POLICY,
            "transcendentalPolicy": TRANSCENDENTAL_POLICY,
            "cancellationWarningDigitsThreshold": 8.0,
            "maxDegreeOfParallelism": 2,
            "cancellationWarningCount": 0,
        }
        exact_with_receipt = run_sql(
            f"BEGIN; UPDATE risk.jobs SET binary64_receipt={json_literal(valid_receipt)} "
            f"WHERE id='{pre_completed['jobId']}'; ROLLBACK;",
            checked=False,
        )
        assert exact_with_receipt.returncode != 0 and (
            "risk_jobs_binary64_receipt" in exact_with_receipt.stderr
        ), exact_with_receipt.stderr

        # Submit a binary64 job via SQL and test malformed finish receipts + write-once immutability.
        b64_sql_req = {
            **pre_request,
            "numericalPolicy": BINARY64_POLICY,
            "engineVersion": "synthetic_b64_sql_engine_v1",
        }
        # Refuse holdings detail and volatilityDynamics at SQL layer too.
        for bad_sql_req in (
            {**b64_sql_req, "detail": "holdings"},
            {**b64_sql_req, "volatilityDynamics": "sticky_strike_v1"},
        ):
            bad_res = submit_sql_raw(bad_sql_req, pre_frame, checked=False)
            assert bad_res.returncode != 0 and "risk_job_input" in bad_res.stderr, (
                bad_res.stderr
            )

        b64_sql_job = submit_sql(b64_sql_req, pre_frame)
        assert b64_sql_job["numericalPolicy"] == BINARY64_POLICY
        assert b64_sql_job["binary64Receipt"] is None

        b64_claim = json.loads(
            query(
                "SET SESSION AUTHORIZATION preview_risk_worker;"
                "SELECT risk.claim(30,'synthetic_b64_sql_engine_v1');"
            )
        )
        assert b64_claim["jobId"] == b64_sql_job["jobId"]

        # Malformed binary64 finish payloads must be refused with risk_job_input.
        bad_payloads = [
            {"numericalPolicy": BINARY64_POLICY},  # missing binary64Receipt
            {
                "numericalPolicy": EXACT_POLICY,
                "binary64Receipt": valid_receipt,
            },  # mismatched policy
            {
                "numericalPolicy": BINARY64_POLICY,
                "binary64Receipt": {**valid_receipt, "extraKey": 1},
            },
            {
                "numericalPolicy": BINARY64_POLICY,
                "binary64Receipt": {**valid_receipt, "maxDegreeOfParallelism": 0},
            },
            {
                "numericalPolicy": BINARY64_POLICY,
                "binary64Receipt": {**valid_receipt, "maxDegreeOfParallelism": "two"},
            },
            {
                "numericalPolicy": BINARY64_POLICY,
                "binary64Receipt": {**valid_receipt, "cancellationWarningCount": -1},
            },
            {
                "numericalPolicy": BINARY64_POLICY,
                "binary64Receipt": {**valid_receipt, "policyId": EXACT_POLICY},
            },
            {
                "numericalPolicy": BINARY64_POLICY,
                "binary64Receipt": {
                    **valid_receipt,
                    "cancellationWarningDigitsThreshold": 16.5,
                },
            },
        ]
        for bad_payload in bad_payloads:
            res = run_sql(
                f"SET SESSION AUTHORIZATION preview_risk_worker;"
                f"SELECT risk.finish('{b64_sql_job['jobId']}','{b64_claim['leaseToken']}',"
                f"{json_literal(bad_payload)},NULL);",
                checked=False,
            )
            assert res.returncode != 0 and "risk_job_input" in res.stderr, (
                bad_payload,
                res.stderr,
            )

        # Valid finish persists binary64_receipt and enforces write-once immutability.
        ok_finish = query(
            f"SET SESSION AUTHORIZATION preview_risk_worker;"
            f"SELECT risk.finish('{b64_sql_job['jobId']}','{b64_claim['leaseToken']}',"
            f"{json_literal({'numericalPolicy': BINARY64_POLICY, 'binary64Receipt': valid_receipt})},NULL);"
        )
        assert ok_finish == "completed"
        mut_receipt = run_sql(
            f"BEGIN; UPDATE risk.jobs SET binary64_receipt={json_literal({**valid_receipt, 'cancellationWarningCount': 9})} "
            f"WHERE id='{b64_sql_job['jobId']}'; ROLLBACK;",
            checked=False,
        )
        assert (
            mut_receipt.returncode != 0 and "risk_job_immutable" in mut_receipt.stderr
        ), mut_receipt.stderr
        # Non-portfolio convention summaries must omit portfolio numericalPolicy.
        fit_summary_has_policy = query(
            "SELECT (risk.summary_inline_report(jsonb_populate_record(NULL::risk.jobs, "
            "jsonb_build_object('request', jsonb_build_object('convention','vol_surface_fit_v1','engineVersion','v1'), "
            "'numerical_policy','exact_rational_portfolio_repricing_v1'))) ? 'numericalPolicy')::text;"
        )
        assert fit_summary_has_policy == "false", fit_summary_has_policy
        check(
            "risk.jobs CHECK constraints, risk.guard_inputs immutability, and risk.submit/finish guards enforce binary64 receipt invariants"
        )

        # Cancel the leftover pre-0524 queued job so RiskWorker later claims only new jobs.
        as_user(f"SELECT risk.cancel('{pre_queued['jobId']}')")

        # =====================================================================
        # 4. Launch Preview API + RiskWorker for live HTTP & Worker qualification
        # =====================================================================
        (owned / ".openetrm-preview").write_text(str(uuid4()))
        (owned / "manifest.json").write_text(json.dumps(manifest))
        (owned / "manifest.json").chmod(0o600)
        shutil.copyfile(
            ROOT / "deploy/process-limits.example.json", owned / "process-limits.json"
        )
        web_dir = owned / "web"
        web_dir.mkdir()
        (web_dir / "index.html").write_text("<!doctype html><title>OpenETRM</title>")
        cred_env: dict[str, str] = {}
        for var, filename in (
            ("OPENETRM_PREVIEW_CREDENTIAL_KEY", "credential.key"),
            ("OPENETRM_PREVIEW_CREDENTIAL_RETRY_KEY", "credential-retry.key"),
        ):
            key_path = owned / filename
            with os.fdopen(
                os.open(key_path, os.O_WRONLY | os.O_CREAT | os.O_EXCL, 0o600), "wb"
            ) as fh:
                fh.write(secrets.token_bytes(32))
            cred_env[var] = str(key_path)

        api_port = reserve_port()
        url = f"http://127.0.0.1:{api_port}"
        conn_template = (
            f"Host={owned};Port={pg_port};Database=postgres;Username={{user}};"
            "SSL Mode=Disable;Timeout=5;Command Timeout=30;Maximum Pool Size=4"
        )
        api_env = {
            **env,
            "OPENETRM_PREVIEW_ROOT": str(owned),
            "OPENETRM_PREVIEW_WEB": str(web_dir),
            "OPENETRM_PREVIEW_PORT": str(api_port),
            "OPENETRM_PREVIEW_AUTHENTICATOR": conn_template.format(
                user="preview_authenticator"
            ),
            "OPENETRM_PREVIEW_RUNTIME": conn_template.format(user="preview_runtime"),
            **cred_env,
        }
        worker_conn_file = owned / "preview_risk_worker.connection"
        worker_conn_file.write_text(conn_template.format(user="preview_risk_worker"))
        os.chmod(worker_conn_file, 0o600)
        worker_cfg_file = owned / "preview_risk_worker.json"
        worker_cfg_file.write_text(
            json.dumps(
                {
                    "connectionFile": str(worker_conn_file),
                    "leaseSeconds": 60,
                    "pollSeconds": 1,
                    "timeoutSeconds": 60,
                }
            )
        )
        os.chmod(worker_cfg_file, 0o600)
        worker_env = {**api_env, "OPENETRM_RISK_WORKER_CONFIG": str(worker_cfg_file)}

        def run_worker_once() -> None:
            subprocess.run(
                [str(dotnet), str(api_dll), "--risk-worker", "once"],
                cwd=ROOT,
                env=worker_env,
                check=True,
                timeout=90,
            )

        log_path = owned / "preview-api.log"
        log_handle = log_path.open("w")
        api_proc = subprocess.Popen(
            [str(dotnet), str(api_dll), "--local-preview"],
            cwd=ROOT,
            env=api_env,
            stdout=log_handle,
            stderr=subprocess.STDOUT,
            text=True,
        )
        wait_ready(api_proc, f"{url}/api/health", log_path)

        # Book Book A = Futures (unsupported in binary64), Book B = 2 clean FinancialSwaps (supported!).
        trader = PreviewClient(url)
        trader.bootstrap()
        trader.call("profile", {"profile": "trader"})
        swap_client = LifecycleSwapClient(trader, **SYNTHETIC_SWAP_REVIEW)
        frames = trader.call("workspace")["frames"]
        booking_frame = next(f for f in frames if f["at"].startswith("2020-12-18"))
        futures_ctx = {
            "snapshotId": booking_frame["id"],
            "convention": "contract_lot_execution_pnl_v2",
            "knowledgeMode": "current",
        }
        swap_ctx = {**futures_ctx, "convention": SWAP_CONVENTION}
        f_catalog = trader.call("futures/catalog", futures_ctx)
        book_a = f_catalog["books"][0]["id"]
        book_b = f_catalog["books"][1]["id"]
        f_contract = next(
            k for k in f_catalog["contracts"] if k["deliveryFrom"] == "2021-01-01"
        )
        tb = trade_booking()
        brokers = futures_brokers(tb)
        trader.call(
            "futures/book",
            {
                **futures_ctx,
                **tb,
                **brokers,
                "operationId": str(uuid4()),
                "bookId": book_a,
                "curve": f_contract["curve"],
                "contractId": f_contract["id"],
                "definitionRevisionId": f_contract["definitionRevisionId"],
                "lots": "10",
                "executionPrice": "2.9",
            },
        )

        s_catalog = trader.call("swaps/catalog", swap_ctx)
        idx = next(i for i in s_catalog["indices"] if i["curve"] == "base_forward")
        payment = {
            "frequency": "monthly",
            "rule": "days_after_period_end",
            "days": 18,
            "dayOfMonth": None,
            "dayBasis": "calendar_days",
            "shortMonth": None,
            "adjustment": "unadjusted",
            "calendar": None,
            "implementation": "monthly_payment_date_rules_v1",
        }
        for qty, strike in (("100", "3.0"), ("250", "2.85")):
            swap_client.call(
                "swaps/book",
                {
                    **swap_ctx,
                    **tb,
                    "bookId": book_b,
                    "executedAt": None,
                    "discounting": False,
                    "definitionRevisionId": idx["definitionRevisionId"],
                    "commodity": idx["commodity"],
                    "operationId": str(uuid4()),
                    "quantity": qty,
                    "fixedCoefficient": "-1",
                    "fixed": {
                        "calendarPolicy": all_dates_policy(observation=False),
                        "price": strike,
                        "currency": idx["currencyCode"],
                        "deliveryFrom": "2021-03-01",
                        "deliveryTo": "2021-04-01",
                        "paymentSchedule": payment,
                    },
                    "floating": {
                        "calendarPolicy": all_dates_policy(observation=True),
                        "settlement": {
                            "mode": "curve_target",
                            "index": None,
                            "projectionPolicy": None,
                        },
                        "curve": idx["curve"],
                        "index": idx["index"],
                        "currency": idx["currencyCode"],
                        "deliveryFrom": "2021-03-01",
                        "deliveryTo": "2021-04-01",
                        "paymentSchedule": payment,
                        "resetFrequency": "monthly",
                        "averagingMethod": "none",
                        "spread": "0",
                    },
                },
            )

        # Risk analyst runs synchronous & queued binary64 risk checks.
        risk = PreviewClient(url)
        risk.bootstrap()
        risk.call("profile", {"profile": "risk"})
        risk_frame = next(
            f
            for f in risk.call("workspace")["frames"]
            if f["at"].startswith("2020-12-18")
        )
        risk_ctx_current = {
            "snapshotId": risk_frame["id"],
            "convention": "trading_workspace_v1",
            "knowledgeMode": "current",
        }
        catalog_b = risk.call(
            "portfolio/risk/catalog",
            {"context": risk_ctx_current, "query": whole_scope_query(book_ids=[book_b])},
        )
        check(
            "portfolio risk catalog preserves exact default policy and exposes deterministic_binary64_v1 opt-in choice",
            catalog_b["numericalPolicy"] == EXACT_POLICY
            and any(
                p["id"] == BINARY64_POLICY and p["optIn"] is True
                for p in catalog_b["numericalPolicies"]
            ),
            catalog_b.get("numericalPolicies"),
        )
        retained_ctx = {
            **risk_ctx_current,
            "knowledgeMode": "retained",
            "contextId": catalog_b["context"]["contextId"],
        }
        swap_factor = catalog_b["factors"][0]
        exact_req = {"context": retained_ctx, "query": whole_scope_query(book_ids=[book_b]), "detail": "books", "convention": catalog_b["convention"], "numericalPolicy": EXACT_POLICY, "pricingPolicy": catalog_b["pricingPolicy"], "bumps": [
                {
                    "factor": swap_factor["factor"],
                    "size": "0.05",
                    "convention": catalog_b["bumpConvention"],
                }
            ], "stress": [
                {
                    "factor": swap_factor["factor"],
                    "size": "0.10",
                    "convention": catalog_b["stressConvention"],
                }
            ]}
        b64_req = {**exact_req, "numericalPolicy": BINARY64_POLICY}

        exact_sync = risk.call("portfolio/risk", exact_req)
        b64_sync = risk.call("portfolio/risk", b64_req)

        # Verify receipt fields and numerical agreement against exact rational oracle.
        receipt_sync = b64_sync["binary64Receipt"]
        exact_total = exact_sync["factors"][0]["totals"][0]["values"]
        b64_total = b64_sync["factors"][0]["totals"][0]["values"]

        def close_to_exact(observed: float, exact_str: str) -> bool:
            oracle = float(Fraction(exact_str))
            return abs(observed - oracle) <= 1e-10 * max(1.0, abs(oracle))

        check(
            "synchronous POST /api/portfolio/risk with deterministic_binary64_v1 returns valid receipt, diagnostics, and exact-oracle parity",
            b64_sync["numericalPolicy"] == BINARY64_POLICY
            and receipt_sync["policyId"] == BINARY64_POLICY
            and receipt_sync["reductionPolicy"] == REDUCTION_POLICY
            and receipt_sync["transcendentalPolicy"] == TRANSCENDENTAL_POLICY
            and receipt_sync["cancellationWarningDigitsThreshold"] == 8.0
            and receipt_sync["maxDegreeOfParallelism"] >= 1
            and receipt_sync["cancellationWarningCount"] == 0
            and len(b64_sync["books"]) == 1
            and close_to_exact(b64_sync["books"][0]["base"], exact_total["base"])
            and close_to_exact(b64_total["base"], exact_total["base"])
            and close_to_exact(b64_total["up"], exact_total["up"])
            and close_to_exact(b64_total["down"], exact_total["down"])
            and close_to_exact(b64_total["delta"], exact_total["delta"])
            and close_to_exact(b64_total["gamma"], exact_total["gamma"])
            and b64_total["diagnostics"]["cancellationWarning"] is False
            and b64_sync["work"]["positionCount"]
            == exact_sync["work"]["positionCount"],
            (receipt_sync, exact_total, b64_total),
        )

        # Explicit refusals: missing/unknown numericalPolicy, holdings detail, unsupported instrument (FuturesContract in Book A).
        for label, bad_body in (
            ("null numericalPolicy", {**b64_req, "numericalPolicy": None}),
            (
                "unknown numericalPolicy",
                {**b64_req, "numericalPolicy": "fast_approx_v1"},
            ),
            ("holdings detail", {**b64_req, "detail": "holdings"}),
            ("omitted detail", {k: v for k, v in b64_req.items() if k != "detail"}),
        ):
            err = risk.call("portfolio/risk", bad_body, expected=422)
            assert err["code"] == "unsupported_numerical_policy", (label, err)

        catalog_a = risk.call(
            "portfolio/risk/catalog",
            {"context": risk_ctx_current, "query": whole_scope_query(book_ids=[book_a])},
        )
        retained_a = {
            **risk_ctx_current,
            "knowledgeMode": "retained",
            "contextId": catalog_a["context"]["contextId"],
        }
        unsupported_book_a_req = {
            **b64_req,
            "context": retained_a,
            "query": whole_scope_query(book_ids=[book_a]),
            "bumps": [
                {
                    "factor": catalog_a["factors"][0]["factor"],
                    "size": "0.05",
                    "convention": catalog_a["bumpConvention"],
                }
            ],
            "stress": [],
        }
        err_sync_a = risk.call("portfolio/risk", unsupported_book_a_req, expected=422)
        err_job_a = risk.call(
            "portfolio/risk/jobs",
            {"requestId": str(uuid4()), "request": unsupported_book_a_req},
            expected=422,
        )
        err_job_fx_b64 = risk.call(
            "portfolio/risk/jobs",
            {
                "requestId": str(uuid4()),
                "request": {
                    **b64_req,
                    "reportingFx": {
                        "currency": {
                            "revision": {
                                "catalogId": manifest["referenceCatalogId"],
                                "revisionId": manifest["referenceRevisionId"],
                            },
                            "code": "usd",
                        },
                        "numericalPolicy": "fx_exact_v1",
                        "valuePolicy": "fx_declared_current_pv_v1",
                        "paths": [],
                    },
                },
            },
            expected=422,
        )
        check(
            "unsupported policies, detail modes, binary64+FX jobs, and instruments (FuturesContract) refuse with HTTP 422 unsupported_numerical_policy without fallback",
            err_sync_a["code"] == "unsupported_numerical_policy"
            and err_job_a["code"] == "unsupported_numerical_policy"
            and err_job_fx_b64["code"] == "unsupported_numerical_policy",
            (err_sync_a, err_job_a, err_job_fx_b64),
        )

        # Queued POST /api/portfolio/risk/jobs + D238 replay + conflict + RiskWorker execution!
        b64_op_id = str(uuid4())
        b64_submission = {"requestId": b64_op_id, "request": b64_req}
        queued_b64 = risk.call("portfolio/risk/jobs", b64_submission)
        replayed_b64 = risk.call("portfolio/risk/jobs", b64_submission)
        conflict_b64 = risk.call(
            "portfolio/risk/jobs",
            {"requestId": b64_op_id, "request": exact_req},
            expected=409,
        )
        check(
            "queued binary64 job admits numericalPolicy, replays idempotently on D238 retry, and refuses conflicting numericalPolicy (409)",
            queued_b64["state"] == "queued"
            and queued_b64["numericalPolicy"] == BINARY64_POLICY
            and queued_b64["binary64Receipt"] is None
            and replayed_b64["id"] == queued_b64["id"]
            and conflict_b64["code"] == "risk_job_conflict",
            (queued_b64, replayed_b64, conflict_b64),
        )

        # Also queue an exact-rational job to confirm both coexist cleanly in RiskWorker.
        exact_job = risk.call(
            "portfolio/risk/jobs", {"requestId": str(uuid4()), "request": exact_req}
        )
        run_worker_once()
        run_worker_once()

        done_b64 = risk.call("portfolio/risk/jobs/" + queued_b64["id"])
        done_exact = risk.call("portfolio/risk/jobs/" + exact_job["id"])
        listed = risk.call("portfolio/risk/jobs")
        listed_b64 = next(item for item in listed if item["id"] == queued_b64["id"])
        db_row = json.loads(
            query(
                f"SELECT jsonb_build_object('policy',numerical_policy,'receipt',binary64_receipt)::text "
                f"FROM risk.jobs WHERE id='{queued_b64['id']}';"
            )
        )
        # Also verify a real chunked-report binary64 job via risk.stage_report_chunk + risk.finish
        # persists binary64_receipt and returns underStatedPricingPolicy=False, statedPricingPolicyId=None.
        chunked_b64_job = submit_sql(
            {
                **b64_sql_req,
                "pricingPolicy": exact_req["pricingPolicy"],
                "engineVersion": "synthetic_chunked_b64_v1",
            },
            pre_frame,
        )
        chunked_claim = json.loads(
            query(
                "SET SESSION AUTHORIZATION preview_risk_worker;"
                "SELECT risk.claim(30,'synthetic_chunked_b64_v1');"
            )
        )
        assert chunked_claim["jobId"] == chunked_b64_job["jobId"]
        chunk_0_sha = hashlib.sha256(b"{" + b" " * 1048575).hexdigest()
        chunk_1m_sha = hashlib.sha256(b" " * 1048576).hexdigest()
        tail_sha = hashlib.sha256(b"}").hexdigest()
        manifest_parts = (
            [{"index": 0, "bytes": 1048576, "sha256": chunk_0_sha}]
            + [
                {"index": i, "bytes": 1048576, "sha256": chunk_1m_sha}
                for i in range(1, 8)
            ]
            + [{"index": 8, "bytes": 1, "sha256": tail_sha}]
        )
        manifest_digest = hashlib.sha256(
            (
                "risk_report_utf8_chunks_v1\n"
                + "".join(
                    f"{p['index']}:{p['bytes']}:{p['sha256']}\n" for p in manifest_parts
                )
            ).encode("utf-8")
        ).hexdigest()
        stage_sql = (
            "SET SESSION AUTHORIZATION preview_risk_worker; BEGIN;\n"
            + f"SELECT risk.stage_report_chunk('{chunked_b64_job['jobId']}','{chunked_claim['leaseToken']}',0,"
            f"convert_to('{{' || repeat(' ', 1048575), 'UTF8'),'{chunk_0_sha}');\n"
            + "\n".join(
                f"SELECT risk.stage_report_chunk('{chunked_b64_job['jobId']}','{chunked_claim['leaseToken']}',{i},"
                f"convert_to(repeat(' ', 1048576), 'UTF8'),'{chunk_1m_sha}');"
                for i in range(1, 8)
            )
            + f"\nSELECT risk.stage_report_chunk('{chunked_b64_job['jobId']}','{chunked_claim['leaseToken']}',8,"
            f"convert_to('}}', 'UTF8'),'{tail_sha}');\nCOMMIT;"
        )
        query(stage_sql)
        chunked_payload = {
            "reportStorage": {
                "protocol": "risk_report_utf8_chunks_v1",
                "digest": manifest_digest,
                "bytes": 8 * 1048576 + 1,
                "chunks": manifest_parts,
            },
            "summary": {
                "numericalPolicy": BINARY64_POLICY,
                "binary64Receipt": valid_receipt,
                "inputs": {"pricingPolicy": exact_req["pricingPolicy"]},
            },
        }
        assert (
            query(
                f"SET SESSION AUTHORIZATION preview_risk_worker;"
                f"SELECT risk.finish('{chunked_b64_job['jobId']}','{chunked_claim['leaseToken']}',"
                f"{json_literal(chunked_payload)},NULL);"
            )
            == "completed"
        )
        done_chunked_b64 = risk.call("portfolio/risk/jobs/" + chunked_b64_job["jobId"])

        check(
            "RiskWorker executes binary64 job, persists numerical_policy & binary64_receipt, matches synchronous result, and excludes binary64 from stated exact-policy flags",
            done_b64["state"] == "completed"
            and done_b64["numericalPolicy"] == BINARY64_POLICY
            and done_b64["binary64Receipt"] == receipt_sync
            and done_b64["underStatedPricingPolicy"] is False
            and done_b64["statedPricingPolicyId"] is None
            and done_chunked_b64["numericalPolicy"] == BINARY64_POLICY
            and done_chunked_b64["underStatedPricingPolicy"] is False
            and done_chunked_b64["statedPricingPolicyId"] is None
            and done_b64["result"]["books"] == b64_sync["books"]
            and done_b64["result"]["factors"] == b64_sync["factors"]
            and done_b64["result"]["binary64Receipt"] == receipt_sync
            and listed_b64["numericalPolicy"] == BINARY64_POLICY
            and listed_b64["binary64Receipt"] == receipt_sync
            and db_row["policy"] == BINARY64_POLICY
            and db_row["receipt"] == receipt_sync
            and done_exact["state"] == "completed"
            and done_exact["numericalPolicy"] == EXACT_POLICY
            and done_exact["binary64Receipt"] is None
            and done_exact["underStatedPricingPolicy"] is True
            and done_exact["statedPricingPolicyId"] == "base",
            (
                done_b64.get("underStatedPricingPolicy"),
                done_b64.get("statedPricingPolicyId"),
                done_chunked_b64.get("underStatedPricingPolicy"),
                done_exact.get("underStatedPricingPolicy"),
                done_exact.get("statedPricingPolicyId"),
            ),
        )

        # =====================================================================
        # 5. CurveGridSlabRoutes HTTP API end-to-end checks
        # =====================================================================
        viewer = PreviewClient(url)
        viewer.bootstrap()
        viewer.call("profile", {"profile": "viewer"})
        editor = PreviewClient(url)
        editor.bootstrap()
        editor.call("profile", {"profile": "editor"})
        approver = PreviewClient(url)
        approver.bootstrap()
        approver.call("profile", {"profile": "approver"})

        quote_code = query(
            f"SELECT code FROM ref_data.quote_specifications "
            f"WHERE catalog_id='{manifest['referenceCatalogId']}' "
            f"AND revision_id='{manifest['referenceRevisionId']}' ORDER BY code LIMIT 1;"
        )
        source_code = query(
            f"SELECT code FROM ref_data.sources "
            f"WHERE catalog_id='{manifest['referenceCatalogId']}' "
            f"AND revision_id='{manifest['referenceRevisionId']}' ORDER BY code LIMIT 1;"
        )
        # Seal a 2026-2027 definition revision for active grids and a 2027-2028 revision for M2 visibility tests.
        grid_rev = str(uuid4())
        future_rev = str(uuid4())
        query(
            f"BEGIN;"
            f"INSERT INTO market_data.revisions VALUES ('{catalog}','{grid_rev}','{manifest['referenceCatalogId']}','{manifest['referenceRevisionId']}','draft',0);"
            f"INSERT INTO market_data.revision_periods VALUES ('{catalog}','{grid_rev}','2026-01-01','2027-12-31');"
            f"UPDATE market_data.revisions SET state='sealed' WHERE (catalog_id,id)=('{catalog}','{grid_rev}');"
            f"INSERT INTO market_data.revisions VALUES ('{catalog}','{future_rev}','{manifest['referenceCatalogId']}','{manifest['referenceRevisionId']}','draft',0);"
            f"INSERT INTO market_data.revision_periods VALUES ('{catalog}','{future_rev}','2027-01-01','2028-01-01');"
            f"UPDATE market_data.revisions SET state='sealed' WHERE (catalog_id,id)=('{catalog}','{future_rev}');"
            f"COMMIT;"
        )
        grid_id = str(uuid4())
        topology_bytes = b"ftr_topology_v1:http_route_check_4x3"
        layout_hash = hashlib.sha256(topology_bytes).digest()
        define_payload = {
            "definitionRevisionId": grid_rev,
            "gridId": grid_id,
            "code": "http_ftr_grid_4x3",
            "quoteCode": quote_code,
            "nodeCount": 4,
            "tenorCount": 3,
            "topologyBase64": base64.b64encode(topology_bytes).decode("ascii"),
            "layoutSha256": layout_hash.hex(),
        }

        # RBAC: viewer & editor lack PublishMarketData -> 403.
        viewer.call("market-data/curve-grids", define_payload, expected=403)
        editor.call("market-data/curve-grids", define_payload, expected=403)

        # Bad SHA-256 -> 422 curve_grid_topology.
        bad_hash_err = approver.call(
            "market-data/curve-grids",
            {**define_payload, "layoutSha256": "0" * 64},
            expected=422,
        )
        assert bad_hash_err["code"] == "curve_grid_topology", bad_hash_err

        # Define grid + D238 replay + D238 conflict + GET metadata.
        defined = approver.call("market-data/curve-grids", define_payload)
        defined_replay = approver.call("market-data/curve-grids", define_payload)
        defined_conflict = approver.call(
            "market-data/curve-grids",
            {
                **define_payload,
                "topologyBase64": base64.b64encode(b"ftr_topology_v1:other").decode(
                    "ascii"
                ),
                "layoutSha256": hashlib.sha256(b"ftr_topology_v1:other").hexdigest(),
            },
            expected=409,
        )
        grid_meta = viewer.call(f"market-data/curve-grids/{grid_id}")
        missing_grid = viewer.call(f"market-data/curve-grids/{uuid4()}", expected=404)
        check(
            "POST/GET /api/market-data/curve-grids enforces RBAC, SHA-256 validation, D238 idempotency, conflict (409), and 404",
            defined["created"] is True
            and defined["gridId"] == grid_id
            and defined["layoutSha256"] == layout_hash.hex()
            and defined_replay["created"] is False
            and defined_conflict["code"] == "curve_grid_conflict"
            and grid_meta["nodeCount"] == 4
            and grid_meta["tenorCount"] == 3
            and grid_meta["pointCount"] == 12
            and grid_meta["layoutSha256"] == layout_hash.hex()
            and missing_grid["code"] == "curve_grid_missing",
            (defined, grid_meta, defined_conflict, missing_grid),
        )

        # Publish slabs: v1 (with quoted 0 and explicit None absent slots), D238 replay, conflict, and v2 correction.
        v1_vals: list[int | None] = [
            35_250_000,
            36_500_000,
            37_125_000,
            -2_500_000,
            None,
            0,
            41_000_001,
            42_000_000,
            43_500_000,
            None,
            10_125_000,
            11_250_000,
        ]
        v1_bytes, v1_sha = encode_slab_i64e6_v1(4, 3, layout_hash, v1_vals)
        transposed_bytes, transposed_sha = encode_slab_i64e6_v1(
            3, 4, layout_hash, v1_vals
        )
        slab1_id = str(uuid4())
        slab1_req = {
            "businessDate": "2026-07-15",
            "slabId": slab1_id,
            "gridId": grid_id,
            "sourceCode": source_code,
            "sourceEventId": "http_evt_1",
            "sourceRevisionId": "rev1",
            "role": "daily_settlement",
            "publicationState": "final",
            "observedAt": "2026-07-15T20:00:00Z",
            "receivedAt": "2026-07-15T20:01:00Z",
            "payloadBase64": base64.b64encode(v1_bytes).decode("ascii"),
            "payloadSha256": v1_sha.hex(),
        }

        viewer.call("market-data/curve-grid-slabs", slab1_req, expected=403)
        bad_slab_sha = approver.call(
            "market-data/curve-grid-slabs",
            {**slab1_req, "payloadSha256": "f" * 64},
            expected=422,
        )
        assert bad_slab_sha["code"] == "curve_grid_slab_payload", bad_slab_sha
        transposed_err = approver.call(
            "market-data/curve-grid-slabs",
            {
                **slab1_req,
                "slabId": str(uuid4()),
                "sourceEventId": "http_evt_transposed",
                "payloadBase64": base64.b64encode(transposed_bytes).decode("ascii"),
                "payloadSha256": transposed_sha.hex(),
            },
            expected=422,
        )
        assert transposed_err["code"] == "curve_grid_slab_payload", transposed_err

        pub1 = approver.call("market-data/curve-grid-slabs", slab1_req)
        pub1_replay = approver.call(
            "market-data/curve-grid-slabs", {**slab1_req, "slabId": str(uuid4())}
        )
        v2_vals = list(v1_vals)
        v2_vals[0] = 39_750_000
        v2_bytes, v2_sha = encode_slab_i64e6_v1(4, 3, layout_hash, v2_vals)
        pub1_conflict = approver.call(
            "market-data/curve-grid-slabs",
            {
                **slab1_req,
                "slabId": str(uuid4()),
                "payloadBase64": base64.b64encode(v2_bytes).decode("ascii"),
                "payloadSha256": v2_sha.hex(),
            },
            expected=409,
        )
        # Trigger certification via summary read on slab1 (with explicit businessDate) and capture D375 cutoff.
        slab1_summary = viewer.call(
            f"market-data/curve-grid-slabs/{slab1_id}?businessDate=2026-07-15"
        )
        cutoff_between = slab1_summary["header"]["knownFrom"]
        time.sleep(0.05)

        slab2_id = str(uuid4())
        pub2 = approver.call(
            "market-data/curve-grid-slabs",
            {
                **slab1_req,
                "slabId": slab2_id,
                "sourceRevisionId": "rev2",
                "receivedAt": "2026-07-15T20:05:00Z",
                "correctsSlabId": slab1_id,
                "payloadBase64": base64.b64encode(v2_bytes).decode("ascii"),
                "payloadSha256": v2_sha.hex(),
            },
        )
        # Publish a different slab with the exact same slab2_id on a different businessDate (2026-07-16).
        day2_vals = list(v1_vals)
        day2_vals[0] = 55_500_000
        day2_bytes, day2_sha = encode_slab_i64e6_v1(4, 3, layout_hash, day2_vals)
        pub_day2_same_id = approver.call(
            "market-data/curve-grid-slabs",
            {
                **slab1_req,
                "businessDate": "2026-07-16",
                "slabId": slab2_id,
                "sourceEventId": "http_evt_day2",
                "sourceRevisionId": "rev1",
                "observedAt": "2026-07-16T20:00:00Z",
                "receivedAt": "2026-07-16T20:01:00Z",
                "payloadBase64": base64.b64encode(day2_bytes).decode("ascii"),
                "payloadSha256": day2_sha.hex(),
            },
        )
        assert (
            pub_day2_same_id["slabId"] == slab2_id
            and pub_day2_same_id["replayed"] is False
        )

        # Define a grid on future_rev (effective 2027-01-01..2028-01-01) and publish a 2026-07-15 slab to prove
        # working-mode ?knownAt= binds security.use_market_context and hides revisions not effective for that date.
        future_grid_id = str(uuid4())
        future_topo = b"ftr_topology_v1:future_rev_4x3"
        future_hash = hashlib.sha256(future_topo).digest()
        approver.call(
            "market-data/curve-grids",
            {
                **define_payload,
                "definitionRevisionId": future_rev,
                "gridId": future_grid_id,
                "code": "http_future_grid_4x3",
                "topologyBase64": base64.b64encode(future_topo).decode("ascii"),
                "layoutSha256": future_hash.hex(),
            },
        )
        future_slab_id = str(uuid4())
        future_bytes, future_sha = encode_slab_i64e6_v1(4, 3, future_hash, v1_vals)
        approver.call(
            "market-data/curve-grid-slabs",
            {
                **slab1_req,
                "slabId": future_slab_id,
                "gridId": future_grid_id,
                "sourceEventId": "http_future_evt",
                "payloadBase64": base64.b64encode(future_bytes).decode("ascii"),
                "payloadSha256": future_sha.hex(),
            },
        )
        time.sleep(0.05)
        cutoff_after_all = query(
            "SELECT to_char(clock_timestamp() AT TIME ZONE 'UTC','YYYY-MM-DD\"T\"HH24:MI:SS.US\"Z\"');"
        )

        prelim_after_final = approver.call(
            "market-data/curve-grid-slabs",
            {
                **slab1_req,
                "slabId": str(uuid4()),
                "sourceEventId": "http_evt_prelim",
                "sourceRevisionId": "rev1",
                "publicationState": "preliminary",
            },
            expected=422,
        )
        check(
            "POST /api/market-data/curve-grid-slabs enforces D238 idempotency, conflict (409), transposed bounds, correction lineage, and preliminary-after-final refusal",
            pub1["replayed"] is False
            and pub1["slabId"] == slab1_id
            and pub1_replay["replayed"] is True
            and pub1_replay["slabId"] == slab1_id
            and pub1_conflict["code"] == "curve_grid_slab_conflict"
            and pub2["replayed"] is False
            and pub2["publicationOrder"] > pub1["publicationOrder"]
            and prelim_after_final["code"] == "curve_grid_slab_state",
            (pub1, pub1_replay, pub1_conflict, pub2, prelim_after_final),
        )

        # GET /headers: current vs D375 historical cutoff, paging, future-revision hiding, and refusal of missing role / unknown query params.
        viewer.call(
            f"market-data/curve-grid-slabs/headers?gridId={grid_id}&fromDate=2026-07-01&toDate=2026-07-31",
            expected=422,
        )
        viewer.call(
            f"market-data/curve-grid-slabs/headers?gridId={grid_id}&fromDate=2026-07-01&toDate=2026-07-31&role=daily_settlement&unexpected=1",
            expected=422,
        )
        headers_current = viewer.call(
            f"market-data/curve-grid-slabs/headers?gridId={grid_id}&fromDate=2026-07-15&toDate=2026-07-15&role=daily_settlement&limit=1&offset=0"
        )
        headers_historical = viewer.call(
            f"market-data/curve-grid-slabs/headers?gridId={grid_id}&fromDate=2026-07-15&toDate=2026-07-15"
            f"&role=daily_settlement&knownAt={quote(cutoff_between, safe='')}&limit=10&offset=0"
        )
        headers_empty_page = viewer.call(
            f"market-data/curve-grid-slabs/headers?gridId={grid_id}&fromDate=2026-07-15&toDate=2026-07-15&role=daily_settlement&limit=1&offset=1"
        )
        headers_future_hidden = viewer.call(
            f"market-data/curve-grid-slabs/headers?gridId={future_grid_id}&fromDate=2026-07-15&toDate=2026-07-15"
            f"&role=daily_settlement&knownAt={quote(cutoff_after_all, safe='')}&limit=10&offset=0"
        )
        check(
            "GET /api/market-data/curve-grid-slabs/headers enforces explicit role, paging, and D375 historical cutoff & revision isolation",
            headers_current["totalCount"] == 1
            and headers_current["knowledgeMode"] == "current"
            and headers_current["items"][0]["slabId"] == slab2_id
            and headers_current["hasMore"] is False
            and headers_historical["totalCount"] == 1
            and headers_historical["knowledgeMode"] == "historical_cutoff"
            and headers_historical["items"][0]["slabId"] == slab1_id
            and headers_empty_page["items"] == []
            and headers_future_hidden["totalCount"] == 0,
            (
                headers_current,
                headers_historical,
                headers_empty_page,
                headers_future_hidden,
            ),
        )

        # GET /{slabId}: require explicit businessDate, disambiguate identical slabId across dates,
        # summary-only default (zero point-array dump), bounded slice with exact null vs '0',
        # partial/oversized slice refusals, and D375 cutoff hiding post-cutoff slab2 & future_rev slab.
        missing_bdate = viewer.call(
            f"market-data/curve-grid-slabs/{slab2_id}", expected=422
        )
        assert missing_bdate["code"] == "curve_grid_read_input", missing_bdate

        slab2_summary = viewer.call(
            f"market-data/curve-grid-slabs/{slab2_id}?businessDate=2026-07-15"
        )
        slab2_slice = viewer.call(
            f"market-data/curve-grid-slabs/{slab2_id}?businessDate=2026-07-15&nodeStart=0&nodeCount=2"
        )
        slab2_day2_slice = viewer.call(
            f"market-data/curve-grid-slabs/{slab2_id}?businessDate=2026-07-16&nodeStart=0&nodeCount=1"
        )
        viewer.call(
            f"market-data/curve-grid-slabs/{slab2_id}?businessDate=2026-07-15&nodeStart=0",
            expected=422,
        )
        viewer.call(
            f"market-data/curve-grid-slabs/{slab2_id}?businessDate=2026-07-15&nodeStart=0&nodeCount=300",
            expected=422,
        )
        hidden_slab2 = viewer.call(
            f"market-data/curve-grid-slabs/{slab2_id}?businessDate=2026-07-15&knownAt={quote(cutoff_between, safe='')}",
            expected=404,
        )
        hidden_day2_at_earlier = viewer.call(
            f"market-data/curve-grid-slabs/{slab2_id}?businessDate=2026-07-16&knownAt={quote(cutoff_between, safe='')}",
            expected=404,
        )
        hidden_future_slab = viewer.call(
            f"market-data/curve-grid-slabs/{future_slab_id}?businessDate=2026-07-15&knownAt={quote(cutoff_after_all, safe='')}",
            expected=404,
        )
        visible_slab1 = viewer.call(
            f"market-data/curve-grid-slabs/{slab1_id}?businessDate=2026-07-15&knownAt={quote(cutoff_between, safe='')}&nodeStart=0&nodeCount=1"
        )
        check(
            "GET /api/market-data/curve-grid-slabs/{slabId} requires businessDate PK, disambiguates cross-date slabId, serves summary & bounded slices, and enforces D375 cutoff & revision isolation",
            slab2_summary["slice"] is None
            and slab2_summary["summary"]["pointCount"] == 12
            and slab2_summary["summary"]["quotedCount"] == 10
            and slab2_summary["summary"]["missingCount"] == 2
            and slab2_slice["slice"]["returnedNodeCount"] == 2
            and slab2_slice["slice"]["hasMoreNodes"] is True
            and slab2_slice["slice"]["nodes"][0]["values"]
            == ["39.75", "36.5", "37.125"]
            and slab2_slice["slice"]["nodes"][1]["values"] == ["-2.5", None, "0"]
            and slab2_day2_slice["slice"]["nodes"][0]["values"]
            == ["55.5", "36.5", "37.125"]
            and hidden_slab2["code"] == "curve_grid_slab_missing"
            and hidden_day2_at_earlier["code"] == "curve_grid_slab_missing"
            and hidden_future_slab["code"] == "curve_grid_slab_missing"
            and visible_slab1["slice"]["nodes"][0]["values"]
            == ["35.25", "36.5", "37.125"],
            (
                slab2_summary["summary"],
                slab2_slice["slice"],
                slab2_day2_slice["slice"],
                hidden_slab2,
                hidden_future_slab,
            ),
        )

        # Historical-view write refusal on CurveGridSlabRoutes.
        approver.call(
            "market/context",
            {
                "effectiveOn": "2020-12-18",
                "knownAt": None,
                "mode": "current",
                "selection": "latest_correction",
            },
        )
        hist_err = approver.call(
            "market-data/curve-grids", define_payload, expected=422
        )
        check(
            "CurveGridSlabRoutes refuses grid/slab writes while a historical market view is active",
            hist_err["code"] == "curve_grid_historical",
            hist_err,
        )

        # =====================================================================
        # 6. Live PreviewDatabase.Read + SealedCurveModelCache verification on PG19
        # =====================================================================
        cache_fixture_path = owned / "p48ab-cache-fixture.json"
        cache_fixture_path.write_text(
            json.dumps(
                {
                    "manifestPath": str(owned / "manifest.json"),
                    "runtimeConnectionString": conn_template.format(
                        user="preview_runtime"
                    ),
                    "readToken1": issue_token("viewer"),
                    "readToken2": issue_token("viewer"),
                    "readToken3": issue_token("viewer"),
                    "draftRevisionId": str(uuid4()),
                }
            )
        )
        # Create a draft revision in PG19 to verify PreviewDatabase.Read refuses it and NEVER caches it.
        draft_rev = json.loads(cache_fixture_path.read_text())["draftRevisionId"]
        query(
            f"INSERT INTO market_data.revisions(catalog_id, id, reference_catalog_id, reference_revision_id, state, generation) "
            f"VALUES ('{catalog}', '{draft_rev}', '{manifest['referenceCatalogId']}', '{manifest['referenceRevisionId']}', 'draft', 0);"
        )
        subprocess.run(
            [
                str(dotnet),
                str(checks_dll),
                "--p48ab-cache-live",
                str(cache_fixture_path),
            ],
            cwd=ROOT,
            env=env,
            check=True,
            timeout=60,
        )
        check(
            "live PG19 PreviewDatabase.Read reuses sealed CurveModel and refuses/never caches draft revisions"
        )

        print(f"ALL {passed} p48ab checks passed.", flush=True)
    finally:
        if api_proc is not None:
            api_proc.terminate()
            try:
                api_proc.wait(timeout=10)
            except subprocess.TimeoutExpired:
                api_proc.kill()
                api_proc.wait(timeout=5)
        if log_handle is not None:
            log_handle.close()
        if started_pg:
            subprocess.run(
                [
                    str(pg_bin / "pg_ctl"),
                    "-D",
                    str(data_dir),
                    "-m",
                    "immediate",
                    "stop",
                ],
                env=env,
                capture_output=True,
                check=False,
            )
        shutil.rmtree(owned, ignore_errors=True)


if __name__ == "__main__":
    main()
