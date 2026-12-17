#!/usr/bin/env python3
"""Populated D541 upgrade check for migration 0545, the scheduled FX cash fixing at the anchor (D587).

Before the migration a sealed definition revision holds a synthetic FX curve definition under the released-bundle
policy. The migration must leave that definition exactly as recorded, admit the anchor policy for a new definition
revision and keep refusing any other value.
"""

from collections.abc import Callable
from pathlib import Path
from typing import Any
from uuid import uuid4

from check_reference_editing import main
from preview_fixture import fixture
from rate_curve_fixture import dated_curve
from seed_fixture_market import load_market

MIGRATION = "0545_fx_cash_fixing_at_anchor.sql"
RELEASED = "fx_scheduled_final_mid_v1"
ANCHORED = "fx_scheduled_final_mid_v2"
CONSTRAINT = "fx_curves_fixing_policy_check"
CODE = "synthetic_usd_cad"
SPOT_SERIES = "90000000-0000-0000-0000-000000000545"
CAD_SERIES = [f"90000000-0000-0000-0000-00000000054{n}" for n in range(3)]
CAD_PILLARS = ["2021-01-18", "2021-06-18", "2021-12-18"]
RATE_CURVES = "'interest_rates','interest_rates_cad'"

Query = Callable[[str], str]


def _refused(work: Callable[[], Any], fragment: str) -> None:
    """Require the statement to fail with the named constraint or guard."""
    try:
        work()
    except RuntimeError as error:
        assert fragment in str(error), f"Expected {fragment!r} in: {error}"
        return
    raise AssertionError(f"Expected a refusal naming {fragment!r}")


def _definition(query: Query, catalog: str, revision: str) -> str:
    """The FX curve definition as stored, every column."""
    return query(
        "SELECT to_jsonb(f)::text FROM market_data.fx_curves f "
        f"WHERE(f.catalog_id,f.revision_id,f.code)=('{catalog}','{revision}','{CODE}');"
    )


def _draft_with(query: Query, manifest: dict[str, Any], policy: str) -> str:
    """Copy the sealed definition and what it references into a new draft definition revision under a fixing policy."""
    catalog, sealed = manifest["catalogId"], manifest["revisionId"]
    draft = str(uuid4())

    def copy(table: str, where: str, changes: str = "") -> str:
        return (
            f"INSERT INTO market_data.{table} SELECT (jsonb_populate_record(NULL::market_data.{table},"
            f"to_jsonb(r)||jsonb_build_object('revision_id','{draft}'{changes}))).* FROM market_data.{table} r "
            f"WHERE(r.catalog_id,r.revision_id)=('{catalog}','{sealed}') AND {where};"
        )

    query(
        "BEGIN;"
        "INSERT INTO market_data.revisions(catalog_id,id,reference_catalog_id,reference_revision_id,state,generation) "
        f"VALUES('{catalog}','{draft}','{manifest['referenceCatalogId']}','{manifest['referenceRevisionId']}','draft',0);"
        + copy(
            "series",
            f"(r.id='{SPOT_SERIES}' OR r.id IN(SELECT t.series_id FROM market_data.rate_curve_tenors t "
            f"WHERE(t.catalog_id,t.revision_id)=(r.catalog_id,r.revision_id) AND t.curve_code IN({RATE_CURVES})))",
        )
        + copy("rate_curves", f"r.code IN({RATE_CURVES})")
        + copy("rate_curve_tenors", f"r.curve_code IN({RATE_CURVES})")
        + copy("fx_curves", f"r.code='{CODE}'", f",'fixing_policy','{policy}'")
        + copy("revision_periods", "true")
        + "COMMIT;"
    )
    return draft


