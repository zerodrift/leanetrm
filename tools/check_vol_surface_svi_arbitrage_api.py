"""End-to-end HTTP + risk-worker checks for D512 Increment 6 (D559 — Raw SVI & Arbitrage Checks).

Verifies:
- Surface definition HTTP authoring enforces explicit arbitragePolicy on smile_svi_raw_v1
  (422 vol_arbitrage_policy_required when omitted, 422 vol_surface_definition when invalid)
  while preserving null arbitragePolicy on pre-existing quadratic definitions,
- On the untouched exchange fixture (which embeds deliberate single-strike rich/cheap spikes
  and a core/wing smile seam creating real discrete butterfly violations), a refuse-policy
  Raw SVI fit fails deterministically with vol_surface_arbitrage_refused (writing no revision),
  while a report-policy Raw SVI fit completes and persists violations_reported with explicit
  violation rows,
- After replacing nymex_on option settlements in the disposable database with smooth
  arbitrage-free undiscounted Black-76 prices, a refuse-policy Raw SVI fit completes cleanly
  with status='clean', violationCount=0, 5 SVI parameters {a, b, rho, m, sigma}, backend
  atTheMoneyVolatility, and deterministic Quick-Delta projection,
- Binding nymex_on to the clean refuse-policy Raw SVI definition exposes all 5 SVI
  modelParameters on /api/portfolio/risk/catalog, computes parallel + all 5 SVI parameter
  vegas without false collinearity (zero calibration solves), enforces SVI parameter
  bounds/unknowns, and replays bit-for-bit on the risk worker.
"""

import json
import math
from collections.abc import Callable
from typing import Any
from uuid import uuid4

from check_futures_option_lifecycle import side_lots
from preview_client import PreviewClient
from preview_fixture import futures_brokers
from seed_session_closes import publish_session, record_close

SVI = "smile_svi_raw_v1"
CRR = "american_futures_option_crr_v1"
OPTION = "futures_option_premium_v1"
TRADING = "trading_workspace_v1"
SENSITIVITY_POLICY = "option_sensitivities_layers_v1"
UTC = {
    "code": "UTC",
    "kind": "fixed_offset",
    "fixedOffsetSeconds": 0,
    "ianaZone": None,
    "tzdbVersion": None,
}
SENSITIVITIES = {
    "policy": SENSITIVITY_POLICY,
    "bump": {
        "ticks": 1,
        "priceSteps": 2,
        "absoluteTolerance": "0.000001",
        "deltaRelativeTolerance": "0.15",
        "gammaRelativeTolerance": "0.1",
    },
    "volatilityBump": "0.01",
    "clock": UTC,
}
DAY = "2026-10-16"
SOLVED_ON_SERIES = "nymex_on_20261201_c3.25"
PAYMENT_DATE = "2026-10-19"
TIMEOUT = 300


def _norm_cdf(x: float) -> float:
    """Standard normal cumulative distribution function."""
    return 0.5 * (1.0 + math.erf(x / math.sqrt(2.0)))


def _undiscounted_black76(
    right: str, forward: float, strike: float, vol: float, t_years: float
) -> float:
    """Compute strictly convex, strictly above-intrinsic undiscounted Black-76 option price."""
    sd = vol * math.sqrt(t_years)
    d1 = (math.log(forward / strike) + 0.5 * sd * sd) / sd
    d2 = d1 - sd
    if right == "call":
        return forward * _norm_cdf(d1) - strike * _norm_cdf(d2)
    return strike * _norm_cdf(-d2) - forward * _norm_cdf(-d1)


