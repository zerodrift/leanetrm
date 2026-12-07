# Desk perspectives and user-configurable skins

Date: 2026-12-06

Status: **Phase 1 (D545) merged (PR #532); Phase 2A (D562) merged (PR #544); Phase 2B (D579) implemented on local branch (deployment qualification remains separate); Phase 3 remains proposed.** The UI uses **Perspectives** (distinct from `security.workspaces`). Exact local checks performed are recorded in [verification.md](../../verification.md); Phase 3 remains an unqualified proposal.

## 1. Intent and Problem Statement

LeanETRM serves two kinds of practitioner work at the same time:

1. **Cross-asset portfolio, risk, and back-office work**, where all commodities and deal types must be seen together: the Blotter, New trade chooser, Portfolio Risk (`Reports`, `P&L explain`, `Scenarios & Greeks`, `VaR / ES`, `Margin`), bilateral Counterparty Settlements (`Statements`, `Documents`, future cross-product cash), shared Accounting Close, Reference Data, and Administration.
2. **Commodity- and instrument-specific domain work**, where the practitioner's working unit is not a generic trade row: listed `Options` chains and strategies, `Operating facilities` parameters and plans, Power ISO `FTRs & Auctions` (auction rounds, clearing prices, bid portfolios, ARR conversions, participant-account hourly funding), daily Power `Virtuals` (operating-day DA-to-RT matrices), `ISO Statements` (charge-code reconciliation and resettlements), Gas `Gas day position` / `Nominations & transport` / `Storage & allocations`, Crude `Parcels & movements` / future terminal and shipping views, `REC inventory`, and future NGL processing.

Today, only `Scheduling` offers a commodity switcher (`Gas | Power | Crude | LNG`, D461, `web/src/scheduling-desks.ts`). Meanwhile, `Trading` mixes cross-asset tools with Power-specific `Operating facilities`, and adding ISO Power workbenches (`FTRs & Auctions`, `Virtuals`, `Capacity & Ancillary`, `ISO LMPs & Nodes`, `ISO Statements`) or future crude/shipping/NGL views to one flat sidebar would crowd every user with screens belonging to other desks.

This design introduces **Desk Perspectives and Skins** — named, schema-validated presentation profiles that curate what a user sees in the sidebar, landing view, pinned Blotter views, and composed multi-pane docks — created from built-in presets, customized directly by the user, or drafted for review by the workspace AI assistant.

### Separation from `security.workspaces`

This feature is strictly a **presentation layer inside one `security.workspace`**, never a replacement for or reuse of `security.workspaces`:

- **`security.workspaces`** (`0003_security.sql`, `0010_workspace_administration.sql`) is the hard tenant, company, and environment isolation boundary enforced by PostgreSQL RLS. Every `market_data.catalogs` row (`security.market_catalog_scopes`), trade ledger, portfolio, book, counterparty, agreement, risk job, and user membership belongs to a single `security.workspace`. Splitting commodities across `security.workspaces` would break cross-commodity instruments (such as Heat-Rate Call Options and Thermal Tolls), prevent unified multi-commodity Blotter/Risk/VaR runs, and fragment counterparty settlements and accounting close.
- **Perspectives / Skins** (`presentation.perspectives`) operate strictly *within* one `security.workspace`. All commodities remain in one shared ledger, curve graph, and risk engine; a skin only curates which authorized views, filters, and panels a user works with at a given moment.

To avoid confusing the two concepts, the UI uses **Perspective** (or **Desk view** / **Skin**) — never "Workspace" — for this presentation layer.

---

## 2. Architecture Boundary: Cross-Asset Backbone vs. Dedicated Workbenches

A skin arranges and filters **real, backend-backed views and widgets**; it does not replace building dedicated domain workbenches, and it never fabricates synthetic UI or calculations.

| Layer | Role | Examples |
| --- | --- | --- |
| **Cross-asset backbone (stays single and shared)** | Portfolio-wide, book-wide, counterparty-wide, and legal-entity-wide workflows shared across every active commodity module | `Dashboard`, `New trade`, `Blotter` (+ saved views), `Lifecycle`, `Curves & prices`, `Vol surfaces`, `Risk` suite (`Reports`, `P&L explain`, `Scenarios & Greeks`, `VaR / ES`, `Margin`, `Run history`), bilateral `Settlements` (`Statements`, `Documents`, future cross-product cash), shared `Accounting close`, `Reference Data`, `Administration` |
| **Dedicated domain workbenches (registered by modules)** | Specialized front-office, market-data, operational, and operator-settlement views whose working unit is not a generic trade row | `Options` (chain/strategy), `Operating facilities`, `ISO Power` (`FTRs & Auctions`, `Virtuals`, `Capacity & Ancillary`), `ISO LMPs & Nodes`, `ISO Statements`, Gas (`Gas day position`, `Nominations & transport`, `Storage & allocations`), Crude (`Receipts & dispatches`, `Parcels & movements`, future terminals/voyages/charters), `REC inventory`, future `ISO Schedules & Dispatch`, future NGL processing |
| **Perspectives / Skins (presentation curation)** | Built-in desk presets, user-customized skins, and assistant-proposed skins that choose which registered pages, saved views, and composed panels appear | Built-in `All`, `Power & ISO`, `Gas`, `Crude`, `LNG`, `Risk & Settlements`; personal skins such as *"PJM FTR & Virtuals"*, *"Gas Morning Scheduler"*, or *"Executive Risk"* |

This integrates directly with [2026-12-05-core-and-product-modules-design.md](2026-12-05-core-and-product-modules-design.md): shared back-office and portfolio engines remain single shared workspaces taking contributions from active modules, while each module registers its own domain workbenches, composable panels, and built-in desk preset entries.

---

## 3. Goals, Non-Goals, Anti-Goals, and Constraints

### Goals
The personal perspective page catalog includes FX markets and ISO LMPs & auctions under `ReadMarketData`.

1. One **Perspective switcher** at the top of the sidebar lets every user switch between `All`, built-in desk presets (filtered by caller permissions and active installation modules), and personal perspectives. Inside `All`, `Scheduling` keeps its desk switcher (`Gas | Power | Crude | LNG`) so shared `Trade deliveries` remains reachable by desk; curated built-in and personal perspectives apply their declared `schedulingDesk` automatically.
2. Users can clone any built-in preset or build a custom skin selecting which sidebar entries, pinned saved Blotter views, and landing views to show, and in what order.
3. Users can ask the workspace AI assistant in plain language to draft or adjust a skin; the assistant proposes a strictly validated skin payload for human review and explicit save/activation.
4. Phase 2 extends skins to **composed multi-pane docks** built on the existing browser-native dock (`web/src/dock.ts`) and typed cross-window selection channel (`web/src/blotter-channel.ts`), with zero proprietary desktop runtime.
5. Returning to `All` always restores every page the account's current permissions allow, in one click.

### Non-Goals
- Separate `security.workspaces` per commodity or per desk.
- Custom user/AI HTML, CSS, JavaScript, formula expressions, or arbitrary layout scripting.
- Proprietary desktop container runtimes or non-browser window managers.
- Per-skin authorization rules, hidden permission elevation, or per-book access control.
- Saving market dates, close snapshots, knowledge cutoffs, valuation policies, or cached numbers inside a skin.
- Multi-version schema compatibility or legacy layout migrations (D541: one current version `1`).

### Anti-Goals
- A skin reveals a page, widget, or book that the account's current permissions or active installation modules do not permit.
- Switching skins silently changes `Market close`, `As known on`, `Close convention`, or any valuation/risk input.
- An AI assistant silently saves or activates a skin without explicit user review and confirmation.
- Switching skins bypasses an unsaved-edit leave guard (`mayLeave`) or drops a retained unconfirmed command (`PendingCommand`).
- A skin makes an authorized page permanently unreachable (the built-in `All` perspective is always available and non-deletable).
- A cross-pane or cross-window selection channel transmits financial figures instead of opaque selection identifiers.

### Constraints
- **TypeScript is presentation only (`AGENTS.md`):** Schema validation, allowlist checks against active modules and registered views, persistence, concurrency checks, and idempotency live in the managed backend.
- **No silent defaults:** Referencing an unknown page ID, unknown panel kind, inactive module, or invalid dock arrangement refuses with a structured error. When a previously saved skin later references a page the account lost permission for or a deleted saved Blotter view, the UI explicitly reports the unavailable item in the skin editor and omits it from live navigation rather than silently substituting another screen.
- **D79 layout purity:** Following `presentation.table_views` (`0012_account_table_views.sql`) and `presentation.dashboard_layouts` (`0139_dashboard_layouts.sql`), persisted skins store strictly structural presentation metadata — never prices, dates, contexts, or authority.
- **D238 idempotency and optimistic concurrency:** Every write carries a `request_id` (first-outcome replay on identical payload; structured conflict on payload mismatch) and `expectedVersion` concurrency guard.
- **Plain domain language:** Built-in presets, skin editor controls, and assistant proposal previews use plain practitioner labels (`display-labels.ts`), never raw internal page IDs or wire enum names.

---

## 4. Built-In Perspectives and Module Registration

Each product module in [2026-12-05-core-and-product-modules-design.md](2026-12-05-core-and-product-modules-design.md) registers three presentation contributions with the host:
1. **Registered pages and views:** stable page/view identifiers (e.g., `iso-ftr-auctions`, `iso-virtuals`, `iso-capacity-ancillary`, `physical-power`, `iso-schedules`, `rec-inventory`, `iso-lmps`, `iso-statements`, `iso-reference`), their plain display labels, parent functional group, and permission gates.
2. **Composable panels and widgets (Phase 2):** typed panel descriptors that can be placed inside a composed dock or dashboard board.
3. **Built-in desk preset entries:** ordered default entries for that module's built-in perspective.

Built-in presets are computed dynamically by the backend from the installation's active modules and the caller's live permissions:

| Built-in preset | Shown when | Default curated focus |
| --- | --- | --- |
| **`All`** (always present) | Always | Full cross-asset sidebar across all permitted groups and active modules |
| **`Power & ISO`** | Power module active and user has at least one permitted Power entry | `FTRs & Auctions`, `Virtuals`, `Capacity & Ancillary`, `Operating facilities`, `Blotter`, `New trade`, `ISO LMPs & Nodes`, `Curves & prices`, `ISO Schedules & Dispatch`, `REC inventory`, `ISO Statements`, `Risk` (`Reports`, `Scenarios & Greeks`, `Margin`), `Reference Data` (`Power & ISO Markets`, `Power TOUs`) |
| **`Gas`** | Gas module active and user has at least one permitted Gas entry | `Gas day position`, `Trade deliveries` (Gas), `Nominations & transport`, `Storage & allocations`, `Blotter`, `New trade`, `Curves & prices`, `Statements`, `Documents`, `Lifecycle` |
| **`Crude`** | Crude module active and user has at least one permitted Crude entry | `Trade deliveries` (Crude), `Receipts & dispatches` (with `Parcels & movements`), `Blotter`, `New trade`, `Curves & prices`, `Statements`, `Documents` |
| **`LNG`** | LNG module active and user has at least one permitted LNG entry | `Trade deliveries` (LNG / Cargoes), `Blotter`, `New trade`, `Curves & prices` |
| **`Risk & Settlements`** | User holds `RunScenario` or `ReadSettlementStatements` | `Dashboard`, `Blotter`, `Risk` (`Reports`, `P&L explain`, `Scenarios & Greeks`, `VaR / ES`, `Margin`, `Run history`), `Settlements` (`Statements`, `Documents`, `ISO Statements`), `End of day`, `Jobs` |

A built-in preset whose permitted entry list is empty for the current account is omitted. If an installation activates only one commodity module and the user has no custom skins, only `All` and that active desk preset appear.

---

## 5. Declarative Perspective Schema (`version: 1`)

A saved perspective is a closed JSON object validated strictly in the managed backend (`[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]`, maximum serialized size 24,000 bytes, matching `DashboardLayouts.cs` and `TableViews.cs`). Phase 2B (D579) adds closed-schema `docks` (1–8 docks, 1–6 panels per dock, closed 6-kind panel registry, `arrangement`, and `dock` sidebar/landing entries); unimplemented fields such as `defaultFilters` remain explicitly rejected:

```json
{
  "version": 1,
  "name": "Power & Risk Desk",
  "basePreset": "power",
  "schedulingDesk": "power",
  "landing": {
    "kind": "page",
    "target": "physical-power"
  },
  "sidebar": {
    "groups": [
      {
        "label": "Power Trading",
        "entries": [
          { "kind": "page", "id": "physical-power" },
          { "kind": "page", "id": "futures" },
          { "kind": "blotter_view", "name": "Power Positions" },
          { "kind": "page", "id": "new-trade" }
        ]
      },
      {
        "label": "Markets & Risk",
        "entries": [
          { "kind": "page", "id": "delivery" },
          { "kind": "page", "id": "interval-series" },
          { "kind": "page", "id": "risk-scenarios" },
          { "kind": "page", "id": "margin" }
        ]
      }
    ]
  }
}
```

### Schema Validation Rules (Phase 1)
- `version`: integer `1` only.
- `name`: trimmed non-empty string, 1–60 characters, no control characters, unique per `(tenant_id, workspace_id, principal_id)` (case-insensitive trimmed uniqueness), and cannot collide with reserved built-in preset names (`All`, `Power & ISO`, `Gas`, `Crude`, `LNG`, `Risk & Settlements`) or preset codes (`all`, `power`, `gas`, `crude`, `lng`, `risk_settlements`).
- `basePreset`: `null` or closed enum of built-in preset codes (`all`, `power`, `gas`, `crude`, `lng`, `risk_settlements`; informational provenance, never silently adds unstated entries at read time).
- `schedulingDesk`: `null` or closed enum (`gas`, `power`, `crude`, `lng`); selects the Scheduling desk when opening shared `Trade deliveries` (`physical-operations`) or `Facilities` from this perspective.
- `landing`: exact object — either `{ kind: "page", target }` (must match a `page` entry present in `sidebar.groups`) or `{ kind: "blotter_view", name }` (must match a `blotter_view` entry present in `sidebar.groups`).
- `sidebar`: exact object `{ groups }` with 1–8 groups; each group has a plain display `label` (trimmed 1–40 chars, no control chars, unique case-insensitively across groups) and 1–16 `entries`. Each entry is one of:
  - `{ kind: "page", id }` — `id` must exist in the host's registered sidebar page catalog and be permitted to the caller on save; no duplicate page IDs across groups.
  - `{ kind: "blotter_view", name }` — references an existing named entry in `presentation.table_views` for `table_key = 'blotter'` (requires Blotter read permissions `ReadMarketData` + `ReadTrades`); no duplicate Blotter view names across groups.
- **Phase 2 extensions (not accepted in Phase 1):**
  - `defaultFilters`: optional presentation pre-filters for screens that support them (never dates, close IDs, knowledge cutoffs, or pricing policies).
  - `docks` and `{ kind: "dock", dockId }` landing/sidebar entries: 0–8 composed multi-pane layouts reusing `dock-model.ts` (`maxDepth: 3`, split ratios in `[0.05, 0.95]`), where every leaf tab names a registered `panelKind`, validated typed `config` (identifiers only), and optional typed `linkChannel` (`null` | `"a"` | `"b"` | `"c"` | `"d"`).

### Composed Multi-Pane Docks and Selection Channels (Phase 2)
- Reuses `web/src/dock.ts` (drag-and-drop split/tab groups, resize dividers, collapse/maximize) and extends the strict parser pattern in `web/src/blotter-channel.ts` so linked panels (in the same tab or a popped-out browser window) share **selection identifiers only** (e.g., `{ kind: "iso_auction", isoMarketCode, auctionId }`, `{ kind: "iso_node", isoMarketCode, nodeId }`, `{ kind: "trade", tradeId, bindingId }`, `{ kind: "book", bookId }`).
- Every linked panel performs its own authorized read against the shared header context (`Market close`, `As known on`) — never reading cached prices or P&L from another pane's message.

---

## 6. Relational Persistence, Authorization, and API

### Additive Migration (`0523_presentation_perspectives.sql`)

Mirrors `0012_account_table_views.sql` and `0139_dashboard_layouts.sql`:

- `presentation.perspectives`:
  - Columns: `tenant_id uuid`, `workspace_id uuid`, `principal_id uuid REFERENCES security.principals(id)`, `id uuid`, `name text CHECK (length(name) BETWEEN 1 AND 60 AND btrim(name) = name)`, `version uuid NOT NULL`, `definition jsonb NOT NULL CHECK (jsonb_typeof(definition) = 'object' AND definition -> 'version' = '1'::jsonb AND definition ->> 'name' = name AND octet_length(definition::text) <= 24000)`.
  - `PRIMARY KEY (tenant_id, workspace_id, principal_id, id)`, `UNIQUE (tenant_id, workspace_id, principal_id, lower(name))`, `FOREIGN KEY (tenant_id, workspace_id) REFERENCES security.workspaces(tenant_id, id)`.
  - Bounded at most 20 personal perspectives per account (matching `table_views` Blotter limit in `blotter-layout.ts`).
- `presentation.perspective_selection`:
  - Columns: `tenant_id uuid`, `workspace_id uuid`, `principal_id uuid`, `selected_kind text CHECK (selected_kind IN ('preset', 'personal'))`, `preset_code text`, `perspective_id uuid`, `version uuid NOT NULL`.
  - `PRIMARY KEY (tenant_id, workspace_id, principal_id)`; `CHECK` enforces `(selected_kind = 'preset' AND preset_code IS NOT NULL AND perspective_id IS NULL)` OR `(selected_kind = 'personal' AND preset_code IS NULL AND perspective_id IS NOT NULL)`; `FOREIGN KEY (tenant_id, workspace_id, principal_id, perspective_id) REFERENCES presentation.perspectives(tenant_id, workspace_id, principal_id, id)`.
- `presentation.perspective_requests`:
  - Columns: `tenant_id uuid`, `workspace_id uuid`, `principal_id uuid`, `request_id uuid`, `body_hash bytea CHECK (octet_length(body_hash) = 32)`, `response jsonb NOT NULL`.
  - `PRIMARY KEY (tenant_id, workspace_id, principal_id, request_id)` with an `immutable_perspective_requests` trigger for D238 first-outcome idempotency.
- **Security & RLS:**
  - `security.perspective_identity()` (`SECURITY DEFINER`, owned by `openetrm_security_owner`): binds `(c.tenant_id, c.workspace_id, c.actor_id)` strictly for `p.kind = 'human'` with an active, unexpired `security.request_contexts` row, no agent delegation, no API token, no pilot run, hosted session binding when the account is hosted, and at least one current workspace permission (never a service/agent principal writing directly without human execution).
  - `ENABLE ROW LEVEL SECURITY` and `FORCE ROW LEVEL SECURITY` on all three tables with `own_perspective` policies bound to `security.perspective_identity()`.
  - Every write acquires `pg_advisory_xact_lock(hashtextextended(tenant_id::text || workspace_id::text || principal_id::text || 'perspective', 0))`, rechecks `security.perspective_identity()`, and replays matching `perspective_requests` before checking mutable state or `expectedVersion`.

### Authorized API Endpoints

| Route | Method | Effect | Contract |
| --- | --- | --- | --- |
| `/api/perspectives/catalog` | `GET` | Read | Returns registered pages permitted to the caller, computed built-in presets, saved personal perspectives (with `unavailableEntries` when permissions or Blotter views changed), saved Blotter views, and current selection. |
| `/api/perspectives/save` | `POST` | Write | Creates or updates a personal perspective (`requestId`, optional `id`, `expectedVersion`, optional `activate`, `definition`). Validates schema, duplicate keys, lone surrogates, 24,000-byte `jsonb` bound, page registry, saved Blotter views, and caller permission for every referenced page; rejects invalid payloads with `perspective_invalid`. |
| `/api/perspectives/delete` | `POST` | Write | Deletes a personal perspective (`requestId`, `id`, `expectedVersion`). If it was active, atomically resets `perspective_selection` to `preset: 'all'`. |
| `/api/perspectives/select` | `POST` | Write | Switches the caller's active perspective (`requestId`, `selectedKind`, `presetCode` or `perspectiveId`). |

---

## 7. AI Assistant Contract

### 7.1 Skin Authoring and Selection (`propose_page_action`)

Perspectives integrate cleanly into the existing allowlisted `AssistantOperations` model (`src/OpenEtrm.Api/AssistantOperations.cs`):

1. **Read capability (`RequiresApproval = false`):**
   - `perspectives.catalog_v1` (`GET perspectives/catalog`) — gives the assistant the caller's exact permitted pages/panels, active modules, built-in presets, saved Blotter view names, and existing skins. The assistant never guesses page IDs or proposes screens from inactive modules.
2. **Proposed write capabilities (`RequiresApproval = true`, `CurrentOnly = true`):**
   - `perspectives.save_v1` (`POST perspectives/save`)
   - `perspectives.select_v1` (`POST perspectives/select`)
   - (Optional paired follow-up: `table_views.blotter.save_v1` with `RequiresApproval = true`, allowing the assistant to propose a filtered Blotter view alongside a skin that pins it.)
3. **Human Review Surface:**
   - The assistant proposal panel renders a structured, backend-validated summary directly from the proposed JSON (never relying on model prose):
     - **Skin name** and whether it creates a new skin or updates an existing one
     - **Landing view**
     - **Sidebar entries included** (plain domain names grouped as proposed)
     - **Authorized entries hidden** relative to `All` (so the user sees immediately what will be tucked away)
     - **Default pre-filters** (if any) and **Referenced saved Blotter views** (flagging any view that does not yet exist)
     - Explicit note: *Permissions, market close, knowledge cutoff, and pricing policies are not changed by a skin.*
   - Clicking **Confirm** submits the exact reviewed request under the human user's current session (`security.perspective_identity()`). The assistant cannot bypass confirmation or apply changes autonomously.

### 7.2 Panel- and Capability-Scoped Prompts and Composite `page_report`

Today, agents themselves (`assistant.agents` / `assistant.agent_versions`, `0066_agent_administration.sql`, `web/src/agent-settings.ts`) are already configured by model, instructions, tools, roles, and limits rather than per page. However, four assistant boundaries still assume **one static page ID per turn**:
- `assistant.is_prompt_page(text)` and single-row `assistant.turn_prompt_pins(turn_id)` (`0162_assistant_page_prompts.sql`) validate one `page_report->>'page'` against a string-patched SQL allowlist and pin at most one page prompt per turn.
- `PageReports.cs` and `web/src/assistant-pages.ts` parse a single `page` and `selection`.
- `AssistantOperations.cs` buckets `discover_page_operations` by one `Page` string.
- `web/src/page-prompts.ts` presents prompts under `Pages` as one flat static list.

In **Phase 1** (sidebar curation over existing single pages), each view still corresponds to one registered page ID, so those boundaries continue to work unchanged. In **Phase 2** (composed multi-pane docks and dynamically assembled screens), a user can view multiple domain panels simultaneously (for example, `iso_ftr_auctions`, `iso_lmps`, and `blotter` side by side), so a single static page ID no longer exists and administrators cannot author prompts per custom user skin.

To support composed screens cleanly without dual legacy paths (D541), Phase 2 extends the multi-scope pattern already introduced by `assistant.turn_instruction_pins(turn_id, scope)` (`0339_assistant_installation_prompts.sql`):

1. **Prompts attach strictly to fixed, registered domain capabilities and panels — never to dynamic skins or dock IDs:**
   - Under `ManageAssistantPrompts`, administrators author versioned guidance once per registered scope: `application`, `tool:<tool>`, `panel:<panelKind>` (where existing standalone pages such as `blotter`, `curves`, `iso_ftr_auctions`, `iso_virtuals`, `iso_lmps`, `risk_jobs`, and `facility_outlook` *are* the registered `panelKind`s), and `provider_test:*`.
   - User-created skins and composed dock IDs are never prompt scopes and require zero per-skin administrator configuration.
2. **Registered panel-scope catalog table (retiring string-patched `assistant.is_prompt_page`):**
   - Replace the hardcoded SQL `IN (...)` allowlist in `assistant.is_prompt_page(text)` with a relational catalog table `assistant.prompt_panel_scopes(panel_kind text PRIMARY KEY, module_code text NOT NULL)` owned by `openetrm_security_owner`. Core and product-module migrations insert their own panel rows rather than string-patching a shared SQL function body (also resolving that cross-module SQL coupling in [2026-12-05-core-and-product-modules-design.md](2026-12-05-core-and-product-modules-design.md)).
3. **Unified multi-scope turn pinning (retiring single-row `assistant.turn_prompt_pins`):**
   - Drop `assistant.turn_prompt_pins` and pin every deduplicated `panel:<panelKind>` mounted in the turn's validated `page_report` directly into `assistant.turn_instruction_pins(turn_id, scope)` alongside `application` and `tool:<tool>`.
   - Enforce explicit bounds at admission: at most **6 mounted panels** per composed dock, and a declared combined panel-prompt budget (refusing admission or explicitly rejecting oversubscribed configurations rather than silently dropping or truncating pinned governance text).
   - `assistant.start_turn` returns the pinned `panelPrompts` map keyed by `panelKind` alongside `applicationPrompt` and `toolPrompts`.
4. **Composite `page_report` and multi-panel tool dispatch (`PageReports.cs`, `AssistantOperations.cs`, `assistant-pages.ts`):**
   - Adopt one canonical `page_report` shape for both standalone views and composed docks (D541: no dual single-page vs. multi-panel reader):
     ```json
     {
       "panels": [
         { "panelId": "p1", "kind": "iso_ftr_auctions", "selection": { "..." : "..." } },
         { "panelId": "p2", "kind": "blotter", "selection": { "..." : "..." }, "layout": { "details": false, "charts": false, "poppedOut": false } }
       ],
       "focusedPanelId": "p1"
     }
     ```
     A standalone page is simply a 1-element `panels` array. The active perspective/skin name stays presentation metadata and never replaces registered panel kinds.
   - `PageReports.Require()` validates every entry in `panels[]` with the exact registered per-`kind` parser, rejecting unknown or inactive-module kinds, duplicate `panelId`s, >6 panels, or a `focusedPanelId` absent from `panels`.
   - `read_current_page` and `read_page_digest` default to `focusedPanelId` or accept an explicit `panelId` to inspect another mounted panel, checking live current permissions for that panel's read tool on every call.
   - `discover_page_operations` accepts an optional `panelId` (defaulting to `focusedPanelId`, or unioning mounted `panelKind`s when requested) and returns only operations allowed by the caller's live permissions and active modules.
   - `Navigate` focuses an already-mounted panel inside the active dock when present, or navigates to the target registered panel/page without bypassing perspective leave guards.

---

## 8. Delivery Order

1. **Phase 1 — Perspectives, Built-In Presets, and AI Perspective Proposals (merged PR #532; deployment qualification remains separate):**
   - Migration `0523_presentation_perspectives.sql`, backend validator/store (`src/OpenEtrm.Api/Perspectives.cs`), and `/api/perspectives/*` routes.
   - Top-of-sidebar Perspective switcher preserving `#scheduling-desks` inside `All` (while curated presets and personal perspectives apply their declared `schedulingDesk` automatically; `Power & ISO` includes `iso-auctions` and `Risk & Settlements` includes `fx-markets`) and preserving every existing page ID, permission gate, leave guard, and pending-command recovery path.
   - Personal perspective editor (clone preset, pick/reorder entries and pinned Blotter views, pick landing page, switch/delete).
   - `AssistantOperations` registration (`perspectives.catalog_v1`, `perspectives.save_v1`, `perspectives.select_v1`, all `CurrentOnly = true`, deletion excluded) with structured plain-language proposal summary and target rename/stale warnings.
2. **Phase 2A — Panel-Scoped Assistant Prompt Governance and Canonical Composite `page_report` Cutover (D562, merged PR #544; deployment qualification remains separate):**
   - Migration `0528_assistant_panel_scopes.sql` (`turns_v24`) retiring `assistant.is_prompt_page(text)`, single-row `assistant.turn_prompt_pins`, and superseded `start_turn` wrappers in favor of relational `assistant.prompt_panel_scopes(panel_kind, module_code)`, `pg_dump`-safe `SECURITY DEFINER` `scope_check` triggers, unified multi-scope `assistant.turn_instruction_pins`, an explicit 18,000-character combined open-panel prompt budget (`panel_prompt_budget_exceeded`, HTTP 409), and canonical composite `page_report` (`panels[]` + `focusedPanelId`, 1–6 panels, ≤ 12,288 bytes).
   - Composite `PageReports.cs`, focused-first deduplicated `TurnWorker.Instructions`, per-panel `panelId` / `"mounted"` tool dispatch on `read_current_page`, `read_page_digest`, and `discover_page_operations`, full per-panel D549 `PageSettings` isolation, and updated TypeScript assistant panel/prompt/walkthrough modules (`web/src/assistant-*.ts`, `web/src/page-prompts.ts`).
3. **Phase 2B — Composed Multi-Pane Docks and Linked Selection Channels (D579, implemented on local branch; deployment qualification remains separate):**
   - Closed 6-kind backend-validated composable panel registry (`blotter`, `curves`, `iso_auctions`, `risk_jobs`, `jobs`, `parties`) inside `presentation.perspectives` `version: 1` (zero new migration; ≤ 8 docks, ≤ 6 panels per dock, panel title ≤ 40 chars, split depth ≤ 3, `minOpenGroups: 1` parity, canonical lowercase UUID scope bounds ≤ 64 per panel / ≤ 128 per dock) hosted in `web/src/dock.ts` (`web/src/composed-dock-view.ts`, `web/src/composed-panels.ts`), plus built-in `Power & ISO Desk` dock on the `Power & ISO` preset.
   - Strict identifier-only selection channel bus (`web/src/selection-channel.ts`, channels `a`–`d`, bounded FIFO queue, zero financial figures), independent per-panel authorized backend reads under the shared header close/cutoff, explicit refusal cards for unavailable panels, and D558 shared acceptance/recording flow (`tests/browser/composed-dock-flow.mjs`, `tests/browser/record-composed-dock.mjs`).
4. **Phase 3 — Workspace-Shared Templates (proposed, opt-in):**
   - Separate explicitly authorized table (`presentation.perspective_templates`) allowing designated workspace leads to publish read-only team templates that members may clone or adopt explicitly.

---

## 9. Verification and Review Gates

- **TDD first:** Failing backend validator, RLS, idempotency, prompt-pinning, and frontend navigation tests written before implementation.
- **Schema and injection checks:** Reject extra JSON properties, duplicate JSON keys, lone UTF-16 surrogates, >24,000-byte PostgreSQL `jsonb` payloads, duplicate names, reserved preset names, unknown/inactive page or panel IDs, non-canonical/oversized scope UUID lists, invalid curve codes, `linkChannel` on panels where `SupportsChannels = false`, financial context keys (`snapshotId`, `knownAt`, `asOf`), and unimplemented fields (`defaultFilters`).
- **Authorization and RLS isolation:**
  - User A cannot read, update, select, or delete User B's perspectives.
  - Revoking a role permission immediately flags that entry in `unavailableEntries` and hides it inside an active perspective on next refresh; direct navigation and panel reads still refuse server-side.
  - Service/agent principals, API tokens, pilot runs, disabled accounts, and zero-permission accounts cannot read or write `presentation.perspectives` directly; assistant proposals execute solely after human confirmation.
  - Direct human presentation mutations (`save`/`delete`/`select`) remain permitted while viewing historical market or knowledge contexts (matching `TableViews`, `DashboardLayouts`, and `UserPreferences`) without mutating financial data or altering retained financial reads; assistant perspective operations enforce `CurrentOnly = true`.
- **Panel-scoped prompt governance and composite `page_report` checks (Phase 2):**
  - Asking from a 3-panel composed dock pins all 3 deduplicated `panel:<kind>` prompts alongside `application` and `tool:*` in `assistant.turn_instruction_pins`; later edits to any panel prompt never alter earlier turns.
  - Reject composite `page_report` containing an unknown or inactive-module `panelKind`, duplicate `panelId`, >6 panels, invalid `focusedPanelId`, or a malformed per-panel `selection`.
  - Verify `read_current_page` and `discover_page_operations` enforce live permissions per mounted panel independently (a mounted panel whose read permission was revoked refuses rather than leaking data through another panel's turn).
  - Verify zero admin prompt entry is needed when a user or assistant creates a new perspective or composed dock.
- **D238 idempotency and concurrency:** Replaying an identical `request_id` returns the first outcome (even after mutable referenced state changes or a pinned Blotter view is deleted); reusing `request_id` with a different body or operation refuses (`perspective_request_conflict`); stale `expectedVersion` refuses (`perspective_conflict`).
- **Browser checks:** Switching perspectives respects `mayLeave` unsaved-edit prompts and never discards a `PendingCommand`; switching to `All` always restores every permitted page; all labels remain plain domain language.
- **Independent adversarial review:** Required for RLS policies, `security.perspective_identity()`, assistant proposal rendering/confirmation, Phase 2 multi-panel prompt pinning/isolation, and cross-window channel parsing.

---

## 10. Owner Decisions

- **Resolved for Phase 1:**
  1. **UI terminology:** **Perspectives** (explicitly distinct from `security.workspaces`).
  2. **Scheduling desk switcher compatibility:** `All` retains `#scheduling-desks` (`Gas | Power | Crude | LNG`) so shared `Trade deliveries` remains switchable by desk; curated built-in and personal perspectives apply their `schedulingDesk` automatically when opening `Trade deliveries` or `Facilities`.
  3. **Phase 1 scope:** Ship Phase 1 locally first (migration `0523_presentation_perspectives.sql`, backend validation/RLS/API, top-of-sidebar Perspective switcher, personal perspective editor with preset cloning, pinned Blotter views, landing view, and AI `perspectives.catalog_v1` / `perspectives.save_v1` / `perspectives.select_v1` with structured plain-language proposal summary and optional atomic `activate` on save).
- **Remaining for Phases 2–3:**
  4. **Phase 2 assistant cutover & composed docks:** Retire single-row `assistant.turn_prompt_pins` and `assistant.is_prompt_page(text)` in favor of `assistant.prompt_panel_scopes`, multi-panel `assistant.turn_instruction_pins`, and canonical composite `page_report` (capped at 6 mounted panels per composed dock) before shipping composed multi-pane docks and typed selection channels.
  5. **Phase 3 shared templates:** Decide later whether opt-in workspace-shared read-only templates (`presentation.perspective_templates`) are needed and which role publishes them.
