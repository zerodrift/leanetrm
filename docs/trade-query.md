# Reusable Server-Side Trade Query Builder (`trade_query_v1`, D580)

## 1. Status and Scope

- **Phase 0 + Phase 1 (implemented on PR branch `feat/trade-query-builder-phase1`, pending review, merge, and hosted qualification):**
  - ADR [D580](decisions.md#d580--reusable-server-side-trade-query-builder-d570-modular-resolution-and-saved-query-store) and this contract.
  - Five D570-compliant migrations (`0539`–`0543`): account-owned saved queries (`presentation.trade_queries`, `presentation.trade_query_requests`, `security.trade_query_identity()`), D570 per-module SQL trade-query candidate projections (`core`, `power`, `gas`, `crude`, `lng`) covering all 21 booked product families through `0538` (including `iso_virtual`), and lifting the hardcoded `256`-trade scope caps in all 15 `security.*_position_scope` / `security.risk_*_trade_heads` functions to the D534 workspace ceiling (`100,000`).
  - Backend contract and endpoints (`POST /api/trading/query/catalog`, `POST /api/trading/query/preview`, `GET /api/trading/queries/catalog`, `POST /api/trading/queries/save`, `POST /api/trading/queries/delete`).
  - Unit checks (`OpenEtrm.Api.Checks --trade-queries`) and live disposable PostgreSQL 19 integration/security checks (`tools/check_trade_queries.py`).
- **Phase 2 (implemented on PR branch `feat/trade-query-builder-phase2`, pending review, merge, and hosted qualification):**
  - Single D541 cutover replacing standalone `bookIds`/`portfolioIds` with `query` (`trade_query_v1`) on `POST /api/trading/blotter`, `POST /api/trading/workspace`, `POST /api/trading/workspace/stream`, `POST /api/trading/positions`, `POST /api/futures/blotter`, `POST /api/v1/trading/positions`, and `POST /api/v1/trading/blotter` (with strict OpenAPI 3.1 `oneOf` `TradeQueryV1` schema).
  - Pre-valuation server-side narrowing across `TradingBlotter`, all 21 product `*Blotter.Run` pipelines (including `IsoVirtualBlotter.Run`), `TradePositionFacts`, and `PpaPortfolio.Scope` (with deterministic ordering and `SAVEPOINT`-guarded chunk halving on `ppa_limit`), returning explicit `queryCoverage` (`predicateDigest`, `resolvedSetSha256`, `isWholeBookScope`, `totalMatchedTrades`, `omittedProducts`) and surfacing filtered query digests and omitted product families in `PageDigest.Blotter`.
  - Shared reusable GUI Trade Query picker/builder (`web/src/trade-query-picker.ts`) mounted on the Blotter workbench (`web/src/futures-view.ts`, `web/src/table-workspace.ts`) with saved-query CRUD, live `Preview matches`, active removable query chips, Decision #6 omitted-product banners, `BlotterView` v6 → v7 single D541 cutover (`web/src/blotter-layout.ts`, `src/OpenEtrm.Api/TableViews.cs`), and D558 shared acceptance/recording flow (`tests/browser/trade-query-blotter-flow.mjs`, `tests/browser/record-trade-query-blotter.mjs`).
- **Phase 3 (implemented on PR branch `feat/trade-query-builder-phase3`, pending review, merge, and hosted qualification):**
  - Migrations `0544_risk_job_trade_query.sql` (`-- module: core`) and `0545_gas_trade_query_ceiling.sql` (`-- module: gas`): additive query provenance (`query_json`, `predicate_digest`, `resolved_set_sha256`) on `risk.jobs` leaving pre-cutover rows untouched (`NULL`), immutable pinned trade-revision table `risk.job_trades`, `risk.submit_portfolio_query` (strict integer version, 1D `cardinality <= 100,000`, SQL `resolved_set_sha256` verification, D238 replay consistency check), lease-fenced `risk.worker_job_trades`, owner-gated `risk.read_job_query`, exact-FK `risk.run_definition_portfolios`, deterministic D541 `risk.run_definition_versions.query_json` backfill with `>128`-book / `>24,000`-byte refusal pre-checks, and lifting remaining `4,096`-trade selector ceilings across 6 Gas helpers to `100,000`.
  - Single D541 cutover replacing standalone `bookIds`/`portfolioIds`/`tradeIds` with canonical `query` (`trade_query_v1`) across `/api/portfolio/risk*` (scope, setup, catalog, calculate, jobs, history, parametric, historical, monte-carlo, economic, binary64), `/api/portfolio/pnl/run` (requiring explicit `endpointQueryPolicy` on dynamic queries with zero silent defaults — `422 pnl_endpoint_query_policy`), `/api/margin/{catalog,evaluate}`, `/api/iso/ftr/credit/evaluate`, `/api/risk/definitions`, and `/api/v1/risk/{catalog,calculate,jobs}` (with strict `TradeQueryV1` OpenAPI 3.1 schema).
  - Read-only replay of pre-cutover completed and queued `risk.jobs` rows (verified via populated-database D541 upgrade check `tools/check_trade_query_phase3_upgrade.py`), `RiskWorker` digest and revision-set verification against `risk.job_trades`, `GasOwned` whole-book scope guard (`422 gas_owned_scope`), and `TradingPnlReport` two-endpoint membership attribution (`both`, `opening_only`, `closing_only`, `reclassified_in`, `reclassified_out`, `cash_only`).
  - Shared Trade Query Builder mounted across Risk, P&L, Margin, and Saved Risk Run Definitions (`web/src/risk-workspace.ts`, `web/src/pnl-view.ts`, `web/src/pnl-report.ts`, `web/src/margin-workbench.ts`, `web/src/risk-scope.ts`, `web/src/risk-view.ts`, `web/src/risk-results-view.ts`, `web/src/dashboard-positions.ts`) plus D558 shared acceptance/recording flow (`tests/browser/trade-query-risk-flow.mjs`, `tests/browser/record-trade-query-risk.mjs`).
- **Phase 4 (planned):** Agreement-safe Settlements facets (refusing sub-agreement exclusions), `/api/v1/*` P&L and saved-query OpenAPI parity, Assistant operations (`trade_queries.catalog_v1`, `trade_queries.save_v1`), Perspectives `defaultFilters`, and workspace-shared read-only saved queries.

---

## 2. Core Invariants

1. **Bi-temporal head resolution precedes attribute filtering.**
   Every product family resolves visibility (`security.trading_visible(...)` / `security.ppa_visible_at(...)` / module visibility helpers) and selects `DISTINCT ON (trade_id) ... ORDER BY trade_id, revision DESC` **before** applying book, party, date, delivery, maturity, commodity, currency, reference, or lifecycle filters. Amendments that move a trade between books, counterparties, dates, or statuses are reflected accurately at every D375 knowledge cutoff.
2. **Official trade ledger boundary (D542).**
   Every module SQL contributor reads exclusively through the official `trading.*` views (`WHERE official`) and never queries `trading_ledger.*` directly or exposes unofficial (`draft`/`proposed`) trades.
3. **D570 Core + Product Module isolation.**
   Core (`-- module: core`) owns `presentation.trade_queries`, `presentation.trade_query_requests`, `security.trade_query_identity()`, `security.core_trade_query_candidates(...)` (`future`, `financial_swap`, `heat_rate`, `futures_option`, `fx_forward`, `fx_swap`), and the `TradeQueryRegistry` / `TradeQueryResolver` orchestrator. Each product module (`power`, `gas`, `crude`, `lng`) owns its own SQL candidate function in its own migration (`0540`–`0543`) and registers its own `ITradeQueryContributor` at host composition time. Core never names module product codes, module types, or module SQL objects.
4. **Zero unauthorized existence leakage and zero silent widening (D294).**
   - Filter catalogs (`books`, `portfolios`, `legalEntities`, `counterparties`, `traders`, `commodities`, `currencies`, `instrumentTypes`, `lifecycleStatuses`) come strictly from the caller's authorized bound `TradingView`.
   - If a query references a book, portfolio, legal entity, counterparty, trader, commodity, or explicit trade ID that is unavailable at the selected D375 context or under current permissions, execution **refuses explicitly** (`trade_query_unavailable_selector` or `trade_query_unavailable_trade`), identifying only the selector kind and ID (never leaking unauthorized names) and never dropping the clause to widen results.
   - Empty result sets return `0` rows honestly (never falling back to whole books).
5. **Explicit gas-service permission coverage (Owner Decision #6).**
   - In cross-product queries (`instrumentTypes` omitted), when a caller holds `ReadTrades` without `ReadGasOwnedHoldings` and/or `ReadGasOperations`, unauthorized gas service families (`physical_gas_park_loan`, `physical_gas_park_custody`) are omitted with an explicit structured `omittedProducts` entry (`product`, `reason`) in the response.
   - If the caller **explicitly names** an unauthorized product family in `instrumentTypes`, execution refuses explicitly (`trade_query_product_denied`, HTTP 403).
6. **Whole-book scope transparency.**
   `isWholeBookScope` is `true` if and only if `mode == "query"` and `filters` is null/empty (only optional `scope.portfolioIds` / `scope.bookIds` constrain the set). Downstream risk pricing policies (e.g., `GasOwned`) use `isWholeBookScope` directly to enforce `gas_owned_scope` refusals without guessing.
7. **Deterministic digests and immutable saved-query provenance.**
   - `predicateDigest = "trade_query_v1:" + sha256(canonicalJson)` is computed from a sorted, deduplicated canonical JSON representation of the validated query.
   - `resolvedSetSha256 = sha256(newline-joined sorted "<trade_id>:<revision>")` hashes the exact resolved trade-revision set at the active `(effective_at, known_at)` context.
   - Editing or deleting an account-owned saved query in `presentation.trade_queries` never alters retained risk jobs, P&L reports, or command receipts (D238).

---

## 3. Schema: `trade_query_v1`

Strict closed JSON (`[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]`, duplicate JSON keys rejected, maximum serialized saved definition size `24,000` bytes):

```json
{
  "version": 1,
  "mode": "query",
  "scope": {
    "portfolioIds": ["..."],
    "bookIds": ["..."]
  },
  "filters": {
    "instrumentTypes": ["financial_swap", "heat_rate"],
    "legalEntityIds": ["..."],
    "counterpartyIds": ["..."],
    "traderIds": ["..."],
    "commodities": {
      "op": "any_in",
      "codes": ["power", "natural_gas"]
    },
    "currencies": ["usd"],
    "tradeReferences": {
      "op": "in",
      "values": [101, 102]
    },
    "tradeDate": {
      "from": "2026-01-01",
      "to": "2026-12-31"
    },
    "deliveryWindow": {
      "op": "overlaps",
      "from": "2026-07-01",
      "to": "2026-09-30"
    },
    "maturityWindow": {
      "from": "2026-07-01",
      "to": "2026-12-31"
    },
    "lifecycleStatuses": ["active"]
  }
}
```

### Modes and Rules

- **`version`**: must equal `1`.
- **`mode`**:
  - `"query"`: evaluates `scope` + optional `filters` dynamically at the operation's `(effective_at, known_at)`. `tradeIds` must be `null`/omitted.
  - `"explicit_trades"`: requires `tradeIds` (1–100,000 distinct non-empty UUIDs) and `filters` must be `null`/omitted. Every named trade ID must resolve cleanly within `scope` (unavailable or out-of-scope IDs refuse explicitly with `trade_query_unavailable_trade`).
- **`scope`**: optional object `{ portfolioIds?: uuid[], bookIds?: uuid[] }`. Uses D294 intersection semantics (`BookScope.Select`); empty arrays mean all authorized books in the catalog; unavailable IDs refuse with `trade_query_unavailable_selector`.
- **`filters`** (conjunction across fields — `AND` across fields, `OR` within each multi-select list; any present array must be non-empty and contain distinct valid values; at most 128 items per selector list):
  - `instrumentTypes`: subset of currently registered product codes across active modules (21 total across `core`, `power`, `gas`, `crude`, `lng`).
  - `legalEntityIds`, `counterpartyIds`, `traderIds`: canonical UUIDs validated against the caller's authorized bound `TradingView` (`legalEntityIds` and `counterpartyIds` require `ReadTradeParties`).
  - `commodities`: `{ op: "any_in" | "all_in", codes: string[] }`. Logical `commodity_code` (`ref_data.code`) values resolved across visible reference catalog revisions at the active D375 cutoff. `"any_in"` matches a trade if any of its commodities is in `codes`; `"all_in"` matches if every code in `codes` is present on the trade (supporting multi-commodity trades such as `heat_rate` and `heat_rate_call`).
  - `currencies`: logical `ref_data.currencies.code` values (e.g., `"usd"`, `"eur"`, validated against visible reference catalog revisions at the active D375 cutoff) matched against the trade's currency set (valuation/settlement/leg currencies, including both base and quote currencies on `fx_forward` / `fx_swap`).
  - `tradeReferences`: either `{ op: "in", values: int[] }` (1–256 positive integers) or `{ op: "range", from: int, to: int }` (`1 <= from <= to`).
  - `tradeDate`: `{ from?: "YYYY-MM-DD", to?: "YYYY-MM-DD" }` (at least one bound required; `from <= to`).
  - `deliveryWindow`: `{ op: "overlaps" | "contained_within" | "starts_between" | "ends_between", from: "YYYY-MM-DD", to: "YYYY-MM-DD" }` (`from <= to`).
    - `overlaps`: `trade.deliveryFrom <= to && trade.deliveryTo >= from`
    - `contained_within`: `trade.deliveryFrom >= from && trade.deliveryTo <= to`
    - `starts_between`: `trade.deliveryFrom >= from && trade.deliveryFrom <= to`
    - `ends_between`: `trade.deliveryTo >= from && trade.deliveryTo <= to`
  - `maturityWindow`: `{ from?: "YYYY-MM-DD", to?: "YYYY-MM-DD" }` (at least one bound required; `from <= to`). Matches `trade.maturityDate` (expiry/final payment/delivery end date depending on product contract).
  - `lifecycleStatuses`: non-empty distinct subset of `["active", "terminated", "closed", "expired"]`.
    - `terminated`: explicitly terminated revision (`ppa_trade_revisions.event_kind = 'terminated'`).
    - `closed`: explicitly closed financial state (`gas_transport_financial_states.status = 'closed'`).
    - `expired`: option or contract whose explicit expiry / remaining-lots state is expired at the active effective date.
    - `active`: all live non-terminated, non-closed, non-expired official trades.

### Saved Query Envelope (`presentation.trade_queries`)

- Account-owned inside one `security.workspace`, enforced by forced RLS through `security.trade_query_identity()` (active unexpired interactive human workspace member holding `ReadTrades`, excluding agent delegations, programmatic API tokens, and pilot contexts).
- Maximum `50` saved queries per account/workspace; query name 1–60 trimmed non-control characters, case-insensitively unique per account/workspace; optimistic `version` UUID; D238 immutable idempotency receipts in `presentation.trade_query_requests` (`operation IN ('save', 'delete')`, 32-byte SHA-256 `body_hash`).
- Saved definition JSON: `{ "version": 1, "name": "...", "description": "...?", "query": <trade_query_v1> }`. Never stores market closes, effective timestamps, knowledge cutoffs, financial figures, or permissions (D79).

---

## 4. Product Coverage by D570 Module (All 21 Product Families)

| D570 Module | Migration | SQL Candidate Function | Product Codes Covered | Extra Permission Guard |
| :--- | :--- | :--- | :--- | :--- |
| `core` | `0539_core_trade_queries.sql` | `security.core_trade_query_candidates` | `future`, `financial_swap`, `heat_rate`, `futures_option`, `fx_forward`, `fx_swap` | `ReadTrades` |
| `power` | `0540_power_trade_query.sql` | `security.power_trade_query_candidates` | `ppa`, `operating_right`, `rec_forward`, `heat_rate_call`, `iso_ftr_obligation`, `iso_ftr_option`, `iso_arr`, `iso_virtual` | `ReadPhysical` (`operating_right`) |
| `gas` | `0541_gas_trade_query.sql` | `security.gas_trade_query_candidates` | `physical_gas`, `gas_storage`, `physical_gas_park_loan`, `physical_gas_park_custody`, `physical_gas_transport` | `ReadGasOwnedHoldings` (`physical_gas_park_loan`, `physical_gas_park_custody`); `ReadGasOperations` (`physical_gas_park_custody`) |
| `crude` | `0542_crude_trade_query.sql` | `security.crude_trade_query_candidates` | `physical_crude` | `ReadTrades` |
| `lng` | `0543_lng_trade_query.sql` | `security.lng_trade_query_candidates` | `physical_lng` | `ReadTrades` |

---

## 5. HTTP API (Phase 1)

All endpoints run inside the caller's authorized request context and reject unknown JSON members:

- **`POST /api/trading/query/catalog`** (`ReadTrades`): accepts `FuturesReadRequest Context` (`convention: "trading_workspace_v1"`) and returns authorized filter choices at the active D375 `TradingView`: `books`, `portfolios`, `legalEntities` (`ReadTradeParties`), `counterparties` (`ReadTradeParties`), `traders`, `commodities`, `currencies` (`code`, `displayCode`, `name`), `instrumentTypes` (annotated with availability/module), `lifecycleStatuses`, `limits`, and bound context metadata (`snapshotId`, `contextId`, `at`, `context`).
- **`POST /api/trading/query/preview`** (`ReadTrades`): accepts `{ context, query, offset, limit }` (`convention: "trading_workspace_v1"`, `limit` 1–100), executes `TradeQueryResolver` across active contributors, and returns `{ predicateDigest, resolvedSetSha256, isWholeBookScope, totalTrades, byProduct, omittedProducts, trades, nextOffset, snapshotId, contextId, at, context }`.
- **`GET /api/trading/queries/catalog`** (active human member with `ReadTrades`): lists saved personal queries (`id`, `name`, `version`, `definition` containing optional `description`, `predicateDigest`, `unavailableSelectors`) plus limits (`maxSavedQueries`, `maxSavedBytes`, `maxNameLength`, `maxDescriptionLength`).
- **`POST /api/trading/queries/save`** (active human member with `ReadTrades`, current knowledge only): `{ requestId, id?, expectedVersion?, definition }` with D238 replay and optimistic concurrency.
- **`POST /api/trading/queries/delete`** (active human member with `ReadTrades`, current knowledge only): `{ requestId, id, expectedVersion }` with D238 replay and optimistic concurrency.

---

## 6. Two-Endpoint P&L Semantics & D541 Cutover (Phases 2–3)

- **Trading P&L (`endpointQueryPolicy`, Owner Decision #3):** When Phase 3 wires `trade_query_v1` into `TradingPnlReport`, dynamic query requests (`mode == "query"`) MUST specify `endpointQueryPolicy` explicitly (`"union_with_reclassified"` or `"closing_membership"`). Missing or unknown policy raises a structured `422` refusal; no silent default is permitted.
- **Single D541 cutover (Owner Decision #7):** Phase 2 replaces standalone `BookIds`/`PortfolioIds` on Blotter (`BlotterView` v6 → v7) and `TradePositionFacts` with `TradeQuery`; Phase 3 replaces standalone `BookIds`/`PortfolioIds`/`TradeIds` on Risk/P&L/Margin with `TradeQuery`, adds `risk.job_trades` with worker digest verification, retains read-only replay of pre-cutover `risk.jobs`, and ships a populated-database D541 upgrade reconciliation check.
