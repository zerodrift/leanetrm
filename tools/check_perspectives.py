"""Account-owned desk perspectives against a disposable synthetic preview."""

from collections.abc import Callable, Sequence
from typing import Protocol
from uuid import uuid4


class _PreviewSession(Protocol):
    def call(
        self,
        path: str,
        body: object = None,
        *,
        expected: int = 200,
    ) -> dict[str, object]: ...


type _QueryFn = Callable[[str], str]


def _definition(
    name: str,
    *,
    base_preset: str | None = "power",
    scheduling_desk: str | None = "power",
    landing: dict[str, object] | None = None,
    groups: list[dict[str, object]] | None = None,
) -> dict[str, object]:
    resolved_groups = groups or [
        {
            "label": "Trading",
            "entries": [
                {"kind": "page", "id": "futures"},
                {"kind": "page", "id": "new-trade"},
            ],
        },
        {
            "label": "Markets",
            "entries": [
                {"kind": "page", "id": "market"},
                {"kind": "page", "id": "delivery"},
            ],
        },
    ]
    return {
        "version": 1,
        "name": name,
        "basePreset": base_preset,
        "schedulingDesk": scheduling_desk,
        "landing": landing or {"kind": "page", "target": "futures"},
        "sidebar": {"groups": resolved_groups},
    }


def _blotter_layout(name: str) -> dict[str, object]:
    return {
        "version": 6,
        "name": name,
        "sidebar": True,
        "mode": "trades",
        "rowGroup": None,
        "columns": [
            "tradeDate",
            "book",
            "market",
            "contract",
            "quantity",
            "unit",
            "presentValue",
            "currency",
        ],
        "bookIds": [],
        "portfolioIds": [],
        "groupBy": [],
        "measures": ["presentValue"],
        "query": "",
        "columnFilters": {},
        "splitBy": [],
        "grid": {"order": [], "widths": {}, "sort": []},
        "panes": {
            "layout": {
                "kind": "split",
                "direction": "row",
                "ratio": 0.7,
                "children": [
                    {"kind": "group", "tabs": ["summary", "grid"], "active": "grid"},
                    {
                        "kind": "group",
                        "tabs": ["details", "charts"],
                        "active": "details",
                    },
                ],
            },
            "collapsed": [],
        },
        "chart": {"visible": False, "measure": "presentValue", "kind": "bar"},
    }


def _as_dict(value: object) -> dict[str, object]:
    assert isinstance(value, dict)
    return value


def _as_list(value: object) -> list[object]:
    assert isinstance(value, list)
    return value


def _as_str(value: object) -> str:
    assert isinstance(value, str)
    return value


