"""Reusable server-side Trade Query Builder (D580) checks against a disposable preview."""

from collections.abc import Callable, Sequence
from typing import Protocol
from uuid import uuid4

from preview_fixture import futures_brokers, trade_booking


class _PreviewSession(Protocol):
    def call(
        self,
        path: str,
        body: object = None,
        *,
        expected: int = 200,
    ) -> dict[str, object]: ...


type _QueryFn = Callable[[str], str]


def _as_dict(value: object) -> dict[str, object]:
    if not isinstance(value, dict):
        raise TypeError(f"Expected dict, got {type(value).__name__}: {value!r}")
    return value


def _as_list(value: object) -> list[object]:
    if not isinstance(value, list):
        raise TypeError(f"Expected list, got {type(value).__name__}: {value!r}")
    return value


def _as_int(value: object) -> int:
    if isinstance(value, bool) or not isinstance(value, int):
        raise TypeError(f"Expected int, got {type(value).__name__}: {value!r}")
    return value


def _as_str(value: object) -> str:
    if not isinstance(value, str):
        raise TypeError(f"Expected str, got {type(value).__name__}: {value!r}")
    return value


def _context(snapshot_id: str, *, context_id: str | None = None) -> dict[str, object]:
    if context_id is not None:
        return {
            "snapshotId": snapshot_id,
            "convention": "trading_workspace_v1",
            "knowledgeMode": "retained",
            "contextId": context_id,
        }
    return {
        "snapshotId": snapshot_id,
        "convention": "trading_workspace_v1",
        "knowledgeMode": "current",
    }


