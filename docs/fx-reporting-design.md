# FX curves and reporting-currency P&L

Status: selected design, 2026-11-30; user-supplied FX tables, connected FX
conversion, reporting translation and symmetric FX risk
([D552](decisions.md#d552--first-class-user-supplied-fx-tables-connected-fx-conversion-symmetric-fx-risk-and-the-fx-markets-workspace),
migration `0520_fx_tables_and_discount_defaults.sql`), durable `risk.jobs` FX
table pinning and persisted `fx_convert` custom curve nodes
([D563](decisions.md#d563--durable-fx-risk-job-table-pinning-and-persisted-fx_convert-custom-curve-nodes),
migration `0529`), and cross-currency `SidedInstrument` FX Forward / FX Swap
hedges ([D565](decisions.md#d565--cross-currency-sidedinstrument-legs-and-bookable-fx-forward-and-fx-swap-hedges),
migration `0531`) are **merged on `master`** (PR #531 and PR #554; deployment
qualification remains separate).
[D509](decisions.md#d509--initial-fx-development-scope) records the initial
scope; [D511](decisions.md#d511--fx-first-delivery-contracts) selects the CIP
curve and P&L contracts; and
[D510](decisions.md#d510--original-and-restated-native-pl-contexts) covers
independent endpoint cutoffs.

Implemented (merged on `master` via PR #531 and PR #554):
- Managed same-anchor CIP FX curves, scheduled fixing selection, exact-date
  settlement, explicit direct/inverse/two-leg paths, reporting P&L over
  complete native points (including translated commission/fee P&L via
  `FxCommissionPnl`) and recorded dated-cash conversion.
- Immutable user-supplied FX spot/forward tables (`FxObservedTable`, migration
  `0520_fx_tables_and_discount_defaults.sql`) with explicit interpolation
  (`fx_table_linear_days_v1`, `fx_table_exact_pillar_only_v1`,
  `fx_table_spot_only_v1`) and extrapolation (`none`, `flat_nearest_pillar_v1`)
  policies, CSV parsing in the managed backend, explicit triangulation path
  discovery/prompts, unit-price + multiplier conversion (`ExactUnitPrice`),
  D238 command receipts and D375 commit-certified knowledge cutoffs.
- Connected calculation graph `ConnectedFxConvert` / persisted `fx_convert`
  custom-curve nodes (`0529`, D563), immutable `GraphSession<T>.WithOverlay(...)`
  and `FxShift` scenarios preserving pre-FX curve digests.
- Durable `risk.jobs` and `risk-worker` FX table pinning (`0529` / `0531`,
  `risk.job_fx_tables` supporting `reporting_fx_v1`, `custom_curve_fx_v1` and
  `instrument_fx_v1` with lease-fenced `risk.read_job_fx_tables`, D375 cutoff
  enforcement and bit-for-bit interactive/worker parity).
- Bookable cross-currency `FxForwardInstrument` (2 `CurrencyCashSide`s) and
  `FxSwapInstrument` (4 `CurrencyCashSide`s) hedges (`0531`, D565) with
  D417/D516 canonical cross-book unit reuse, D542 `trading_ledger.fx_trade_revisions`
  + official view `trading.fx_trade_revisions`, `MultiCurrencyDefaultDiscounting`
  (independent Base and Quote Rate Rho), explicit `fx_two_curve_spot_pv_v1` /
  `fx_observed_forward_pv_v1` policies, `/api/fx/trades/*`, Blotter `fxValuation`
  integration (failing closed with `fx_table_not_selected` when omitted),
  FX-only sensitivity runs (`bumps = []`), native `fxRisk` reporting and the
  presentation-only FX deal ticket / inspection UI (`web/src/fx-trade-view.ts`).
- Live API and UI integration: `/api/fx/*` endpoints (`workspace`,
  `tables/save`, `tables/convert`, `tables/paths`, `fixings/record`,
  `currency-discount-defaults`, `dated-cash`, `trades/*`), **Markets → FX
  markets** workspace (`web/src/fx-workspace.ts`), Blotter `reportingFx` and
  `fxValuation`, Trading P&L table-backed `fx` selection, and Portfolio Risk
  `reportingFx` + `fxValuation` + `fxBumps` (`FxPortfolioRisk` base/up/down
  repricing producing exact FX Delta and non-zero inverse-pair FX Gamma).

Remaining open: population replay, database/report adapter for `FxDatedCash`,
cross-currency correlation marks / `CorrelationShift`, Black-76 quanto/compo and
cross-currency HRCO payoffs (Phase 4A), FX maturity cash-settlement lifecycle
(`fx_delivery_due`), and hosted deployment qualification.

## FX markets workspace: write forms and authorization

`GET /api/fx/workspace` states, under `permissions`, which of the three write
forms **Markets → FX markets** offers the person reading it:

| Flag | Form | Permission | Endpoint that enforces it |
| --- | --- | --- | --- |
| `canWriteTables` | Record or revise FX table | `WriteMarketDefinitions` | `POST /api/fx/tables/save` |
| `canImportFixings` | Record fixing release, on a selected CIP curve | `ImportObservations` | `POST /api/fx/fixings/record` |
| `canSealDefaults` | Set currency discount default | `SealMarketDefinitions` | `POST /api/fx/currency-discount-defaults` |

A flag is true when the person is working in current knowledge and their
request holds the permission at that moment (`security.has_permission`, the
test each endpoint applies to its caller). Working in current knowledge means
both that the session has no selected market context and that the read is a
current-knowledge read. Every other read states all three false, because a
replay offers no write: a read while the person views a selected market
context, and a read in another knowledge mode such as a historical cutoff
(`knowledgeMode=at`). The read also states `working`: true exactly when it is a
current-knowledge read in working data, so the page can say why a replay offers
no form. The workspace's catalog scope and `ReadMarketData` are already required
to read it.

The flags are presentation only and grant nothing. Each endpoint requires
`ReadMarketData`, its own permission and the catalog scope in its own write
context (`security.fx_authority` with `writing = true`), checks them again when
its command commits, and answers `403` to a caller without them whatever a read
stated. A caller who holds them is refused `422 historical_read_only` while the
session views a selected market context (see
[the selected market context and the market date](#the-selected-market-context-and-the-market-date)).

The read cannot ask `security.market_access` about these permissions. It binds
a market context to resolve its knowledge view, and `market_access` answers a
permission other than `ReadMarketData` only in a write context, which a request
with a bound market context is not.

Two defects kept every person from these forms, and both are corrected on
branch `claude/exciting-curie-dd5mfl` (pending review and merge; see
[verification](verification.md#fx-markets-write-forms-follow-the-persons-permissions-claudeexciting-curie-dd5mfl)):

- The D552 workspace read asked `security.market_access` and so stated all
  three flags false for every person, although the endpoints accepted the same
  people over HTTP.
- Navigation to **Markets → FX markets** set the page title but never showed
  the page's section, so the workspace was drawn where nobody could see it.

Recording a fixing on a synthetic CIP curve found two more, corrected on the
same branch:

- `security.record_fx_fixing` (0520) refused every correction of a fixing,
  because the variable holding the corrected observation is named like a column
  of `market_data.observations`, which PL/pgSQL reports as an ambiguous column
  reference. Migration 0545 renames the variable and changes nothing else. A
  correction keeps the source event, curve, anchor and original publication
  time of the fixing it corrects, names it in `correctsObservationId` with a
  new `sourceRevisionId`, and is a new revision of the same release
  (`firstObservationId`), visible only from its own knowledge time.
- Each of the page's tables (FX tables and their rates, CIP curves, fixings,
  discount defaults and dated cash) passed its rows' identities where the
  shared table takes its column identities, so it drew one column per row: a
  single curve showed only its name, two fixings only their anchor and
  published times. The tables now name their columns, and their rows by the
  record each shows. Dated cash rows stay keyed by position: their item names
  are typed by the person and need not differ.

### The selected market context and the market date

D589, on branch `claude/intelligent-allen-90r7cj` (stacked on
`claude/exciting-curie-dd5mfl`; both pending review and merge; see
[verification](verification.md#fx-markets-follow-the-headers-market-context-and-ask-for-a-market-date-claudeintelligent-allen-90r7cj)),
brings the FX endpoints under the rules every other market page follows:
historical requests keep their selected context and stay read-only, and no read
takes its market date from the clock.

| Request | Working data | Session viewing a selected market context |
| --- | --- | --- |
| `POST /api/fx/tables/save`, `/fixings/record`, `/currency-discount-defaults` | As before | `403 access_denied` without the endpoint's permission; with it, `422 historical_read_only`, a retry of a recorded request included. Nothing is recorded. |
| `GET /api/fx/workspace` with no `effectiveOn`, `knownAt` or `knowledgeMode` | Current knowledge at the snapshot's date; `422 fx_market_date` with no `snapshotId` | The selected context, retained as selected, with the named snapshot when there is one; `working` is false and no write is offered |
| `GET /api/fx/workspace` stating a knowledge view | That view; `422 fx_market_date` when neither `effectiveOn` nor `snapshotId` gives its date | A stated cutoff (`knowledgeMode=at`, as the P&L page sends) is read as stated, at that cutoff; current knowledge, stated or implied by a mode left out, is `422 fx_read_context` |
| `POST /api/fx/tables/convert`, `/tables/paths`, `/dated-cash` | As stated; `422 fx_market_date` without `effectiveOn` | As stated for a cutoff; `422 fx_read_context` for current knowledge |

A write is denied before it is refused: `security.has_permission` is checked
first, so a person without the permission still receives `403`. The refusal
comes before any request lookup, so a retry of a recorded request answers its
first outcome again only once the person returns to working data
(`POST /api/market/current`), as the sibling write routes do.

A selected market context is a historical view or a live view; both set it, and
both refuse the writes. Opening **Markets → FX markets** pauses a live view, as
every page outside the market pages does, so the page meets only a historical
view. The refusal of current-knowledge reads keeps a read that
states no cutoff from substituting current data for the selected view. It is
not an authorization boundary: a stated cutoff is read at that cutoff, even one
later than the selected context's, as it would be in working data.

The page sends the header's snapshot and no knowledge view, so it reads the
context the header selected. While it does, it shows **Historical view is
read-only. Return to working data to record FX tables, fixings or currency
discount defaults.** above the tabs and offers no form; its conversion, path and
dated-cash reads state the workspace read's own date and knowledge cutoff. With
no market close chosen in working data it shows **Choose a market close in the
header to read FX markets.** in place of the workspace rather than an error.

Remaining:

- The fixing form is drawn for a selected CIP curve, and only the FX workspace
  check's fixture (`tools/check_fx_workspace.py`, which the `fx-markets`
  recording also uses) defines one: the synthetic EUR/USD curve `fx_eur_usd`.
  The ordinary preview defines none, so there it offers the fixing form to
  nobody.
- The browser acceptance flow shows which forms each person is offered, the
  editor's read-only historical view and the prompt for a market close. It
  submits none: saving and the refusals are checked over HTTP, and by the page's
  own test against a supplied workspace read.
- In a selected market context a stated cutoff is not bounded by the selected
  context's: a later cutoff reads later knowledge. Bounding it, and how the P&L
  page would then state its cutoff, is a decision still to make.
- A read that states a cutoff resolves and binds its own context exactly; it
  does not take the close-in-force binding that the selected context's retained
  read takes. This predates D589.
- In working data the workspace read takes its market date from the UTC date of
  the snapshot's instant, not the snapshot's business day, so a snapshot whose
  instant falls on another UTC date reads that date. This predates D589.
- With no snapshot chosen, the P&L page's FX currency and table choices are
  hidden without a note, as any failed FX read there hides them.

## Value basis and first consumers

Translation must consume a declared measure, valuation instant and funding
context. A factor of one does not identify the measure: genuine PV can have a
unit factor under a selected zero-rate policy.

| Native result | Selected treatment |
| --- | --- |
| Remaining PV at valuation instant t | Convert with valuation-effective X(t), retaining the native PV and its contract |
| Deterministic nominal cash N payable at exact T > t | Report forward-converted future cash N × F(t,T), clearly labelled with T; PV is N × F(t,T) × D_Q(t,T) under an explicitly selected compatible funding context |
| Due or overdue unpaid cash, T <= t | Reuse the native due/unpaid valuation policy and convert its current remaining PV with X(t); the existing nominal policy gives N × X(t) |
| Generic undiscounted model value, stochastic payoff aggregate, execution P&L or horizon value | No automatic conversion into remaining PV; translated P&L is unavailable until that measure has a qualified conversion contract |

An undiscounted swap, LNG value, option model or lifecycle projection cannot be
made eligible by guessing a cash date. In particular, multiplying a stochastic
foreign payoff estimate by a forward is not a general cross-currency model.
Native diagnostic values remain available under their original meanings.

The managed dated-cash consumer reads **existing recorded currency-cash
memberships**: premiums, determined commissions and finalized settlement
obligations. It displays owned remaining nominal cash and its forward-converted
amount at each future due date, with optional explicitly selected PV. Due unpaid
amounts retain their original due dates and native remaining-value policy; do not
construct a backward forward, move the due date or treat due as paid. Actual paid
amounts are excluded. It consumes the existing Instrument/Side current PV,
preserves native ownership/quantity, and checks numerical funding compatibility
with its selected currency curve. Fully paid cash requires no FX input.
Commissions remain outside gross P&L. This is the executable component consumer
of longer-dated forwards; its database/report adapter remains open.
Future cash from different dates is not summed and labelled present value.

Existing currency-specific rates and Side cash schedules supply the calculation.
The converted reporting projection never changes native economic terms or
discounting. Forward/PV equality requires matching funding conventions.

## Fixing and curve bundle

Select `fx_same_anchor_bundle_v1`. A bundle contains the ordered exact pair
B/Q (rate in Q per B), mid spot S, source trade date, spot value date s,
**one valuation-effective anchor a**, and exact base/quote discount definitions
and their input receipts. Spot belongs to a; both curves are evaluated at a,
with all underlying observations eligible at or before a. Curve definitions
retain their own day count, compounding, interpolation and numerical policies.

The profile explicitly names the source and regional close session that produces
these complete bundles, including its release schedule and clock. First delivery
seeds a spot observation and both currency curve contexts at every supported
bundle anchor. A raw external fixing is incomplete; neither “latest close” nor
a different session supplies its curves. Older curve valuations require a future
explicit rebasing contract, not automatic reuse. Older pillar observations can
still be valid inputs to a curve explicitly evaluated at a.

Keep observation/valuation anchor a, original source publication p, platform
knowledge time and conversion instant u distinct. For cash require
`a <= p <= u`; all selected revisions must be visible at the report's cutoff.
A correction can revise evidence for the original anchor, not introduce market
observations after it into frozen carry.

## Fixing selection and carry

Select `fx_scheduled_final_mid_v1`: endpoint valuation consumes the exact
bundle retained by its selected close. Cash consumes the latest **scheduled**
bundle whose release was due by payment time u; its original publication must
also be at or before u, with a final revision visible at the selected cutoff.
A missing expected bundle cannot be skipped in favour of an older one.
Corrections resolve under the knowledge cutoff without replacing source dates.

For a 10:00 payment whose named profile publishes daily at 16:05, use the prior
scheduled 16:00-anchor/16:05-release bundle and its two curves. For a 16:10
payment, that day's bundle is required. An unavailable expected bundle makes the
translation unavailable. The cash profile is explicitly selected, not inferred
from either endpoint's region.

Select `fx_scheduled_gap_frozen_curves_v1`: carry only through a gap allowed
by that publication schedule, up to **168 elapsed hours from a**. The proposed
synthetic fixture includes a longest five-day publication gap; two extra days
provide a protective age ceiling, never permission to skip a due release.
Publication and settlement calendars remain separate. A longer closure requires
another explicit policy version.

Every translation after a, including same-day cash after publication, consumes
the bundle's spot and both curves covering u and s. This cost is intentional:
using raw S as immediate cash would mix spot-value-date money with endpoint PV.
Carried values are derived and retain age, reason and original receipts. Close
capture must explicitly retain any carry; report reads cannot repair missing
close inputs. Actual payment dates are never shifted by FX calendars.

## Forward and immediate conversion

For positive discount factors from the bundle at a:

```text
F(a,T) = S(a,s) × [D_B(a,T)/D_B(a,s)] / [D_Q(a,T)/D_Q(a,s)]
X(a)   = S(a,s) × D_Q(a,s)/D_B(a,s)
X_carried(u) = F(a,u)
X(a) × D_B(a,T) = F(a,T) × D_Q(a,T)
```

A current bundle has a=t. The same retained factors supply every route; dates
outside either curve's coverage are unavailable. Zero-basis covered interest
parity is a selected synthetic construction, not a prediction of future spot;
[the BIS describes the parity and basis distinction](https://www.bis.org/publications/cip-fx-swaps-cross-currency-swaps-and-factors-move-basis).
Nonzero basis and observed-forward calibration remain later consumers.

## Settlement calendars and exact currencies

Select pair-specific, versioned source trade-date/value-date rules:
EUR/USD and GBP/USD T+2; USD/CAD T+1. Their settlement-centre calendars are
respectively TARGET/New York, London/New York and Toronto/New York.
These synthetic profiles require qualification; they are not universal market rules.
Each additional populated currency needs its own supported profile.

The initial synthetic T+2 profiles require two eligible foreign-currency days
after trade date, excluding weekends; the final date must also be USD eligible.
The CAD profile requires one CAD-eligible day and a USD-eligible final date.
Thus an intervening USD-only holiday can differ from a holiday on the value
date. Source trade dates are explicit; source day-roll/cutoff rules, DST,
calendar versions and coverage are validated. The first source-date rule uses
the captured source clock's local anchor date with no next-day roll, and an
explicit settlement clock/time resolves the exact spot instant. An unrelated
trade date or a shifted time on the right value date is refused. Production calendars need separate
qualification. First delivery queries exact maturities; it does not generate
standard tenors or adjust existing contractual cash dates.

Use an explicitly selected direct, inverse or triangulated path. Normalize legs
with different spot dates to a common value date before multiplication.
No cross-reference-revision currency mapping exists: refuse it in first delivery,
even when codes match. Same-exact-currency conversion is one. A pair definition
contains two exact currency references; any permitted reference revisions are
explicit in that definition, never matched by code.

## Numerical policy

Select `fx_reporting_leaf_half_even_18_v1`:

- Consume discount factors from their retained rate policy, currently
  `rate_curve_lattice30_to_even_18_v1`; they have already rounded to 18 places.
  Keep X and F as reduced exact ratios of those factors. Do not round the FX rate
  for display and then reuse it in calculation.
- Apply native signed quantity once. Translate each full owned holding/binding
  or cash allocation, then round that monetary leaf **once to 18 decimal places,
  ties to even**. Retain native exact amounts and exact leaf calculation evidence.
  A requested PV uses the unrounded future conversion, not a rounded nominal row.
- Aggregate the resulting scaled integers exactly; never round worker subtotals.
  Stable native leaf identities must be identical across partitions. A correction
  subtracts separately rounded original/revised leaves, not a separately rounded
  correction amount. Display/currency-minor-unit rounding does not feed results.
- Limit reduced per-operation rational numerators/denominators to 4096 bits,
  cancelling before multiplication. Two bounded operands need at most 8192-bit
  product/denominator scratch and 8193-bit addition scratch; reduce and check the
  result after each operation. Check before multiplying a leaf by 10^18 for
  quantization. Admit each aggregate only if the sum of absolute scaled leaf
  values fits 4096 bits; this bounds all intermediate totals independently of
  ordering or partitioning, even when positive and negative leaves cancel.
  The implemented P&L consumer retains original converted leaves through final
  aggregation; its API does not accept worker subtotals as replacement leaves.
- Range failure makes the affected reporting aggregate unavailable, not rounded
  more coarsely. Native results are unaffected. No unbounded portfolio-wide sum
  of rational values or rational rounding errors is required.

The translation quantization bound is 0.5 × 10^-18 per rounding operation,
counting both endpoint/version evaluations; a matched difference can contribute
10^-18. This does not bound the rate engine's own approximation error.
Fee bridges retain independently computed local event/subinterval quantization
adjustments, summed as integers. Lifecycle conservation checks also distinguish
bounded leaf-quantization differences from economic movement when an event
splits or merges holdings. Compute such explanations locally without changing
the gross-P&L identity; neither bridge may use an unexplained residual or rebuild
an unbounded exact aggregate merely to calculate roundoff.

## Completeness and failure boundary

Run native accounting and reporting conversion as distinct result sections.
If native accounting is complete but any required FX/basis/date input is missing,
retain native totals, list affected holdings/allocations, and mark the **requested
reporting-currency total unavailable**. Available converted rows are explicitly
partial; do not display their subtotal as the full result. A new source/target
currency combination is a coverage gap, not zero.

Missing FX for one source currency need not hide other native currency totals.
Commission payment translation has its own completeness status: missing fee FX
does not suppress otherwise complete gross reporting P&L.
Native accounting failures keep their existing refusal behavior. Authorization,
malformed context and integrity failures do not produce financial partial results.
Unavailable optional Greeks affect explanation only, not a complete actual P&L.

## P&L, revisions and fees

Use original endpoint PVs and event-effective cash conversions:

```text
gross P&L = closing value - opening value + period economic cash
          + prior-cash knowledge adjustments - non-earning transfers
```

Keep native allocation revision/amount/knowledge time separate from FX bundle
revisions. Do not feed translated copies into native `AccountingFlow` or invent
payment revisions when historical FX changes. An unchanged EUR +100 receipt
corrected from 1.10 to 1.12 USD/EUR has native adjustment zero and reporting
prior-cash adjustment USD +2.

An as-known report retains opening FX under opening knowledge; a later correction
of that opening quote does not rewrite it or become a cash adjustment. A restated
run recomputes both endpoints under its later cutoff. Historical cash corrections
appear separately because the native accounting contract compares accumulated
cash facts across cutoffs. This asymmetry is intentional.

Commission balances remain nominal and separate. Native signed unpaid U=A-P,
where A is recognized determinations/reversals and P is payments. For the fee
balance bridge, recompute opening unpaid/FX under closing knowledge, state the
difference as a prior-knowledge adjustment, then add translated period fee facts,
subtract payments and add independently calculated FX movement on outstanding
balances between events, plus explicit quantization adjustments.
This restated-opening bridge explains a balance; it is not the gross-P&L identity.
Prior corrections must not also be added a second time as event flows.

Paid trade cash stops carrying trade FX exposure; subsequent bank-balance FX
requires its own owner/consumer. Contractual fee Sides retain their economics:
D496 separates commissions, not every charge named a fee.

## Risk contracts and remaining integration

Native Instrument/Side PV remains authoritative. Shared managed reporting
valuation adds declared conversion dependencies and revalues through the same
base/up/down scenario boundary. Risk must not multiply completed native risk by
base FX or infer exposure from nominal amounts.

With EUR/GBP derived through USD, primitive exposure is on EUR/USD and GBP/USD.
A cross-pair display can group those contributions but must not invent a third
independent factor. Quote direction is part of factor identity: a relative shock
to EUR/USD is not the same relative shock to its reciprocal.

Configured native price and volatility shock settings are implemented under
D551; see [curve risk settings](curve-risk-settings.md). FX scenarios retain their
own explicit versioned contracts. Conversion factor identity, units, defaults
and overrides remain pinned with each run.

## Independent acceptance examples

All values below are synthetic. Numeric cases use explicitly supplied factors;
calendar cases are independent of real holiday schedules.

| Case | Inputs and expected result |
| --- | --- |
| Same-day parity and dated cash | S=1.10, EUR DF=.98, USD DF=.95: F=539/475. EUR 100 due at T becomes USD 2156/19 future cash, rounded once if reported; USD PV is 107.80. Future cash and PV cannot share a measure label |
| Deferred spot | Spot-date EUR/USD factors .99/.98, T factors .90/.80, S=1.10: F=1.225, X=49/45; EUR 100 due at T has USD PV 98 |
| Published-then-carried cash | a=2026-11-20 16:00Z, p=16:05Z, u=2026-11-22 12:00Z, s=2026-11-24 00:00Z; S=1.10; base D(u)/D(s)=.999/.998, quote=.997/.996. X_carried=2736261/2487515; EUR +100 translates to USD 109.999778895805653433 after the selected leaf rounding |
| Value-basis refusal | A true PV with unit discount remains eligible; an undated undiscounted option/model total is unavailable, not assigned an inferred T |
| Overdue cash and actual payment | EUR +100 due yesterday remains unpaid: at X=1.10 its current value is USD 110. Hold X fixed; payment today replaces that remaining value with USD +110 economic cash, giving zero gross P&L. No backward forward, shifted due date or inferred payment |
| Market/FX | EUR PV 100 unchanged, X 1.10→1.20: USD P&L 10. EUR PV 100→105 instead: USD 16, including the .50 interaction |
| Fees | EUR unpaid -100 at X=1.10; pay -40 at 1.15; close at 1.20: USD opening -110, payment -46, FX movement -8, closing -72. Correct payment to -45 in a later view: payment -51.75, FX movement -7.75, closing -66 |
| Missing input | Missing Friday bundle prevents Sunday conversion despite a valid Thursday bundle. Native totals survive; requested translated total is unavailable with affected identities |
| Age | Scheduled-gap inputs admit exactly 168 elapsed hours, reject one instant beyond, and never skip an expected release |
| Synthetic USD-only holiday | Trade Fri 2026-11-20; weekends closed, Mon 23 USD closed only: EUR/USD spot Tue 24. Instead close USD Tue 24 only: spot Wed 25 |
| Synthetic local holiday/T+1 | Same trade, EUR closed Mon 23: EUR/USD spot Wed 25. With no weekday closures USD/CAD spot Mon 23; with USD Mon closed, Tue 24 |
| Numerical population | Many distinct fixing denominators: bounded leaf evaluation and exact integer totals; reordered/partitioned rows reproduce values. Test signed ties, corrections, local fee roundoff, range bounds and operation-count error bounds |

These are acceptance cases, not evidence of executed application FX checks. The
[lifecycle qualification plan](pnl-lifecycle-qualification.md) owns population
coverage and native reconciliation. Implementation and verification status are
recorded there separately from policy selection.