def run_checks(url: str, query: _QueryFn, browsers: Sequence[_PreviewSession]) -> None:
    """Verify account-owned perspectives, RLS isolation, D238 replay, and concurrency."""
    del url
    passed = 0

    def check(name: str, condition: bool = True) -> None:
        nonlocal passed
        assert condition, name
        passed += 1
        print("PASS " + name, flush=True)

    trader, other = browsers[0], browsers[1]
    for session in (trader, other):
        session.call("profile", {"profile": "trader"})

    def save(
        session: _PreviewSession,
        definition: dict[str, object],
        *,
        request_id: str | None = None,
        item_id: str | None = None,
        expected_version: str | None = None,
        activate: bool | None = None,
        status: int = 200,
    ) -> dict[str, object]:
        body: dict[str, object] = {
            "requestId": request_id or str(uuid4()),
            "id": item_id,
            "expectedVersion": expected_version,
            "definition": definition,
        }
        if activate is not None:
            body["activate"] = activate
        return session.call("perspectives/save", body, expected=status)

    def select(
        session: _PreviewSession,
        selected_kind: str,
        *,
        preset_code: str | None = None,
        perspective_id: str | None = None,
        request_id: str | None = None,
        status: int = 200,
    ) -> dict[str, object]:
        return session.call(
            "perspectives/select",
            {
                "requestId": request_id or str(uuid4()),
                "selectedKind": selected_kind,
                "presetCode": preset_code,
                "perspectiveId": perspective_id,
            },
            expected=status,
        )

    def delete(
        session: _PreviewSession,
        item_id: str,
        expected_version: str,
        *,
        request_id: str | None = None,
        status: int = 200,
    ) -> dict[str, object]:
        return session.call(
            "perspectives/delete",
            {
                "requestId": request_id or str(uuid4()),
                "id": item_id,
                "expectedVersion": expected_version,
            },
            expected=status,
        )

    # 1. Default state and built-in presets.
    initial = trader.call("perspectives/catalog")
    preset_codes = [_as_str(_as_dict(p)["code"]) for p in _as_list(initial["presets"])]
    check(
        "account starts on preset all with permitted presets and no personal perspectives",
        initial["selection"]
        == {
            "version": None,
            "selectedKind": "preset",
            "presetCode": "all",
            "perspectiveId": None,
        }
        and initial["perspectives"] == []
        and preset_codes[0] == "all"
        and "power" in preset_codes
        and "gas" in preset_codes
        and "crude" in preset_codes
        and "lng" in preset_codes,
    )

    # 2. Create with D238 idempotency replay and conflict detection.
    first_def = _definition("Power Focus Desk")
    create_req = str(uuid4())
    created = save(trader, first_def, request_id=create_req, activate=True)
    replayed = save(trader, first_def, request_id=create_req, activate=True)
    created_id = _as_str(created["id"])
    created_version = _as_str(created["version"])
    created_selection = _as_dict(created["selection"])
    check(
        "creating and activating a personal perspective replays identically by request id",
        created == replayed
        and created["definition"] == first_def
        and created["activated"] is True
        and created_selection["selectedKind"] == "personal"
        and created_selection["perspectiveId"] == created_id,
    )

    mismatch = save(
        trader, _definition("Different Name"), request_id=create_req, status=409
    )
    cross_op = select(
        trader, "preset", preset_code="all", request_id=create_req, status=409
    )
    check(
        "reusing a request id with a different payload or operation returns perspective_request_conflict",
        mismatch["code"] == "perspective_request_conflict"
        and cross_op["code"] == "perspective_request_conflict",
    )

    # 3. Perspective follows account into another browser session and enforces optimistic concurrency.
    other_catalog = other.call("perspectives/catalog")
    other_perspectives = _as_list(other_catalog["perspectives"])
    other_selection = _as_dict(other_catalog["selection"])
    check(
        "saved perspective and selection follow the account across browser sessions",
        len(other_perspectives) == 1
        and _as_dict(other_perspectives[0])["id"] == created_id
        and other_selection["perspectiveId"] == created_id,
    )

    updated_def = _definition(
        "Power & Risk Focus", base_preset="power", scheduling_desk="power"
    )
    stale = save(
        other,
        updated_def,
        item_id=created_id,
        expected_version=str(uuid4()),
        status=409,
    )
    dup_name = save(other, _definition("power focus desk"), status=409)
    check(
        "stale version and case-insensitive duplicate names are refused",
        stale["code"] == "perspective_conflict"
        and dup_name["code"] == "perspective_name_conflict",
    )

    updated = save(
        trader, updated_def, item_id=created_id, expected_version=created_version
    )
    updated_id = _as_str(updated["id"])
    updated_version = _as_str(updated["version"])
    check(
        "updating with exact expectedVersion advances version cleanly",
        updated_id == created_id
        and updated_version != created_version
        and _as_dict(updated["definition"])["name"] == "Power & Risk Focus",
    )

    # 4. Schema, financial-context injection, reserved names, and permission refusals.
    bad_as_of: dict[str, object] = {**first_def, "asOf": "2026-10-30"}
    bad_orphan_dock: dict[str, object] = {
        **first_def,
        "docks": [
            {
                "id": "orphan-desk",
                "name": "Orphan Desk",
                "panels": [
                    {
                        "panelId": "curves",
                        "kind": "curves",
                        "title": None,
                        "linkChannel": None,
                        "config": {"curve": None, "tab": "prices"},
                    }
                ],
                "arrangement": {
                    "layout": {"kind": "group", "tabs": ["curves"], "active": "curves"},
                    "collapsed": [],
                },
            }
        ],
    }
    bad_reserved = _definition("Power & ISO")
    bad_unauth = _definition(
        "Admin Escalation",
        landing={"kind": "page", "target": "admin"},
        groups=[{"label": "Admin", "entries": [{"kind": "page", "id": "admin"}]}],
    )
    bad_missing_view = _definition(
        "Missing Blotter View",
        landing={"kind": "blotter_view", "name": "Nonexistent View"},
        groups=[
            {
                "label": "Desk",
                "entries": [{"kind": "blotter_view", "name": "Nonexistent View"}],
            }
        ],
    )
    check(
        "extra financial keys, orphan docks, reserved names, unauthorized pages, and missing Blotter views are refused",
        all(
            save(trader, body, status=422)["code"] == "perspective_invalid"
            for body in (
                bad_as_of,
                bad_orphan_dock,
                bad_reserved,
                bad_unauth,
                bad_missing_view,
            )
        ),
    )

    # 5. Saved Blotter view pinning and explicit unavailableEntries reporting after Blotter view deletion.
    blotter_view_name = "Power Desk Synthetic View"
    saved_view = trader.call(
        "table-views/blotter",
        {"layout": _blotter_layout(blotter_view_name), "expectedVersion": None},
    )
    pinned_def = _definition(
        "Pinned Blotter Desk",
        landing={"kind": "blotter_view", "name": blotter_view_name},
        groups=[
            {
                "label": "Trading",
                "entries": [
                    {"kind": "blotter_view", "name": blotter_view_name},
                    {"kind": "page", "id": "futures"},
                ],
            }
        ],
    )
    pinned_req = str(uuid4())
    pinned = save(trader, pinned_def, request_id=pinned_req)
    pinned_id = _as_str(pinned["id"])
    pinned_version = _as_str(pinned["version"])
    trader.call(
        "table-views/blotter/delete",
        {"name": blotter_view_name, "expectedVersion": saved_view["version"]},
    )
    pinned_replay = save(trader, pinned_def, request_id=pinned_req)
    after_view_delete = trader.call("perspectives/catalog")
    pinned_after = next(
        _as_dict(p)
        for p in _as_list(after_view_delete["perspectives"])
        if _as_dict(p)["id"] == pinned_id
    )
    check(
        "deleting a pinned Blotter view flags unavailableEntries while D238 retry still replays its first outcome",
        pinned_replay == pinned
        and pinned_after["unavailableEntries"]
        == [
            {
                "kind": "blotter_view",
                "id": None,
                "name": blotter_view_name,
                "label": blotter_view_name,
                "reason": "blotter_view_missing",
            }
        ],
    )

    # 6. Deleting an active perspective atomically resets selection to preset all.
    deleted_active = delete(trader, updated_id, updated_version)
    deleted_selection = _as_dict(deleted_active["selection"])
    check(
        "deleting the active personal perspective atomically resets selection to preset all",
        deleted_active["deleted"] is True
        and deleted_selection["selectedKind"] == "preset"
        and deleted_selection["presetCode"] == "all"
        and deleted_selection["perspectiveId"] is None,
    )
    delete(trader, pinned_id, pinned_version)

    # 7. Cross-user RLS isolation (trader vs viewer).
    trader_only = save(trader, _definition("Trader Private Desk"), activate=True)
    trader_only_id = _as_str(trader_only["id"])
    trader_only_version = _as_str(trader_only["version"])
    other.call("profile", {"profile": "viewer"})
    viewer_catalog = other.call("perspectives/catalog")
    viewer_selection = _as_dict(viewer_catalog["selection"])
    check(
        "another human user sees none of the first user perspectives and cannot select or delete them",
        viewer_catalog["perspectives"] == []
        and viewer_selection["presetCode"] == "all"
        and select(other, "personal", perspective_id=trader_only_id, status=422)["code"]
        == "perspective_invalid"
        and delete(other, trader_only_id, trader_only_version, status=409)["code"]
        == "perspective_conflict",
    )

    # 8. DB-level RLS, immutability trigger, & security.perspective_identity() checks.
    forced_rls_count = query(
        "SELECT count(*) FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace "
        "WHERE n.nspname='presentation' "
        "AND c.relname IN ('perspectives','perspective_selection','perspective_requests') "
        "AND c.relrowsecurity AND c.relforcerowsecurity;"
    )
    check(
        "all perspective tables enforce forced row-level security",
        forced_rls_count == "3",
    )

    trigger_count = query(
        "SELECT count(*) FROM pg_trigger t JOIN pg_class c ON c.oid=t.tgrelid "
        "JOIN pg_namespace n ON n.oid=c.relnamespace "
        "WHERE n.nspname='presentation' AND c.relname='perspective_requests' "
        "AND t.tgname='immutable_perspective_requests' AND NOT t.tgisinternal;"
    )
    check(
        "perspective_requests enforces an immutability trigger",
        trigger_count == "1",
    )

    identity_without_context = query(
        "SELECT count(*) FROM security.perspective_identity();"
    )
    check(
        "security.perspective_identity() returns zero rows without a bound human context",
        identity_without_context == "0",
    )

    # 8b. Permission downgrade flags unavailableEntries; zero roles and disabled accounts receive 403; restore retains perspectives.
    other.call("profile", {"profile": "admin"})
    member = other.call(
        "admin/create",
        {
            "operationId": str(uuid4()),
            "login": "perspective_other",
            "name": "Synthetic Perspective User",
            "kind": "human",
            "roles": ["trader"],
        },
    )
    other.call("profile", {"profile": "perspective_other"})
    other_saved = save(other, _definition("Other Trader Desk"), activate=True)
    other_saved_id = _as_str(other_saved["id"])
    other_saved_version = _as_str(other_saved["version"])

    other.call("profile", {"profile": "admin"})
    downgraded = other.call(
        "admin/update",
        {
            "operationId": str(uuid4()),
            "id": member["id"],
            "expectedVersion": member["version"],
            "name": member["name"],
            "enabled": True,
            "roles": ["viewer"],
        },
    )
    other.call("profile", {"profile": "perspective_other"})
    downgraded_catalog = other.call("perspectives/catalog")
    downgraded_item = next(
        _as_dict(p)
        for p in _as_list(downgraded_catalog["perspectives"])
        if _as_dict(p)["id"] == other_saved_id
    )
    unavailable_ids = sorted(
        _as_str(_as_dict(u)["id"])
        for u in _as_list(downgraded_item["unavailableEntries"])
        if _as_dict(u)["reason"] == "permission_unavailable"
    )
    check(
        "downgrading roles flags revoked trading pages as permission_unavailable without widening access",
        unavailable_ids == ["futures", "new-trade"],
    )

    other.call("profile", {"profile": "admin"})
    no_roles = other.call(
        "admin/update",
        {
            "operationId": str(uuid4()),
            "id": member["id"],
            "expectedVersion": downgraded["version"],
            "name": member["name"],
            "enabled": True,
            "roles": [],
        },
    )
    other.call("profile", {"profile": "perspective_other"})
    other.call("perspectives/catalog", expected=403)
    save(other, _definition("Should Fail"), status=403)
    select(other, "preset", preset_code="all", status=403)
    check(
        "a human account with zero workspace permissions cannot read or write perspectives"
    )

    other.call("profile", {"profile": "admin"})
    disabled = other.call(
        "admin/update",
        {
            "operationId": str(uuid4()),
            "id": member["id"],
            "expectedVersion": no_roles["version"],
            "name": member["name"],
            "enabled": False,
            "roles": ["trader"],
        },
    )
    other.call("profile", {"profile": "perspective_other"})
    other.call("perspectives/catalog", expected=403)
    save(other, _definition("Disabled Save"), status=403)
    check("a disabled human account cannot read or mutate perspectives")

    other.call("profile", {"profile": "admin"})
    other.call(
        "admin/update",
        {
            "operationId": str(uuid4()),
            "id": member["id"],
            "expectedVersion": disabled["version"],
            "name": member["name"],
            "enabled": True,
            "roles": ["trader"],
        },
    )
    other.call("profile", {"profile": "perspective_other"})
    restored = other.call("perspectives/catalog")
    check(
        "restoring a disabled account retains its own saved perspective",
        len(_as_list(restored["perspectives"])) == 1
        and _as_dict(_as_list(restored["perspectives"])[0])["id"] == other_saved_id,
    )
    delete(other, other_saved_id, other_saved_version)

    # 9. Clean up trader state and verify 20-perspective cap.
    delete(trader, trader_only_id, trader_only_version)
    created_ids: list[tuple[str, str]] = []
    for i in range(20):
        item = save(trader, _definition(f"Cap Desk {i + 1:02d}"))
        created_ids.append((_as_str(item["id"]), _as_str(item["version"])))
    limit_err = save(trader, _definition("Cap Desk 21"), status=422)
    check(
        "saving more than 20 personal perspectives returns perspective_limit",
        limit_err["code"] == "perspective_limit",
    )
    for item_id, version in created_ids:
        delete(trader, item_id, version)

    # 9b. Composed multi-pane docks (Phase 2B / D579): catalog, save/replay/update,
    # invalid payload rejection, blotter view deletion, and role downgrade detection.
    limits = _as_dict(initial["limits"])
    composable_kinds = [
        _as_str(_as_dict(p)["kind"]) for p in _as_list(initial["composablePanels"])
    ]
    power_preset = next(
        _as_dict(p)
        for p in _as_list(initial["presets"])
        if _as_dict(p)["code"] == "power"
    )
    power_docks = [_as_dict(d) for d in _as_list(power_preset["docks"])]
    check(
        "catalog exposes composable panels, dock limits, and built-in composed preset docks",
        limits["maxDocks"] == 8
        and limits["maxPanelsPerDock"] == 6
        and limits["maxDockDepth"] == 3
        and "blotter" in composable_kinds
        and "curves" in composable_kinds
        and any(d["id"] == "power-desk" for d in power_docks),
    )

    dock_view_name = "Composed Dock Synthetic View"
    saved_dock_view = trader.call(
        "table-views/blotter",
        {"layout": _blotter_layout(dock_view_name), "expectedVersion": None},
    )
    dock_def: dict[str, object] = {
        **_definition(
            "Composed Power Desk",
            landing={"kind": "dock", "dockId": "power-desk"},
            groups=[
                {
                    "label": "Composed desk",
                    "entries": [{"kind": "dock", "dockId": "power-desk"}],
                },
                {"label": "Markets", "entries": [{"kind": "page", "id": "market"}]},
            ],
        ),
        "docks": [
            {
                "id": "power-desk",
                "name": "Power Trading Desk",
                "panels": [
                    {
                        "panelId": "blotter",
                        "kind": "blotter",
                        "title": "Desk Blotter",
                        "linkChannel": "a",
                        "config": {
                            "blotterView": dock_view_name,
                            "mode": "trades",
                            "bookIds": [],
                            "portfolioIds": [],
                        },
                    },
                    {
                        "panelId": "curves",
                        "kind": "curves",
                        "title": "Desk Curves",
                        "linkChannel": "a",
                        "config": {"curve": None, "tab": "prices"},
                    },
                ],
                "arrangement": {
                    "layout": {
                        "kind": "split",
                        "direction": "row",
                        "ratio": 0.6,
                        "children": [
                            {"kind": "group", "tabs": ["blotter"], "active": "blotter"},
                            {"kind": "group", "tabs": ["curves"], "active": "curves"},
                        ],
                    },
                    "collapsed": [],
                },
            }
        ],
    }
    dock_req = str(uuid4())
    saved_dock = save(trader, dock_def, request_id=dock_req, activate=True)
    replayed_dock = save(trader, dock_def, request_id=dock_req, activate=True)
    saved_dock_id = _as_str(saved_dock["id"])
    saved_dock_version = _as_str(saved_dock["version"])
    check(
        "saving a composed dock perspective persists docks and replays identically by request id",
        saved_dock == replayed_dock
        and saved_dock["definition"] == dock_def
        and _as_dict(saved_dock["selection"])["perspectiveId"] == saved_dock_id,
    )

    # Reject bad channel, financial config injection, bad ratio, and unauthorized panel (viewer saving blotter).
    bad_dock_channel = {
        **dock_def,
        "docks": [
            {
                **_as_dict(_as_list(dock_def["docks"])[0]),
                "panels": [
                    {
                        "panelId": "curves",
                        "kind": "curves",
                        "title": None,
                        "linkChannel": "z",
                        "config": {"curve": None, "tab": "prices"},
                    }
                ],
                "arrangement": {
                    "layout": {"kind": "group", "tabs": ["curves"], "active": "curves"},
                    "collapsed": [],
                },
            }
        ],
    }
    bad_dock_financial = {
        **dock_def,
        "docks": [
            {
                **_as_dict(_as_list(dock_def["docks"])[0]),
                "panels": [
                    {
                        "panelId": "curves",
                        "kind": "curves",
                        "title": None,
                        "linkChannel": None,
                        "config": {
                            "curve": None,
                            "tab": "prices",
                            "asOf": "2026-10-30",
                        },
                    }
                ],
                "arrangement": {
                    "layout": {"kind": "group", "tabs": ["curves"], "active": "curves"},
                    "collapsed": [],
                },
            }
        ],
    }
    bad_dock_ratio = {
        **dock_def,
        "docks": [
            {
                **_as_dict(_as_list(dock_def["docks"])[0]),
                "arrangement": {
                    "layout": {
                        "kind": "split",
                        "direction": "row",
                        "ratio": 0.99,
                        "children": [
                            {"kind": "group", "tabs": ["blotter"], "active": "blotter"},
                            {"kind": "group", "tabs": ["curves"], "active": "curves"},
                        ],
                    },
                    "collapsed": [],
                },
            }
        ],
    }
    other.call("profile", {"profile": "viewer"})
    viewer_unauth_dock = save(other, dock_def, status=422)
    check(
        "invalid link channel, financial panel config, out-of-range split ratio, and unauthorized dock panel are refused",
        save(trader, bad_dock_channel, status=422)["code"] == "perspective_invalid"
        and save(trader, bad_dock_financial, status=422)["code"]
        == "perspective_invalid"
        and save(trader, bad_dock_ratio, status=422)["code"] == "perspective_invalid"
        and viewer_unauth_dock["code"] == "perspective_invalid",
    )

    # Deleting the Blotter view pinned inside a composed dock flags kind=dock_panel blotter_view_missing.
    trader.call(
        "table-views/blotter/delete",
        {"name": dock_view_name, "expectedVersion": saved_dock_view["version"]},
    )
    dock_catalog = trader.call("perspectives/catalog")
    dock_item = next(
        _as_dict(p)
        for p in _as_list(dock_catalog["perspectives"])
        if _as_dict(p)["id"] == saved_dock_id
    )
    check(
        "deleting a Blotter view pinned inside a composed dock panel flags dock_panel blotter_view_missing",
        any(
            _as_dict(u)["kind"] == "dock_panel"
            and _as_dict(u)["id"] == "power-desk/blotter"
            and _as_dict(u)["reason"] == "blotter_view_missing"
            for u in _as_list(dock_item["unavailableEntries"])
        ),
    )

    # Clean up composed dock perspective and reset both browsers to trader on preset all.
    delete(trader, saved_dock_id, saved_dock_version)
    select(trader, "preset", preset_code="all")
    other.call("profile", {"profile": "trader"})
    check(
        "perspectives cleanup leaves account cleanly on preset all",
        trader.call("perspectives/catalog")["perspectives"] == [],
    )
    print(f"{passed} desk perspectives checks passed.", flush=True)