def run_standalone(
    url: str,
    query: Callable[[str], str],
    manifest: dict[str, Any],
    *,
    run_worker: Callable[[], None],
) -> None:
    """Run the complete live HTTP + PostgreSQL + risk-worker Raw SVI and arbitrage qualification."""

    def sign_in(profile: str) -> PreviewClient:
        base = PreviewClient(url)
        base.bootstrap()
        client = PreviewClient(url, "exchange")
        client.opener = base.opener
        client.bootstrap()
        client.call("profile", {"profile": profile})
        return client

    def check(name: str, condition: bool, actual: object = None) -> None:
        assert condition, f"{name}: {actual}"
        print("PASS " + name, flush=True)

    catalog, tenant, workspace = (
        manifest[k] for k in ("catalogId", "tenantId", "workspaceId")
    )
    ref_catalog = manifest["referenceCatalogId"]
    ref_revision = manifest["referenceRevisionId"]
    product_on = {
        "referenceCatalogId": ref_catalog,
        "referenceRevisionId": ref_revision,
        "code": "nymex_on",
    }

    # Grant trader PublishMarketData (synthetic fitter) so /api/vol-surfaces/fit works cleanly.
    trader_id = query(
        "SELECT principal_id FROM security.workspace_memberships "
        f"WHERE(tenant_id,workspace_id,login_handle)=('{tenant}','{workspace}','trader');"
    )
    fitter_role, fitter_grant = str(uuid4()), str(uuid4())
    query(
        f"INSERT INTO security.roles(id,code,name) VALUES('{fitter_role}','synthetic_svi_fitter','Synthetic SVI fitter') ON CONFLICT DO NOTHING;"
        f"INSERT INTO security.role_permissions VALUES('{fitter_role}','PublishMarketData') ON CONFLICT DO NOTHING;"
        f"INSERT INTO security.role_grants VALUES('{fitter_grant}','{trader_id}','{fitter_role}','{tenant}','{workspace}',clock_timestamp(),'9999-12-31',false);"
    )

    editor = sign_in("editor")
    approver = sign_in("approver")
    trader = sign_in("trader")

    a_frame = next(
        f for f in approver.call("workspace")["frames"] if f["at"].startswith(DAY)
    )
    t_frames = trader.call("workspace")["frames"]
    first_frame = next(f for f in t_frames if f["at"].startswith("2026-10-13T16"))
    val_frame = next(f for f in t_frames if f["at"].startswith(DAY))
    booking_ctx = {"snapshotId": first_frame["id"], "knowledgeMode": "current"}
    current_ctx = {"snapshotId": val_frame["id"], "knowledgeMode": "current"}

    opt_catalog = trader.call("options/catalog", {**current_ctx, "convention": OPTION})
    on_solved = next(
        o for o in opt_catalog["options"] if o["series"] == SOLVED_ON_SERIES
    )
    book_on = opt_catalog["books"][0]["id"]
    parties = {
        "legalEntityId": opt_catalog["legalEntities"][0]["id"],
        "legalEntityRevision": opt_catalog["legalEntities"][0]["revision"],
        "counterpartyId": opt_catalog["counterparties"][0]["id"],
        "counterpartyRevision": opt_catalog["counterparties"][0]["revision"],
    }
    trader.call(
        "options/book",
        {
            "operationId": str(uuid4()),
            **booking_ctx,
            "convention": OPTION,
            "bookId": book_on,
            "series": on_solved["series"],
            "definitionRevisionId": on_solved["definitionRevisionId"],
            **side_lots("2"),
            "premium": "0.150",
            "premiumPaymentDate": PAYMENT_DATE,
            "premiumStyle": "premium_paid_up_front",
            **parties,
            **futures_brokers(parties),
        },
    )

    def refresh_risk_client(
        close_id: str | None = None,
    ) -> tuple[PreviewClient, dict[str, Any], dict[str, Any]]:
        rc = sign_in("risk")
        frames = rc.call("workspace")["frames"]
        rf = (
            next(f for f in frames if f.get("originCloseId") == close_id)
            if close_id is not None
            else next(f for f in frames if f["at"].startswith(DAY))
        )
        blotter_on = rc.call(
            "trading/blotter",
            {
                "context": {
                    "snapshotId": rf["id"],
                    "knowledgeMode": "current",
                    "convention": TRADING,
                },
                "view": {"mode": "trades", "query": {"version": 1, "mode": "query", "scope": {"portfolioIds": [], "bookIds": [book_on]}}, "groupBy": [], "measures": [], "pivotConvention": None},
            },
            timeout=TIMEOUT,
        )
        retained = {
            "snapshotId": rf["id"],
            "convention": TRADING,
            "knowledgeMode": "retained",
            "contextId": blotter_on["context"]["contextId"],
        }
        rc.select_inputs(blotter_on["context"])
        return rc, rf, retained

    risk0, _, retained0 = refresh_risk_client()
    risk_setup = risk0.call(
        "portfolio/risk/setup",
        {"context": retained0, "bookIds": [book_on], "portfolioIds": []},
    )
    surface_policy = next(
        p["pricingPolicy"]
        for p in risk_setup["pricingPolicies"]
        if p["id"] == "surface-bound-v1"
    )

    # 1. Surface definition HTTP authoring: Raw SVI requires explicit arbitragePolicy.
    missing_policy = editor.call(
        "vol-surface-definitions/save",
        {
            "requestId": str(uuid4()),
            "definition": {
                "code": "nymex_on_svi_missing_arb",
                "name": "NYMEX ON Raw SVI Missing Arbitrage Policy",
                "product": product_on,
                "model": SVI,
                "solverPolicy": CRR,
                "transportWingRule": "model_continuation_v1",
            },
        },
        expected=422,
    )
    bad_policy = editor.call(
        "vol-surface-definitions/save",
        {
            "requestId": str(uuid4()),
            "definition": {
                "code": "nymex_on_svi_bad_arb",
                "name": "NYMEX ON Raw SVI Invalid Arbitrage Policy",
                "product": product_on,
                "model": SVI,
                "solverPolicy": CRR,
                "arbitragePolicy": "warn",
            },
        },
        expected=422,
    )
    check(
        "vol-surface-definitions/save refuses Raw SVI missing arbitragePolicy (422 vol_arbitrage_policy_required) and invalid policy (422 vol_surface_definition)",
        missing_policy["code"] == "vol_arbitrage_policy_required"
        and bad_policy["code"] == "vol_surface_definition",
        (missing_policy, bad_policy),
    )

    svi_refuse_save = editor.call(
        "vol-surface-definitions/save",
        {
            "requestId": str(uuid4()),
            "definition": {
                "code": "nymex_on_svi_refuse",
                "name": "NYMEX ON Raw SVI (Refuse Arbitrage)",
                "product": product_on,
                "model": SVI,
                "solverPolicy": CRR,
                "transportWingRule": "model_continuation_v1",
                "arbitragePolicy": "refuse",
            },
        },
    )
    svi_refuse_pub = approver.call(
        "vol-surface-definitions/publish",
        {
            "requestId": str(uuid4()),
            "id": svi_refuse_save["id"],
            "version": svi_refuse_save["version"],
            "generation": svi_refuse_save["generation"],
            "shockDefault": {"basis": "absolute", "amount": "0.01"},
        },
    )
    svi_report_save = editor.call(
        "vol-surface-definitions/save",
        {
            "requestId": str(uuid4()),
            "definition": {
                "code": "nymex_on_svi_report",
                "name": "NYMEX ON Raw SVI (Report Arbitrage)",
                "product": product_on,
                "model": SVI,
                "solverPolicy": CRR,
                "transportWingRule": "model_continuation_v1",
                "arbitragePolicy": "report",
            },
        },
    )
    svi_report_pub = approver.call(
        "vol-surface-definitions/publish",
        {
            "requestId": str(uuid4()),
            "id": svi_report_save["id"],
            "version": svi_report_save["version"],
            "generation": svi_report_save["generation"],
            "shockDefault": {"basis": "absolute", "amount": "0.01"},
        },
    )

    defs_after = approver.call("vol-surface-definitions")["definitions"]
    by_code = {d["code"]: d for d in defs_after if d["state"] == "published"}
    check(
        "vol-surface-definitions echoes smile_svi_raw_v1 and arbitragePolicy (refuse, report, and null on pre-existing quadratic)",
        by_code["nymex_on_svi_refuse"]["model"] == SVI
        and by_code["nymex_on_svi_refuse"].get("arbitragePolicy") == "refuse"
        and by_code["nymex_on_svi_report"]["model"] == SVI
        and by_code["nymex_on_svi_report"].get("arbitragePolicy") == "report"
        and by_code["nymex_on_default"].get("arbitragePolicy") is None,
        {
            k: (by_code[k]["model"], by_code[k].get("arbitragePolicy"))
            for k in ("nymex_on_svi_refuse", "nymex_on_svi_report", "nymex_on_default")
        },
    )

    svi_refuse_sel = {
        "id": svi_refuse_pub["id"],
        "version": svi_refuse_pub["version"],
    }
    svi_report_sel = {
        "id": svi_report_pub["id"],
        "version": svi_report_pub["version"],
    }
    read_ctx = {
        "snapshotId": val_frame["id"],
        "convention": OPTION,
        "knowledgeMode": "current",
    }

    # 2. On the untouched exchange fixture (deliberate rich/cheap single-strike spikes & core/wing seam),
    #    refuse policy fails deterministically with vol_surface_arbitrage_refused while report policy persists violations_reported!
    trader.call(
        "vol-surfaces/fit",
        {
            "requestId": str(uuid4()),
            "snapshotId": val_frame["id"],
            "product": "nymex_on",
            "model": SVI,
            "surfaceDefinition": svi_refuse_sel,
            "sensitivities": {
                **SENSITIVITIES,
                "volatilityBump": "0.01",
                "volatilityBumpBasis": "absolute",
            },
        },
        timeout=TIMEOUT,
    )
    run_worker()
    refuse_violated = trader.call(
        "vol-surfaces/read",
        {
            "context": read_ctx,
            "product": "nymex_on",
            "model": SVI,
            "surfaceDefinition": svi_refuse_sel,
            "axis": "log_moneyness_v1",
            "points": ["0"],
        },
        timeout=TIMEOUT,
    )
    check(
        "untouched exchange fixture with discrete butterfly violation fails refuse-policy Raw SVI fit with vol_surface_arbitrage_refused and writes no revision",
        refuse_violated.get("state") == "notFitted"
        and refuse_violated.get("job", {}).get("state") == "failed"
        and refuse_violated.get("job", {}).get("errorCode")
        == "vol_surface_arbitrage_refused",
        (refuse_violated.get("state"), refuse_violated.get("job")),
    )

    trader.call(
        "vol-surfaces/fit",
        {
            "requestId": str(uuid4()),
            "snapshotId": val_frame["id"],
            "product": "nymex_on",
            "model": SVI,
            "surfaceDefinition": svi_report_sel,
            "sensitivities": {
                **SENSITIVITIES,
                "volatilityBump": "0.01",
                "volatilityBumpBasis": "absolute",
            },
        },
        timeout=TIMEOUT,
    )
    run_worker()
    report_violated = trader.call(
        "vol-surfaces/read",
        {
            "context": read_ctx,
            "product": "nymex_on",
            "model": SVI,
            "surfaceDefinition": svi_report_sel,
            "axis": "log_moneyness_v1",
            "points": ["0"],
        },
        timeout=TIMEOUT,
    )
    rep_arb = (report_violated.get("surface") or {}).get("arbitrage") or {}
    check(
        "untouched exchange fixture completes under report-policy Raw SVI and persists violations_reported with non-empty violation rows",
        report_violated.get("state") == "fitted"
        and rep_arb.get("policy") == "report"
        and rep_arb.get("status") == "violations_reported"
        and rep_arb.get("violationCount", 0) >= 1
        and len(rep_arb.get("violations", [])) == rep_arb.get("violationCount"),
        (report_violated.get("state"), rep_arb),
    )

    # 3. Publish clean, strictly convex undiscounted Black-76 option settlements from a true skewed SVI smile
    #    for nymex_on at DAY in this disposable database, then verify clean refuse-policy Raw SVI fit,
    #    Quick-Delta projection, bound 5-parameter SVI risk without false collinearity, and bit-for-bit worker replay!
    series_rows = json.loads(
        query(
            "SELECT coalesce(jsonb_agg(jsonb_build_object("
            "'obsId', opt_obs.id, 'right', s.option_right, 'strike', s.strike::text, "
            f"'tYears', EXTRACT(EPOCH FROM (s.expiry_at - '{val_frame['at']}'::timestamptz)) / (365.0 * 86400.0), "
            "'forward', fut_obs.value::text)), '[]'::jsonb)::text "
            "FROM ref_data.futures_option_series s "
            "JOIN LATERAL ("
            "  SELECT o.id FROM market_data.observations o "
            "  JOIN market_data.series ms ON (ms.catalog_id,ms.revision_id,ms.id)=(o.catalog_id,o.definition_revision_id,o.series_id) "
            f" WHERE o.catalog_id='{catalog}' AND ms.code=s.code AND o.observed_at<='{val_frame['at']}'::timestamptz "
            "  ORDER BY o.observed_at DESC, o.received_at DESC LIMIT 1"
            ") opt_obs ON true "
            "JOIN LATERAL ("
            "  SELECT o.value FROM market_data.observations o "
            "  JOIN market_data.series ms ON (ms.catalog_id,ms.revision_id,ms.id)=(o.catalog_id,o.definition_revision_id,o.series_id) "
            f" WHERE o.catalog_id='{catalog}' AND ms.code=s.underlying_series_code AND o.observed_at<='{val_frame['at']}'::timestamptz "
            "  ORDER BY o.observed_at DESC, o.received_at DESC LIMIT 1"
            ") fut_obs ON true "
            f"WHERE (s.catalog_id,s.revision_id)=('{ref_catalog}','{ref_revision}') AND s.product_code='nymex_on';"
        )
    )
    assert len(series_rows) >= 20, (
        f"Expected nymex_on option series, got {len(series_rows)}"
    )
    inserts: list[str] = []
    replaced: dict[str, str] = {}
    for row in series_rows:
        strike_f = float(row["strike"])
        fwd_f = float(row["forward"])
        t_years = float(row["tYears"])
        if t_years <= 0:
            continue
        # Smooth arbitrage-free skewed Raw SVI total variance scaled by T so every fitted expiry has
        # interior parameters (a >= 0.017, b >= 0.021, rho = -0.30, m = 0.01, sigma = 0.25) safely away
        # from domain boundaries under half/nominal/double central differences.
        k_lm = math.log(strike_f / fwd_f)
        a_svi = 0.16 * t_years
        b_svi = 0.20 * t_years
        rho_svi = -0.30
        m_svi = 0.01
        sigma_svi = 0.25
        w_svi = a_svi + b_svi * (
            rho_svi * (k_lm - m_svi) + math.sqrt((k_lm - m_svi) ** 2 + sigma_svi**2)
        )
        vol_svi = math.sqrt(w_svi / t_years)
        price_clean = _undiscounted_black76(
            row["right"], fwd_f, strike_f, vol_svi, t_years
        )
        # Round to nymex_on's explicit 0.001 clearing increment (enforced by market_data.guard_observation).
        price_text = f"{price_clean:.3f}"
        new_obs_id = str(uuid4())
        replaced[row["obsId"]] = new_obs_id
        inserts.append(
            "INSERT INTO market_data.observations "
            "SELECT (jsonb_populate_record(NULL::market_data.observations, to_jsonb(o) || jsonb_build_object("
            f"'id', '{new_obs_id}', 'source_revision_id', o.source_revision_id || '_clean_svi', "
            f"'received_at', clock_timestamp(), 'value', {price_text}::numeric, 'corrects_id', NULL))).* "
            f"FROM market_data.observations o WHERE (o.catalog_id,o.id)=('{catalog}','{row['obsId']}');"
        )
    query("BEGIN;\n" + "\n".join(inserts) + "\nCOMMIT;")

    manifest_day_frame = next(f for f in manifest["frames"] if f["at"].startswith(DAY))
    overlap = len(set(replaced) & set(manifest_day_frame["observationIds"]))
    assert overlap == len(replaced) and overlap >= 130, (
        f"Expected all clean nymex_on pins in DAY frame, got {overlap}/{len(replaced)}"
    )
    clean_frame = {
        **manifest_day_frame,
        "observationIds": [
            replaced.get(oid, oid) for oid in manifest_day_frame["observationIds"]
        ],
    }
    window = [
        {
            "curves": sorted(manifest_day_frame["curveContracts"]),
            "cutoff": manifest_day_frame["at"][11:16],
            "from": "2026-10-13",
            "to": "2026-10-17",
        }
    ]
    publish_session(
        query,
        manifest,
        "svi_clean_close",
        "Synthetic SVI Clean Close",
        window,
        calendar="source_business_days",
    )
    clean_close_id = record_close(query, manifest, "svi_clean_close", 1, clean_frame)

    trader2 = sign_in("trader")
    val_frame2 = next(
        f
        for f in trader2.call("workspace")["frames"]
        if f.get("originCloseId") == clean_close_id
    )
    read_ctx2 = {
        "snapshotId": val_frame2["id"],
        "convention": OPTION,
        "knowledgeMode": "current",
    }

    trader2.call(
        "vol-surfaces/fit",
        {
            "requestId": str(uuid4()),
            "snapshotId": val_frame2["id"],
            "product": "nymex_on",
            "model": SVI,
            "surfaceDefinition": svi_refuse_sel,
            "sensitivities": {
                **SENSITIVITIES,
                "clock": None,
                "volatilityBump": "0.01",
                "volatilityBumpBasis": "absolute",
            },
        },
        timeout=TIMEOUT,
    )
    run_worker()

    axes_offer = trader2.call(
        "vol-surfaces/axes",
        {
            "context": read_ctx2,
            "product": "nymex_on",
            "model": SVI,
            "surfaceDefinition": svi_refuse_sel,
        },
        timeout=TIMEOUT,
    )
    svi_read = trader2.call(
        "vol-surfaces/read",
        {
            "context": read_ctx2,
            "product": "nymex_on",
            "model": SVI,
            "surfaceDefinition": svi_refuse_sel,
            "axis": "quick_delta_v1",
            "points": ["0.75", "0.5", "0.25"],
        },
        timeout=TIMEOUT,
    )
    svi_library = trader2.call(
        "vol-surfaces/library",
        {
            "context": read_ctx2,
            "model": SVI,
            "product": "nymex_on",
            "surfaceDefinition": svi_refuse_sel,
            "offset": 0,
        },
        timeout=TIMEOUT,
    )
    surface = svi_read.get("surface") or {}
    fitted_expiries = [
        e for e in surface.get("expiries", []) if e.get("status") == "fitted"
    ]
    arb = surface.get("arbitrage") or {}
    first_params = fitted_expiries[0].get("parameters", {}) if fitted_expiries else {}
    check(
        "clean arbitrage-free Raw SVI surface fits under refuse policy, emits 5 SVI params + backend ATM vol, and projects onto Quick-Delta",
        axes_offer.get("model") == SVI
        and not axes_offer.get("requiresRefit")
        and svi_read.get("state") == "fitted"
        and surface.get("modelId") == SVI
        and surface.get("surfaceDefinition", {}).get("arbitragePolicy") == "refuse"
        and arb.get("policy") == "refuse"
        and arb.get("status") == "clean"
        and arb.get("violationCount") == 0
        and arb.get("violations") == []
        and arb.get("discreteButterflyChecked") is True
        and arb.get("continuousButterflyChecked") is False
        and len(fitted_expiries) >= 1
        and set(first_params.keys()) == {"a", "b", "rho", "m", "sigma"}
        and fitted_expiries[0].get("atTheMoneyVolatility") is not None
        and surface.get("projection", {}).get("x", {}).get("id") == "quick_delta_v1"
        and len(svi_library.get("surfaces", [])) >= 1,
        (
            axes_offer,
            svi_read.get("state"),
            arb,
            first_params,
            svi_library.get("surfaces"),
        ),
    )

    # 4. Bind nymex_on to the clean refuse-policy Raw SVI definition and run catalog + interactive + queued worker 5-parameter SVI risk.
    a_bind_svi = approver.call(
        "vol-surface-bindings/setup",
        {"snapshotId": a_frame["id"], "products": [product_on]},
    )
    approver.call(
        "vol-surface-bindings/record",
        {
            "context": a_bind_svi["context"],
            "asOf": a_bind_svi["asOf"],
            "command": {
                "requestId": str(uuid4()),
                "product": product_on,
                "expectedRevision": a_bind_svi["states"][0]["headRevision"],
                "definition": svi_refuse_sel,
                "effectiveAt": None,
                "reason": "Bind clean Raw SVI refuse-arbitrage surface for Increment 6 risk qualification",
            },
        },
    )

    risk_svi, _, retained_svi = refresh_risk_client(clean_close_id)
    svi_cat = risk_svi.call(
        "portfolio/risk/catalog",
        {
            "context": retained_svi,
            "bookIds": [book_on],
            "portfolioIds": [],
            "pricingPolicy": surface_policy,
        },
        timeout=TIMEOUT,
    )
    target_entry = svi_cat["volSurfaceTargets"][0]
    by_param = {p["name"]: p for p in target_entry.get("modelParameters", [])}
    check(
        "portfolio/risk/catalog exposes Raw SVI 5 modelParameters (a,b,rho,m,sigma), arbitragePolicy, and clean arbitrage summary",
        target_entry.get("model") == SVI
        and target_entry.get("arbitragePolicy") == "refuse"
        and target_entry.get("arbitrage", {}).get("status") == "clean"
        and set(by_param.keys()) == {"a", "b", "rho", "m", "sigma"}
        and all(p.get("collinearWithBasis") is None for p in by_param.values())
        and by_param["a"]["maxBumpSize"] == "1"
        and by_param["b"]["maxBumpSize"] == "2"
        and by_param["rho"]["maxBumpSize"] == "1"
        and by_param["m"]["maxBumpSize"] == "5"
        and by_param["sigma"]["maxBumpSize"] == "5",
        target_entry,
    )

    whole_target = target_entry["target"]
    bump_convs = svi_cat["volatilityBumpConventions"]
    all_svi_bumps = [
        {
            "target": whole_target,
            "basis": "absolute",
            "size": "0.01",
            "convention": bump_convs["absolute"],
        },
        *[
            {
                "target": whole_target,
                "basis": "model_parameter",
                "parameter": name,
                "size": size,
                "convention": bump_convs["modelParameter"],
            }
            for name, size in (
                ("a", "0.005"),
                ("b", "0.005"),
                ("rho", "0.01"),
                ("m", "0.01"),
                ("sigma", "0.01"),
            )
        ],
    ]
    svi_risk_req = {
        "context": retained_svi,
        "bookIds": [book_on],
        "portfolioIds": [],
        "bumps": [],
        "stress": [],
        "volatilityBumps": all_svi_bumps,
        "volatilityDynamics": "sticky_moneyness_model_v1",
        "convention": svi_cat["convention"],
        "numericalPolicy": svi_cat["numericalPolicy"],
        "pricingPolicy": surface_policy,
        "detail": "holdings",
    }
    svi_rep = risk_svi.call("portfolio/risk", svi_risk_req, timeout=TIMEOUT)
    vfs = svi_rep.get("volatilityFactors", [])
    check(
        "interactive Raw SVI risk computes parallel + all 5 SVI parameter vegas without false collinearity and zero calibration solves",
        len(vfs) == 6
        and svi_rep["optionWork"]["calibrationTreePrices"] == 0
        and {v.get("modelParameter") for v in vfs}
        == {None, "a", "b", "rho", "m", "sigma"},
        (len(vfs), svi_rep.get("optionWork"), [v.get("modelParameter") for v in vfs]),
    )

    bad_c = risk_svi.call(
        "portfolio/risk",
        {
            **svi_risk_req,
            "volatilityBumps": [
                {
                    "target": whole_target,
                    "basis": "model_parameter",
                    "parameter": "c",
                    "size": "0.01",
                    "convention": bump_convs["modelParameter"],
                }
            ],
        },
        expected=422,
        timeout=TIMEOUT,
    )
    bad_rho = risk_svi.call(
        "portfolio/risk",
        {
            **svi_risk_req,
            "volatilityBumps": [
                {
                    "target": whole_target,
                    "basis": "model_parameter",
                    "parameter": "rho",
                    "size": "1",
                    "convention": bump_convs["modelParameter"],
                }
            ],
        },
        expected=422,
        timeout=TIMEOUT,
    )
    check(
        "Raw SVI risk refuses unknown quadratic parameter c (vol_model_param) and out-of-range rho bump (risk_bump)",
        bad_c["code"] == "vol_model_param" and bad_rho["code"] == "risk_bump",
        (bad_c, bad_rho),
    )

    queued_svi = risk_svi.call(
        "portfolio/risk/jobs",
        {"requestId": str(uuid4()), "request": svi_risk_req},
        timeout=TIMEOUT,
    )
    run_worker()
    done_svi = risk_svi.call("portfolio/risk/jobs/" + queued_svi["id"])
    check(
        "queued Raw SVI worker risk job replays bit-for-bit identically to interactive calculation",
        done_svi["state"] == "completed"
        and done_svi["result"]["volatilityFactors"] == svi_rep["volatilityFactors"]
        and done_svi["result"]["optionWork"]["calibrationTreePrices"] == 0,
        (done_svi.get("state"), done_svi.get("error")),
    )

    print("All Raw SVI and static-arbitrage HTTP + worker checks passed.", flush=True)
