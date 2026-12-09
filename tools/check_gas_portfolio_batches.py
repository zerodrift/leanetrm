"""Exact gas portfolio values across composition batches and retained cutoffs."""

from copy import deepcopy
from decimal import Decimal
from fractions import Fraction
from uuid import uuid4

from preview_client import PreviewClient, explicit_trades_query


def book_variant(
    client: PreviewClient, template: dict, index: int
) -> tuple[str, tuple[Fraction, Fraction]]:
    """Book distinct synthetic terms and derive PV and hub delta independently."""
    quantity = 1000 + 50 * index
    fee = Fraction(10 + index, 100)
    terms = deepcopy(template)
    terms["operationId"] = str(uuid4())
    terms["physicalSides"][0]["quantity"] = str(quantity)
    terms["cashSides"][0]["price"] = str(Decimal(10 + index) / 100)
    booked = client.call("gas/composition/book", terms)
    # The fixture marks are 3.20 at receipt and 3.10 at delivery; the link
    # retains 98% of the receipt. The fixed usage fee has no hub sensitivity.
    delivery = Fraction(98, 100) * quantity
    base = Fraction("3.2") * quantity - delivery * (Fraction("3.1") + fee)
    return booked["tradeId"], (base, quantity - delivery)


def assert_values(report: dict, expected: dict[str, tuple[Fraction, Fraction]]) -> None:
    """Check every position without relying on API row order or aggregate totals."""
    assert not report["excludedPositions"], report["excludedPositions"]
    inputs = report["inputs"]["positions"]
    assert len(inputs) == len(expected)
    assert {row["tradeId"] for row in inputs} == set(expected)
    assert len(report["factors"]) == 1
    positions = report["factors"][0]["positions"]
    assert len(positions) == len(expected)
    assert {row["tradeId"] for row in positions} == set(expected)
    for row in positions:
        base, delta = expected[row["tradeId"]]
        actual = {
            key: Fraction(row["values"][key])
            for key in ("base", "up", "down", "delta", "gamma")
        }
        assert actual == {
            "base": base,
            "up": base + delta / 10,
            "down": base - delta / 10,
            "delta": delta,
            "gamma": 0,
        }, (row["tradeId"], actual)


def run_checks(url: str, template: dict) -> None:
    """Cross the 32-composition boundary, then exclude a booking after the cutoff."""
    trader = PreviewClient(url)
    trader.bootstrap()
    trader.call("profile", {"profile": "trader"})
    context = {
        key: template[key] for key in ("snapshotId", "convention", "knowledgeMode")
    }
    # Obtain this client's own authority for the template's exact references.
    gas = trader.call("gas/catalog", context)
    receipt = template["physicalSides"][0]
    curve = next(
        location["valuation"]["curve"]
        for location in gas["locations"]
        if all(
            location[key] == receipt[key]
            for key in ("pipeline", "zone", "deliveryPoint", "product")
        )
    )
    expected = dict(book_variant(trader, template, index) for index in range(33))
    assert len(expected) == 33
    risk = PreviewClient(url)
    risk.bootstrap()
    risk.call("profile", {"profile": "risk"})
    shared = {**context, "convention": "trading_workspace_v1"}
    scope = {"context": shared, "query": explicit_trades_query(list(expected), book_ids=[template["bookId"]])}
    catalog = risk.call("portfolio/risk/catalog", scope, timeout=60)
    assert not catalog["excludedPositions"], catalog["excludedPositions"]
    targets = [
        target
        for target in catalog["scenarioTargets"]
        if target["kind"] == "contract"
        and target["factor"]["target"]["curve"]["code"] == curve
        and target["id"] in catalog["heldContractTargets"]
    ]
    assert len(targets) == 1, targets
    retained = {
        **shared,
        "knowledgeMode": "retained",
        "contextId": catalog["context"]["contextId"],
    }
    request = {
        **scope,
        "context": retained,
        "detail": "holdings",
        "convention": catalog["convention"],
        "numericalPolicy": catalog["numericalPolicy"],
        "pricingPolicy": catalog["pricingPolicy"],
        "stress": [],
        "bumps": [
            {
                "factor": targets[0]["factor"],
                "size": "0.1",
                "convention": catalog["bumpConvention"],
            }
        ],
    }
    first = risk.call("portfolio/risk", request, timeout=60)
    assert_values(first, expected)

    later, later_values = book_variant(trader, template, 33)
    expanded = {**expected, later: later_values}
    assert len(expanded) == 34
    replay = risk.call("portfolio/risk", request, timeout=60)
    assert_values(replay, expected)
    assert replay["factors"] == first["factors"]
    # Merely retaining the original trade filter would not prove cutoff
    # isolation: explicitly selecting the later booking must also refuse.
    expanded_query = explicit_trades_query(list(expanded), book_ids=[template["bookId"]])
    refused = risk.call(
        "portfolio/risk",
        {**request, "query": expanded_query},
        expected=422,
        timeout=60,
    )
    assert refused["code"] == "risk_trade_scope", refused
    current_scope = {**scope, "query": expanded_query}
    current = risk.call("portfolio/risk/catalog", current_scope, timeout=60)
    current_request = {
        **request,
        "query": expanded_query,
        "context": {
            **shared,
            "knowledgeMode": "retained",
            "contextId": current["context"]["contextId"],
        },
        "convention": current["convention"],
        "numericalPolicy": current["numericalPolicy"],
        "pricingPolicy": current["pricingPolicy"],
    }
    assert_values(risk.call("portfolio/risk", current_request, timeout=60), expanded)
    print(
        "PASS gas portfolio batches: 33 distinct compositions, exact per-trade PV/delta/gamma, retained cutoff excludes later booking, current 34 valued",
        flush=True,
    )