def qualification() -> None:
    """Load a sealed released-bundle definition before 0545 and reconcile it after."""
    retained: dict[str, Any] = {}

    def before(query: Query, migration: Path) -> None:
        if migration.name != MIGRATION:
            return
        reference, market, security, manifest = fixture(migration.parents[2])
        catalog, revision = manifest["catalogId"], manifest["revisionId"]
        ref = f"'{manifest['referenceCatalogId']}','{manifest['referenceRevisionId']}'"
        extra_reference = (
            "INSERT INTO ref_data.currencies(catalog_id,revision_id,code,display_code,name,display_minor_units) "
            f"VALUES({ref},'cad','CAD','Synthetic Canadian Dollar',2);\n"
            f"INSERT INTO ref_data.value_specifications VALUES({ref},'test_fx_spot','dimensionless',NULL,NULL,0.0001,1000);\n"
        )
        extra_market = (
            "".join(
                f"INSERT INTO market_data.series VALUES('{catalog}','{revision}','{series}','zero_rate_cad_{n}',{ref},NULL,NULL,'test_zero_rate');\n"
                for n, series in enumerate(CAD_SERIES)
            )
            + dated_curve(
                catalog,
                revision,
                ref,
                "interest_rates_cad",
                "Synthetic CAD rates",
                CAD_PILLARS,
                CAD_SERIES,
                currency="cad",
                source="fixture",
                interest_rate="test_interest",
            )
            + f"\nINSERT INTO market_data.series VALUES('{catalog}','{revision}','{SPOT_SERIES}','usd_cad_spot',{ref},NULL,NULL,'test_fx_spot');\n"
            "INSERT INTO market_data.fx_curves(catalog_id,revision_id,code,reference_catalog_id,reference_revision_id,"
            "base_currency_code,quote_currency_code,spot_series_id,source_code,base_rate_curve_code,quote_rate_curve_code,"
            "publication_calendar_code,counting_calendar_code,value_calendar_code,source_clock_code,settlement_clock_code,"
            "anchor_time,release_time,settlement_time,spot_lag,basis_policy,bundle_policy,fixing_policy,carry_policy,"
            "settlement_policy,date_policy) "
            f"VALUES('{catalog}','{revision}','{CODE}',{ref},'usd','cad','{SPOT_SERIES}','fixture','interest_rates','interest_rates_cad',"
            "'test_utc_every_day','test_utc_every_day','test_utc_every_day','test_utc','test_utc','16:00','16:05','16:00',1,"
            f"'fx_zero_basis_covered_interest_parity_v1','fx_same_anchor_bundle_v1','{RELEASED}','fx_scheduled_gap_frozen_curves_v1',"
            "'fx_local_days_usd_value_date_v1','fx_source_local_date_explicit_spot_time_v1');\n"
        )
        for seal, extra in (
            ("UPDATE ref_data.revisions SET", extra_reference),
            ("UPDATE market_data.revisions SET", extra_market),
        ):
            assert seal in market, seal
            market = market.replace(seal, extra + seal, 1)
        query(reference)
        security = load_market(query, market, security, manifest)
        if security:
            query(security)
        assert (
            query(
                f"SELECT state FROM market_data.revisions WHERE(catalog_id,id)=('{catalog}','{revision}');"
            )
            == "sealed"
        )
        recorded = _definition(query, catalog, revision)
        assert f'"fixing_policy": "{RELEASED}"' in recorded, recorded
        # Before the migration the anchor policy is not a value a definition can name.
        _refused(lambda: _draft_with(query, manifest, ANCHORED), CONSTRAINT)
        # A constraint changed locally is refused, not replaced.
        changed = (
            f"BEGIN;ALTER TABLE market_data.fx_curves DROP CONSTRAINT {CONSTRAINT};"
            f"ALTER TABLE market_data.fx_curves ADD CONSTRAINT {CONSTRAINT} CHECK(fixing_policy IN('{RELEASED}','local'));"
        )
        body = migration.read_text().split("BEGIN;", 1)[1].rsplit("COMMIT;", 1)[0]
        _refused(
            lambda: query(changed + body + "ROLLBACK;"),
            "fx_cash_fixing_policy: unexpected fixing policy constraint",
        )
        retained.update(manifest=manifest, recorded=recorded)

    def after(query: Query, _: dict[str, Any]) -> None:
        manifest = retained["manifest"]
        catalog, sealed = manifest["catalogId"], manifest["revisionId"]
        assert _definition(query, catalog, sealed) == retained["recorded"], (
            "The migration changed a sealed FX curve definition."
        )
        # A sealed definition keeps the policy it was sealed with.
        _refused(
            lambda: query(
                f"UPDATE market_data.fx_curves SET fixing_policy='{ANCHORED}' "
                f"WHERE(catalog_id,revision_id,code)=('{catalog}','{sealed}','{CODE}');"
            ),
            "Market definitions are immutable",
        )
        assert _definition(query, catalog, sealed) == retained["recorded"]
        # A new definition revision names either supported policy and nothing else.
        for policy in (ANCHORED, RELEASED):
            draft = _draft_with(query, manifest, policy)
            query(
                f"UPDATE market_data.revisions SET state='sealed' WHERE(catalog_id,id)=('{catalog}','{draft}');"
            )
            assert f'"fixing_policy": "{policy}"' in _definition(query, catalog, draft)
        _refused(
            lambda: _draft_with(query, manifest, "fx_scheduled_final_mid_v3"),
            CONSTRAINT,
        )
        print(
            "PASS 0545 D541 populated upgrade (D587): a sealed released-bundle FX curve definition is unchanged and "
            "cannot be edited to the anchor policy; a new definition revision names either supported fixing policy "
            "and seals; any other value and a locally changed constraint are refused",
            flush=True,
        )

    main(
        checks=after,
        before_migration=before,
        fixture_factory=lambda _root: ("", "", "", {}),
        through_migration="0545",
    )


if __name__ == "__main__":
    qualification()