def run_checks(
    url: str,
    query: _QueryFn,
    browsers: Sequence[_PreviewSession],
) -> None:
    """Exercise D580 Trade Query catalog, modular resolution, bi-temporal D375 cutoffs, D238 saved queries, RLS, and 256+ cap lift."""
    _ = url
    if len(browsers) < 2:
        raise AssertionError("check_trade_queries requires two PreviewClient sessions.")
    trader, other = browsers[0], browsers[1]
    passed = 0

    def check(label: str, ok: bool, detail: object = None) -> None:
        nonlocal passed
        if not ok:
            raise AssertionError(
                f"FAIL {label}" + (f": {detail!r}" if detail is not None else "")
            )
        passed += 1
        print(f"PASS {label}", flush=True)

    trader.call("profile", {"profile": "trader"})
    other.call("profile", {"profile": "risk"})

    # Discover working market close frames via GET /api/workspace/catalog.
    nav = trader.call("workspace/catalog")
    initial_ids = {_as_str(x) for x in _as_list(nav["initialFrameIds"])}
    frames = sorted(
        (
            _as_dict(f)
            for f in _as_list(nav["frames"])
            if _as_str(_as_dict(f)["id"]) in initial_ids
        ),
        key=lambda f: _as_str(f["at"]),
    )
    check("preview exposes at least two market close frames", len(frames) >= 2, nav)
    earlier_frame = frames[-2]
    latest_frame = frames[-1]
    snapshot_id = _as_str(latest_frame["id"])
    earlier_snapshot_id = _as_str(earlier_frame["id"])
    ctx = _context(snapshot_id)
    earlier_ctx = _context(earlier_snapshot_id)

    def _session_ctx(session: _PreviewSession) -> dict[str, object]:
        s_nav = session.call("workspace/catalog")
        s_initial = {_as_str(x) for x in _as_list(s_nav["initialFrameIds"])}
        s_frames = sorted(
            (
                _as_dict(f)
                for f in _as_list(s_nav["frames"])
                if _as_str(_as_dict(f)["id"]) in s_initial
            ),
            key=lambda f: _as_str(f["at"]),
        )
        return _context(_as_str(s_frames[-1]["id"]))

    other_ctx = _session_ctx(other)

    # 1. Authorized query catalog exposes books, portfolios, parties, commodities, currencies, and all 21 products.
    catalog = trader.call("trading/query/catalog", {"context": ctx})
    books = [_as_dict(b) for b in _as_list(catalog["books"])]
    portfolios = [_as_dict(p) for p in _as_list(catalog["portfolios"])]
    legal_entities = [_as_dict(x) for x in _as_list(catalog["legalEntities"])]
    counterparties = [_as_dict(x) for x in _as_list(catalog["counterparties"])]
    commodities = [_as_dict(x) for x in _as_list(catalog["commodities"])]
    currencies = [_as_dict(x) for x in _as_list(catalog["currencies"])]
    instrument_types = [_as_dict(x) for x in _as_list(catalog["instrumentTypes"])]
    product_codes = {_as_str(x["code"]) for x in instrument_types}
    currency_codes = {_as_str(x["code"]) for x in currencies}
    check(
        "query catalog exposes all 21 D570 product families and authorized books/parties/commodities/currencies",
        len(instrument_types) == 21
        and len(books) >= 2
        and len(portfolios) >= 1
        and len(legal_entities) >= 1
        and len(counterparties) >= 1
        and len(commodities) >= 1
        and "usd" in currency_codes
        and {
            "future",
            "financial_swap",
            "heat_rate",
            "futures_option",
            "fx_forward",
            "fx_swap",
            "ppa",
            "operating_right",
            "rec_forward",
            "heat_rate_call",
            "iso_ftr_obligation",
            "iso_ftr_option",
            "iso_arr",
            "iso_virtual",
            "physical_gas",
            "gas_storage",
            "physical_gas_park_loan",
            "physical_gas_park_custody",
            "physical_gas_transport",
            "physical_crude",
            "physical_lng",
        }.issubset(product_codes),
        {
            "count": len(instrument_types),
            "books": len(books),
            "currencies": currency_codes,
        },
    )

    # 2. Book a synthetic future in Book A at earlier_frame so bi-temporal D375 + head-first tests always have a fresh trade.
    fut_ctx = {
        "snapshotId": snapshot_id,
        "convention": "contract_lot_execution_pnl_v2",
        "knowledgeMode": "current",
    }
    fut_catalog = trader.call("futures/catalog", fut_ctx)
    fut_contracts = [_as_dict(c) for c in _as_list(fut_catalog["contracts"])]
    contract = next(
        (c for c in fut_contracts if c.get("deliveryFrom") == "2021-01-01"),
        fut_contracts[0],
    )
    book_a = _as_str(books[0]["id"])
    book_b = _as_str(books[1]["id"])
    parties_payload = trade_booking()
    booking = {
        "operationId": str(uuid4()),
        **fut_ctx,
        "snapshotId": earlier_snapshot_id,
        **parties_payload,
        **futures_brokers(parties_payload),
        "bookId": book_a,
        "curve": contract["curve"],
        "contractId": contract["id"],
        "definitionRevisionId": contract["definitionRevisionId"],
        "lots": "1",
        "executionPrice": "2.9",
    }
    booked = trader.call("futures/book", booking)
    booked_trade_id = _as_str(booked["tradeId"])

    # Capture pre-amendment D375 knowledge context on latest_frame.
    pre_book_a = trader.call(
        "trading/query/preview",
        {
            "context": ctx,
            "query": {
                "version": 1,
                "mode": "query",
                "scope": {"bookIds": [book_a]},
                "filters": {"instrumentTypes": ["future"]},
            },
            "offset": 0,
            "limit": 100,
        },
    )
    pre_context_id = _as_str(_as_dict(pre_book_a["context"])["contextId"])
    pre_a_trades = {
        _as_str(_as_dict(t)["tradeId"]): _as_dict(t)
        for t in _as_list(pre_book_a["trades"])
    }
    check(
        "freshly booked future appears in Book A query at revision 1 with TR- reference",
        booked_trade_id in pre_a_trades
        and _as_int(pre_a_trades[booked_trade_id]["revision"]) == 1
        and _as_str(pre_a_trades[booked_trade_id]["tradeReference"]).startswith("TR-"),
        pre_a_trades.get(booked_trade_id),
    )

    # Amend the synthetic future from Book A to Book B effective at latest_frame.
    amendment = {
        **booking,
        "operationId": str(uuid4()),
        "snapshotId": snapshot_id,
        "tradeId": booked_trade_id,
        "expectedRevision": 1,
        "effectiveAt": latest_frame["at"],
        "reason": "Synthetic trade query bi-temporal book transfer",
        "amendmentConvention": "unprocessed_futures_booking_amendment_v1",
        "bookId": book_b,
        "lots": "2",
        "executionPrice": "2.95",
    }
    amended = trader.call("futures/amend", amendment)
    check(
        "synthetic future amended cleanly to Book B at revision 2",
        _as_int(amended["revision"]) == 2,
        amended,
    )

    # 3. Bi-temporal head-first resolution & D375 historical cutoff verification.
    post_book_a = trader.call(
        "trading/query/preview",
        {
            "context": ctx,
            "query": {
                "version": 1,
                "mode": "query",
                "scope": {"bookIds": [book_a]},
                "filters": {"instrumentTypes": ["future"]},
            },
            "offset": 0,
            "limit": 100,
        },
    )
    post_book_b = trader.call(
        "trading/query/preview",
        {
            "context": ctx,
            "query": {
                "version": 1,
                "mode": "query",
                "scope": {"bookIds": [book_b]},
                "filters": {"instrumentTypes": ["future"]},
            },
            "offset": 0,
            "limit": 100,
        },
    )
    retained_ctx = _context(snapshot_id, context_id=pre_context_id)
    retained_book_a = trader.call(
        "trading/query/preview",
        {
            "context": retained_ctx,
            "query": {
                "version": 1,
                "mode": "query",
                "scope": {"bookIds": [book_a]},
                "filters": {"instrumentTypes": ["future"]},
            },
            "offset": 0,
            "limit": 100,
        },
    )
    retained_book_b = trader.call(
        "trading/query/preview",
        {
            "context": retained_ctx,
            "query": {
                "version": 1,
                "mode": "query",
                "scope": {"bookIds": [book_b]},
                "filters": {"instrumentTypes": ["future"]},
            },
            "offset": 0,
            "limit": 100,
        },
    )
    earlier_book_a = trader.call(
        "trading/query/preview",
        {
            "context": earlier_ctx,
            "query": {
                "version": 1,
                "mode": "query",
                "scope": {"bookIds": [book_a]},
                "filters": {"instrumentTypes": ["future"]},
            },
            "offset": 0,
            "limit": 100,
        },
    )
    post_a_ids = {
        _as_str(_as_dict(t)["tradeId"]) for t in _as_list(post_book_a["trades"])
    }
    post_b_by_id = {
        _as_str(_as_dict(t)["tradeId"]): _as_dict(t)
        for t in _as_list(post_book_b["trades"])
    }
    ret_a_by_id = {
        _as_str(_as_dict(t)["tradeId"]): _as_dict(t)
        for t in _as_list(retained_book_a["trades"])
    }
    ret_b_ids = {
        _as_str(_as_dict(t)["tradeId"]) for t in _as_list(retained_book_b["trades"])
    }
    early_a_by_id = {
        _as_str(_as_dict(t)["tradeId"]): _as_dict(t)
        for t in _as_list(earlier_book_a["trades"])
    }
    check(
        "bi-temporal head-first resolution & D375 cutoff: current moves trade to Book B rev 2; retained cutoff & earlier effective date preserve Book A rev 1",
        booked_trade_id not in post_a_ids
        and booked_trade_id in post_b_by_id
        and _as_int(post_b_by_id[booked_trade_id]["revision"]) == 2
        and post_book_a["resolvedSetSha256"] != pre_book_a["resolvedSetSha256"]
        and booked_trade_id in ret_a_by_id
        and _as_int(ret_a_by_id[booked_trade_id]["revision"]) == 1
        and booked_trade_id not in ret_b_ids
        and retained_book_a["resolvedSetSha256"] == pre_book_a["resolvedSetSha256"]
        and booked_trade_id in early_a_by_id
        and _as_int(early_a_by_id[booked_trade_id]["revision"]) == 1,
        {
            "post_a": booked_trade_id in post_a_ids,
            "post_b": post_b_by_id.get(booked_trade_id),
            "ret_a": ret_a_by_id.get(booked_trade_id),
            "ret_b": booked_trade_id in ret_b_ids,
            "early_a": early_a_by_id.get(booked_trade_id),
        },
    )

    # 4. Whole-book preview matches trades with identical canonical digest for omitted vs empty filters.
    whole_omitted = trader.call(
        "trading/query/preview",
        {
            "context": ctx,
            "query": {"version": 1, "mode": "query"},
            "offset": 0,
            "limit": 50,
        },
    )
    whole_empty = trader.call(
        "trading/query/preview",
        {
            "context": ctx,
            "query": {"version": 1, "mode": "query", "filters": {}},
            "offset": 0,
            "limit": 50,
        },
    )
    total_trades = _as_int(whole_omitted["totalTrades"])
    trades = [_as_dict(t) for t in _as_list(whole_omitted["trades"])]
    check(
        "whole-book query resolves trades with identical digest for omitted vs empty filters",
        total_trades >= 1
        and len(trades) >= 1
        and whole_omitted["isWholeBookScope"] is True
        and whole_empty["isWholeBookScope"] is True
        and whole_omitted["predicateDigest"] == whole_empty["predicateDigest"]
        and whole_omitted["resolvedSetSha256"] == whole_empty["resolvedSetSha256"],
        {
            "total": total_trades,
            "d1": whole_omitted["predicateDigest"],
            "d2": whole_empty["predicateDigest"],
        },
    )

    # 5. Pagination works cleanly when limit < totalTrades.
    if total_trades > 1:
        page1 = trader.call(
            "trading/query/preview",
            {
                "context": ctx,
                "query": {"version": 1, "mode": "query"},
                "offset": 0,
                "limit": 1,
            },
        )
        page2 = trader.call(
            "trading/query/preview",
            {
                "context": ctx,
                "query": {"version": 1, "mode": "query"},
                "offset": 1,
                "limit": 1,
            },
        )
        p1_id = _as_str(_as_dict(_as_list(page1["trades"])[0])["tradeId"])
        p2_id = _as_str(_as_dict(_as_list(page2["trades"])[0])["tradeId"])
        check(
            "query preview pagination advances cleanly with stable resolvedSetSha256",
            page1["nextOffset"] == 1
            and p1_id != p2_id
            and page1["resolvedSetSha256"] == page2["resolvedSetSha256"],
            {"p1": p1_id, "p2": p2_id},
        )

    # 6. Filtered query by instrumentTypes, canonical lowercase currencies, and reordered array digest parity.
    sample = post_b_by_id[booked_trade_id]
    sample_id = _as_str(sample["tradeId"])
    sample_book = _as_str(sample["bookId"])
    sample_product = _as_str(sample["product"])
    sample_currencies = [_as_str(c) for c in _as_list(sample["currencies"])]
    filtered_a = trader.call(
        "trading/query/preview",
        {
            "context": ctx,
            "query": {
                "version": 1,
                "mode": "query",
                "scope": {"bookIds": [sample_book]},
                "filters": {
                    "instrumentTypes": [sample_product],
                    "currencies": sample_currencies or ["usd"],
                    "lifecycleStatuses": ["terminated", "active"],
                },
            },
            "offset": 0,
            "limit": 50,
        },
    )
    filtered_b = trader.call(
        "trading/query/preview",
        {
            "context": ctx,
            "query": {
                "version": 1,
                "mode": "query",
                "scope": {"bookIds": [sample_book]},
                "filters": {
                    "instrumentTypes": [sample_product],
                    "currencies": sample_currencies or ["usd"],
                    "lifecycleStatuses": ["active", "terminated"],
                },
            },
            "offset": 0,
            "limit": 50,
        },
    )
    filtered_ids = {
        _as_str(_as_dict(t)["tradeId"]) for t in _as_list(filtered_a["trades"])
    }
    check(
        "attribute-filtered query (product + canonical currency + lifecycle) sets isWholeBookScope=false and canonicalizes predicateDigest",
        filtered_a["isWholeBookScope"] is False
        and sample_id in filtered_ids
        and filtered_a["predicateDigest"] == filtered_b["predicateDigest"]
        and filtered_a["resolvedSetSha256"] == filtered_b["resolvedSetSha256"],
        {
            "sample_id": sample_id,
            "currencies": sample_currencies,
            "matched": len(filtered_ids),
        },
    )

    # 6b. Half-open DB delivery bounds normalize to inclusive last delivery day (Finding #7):
    # January 2021 contract (DB [2021-01-01, 2021-02-01)) must project 2021-01-01..2021-01-31,
    # match Jan contained_within/ends_between, and NOT falsely overlap Feb 2021.
    if contract.get("deliveryFrom") == "2021-01-01":
        jan_contained = trader.call(
            "trading/query/preview",
            {
                "context": ctx,
                "query": {
                    "version": 1,
                    "mode": "query",
                    "scope": {"bookIds": [sample_book]},
                    "filters": {
                        "deliveryWindow": {
                            "op": "contained_within",
                            "from": "2021-01-01",
                            "to": "2021-01-31",
                        }
                    },
                },
                "offset": 0,
                "limit": 100,
            },
        )
        feb_overlaps = trader.call(
            "trading/query/preview",
            {
                "context": ctx,
                "query": {
                    "version": 1,
                    "mode": "query",
                    "scope": {"bookIds": [sample_book]},
                    "filters": {
                        "deliveryWindow": {
                            "op": "overlaps",
                            "from": "2021-02-01",
                            "to": "2021-02-28",
                        }
                    },
                },
                "offset": 0,
                "limit": 100,
            },
        )
        jan_ids = {
            _as_str(_as_dict(t)["tradeId"]) for t in _as_list(jan_contained["trades"])
        }
        feb_ids = {
            _as_str(_as_dict(t)["tradeId"]) for t in _as_list(feb_overlaps["trades"])
        }
        check(
            "half-open DB delivery_to normalizes to inclusive last delivery day without next-month false overlap",
            sample.get("deliveryFrom") == "2021-01-01"
            and sample.get("deliveryTo") == "2021-01-31"
            and sample_id in jan_ids
            and sample_id not in feb_ids,
            {
                "deliveryFrom": sample.get("deliveryFrom"),
                "deliveryTo": sample.get("deliveryTo"),
                "in_jan": sample_id in jan_ids,
                "in_feb": sample_id in feb_ids,
            },
        )

    # 7. Non-matching filter returns 0 trades honestly (never silently widens to whole books).
    empty_match = trader.call(
        "trading/query/preview",
        {
            "context": ctx,
            "query": {
                "version": 1,
                "mode": "query",
                "filters": {"lifecycleStatuses": ["closed"]},
            },
            "offset": 0,
            "limit": 50,
        },
    )
    check(
        "unmatched filter returns 0 trades honestly without widening",
        _as_int(empty_match["totalTrades"]) == 0
        and len(_as_list(empty_match["trades"])) == 0,
        empty_match,
    )

    # 8. Multi-commodity all_in vs any_in on seeded heat_rate swap trades (when present).
    by_product = _as_dict(whole_omitted["byProduct"])
    if _as_int(by_product.get("heat_rate", 0)) > 0:
        hr_trade = next(t for t in trades if t["product"] == "heat_rate")
        hr_comms = [_as_str(c) for c in _as_list(hr_trade["commodities"])]
        if len(hr_comms) >= 2:
            all_in_res = trader.call(
                "trading/query/preview",
                {
                    "context": ctx,
                    "query": {
                        "version": 1,
                        "mode": "query",
                        "filters": {
                            "commodities": {"op": "all_in", "codes": hr_comms[:2]}
                        },
                    },
                    "offset": 0,
                    "limit": 50,
                },
            )
            all_in_products = {
                _as_str(_as_dict(t)["product"]) for t in _as_list(all_in_res["trades"])
            }
            check(
                "commodities.all_in matches multi-commodity heat_rate trades and excludes single-commodity futures",
                _as_int(all_in_res["totalTrades"]) >= 1
                and "heat_rate" in all_in_products
                and "future" not in all_in_products,
                all_in_products,
            )

    # 9. Explicit trade list mode resolves exact trades and refuses unavailable trade UUIDs.
    explicit_ok = trader.call(
        "trading/query/preview",
        {
            "context": ctx,
            "query": {
                "version": 1,
                "mode": "explicit_trades",
                "tradeIds": [sample_id],
            },
            "offset": 0,
            "limit": 10,
        },
    )
    explicit_missing = trader.call(
        "trading/query/preview",
        {
            "context": ctx,
            "query": {
                "version": 1,
                "mode": "explicit_trades",
                "tradeIds": [str(uuid4())],
            },
            "offset": 0,
            "limit": 10,
        },
        expected=422,
    )
    check(
        "explicit_trades mode resolves exact trade list and refuses unknown trade IDs (422)",
        explicit_ok["isWholeBookScope"] is False
        and _as_int(explicit_ok["totalTrades"]) == 1
        and explicit_missing.get("code") == "trade_query_unavailable_trade",
        {"ok": explicit_ok["totalTrades"], "missing": explicit_missing},
    )

    # 10. D294 zero-silent-widening: unknown book, counterparty, commodity, and currency refuse with 422.
    bad_book = trader.call(
        "trading/query/preview",
        {
            "context": ctx,
            "query": {
                "version": 1,
                "mode": "query",
                "scope": {"bookIds": [str(uuid4())]},
            },
            "offset": 0,
            "limit": 10,
        },
        expected=422,
    )
    bad_cp = trader.call(
        "trading/query/preview",
        {
            "context": ctx,
            "query": {
                "version": 1,
                "mode": "query",
                "filters": {"counterpartyIds": [str(uuid4())]},
            },
            "offset": 0,
            "limit": 10,
        },
        expected=422,
    )
    bad_comm = trader.call(
        "trading/query/preview",
        {
            "context": ctx,
            "query": {
                "version": 1,
                "mode": "query",
                "filters": {
                    "commodities": {"op": "any_in", "codes": ["nonexistent_comm_xyz"]}
                },
            },
            "offset": 0,
            "limit": 10,
        },
        expected=422,
    )
    bad_curr = trader.call(
        "trading/query/preview",
        {
            "context": ctx,
            "query": {
                "version": 1,
                "mode": "query",
                "filters": {"currencies": ["zzz"]},
            },
            "offset": 0,
            "limit": 10,
        },
        expected=422,
    )
    upper_curr = trader.call(
        "trading/query/preview",
        {
            "context": ctx,
            "query": {
                "version": 1,
                "mode": "query",
                "filters": {"currencies": ["USD"]},
            },
            "offset": 0,
            "limit": 10,
        },
        expected=422,
    )
    check(
        "unavailable book, counterparty, commodity, and currency selectors refuse explicitly (D294)",
        bad_book.get("code") == "trade_query_unavailable_selector"
        and bad_cp.get("code") == "trade_query_unavailable_selector"
        and bad_comm.get("code") == "trade_query_unavailable_selector"
        and bad_curr.get("code") == "trade_query_unavailable_selector"
        and upper_curr.get("code") == "trade_query_invalid",
        {
            "book": bad_book,
            "cp": bad_cp,
            "comm": bad_comm,
            "curr": bad_curr,
            "upper": upper_curr,
        },
    )

    # 11. Owner Decision #6 + ReadTradeParties gating: revoke ReadGasOwnedHoldings, ReadGasOperations, and ReadTradeParties
    # on risk role temporarily; verify omittedProducts, 403 explicit product refusal, and empty party directory.
    sample_cp_id = _as_str(counterparties[0]["id"])
    removed_perms = [
        p
        for p in query(
            "WITH removed AS ("
            " DELETE FROM security.role_permissions rp"
            " USING security.roles r"
            " WHERE rp.role_id = r.id AND r.code = 'risk_analyst'"
            "  AND rp.permission IN ('ReadGasOwnedHoldings', 'ReadGasOperations', 'ReadTradeParties')"
            " RETURNING rp.permission"
            ") SELECT permission FROM removed ORDER BY permission;"
        ).splitlines()
        if p
    ]
    try:
        restricted_cat = other.call("trading/query/catalog", {"context": other_ctx})
        cross = other.call(
            "trading/query/preview",
            {
                "context": other_ctx,
                "query": {"version": 1, "mode": "query"},
                "offset": 0,
                "limit": 10,
            },
        )
        omitted_codes = {
            _as_str(_as_dict(o)["product"]) for o in _as_list(cross["omittedProducts"])
        }
        explicit_denied = other.call(
            "trading/query/preview",
            {
                "context": other_ctx,
                "query": {
                    "version": 1,
                    "mode": "query",
                    "filters": {"instrumentTypes": ["physical_gas_park_loan"]},
                },
                "offset": 0,
                "limit": 10,
            },
            expected=403,
        )
        save_denied = other.call(
            "trading/queries/save",
            {
                "requestId": str(uuid4()),
                "definition": {
                    "version": 1,
                    "name": "Unauthorized Gas Park Loan",
                    "query": {
                        "version": 1,
                        "mode": "query",
                        "filters": {"instrumentTypes": ["physical_gas_park_loan"]},
                    },
                },
            },
            expected=403,
        )
        party_filter_refused = other.call(
            "trading/query/preview",
            {
                "context": other_ctx,
                "query": {
                    "version": 1,
                    "mode": "query",
                    "filters": {"counterpartyIds": [sample_cp_id]},
                },
                "offset": 0,
                "limit": 10,
            },
            expected=422,
        )
        cross_rows = [_as_dict(r) for r in _as_list(cross["trades"])]
        party_ids_hidden = len(cross_rows) > 0 and all(
            r.get("legalEntityId") is None
            and r.get("legalEntity") is None
            and r.get("counterpartyId") is None
            and r.get("counterparty") is None
            for r in cross_rows
        )
        check(
            "Decision #6 & ReadTradeParties: unauthorized gas products omitted with notice (explicit 403), party directory & preview UUIDs hidden without ReadTradeParties",
            {"physical_gas_park_loan", "physical_gas_park_custody"}.issubset(
                omitted_codes
            )
            and explicit_denied.get("code") == "trade_query_product_denied"
            and save_denied.get("code") == "trade_query_product_denied"
            and _as_list(restricted_cat["legalEntities"]) == []
            and _as_list(restricted_cat["counterparties"]) == []
            and party_ids_hidden
            and party_filter_refused.get("code") == "trade_query_unavailable_selector",
            {
                "omitted": omitted_codes,
                "denied": explicit_denied,
                "save": save_denied,
                "party": party_filter_refused,
                "party_ids_hidden": party_ids_hidden,
            },
        )
    finally:
        if removed_perms:
            values = ", ".join(f"('{perm}')" for perm in removed_perms)
            query(
                "INSERT INTO security.role_permissions(role_id, permission)"
                f" SELECT r.id, p.perm FROM security.roles r CROSS JOIN (VALUES {values}) p(perm)"
                " WHERE r.code = 'risk_analyst'"
                " ON CONFLICT DO NOTHING;"
            )

    # 12. Saved trade queries: create, D238 replay, conflict, duplicate name, optimistic update, RLS, delete, and 50-query cap.
    initial_saved = trader.call("trading/queries/catalog")
    check(
        "saved trade queries catalog starts empty for trader",
        _as_list(initial_saved["queries"]) == [],
        initial_saved,
    )

    save_req_id = str(uuid4())
    def_v1 = {
        "version": 1,
        "name": "Power & Futures Core",
        "description": "Synthetic power and futures scope",
        "query": {
            "version": 1,
            "mode": "query",
            "scope": {"bookIds": [sample_book]},
            "filters": {"instrumentTypes": [sample_product]},
        },
    }
    saved = trader.call(
        "trading/queries/save",
        {"requestId": save_req_id, "definition": def_v1},
    )
    replayed = trader.call(
        "trading/queries/save",
        {"requestId": save_req_id, "definition": def_v1},
    )
    check(
        "saving a trade query persists and replays identically by request id (D238)",
        saved["id"] == replayed["id"]
        and saved["version"] == replayed["version"]
        and saved["predicateDigest"] == replayed["predicateDigest"],
        {"saved": saved, "replayed": replayed},
    )

    req_conflict = trader.call(
        "trading/queries/save",
        {
            "requestId": save_req_id,
            "definition": {**def_v1, "name": "Different Name"},
        },
        expected=409,
    )
    dup_name = trader.call(
        "trading/queries/save",
        {
            "requestId": str(uuid4()),
            "definition": {**def_v1, "name": "power & futures core"},
        },
        expected=409,
    )
    check(
        "reused request id with different body and case-insensitive duplicate names refuse with 409",
        req_conflict.get("code") == "trade_query_request_conflict"
        and dup_name.get("code") == "trade_query_name_conflict",
        {"req": req_conflict, "dup": dup_name},
    )

    saved_id = _as_str(saved["id"])
    saved_version = _as_str(saved["version"])

    # Cross-user RLS: other user sees none of trader's saved queries and cannot overwrite or delete them.
    other_saved = other.call("trading/queries/catalog")
    other_del = other.call(
        "trading/queries/delete",
        {
            "requestId": str(uuid4()),
            "id": saved_id,
            "expectedVersion": saved_version,
        },
        expected=409,
    )
    check(
        "cross-user RLS isolates saved trade queries completely",
        _as_list(other_saved["queries"]) == []
        and other_del.get("code") == "trade_query_conflict",
        {"other": other_saved, "del": other_del},
    )

    # Stale expectedVersion refuses 409; exact expectedVersion updates version cleanly.
    stale = trader.call(
        "trading/queries/save",
        {
            "requestId": str(uuid4()),
            "id": saved_id,
            "expectedVersion": str(uuid4()),
            "definition": def_v1,
        },
        expected=409,
    )
    updated = trader.call(
        "trading/queries/save",
        {
            "requestId": str(uuid4()),
            "id": saved_id,
            "expectedVersion": saved_version,
            "definition": {**def_v1, "name": "Power & Futures Core v2"},
        },
    )
    updated_version = _as_str(updated["version"])
    check(
        "stale expectedVersion refuses 409 and exact expectedVersion advances version cleanly",
        stale.get("code") == "trade_query_conflict"
        and updated_version != saved_version
        and updated["name"] == "Power & Futures Core v2",
        {"stale": stale, "updated": updated},
    )

    # Delete + D238 delete replay.
    del_req_id = str(uuid4())
    deleted = trader.call(
        "trading/queries/delete",
        {
            "requestId": del_req_id,
            "id": saved_id,
            "expectedVersion": updated_version,
        },
    )
    del_replayed = trader.call(
        "trading/queries/delete",
        {
            "requestId": del_req_id,
            "id": saved_id,
            "expectedVersion": updated_version,
        },
    )
    check(
        "deleting a saved trade query succeeds and replays identically by request id",
        deleted["deletedId"] == saved_id
        and del_replayed["deletedId"] == saved_id
        and _as_list(trader.call("trading/queries/catalog")["queries"]) == [],
        {"deleted": deleted, "replayed": del_replayed},
    )

    # 50-query per-account limit enforced with 422 trade_query_limit, then cleaned up completely.
    created_batch: list[tuple[str, str]] = []
    try:
        for i in range(50):
            row = trader.call(
                "trading/queries/save",
                {
                    "requestId": str(uuid4()),
                    "definition": {
                        "version": 1,
                        "name": f"Batch Query {i + 1:02d}",
                        "query": {"version": 1, "mode": "query"},
                    },
                },
            )
            created_batch.append((_as_str(row["id"]), _as_str(row["version"])))
        over_limit = trader.call(
            "trading/queries/save",
            {
                "requestId": str(uuid4()),
                "definition": {
                    "version": 1,
                    "name": "Batch Query 51",
                    "query": {"version": 1, "mode": "query"},
                },
            },
            expected=422,
        )
        check(
            "51st saved trade query refuses with 422 trade_query_limit",
            over_limit.get("code") == "trade_query_limit",
            over_limit,
        )
    finally:
        for qid, qver in created_batch:
            trader.call(
                "trading/queries/delete",
                {"requestId": str(uuid4()), "id": qid, "expectedVersion": qver},
            )

    # 13. Database security invariants: forced RLS, immutability trigger, D542 official views,
    # zero unbound identity rows, and lifted 256-trade SQL caps (>256 UUIDs accepted).
    forced_rls = query(
        "SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid = c.relnamespace"
        " WHERE n.nspname = 'presentation'"
        "  AND c.relname IN ('trade_queries', 'trade_query_requests')"
        "  AND c.relrowsecurity AND c.relforcerowsecurity;"
    ).strip()
    imm_trigger = query(
        "SELECT count(*) FROM pg_trigger t JOIN pg_class c ON c.oid = t.tgrelid"
        " JOIN pg_namespace n ON n.oid = c.relnamespace"
        " WHERE n.nspname = 'presentation' AND c.relname = 'trade_query_requests'"
        "  AND t.tgname = 'immutable_trade_query_requests' AND NOT t.tgisinternal;"
    ).strip()
    unbound_identity = query(
        "SELECT count(*) FROM security.trade_query_identity();"
    ).strip()
    check(
        "forced RLS, immutability trigger, and zero unbound security.trade_query_identity() rows hold",
        forced_rls == "2" and imm_trigger == "1" and unbound_identity == "0",
        {"rls": forced_rls, "trigger": imm_trigger, "unbound": unbound_identity},
    )

    # D542 & Finding #1 check: all 5 candidate functions are SECURITY DEFINER owned by openetrm_security_owner,
    # read official trading.* views only, and do NOT grant EXECUTE to openetrm_risk_worker.
    definer_ok = query(
        "SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace"
        " WHERE n.nspname = 'security'"
        "  AND p.proname IN ("
        "   'core_trade_query_candidates', 'power_trade_query_candidates',"
        "   'gas_trade_query_candidates', 'crude_trade_query_candidates',"
        "   'lng_trade_query_candidates'"
        "  )"
        "  AND p.prosecdef"
        "  AND pg_get_userbyid(p.proowner) = 'openetrm_security_owner'"
        "  AND pg_get_functiondef(p.oid) NOT ILIKE '%trading_ledger%'"
        "  AND NOT has_function_privilege('openetrm_risk_worker', p.oid, 'EXECUTE');"
    ).strip()
    check(
        "all 5 D570 candidate functions are runtime-only SECURITY DEFINER owned by openetrm_security_owner reading official views only (D542)",
        definer_ok == "5",
        definer_ok,
    )

    # Finding #11: oversized (>24,000 byte) saved trade query definition refuses cleanly with 422 before lock/DB JSONB parse.
    oversized = trader.call(
        "trading/queries/save",
        {
            "requestId": str(uuid4()),
            "definition": {
                "version": 1,
                "name": "Oversized Query",
                "query": {
                    "version": 1,
                    "mode": "explicit_trades",
                    "tradeIds": [str(uuid4()) for _ in range(700)],
                },
            },
        },
        expected=422,
    )
    check(
        "oversized (>24,000 byte) saved trade query definition refuses cleanly with 422 trade_query_invalid",
        oversized.get("code") == "trade_query_invalid",
        oversized,
    )

    # Finding #6: historical mode refuses saved trade query writes (save & delete) with 422 historical_read_only
    # while still allowing read-only catalog inspection.
    other.call(
        "market/context",
        {
            "effectiveOn": _as_str(latest_frame["at"])[:10],
            "mode": "current",
            "selection": "latest_correction",
        },
    )
    try:
        hist_catalog = other.call("trading/queries/catalog")
        hist_save = other.call(
            "trading/queries/save",
            {
                "requestId": str(uuid4()),
                "definition": {
                    "version": 1,
                    "name": "Historical Write Blocked",
                    "query": {"version": 1, "mode": "query"},
                },
            },
            expected=422,
        )
        hist_del = other.call(
            "trading/queries/delete",
            {
                "requestId": str(uuid4()),
                "id": str(uuid4()),
                "expectedVersion": str(uuid4()),
            },
            expected=422,
        )
        check(
            "historical mode refuses saved query save/delete with 422 historical_read_only while keeping catalog readable",
            isinstance(hist_catalog.get("queries"), list)
            and hist_save.get("code") == "historical_read_only"
            and hist_del.get("code") == "historical_read_only",
            {"save": hist_save, "delete": hist_del},
        )
    finally:
        other.call("market/current", {})

    # Lifted 256-trade cap check: verify all 15 upgraded scope functions enforce 100,000 rather than 256.
    lifted_count = query(
        "SELECT count(*) FROM pg_proc p JOIN pg_namespace n ON n.oid = p.pronamespace"
        " WHERE n.nspname = 'security'"
        "  AND p.proname IN ("
        "   'fx_trade_position_scope', 'gas_position_scope', 'gas_storage_position_scope',"
        "   'risk_gas_park_loan_trade_heads', 'risk_gas_park_custody_trade_heads',"
        "   'crude_position_scope', 'lng_position_scope', 'risk_ppa_trade_heads',"
        "   'operating_position_scope', 'rec_forward_position_scope',"
        "   'heat_rate_call_position_scope', 'iso_ftr_position_scope',"
        "   'iso_ftr_option_position_scope', 'iso_arr_position_scope',"
        "   'iso_virtual_position_scope'"
        "  )"
        "  AND pg_get_functiondef(p.oid) LIKE '%cardinality(trades) NOT BETWEEN 1 AND 100000%'"
        "  AND pg_get_functiondef(p.oid) NOT LIKE '%cardinality(trades) NOT BETWEEN 1 AND 256%';"
    ).strip()
    check(
        "all 15 scope/head SQL functions lifted from 256 to 100,000 trades",
        lifted_count == "15",
        lifted_count,
    )

    # Live >256-trade array test via explicit_trades preview (300 distinct UUIDs must pass all 5 SQL 1..100000 guards).
    many_ids = [sample_id] + [str(uuid4()) for _ in range(299)]
    over_256 = trader.call(
        "trading/query/preview",
        {
            "context": ctx,
            "query": {
                "version": 1,
                "mode": "explicit_trades",
                "tradeIds": many_ids,
            },
            "offset": 0,
            "limit": 10,
        },
        expected=422,
    )
    check(
        "300-trade explicit_trades array passes all 5 SQL candidate functions without hitting legacy 256 cap",
        over_256.get("code") == "trade_query_unavailable_trade",
        over_256,
    )

    # 14. Account without ReadTrades is denied (403) on both /api/trading/query/* and /api/trading/queries/*.
    other.call("profile", {"profile": "viewer"})
    viewer_ctx = _session_ctx(other)
    viewer_saved = other.call("trading/queries/catalog", expected=403)
    viewer_preview = other.call(
        "trading/query/preview",
        {
            "context": viewer_ctx,
            "query": {"version": 1, "mode": "query"},
            "offset": 0,
            "limit": 10,
        },
        expected=403,
    )
    check(
        "viewer without ReadTrades is refused (403) on saved queries and query preview",
        viewer_saved.get("code") == "access_denied"
        and viewer_preview.get("code") == "access_denied",
        {"saved": viewer_saved, "preview": viewer_preview},
    )

    # 15. Phase 2 Blotter & Position Facts TradeQuery cutover verification.
    def _blotter_view(
        q: dict[str, object],
        mode: str = "trades",
        group_by: list[str] | None = None,
        measures: list[str] | None = None,
        conv: str | None = None,
    ) -> dict[str, object]:
        return {
            "mode": mode,
            "query": q,
            "groupBy": list(group_by or []),
            "measures": list(measures or []),
            "pivotConvention": conv,
            "priceNumericalPolicy": None,
        }

    whole_q: dict[str, object] = {
        "version": 1,
        "mode": "query",
        "scope": {"portfolioIds": [], "bookIds": []},
    }
    whole_ws = _as_dict(
        trader.call(
            "trading/workspace",
            {
                "context": ctx,
                "view": _blotter_view(whole_q),
                "bookingCatalog": "directory",
                "summaries": [
                    _blotter_view(
                        whole_q,
                        mode="pivot",
                        group_by=["instrumentType"],
                        measures=["presentValue", "executionPnl", "tradeCount"],
                        conv="trading_blotter_money_totals_v1",
                    ),
                ],
            },
        )
    )
    whole_pos = _as_dict(
        trader.call(
            "trading/positions",
            {"context": ctx, "query": whole_q, "offset": 0, "limit": 64},
        )
    )
    whole_blotter = _as_dict(whole_ws["blotter"])
    whole_holdings = [_as_dict(h) for h in _as_list(whole_blotter["holdings"])]
    whole_cov = _as_dict(whole_blotter["queryCoverage"])
    whole_pos_cov = _as_dict(whole_pos["queryCoverage"])
    check(
        "Phase 2 whole-book Blotter workspace and trading/positions match counts and include queryCoverage",
        whole_pos["total"] == len(whole_holdings)
        and whole_cov["isWholeBookScope"] is True
        and whole_pos_cov["predicateDigest"] == whole_cov["predicateDigest"],
        {"pos_total": whole_pos["total"], "holdings": len(whole_holdings)},
    )

    # Filtered by instrumentType=['future'] + book_b: holdings, summaries, and positions must contain ONLY matched futures in book_b.
    fut_q: dict[str, object] = {
        "version": 1,
        "mode": "query",
        "scope": {"portfolioIds": [], "bookIds": [book_b]},
        "filters": {"instrumentTypes": ["future"]},
    }
    fut_ws = _as_dict(
        trader.call(
            "trading/workspace",
            {
                "context": ctx,
                "view": _blotter_view(fut_q),
                "bookingCatalog": "directory",
                "summaries": [
                    _blotter_view(
                        fut_q,
                        mode="pivot",
                        group_by=["instrumentType"],
                        measures=["presentValue", "executionPnl", "tradeCount"],
                        conv="trading_blotter_money_totals_v1",
                    ),
                ],
            },
        )
    )
    fut_pos = _as_dict(
        trader.call(
            "trading/positions",
            {"context": ctx, "query": fut_q, "offset": 0, "limit": 64},
        )
    )
    fut_blotter = _as_dict(fut_ws["blotter"])
    fut_holdings = [_as_dict(h) for h in _as_list(fut_blotter["holdings"])]
    fut_cov = _as_dict(fut_blotter["queryCoverage"])
    fut_summary_groups = [
        _as_dict(g)
        for g in _as_list(_as_dict(_as_list(fut_ws["summaries"])[0])["groups"])
    ]
    fut_group_trades = sum(
        g["tradeCount"] for g in fut_summary_groups if isinstance(g["tradeCount"], int)
    )
    check(
        "Phase 2 filtered Blotter workspace, summaries, and trading/positions include ONLY matched futures in Book B",
        len(fut_holdings) >= 1
        and fut_pos["total"] == len(fut_holdings)
        and all(
            h["instrumentType"] == "future" and h["bookId"] == book_b
            for h in fut_holdings
        )
        and any(h["tradeId"] == booked_trade_id for h in fut_holdings)
        and fut_cov["isWholeBookScope"] is False
        and all(g["instrumentType"] == "future" for g in fut_summary_groups)
        and fut_group_trades == len(fut_holdings),
        {"holdings": len(fut_holdings), "pos_total": fut_pos["total"], "groups": fut_summary_groups},
    )

    # Mismatched summary TradeQuery predicate must be refused with 422.
    mismatched_summary = _as_dict(
        trader.call(
            "trading/workspace",
            {
                "context": ctx,
                "view": _blotter_view(fut_q),
                "bookingCatalog": "directory",
                "summaries": [
                    _blotter_view(
                        whole_q,
                        mode="pivot",
                        group_by=["instrumentType"],
                        measures=["tradeCount"],
                        conv="trading_blotter_money_totals_v1",
                    ),
                ],
            },
            expected=422,
        )
    )
    check(
        "Phase 2 trading/workspace refuses summary view whose TradeQuery predicate differs from primary view",
        bool(mismatched_summary.get("code")),
        mismatched_summary,
    )

    # Zero-match fast path: impossible tradeDate window returns 0 holdings, 0 groups, 0 positions cleanly.
    zero_q: dict[str, object] = {
        "version": 1,
        "mode": "query",
        "scope": {"portfolioIds": [], "bookIds": []},
        "filters": {"tradeDate": {"from": "1990-01-01", "to": "1990-01-02"}},
    }
    zero_ws = _as_dict(
        trader.call(
            "trading/workspace",
            {
                "context": ctx,
                "view": _blotter_view(zero_q),
                "bookingCatalog": "directory",
                "summaries": [
                    _blotter_view(
                        zero_q,
                        mode="pivot",
                        group_by=["instrumentType"],
                        measures=["tradeCount"],
                        conv="trading_blotter_money_totals_v1",
                    ),
                ],
            },
        )
    )
    zero_pos = _as_dict(
        trader.call(
            "trading/positions",
            {"context": ctx, "query": zero_q, "offset": 0, "limit": 64},
        )
    )
    zero_blotter = _as_dict(zero_ws["blotter"])
    zero_cov = _as_dict(zero_blotter["queryCoverage"])
    check(
        "Phase 2 zero-match TradeQuery returns empty Blotter holdings, empty summary groups, and total=0 positions",
        zero_blotter["holdings"] == []
        and zero_cov["totalMatchedTrades"] == 0
        and _as_dict(_as_list(zero_ws["summaries"])[0])["groups"] == []
        and zero_pos["total"] == 0
        and zero_pos["positions"] == [],
        {"ws": zero_cov, "pos": zero_pos["total"]},
    )

    # Explicit trades mode on Blotter workspace and trading/positions returns exact single trade.
    explicit_q: dict[str, object] = {
        "version": 1,
        "mode": "explicit_trades",
        "scope": {"portfolioIds": [], "bookIds": []},
        "tradeIds": [booked_trade_id],
    }
    explicit_ws = _as_dict(
        trader.call(
            "trading/workspace",
            {
                "context": ctx,
                "view": _blotter_view(explicit_q),
                "bookingCatalog": "directory",
                "summaries": [],
            },
        )
    )
    explicit_pos = _as_dict(
        trader.call(
            "trading/positions",
            {"context": ctx, "query": explicit_q, "offset": 0, "limit": 64},
        )
    )
    explicit_holdings = [_as_dict(h) for h in _as_list(_as_dict(explicit_ws["blotter"])["holdings"])]
    explicit_positions = [_as_dict(p) for p in _as_list(explicit_pos["positions"])]
    check(
        "Phase 2 explicit_trades mode returns exact targeted trade across Blotter workspace and positions",
        len(explicit_holdings) == 1
        and explicit_holdings[0]["tradeId"] == booked_trade_id
        and explicit_pos["total"] == 1
        and explicit_positions[0]["tradeId"] == booked_trade_id,
        {"ws_count": len(explicit_holdings), "pos_total": explicit_pos["total"]},
    )

    # Legacy bookIds/portfolioIds on trading/positions and trading/blotter must be rejected (400/422) per D541.
    legacy_pos = trader.call(
        "trading/positions",
        {"context": ctx, "bookIds": [], "portfolioIds": [], "offset": 0, "limit": 10},
        expected=400,
    )
    legacy_blotter = trader.call(
        "trading/blotter",
        {
            "context": ctx,
            "view": {
                "mode": "trades",
                "bookIds": [],
                "portfolioIds": [],
                "groupBy": [],
                "measures": [],
            },
        },
        expected=400,
    )
    check(
        "Phase 2 D541 cutover rejects legacy bookIds/portfolioIds on trading/positions and trading/blotter",
        bool(legacy_pos) and bool(legacy_blotter),
        {"pos": legacy_pos, "blotter": legacy_blotter},
    )

    # Reset sessions cleanly.
    other.call("profile", {"profile": "trader"})
    print(f"{passed} trade query checks passed.", flush=True)
