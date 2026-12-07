// Composable panel renderers for Desk Perspectives Phase 2B (D579).
// Every panel performs its own authorized backend read under the shared header Market close and
// knowledge cutoff. Selection channels carry opaque identifiers only — never prices or figures.

import type {PanelReport} from './assistant-pages.js';
import type {ContractDisplaySelection} from './contract-display.js';
import type {Context} from './date-editor.js';
import type {MarketNavigation} from './market-navigation.js';
import {
  curveName,
  deliveryLabel,
  displayInstant,
  displayName,
  friendly,
  pointDate,
  publicText,
  type CurveResult,
} from './market-view.js';
import {
  composablePanelLabels,
  formatUnavailableReason,
  type BlotterPanelConfig,
  type ComposablePanelKind,
  type CurvesPanelConfig,
  type PartiesPanelConfig,
  type PerspectiveDockPanel,
  type RiskJobsPanelConfig,
  type UnavailablePerspectiveEntry,
} from './perspectives-model.js';
import {readPositionFacts, type PositionFact} from './position-facts.js';
import {retainedKnowledge} from './read-references.js';
import {renderRegularTable} from './regular-table.js';
import type {RiskJob} from './risk-view.js';
import {channelLabels, type SelectionBus, type SelectionSignal} from './selection-channel.js';

export type PanelApi = <T>(path: string, body?: unknown, signal?: AbortSignal) => Promise<T>;

export type PanelMarketContext = {
  snapshotId: string | null;
  convention: string;
  historical: Context | null;
  navigation: MarketNavigation | null;
  contractDisplay: ContractDisplaySelection;
};

export type ComposedPanelHostContext = {
  api: PanelApi;
  busy: () => boolean;
  contextDirty: () => boolean;
  zone: () => string;
  context: () => PanelMarketContext;
  bus: SelectionBus;
  openFullPage: (pageId: string, opts?: {curve?: string; blotterView?: string}) => void;
  onReportChanged: () => void;
};

export type MountedComposablePanel = {
  panelId: string;
  kind: PerspectiveDockPanel['kind'];
  label: string;
  body: HTMLElement;
  available: boolean;
  load(): Promise<void>;
  clear(message?: string): void;
  sync(): void;
  refreshDisplay(): void;
  report(): PanelReport | null;
  focusSelection(selection?: Record<string, unknown> | null): Promise<boolean>;
  dispose(): void;
};

export type ComposablePanelBuilder = (spec: PerspectiveDockPanel, ctx: ComposedPanelHostContext) => MountedComposablePanel;

const registeredBuilders = new Map<ComposablePanelKind, ComposablePanelBuilder>();

export function registerComposablePanel(kind: ComposablePanelKind, builder: ComposablePanelBuilder): void {
  registeredBuilders.set(kind, builder);
}

const curveCodePattern = /^[A-Za-z0-9][A-Za-z0-9_.-]{0,63}$/;

export function composedEl<K extends keyof HTMLElementTagNameMap>(tag: K, className = '', text?: string): HTMLElementTagNameMap[K] {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined) node.textContent = publicText(text);
  return node;
}

const el = composedEl;

export function composedPanelHeader(
  spec: PerspectiveDockPanel,
  titleText: string,
  extraControls: HTMLElement[],
  openLabel: string,
  isBusy: () => boolean,
  onOpen: () => void,
  onReload: () => void,
): {bar: HTMLElement; sync: () => void} {
  const bar = el('div', 'composed-panel-bar');
  const left = el('div', 'composed-panel-meta');
  left.append(el('span', 'composed-panel-kind', titleText));
  if (spec.linkChannel) {
    const badge = el('span', 'composed-channel-badge', channelLabels[spec.linkChannel]);
    badge.dataset.channel = spec.linkChannel;
    left.append(badge);
  }
  const right = el('div', 'composed-panel-actions');
  for (const ctrl of extraControls) right.append(ctrl);
  const reloadBtn = el('button', 'secondary', 'Refresh');
  reloadBtn.type = 'button';
  reloadBtn.onclick = () => {
    if (!isBusy()) onReload();
  };
  const openBtn = el('button', 'secondary', openLabel);
  openBtn.type = 'button';
  openBtn.onclick = () => {
    if (!isBusy()) onOpen();
  };
  right.append(reloadBtn, openBtn);
  bar.append(left, right);
  const sync = () => {
    const disabled = isBusy();
    reloadBtn.disabled = disabled;
    openBtn.disabled = disabled;
    for (const ctrl of extraControls) {
      if (ctrl instanceof HTMLButtonElement || ctrl instanceof HTMLSelectElement || ctrl instanceof HTMLInputElement) {
        ctrl.disabled = disabled;
      }
    }
  };
  sync();
  return {bar, sync};
}

const panelHeader = composedPanelHeader;

export function composedErrorMessage(error: unknown, fallback: string): string {
  if (error instanceof Error && error.message) return publicText(error.message);
  return fallback;
}

const errorMessage = composedErrorMessage;

export function isComposedAbortError(error: unknown): boolean {
  return error instanceof DOMException && error.name === 'AbortError'
    || (typeof error === 'object' && error !== null && (error as {name?: string}).name === 'AbortError');
}

const isAbortError = isComposedAbortError;

function buildUnavailablePanel(
  spec: PerspectiveDockPanel,
  unavailable: UnavailablePerspectiveEntry,
): MountedComposablePanel {
  const label = spec.title ?? composablePanelLabels[spec.kind] ?? (unavailable.label || friendly(spec.kind));
  const body = el('div', 'composed-panel composed-panel-unavailable');
  body.dataset.panelId = spec.panelId;
  body.dataset.panelKind = spec.kind;
  const alert = el('div', 'mode-banner composed-panel-refusal');
  alert.setAttribute('role', 'alert');
  alert.append(
    el('strong', '', `${label} is unavailable`),
    el('p', '', formatUnavailableReason(unavailable.reason)),
    el('p', 'field-help', 'Edit this perspective to update or remove this panel, or ask an administrator to restore access.'),
  );
  body.append(alert);
  return {
    panelId: spec.panelId,
    kind: spec.kind,
    label,
    body,
    available: false,
    async load() {},
    clear() {},
    sync() {},
    refreshDisplay() {},
    report: () => null,
    async focusSelection() {
      return false;
    },
    dispose() {},
  };
}

function buildBlotterPanel(spec: PerspectiveDockPanel, ctx: ComposedPanelHostContext): MountedComposablePanel {
  const cfg = spec.config as BlotterPanelConfig;
  const label = spec.title ?? composablePanelLabels.blotter;
  const body = el('div', 'composed-panel');
  body.dataset.panelId = spec.panelId;
  body.dataset.panelKind = spec.kind;

  const status = el('p', 'composed-panel-status', 'Choose a market date to read positions.');
  status.setAttribute('role', 'status');
  const linkBar = el('div', 'composed-link-filter');
  linkBar.hidden = true;
  const tableHost = el('div', 'composed-panel-table');

  let controller: AbortController | null = null;
  let generation = 0;
  let disposed = false;
  let resolvedBookIds: string[] = [...cfg.bookIds];
  let resolvedPortfolioIds: string[] = [...cfg.portfolioIds];
  let linkedBookId: string | null = null;
  let linkClearBtn: HTMLButtonElement | null = null;
  let rows: PositionFact[] = [];
  let total = 0;
  let selectedTrade: PositionFact | null = null;

  function activeBooks(): string[] {
    return linkedBookId ? [linkedBookId] : resolvedBookIds;
  }

  function activePortfolios(): string[] {
    return linkedBookId ? [] : resolvedPortfolioIds;
  }

  function matchCurveCode(fact: PositionFact): string | null {
    if (!fact.marketLabel) return null;
    const curves = ctx.context().navigation?.curves ?? [];
    const exact = curves.find(c => c.code === fact.marketLabel || c.name === fact.marketLabel);
    if (exact) return exact.code;
    const lower = fact.marketLabel.toLowerCase();
    const byName = curves.find(c => c.name.toLowerCase() === lower || curveName(c.code).toLowerCase() === lower);
    return byName?.code ?? null;
  }

  function clear(message = 'Context changed · choose Apply to refresh.') {
    controller?.abort();
    controller = null;
    generation++;
    rows = [];
    total = 0;
    selectedTrade = null;
    tableHost.replaceChildren();
    status.textContent = message;
    ctx.onReportChanged();
  }

  function renderLinkBar() {
    linkBar.replaceChildren();
    linkClearBtn = null;
    if (!linkedBookId) {
      linkBar.hidden = true;
      return;
    }
    linkBar.hidden = false;
    const clearBtn = el('button', 'secondary', 'Clear linked filter');
    clearBtn.type = 'button';
    clearBtn.disabled = ctx.busy();
    clearBtn.onclick = () => {
      if (ctx.busy()) return;
      linkedBookId = null;
      renderLinkBar();
      void load();
    };
    linkClearBtn = clearBtn;
    linkBar.append(el('span', 'field-help', 'Filtered to linked book selection.'), clearBtn);
  }

  function drawTable() {
    if (!rows.length) {
      tableHost.replaceChildren(el('p', 'empty-state', 'No booked positions in this scope.'));
      return;
    }
    const zone = ctx.zone();
    const displayRows = rows.map(fact => [
      fact.tradeReference,
      displayName(fact.book),
      friendly(fact.instrumentType),
      fact.marketLabel ? displayName(fact.marketLabel) : '—',
      fact.deliveryFrom && fact.deliveryTo ? deliveryLabel(fact.deliveryFrom, fact.deliveryTo, zone) : '—',
      [fact.bookedQuantity, fact.bookedUnit].filter(Boolean).join(' ') || '—',
    ]);
    renderRegularTable(
      tableHost,
      `composed-blotter-${spec.panelId}`,
      JSON.stringify([spec.panelId, ctx.context().snapshotId, activeBooks(), activePortfolios(), zone, rows.length]),
      ['Trade', 'Book', 'Instrument', 'Market', 'Delivery', 'Quantity'],
      displayRows,
      [5],
      ctx.busy,
      {
        onRowActivate: index => {
          const fact = rows[index];
          if (!fact) return;
          selectedTrade = fact;
          status.textContent = `Showing ${rows.length} of ${total} positions · Selected ${fact.tradeReference}`;
          ctx.onReportChanged();
          const reference = fact.tradeReference.trim().slice(0, 80);
          if (spec.linkChannel && reference && fact.tradeId && fact.bindingId && fact.bookId) {
            ctx.bus.publish(spec.linkChannel, spec.panelId, {
              kind: 'trade',
              tradeId: fact.tradeId,
              bindingId: fact.bindingId,
              reference,
              bookId: fact.bookId,
              curveCode: matchCurveCode(fact),
            });
          }
        },
      },
    );
  }

  async function load() {
    if (disposed) return;
    if (ctx.contextDirty()) {
      clear('Context changed · choose Apply to refresh.');
      return;
    }
    controller?.abort();
    const abort = (controller = new AbortController());
    const gen = ++generation;
    const market = ctx.context();
    if (!market.snapshotId) {
      clear('Choose a market date above to read positions.');
      return;
    }
    status.textContent = 'Loading positions…';
    try {
      resolvedBookIds = [...cfg.bookIds];
      resolvedPortfolioIds = [...cfg.portfolioIds];
      if (cfg.blotterView) {
        const views = await ctx.api<{version: string; layout: {name: string; bookIds?: string[]; portfolioIds?: string[]}}[]>(
          'table-views/blotter',
          undefined,
          abort.signal,
        );
        if (disposed || gen !== generation) return;
        const matched = views.find(v => v.layout?.name === cfg.blotterView);
        if (!matched) {
          throw Error(`Saved Blotter view "${cfg.blotterView}" is no longer available.`);
        }
        resolvedBookIds = Array.isArray(matched.layout.bookIds) ? [...matched.layout.bookIds] : [];
        resolvedPortfolioIds = Array.isArray(matched.layout.portfolioIds) ? [...matched.layout.portfolioIds] : [];
      }
      const queryContext = {
        snapshotId: market.snapshotId,
        convention: market.convention,
        ...(market.historical ? retainedKnowledge(market.historical) : {knowledgeMode: 'current'}),
      };
      const raw = await ctx.api<unknown>(
        'trading/positions',
        {
          context: queryContext,
          bookIds: activeBooks(),
          portfolioIds: activePortfolios(),
          offset: 0,
          limit: 64,
        },
        abort.signal,
      );
      if (disposed || gen !== generation) return;
      const page = readPositionFacts(raw, 64);
      rows = page.positions;
      total = page.total;
      if (selectedTrade && !rows.some(r => r.tradeId === selectedTrade!.tradeId)) {
        selectedTrade = null;
      }
      status.textContent = total === 0
        ? 'No booked positions in this scope.'
        : `Showing ${rows.length} of ${total} booked positions${cfg.blotterView ? ` · ${cfg.blotterView}` : ''}. Click a row to link sibling panels.`;
      drawTable();
      ctx.onReportChanged();
    } catch (error) {
      if (disposed || gen !== generation || isAbortError(error)) return;
      rows = [];
      total = 0;
      tableHost.replaceChildren();
      status.textContent = errorMessage(error, 'Positions could not be loaded.');
      ctx.onReportChanged();
    }
  }

  let unsub: (() => void) | null = null;
  if (spec.linkChannel) {
    unsub = ctx.bus.subscribe(spec.linkChannel, spec.panelId, (signal: SelectionSignal) => {
      if (disposed) return;
      if (signal.kind === 'book') {
        if (linkedBookId === signal.bookId) return;
        linkedBookId = signal.bookId;
        renderLinkBar();
        if (!ctx.contextDirty()) void load();
      } else if (signal.kind === 'clear') {
        if (!linkedBookId) return;
        linkedBookId = null;
        renderLinkBar();
        if (!ctx.contextDirty()) void load();
      }
    });
  }

  const header = panelHeader(
    spec,
    label,
    [],
    'Open Blotter',
    ctx.busy,
    () => ctx.openFullPage('futures', cfg.blotterView ? {blotterView: cfg.blotterView} : undefined),
    () => void load(),
  );
  body.append(header.bar, linkBar, status, tableHost);

  return {
    panelId: spec.panelId,
    kind: 'blotter',
    label,
    body,
    available: true,
    load,
    clear,
    sync() {
      header.sync();
      if (linkClearBtn) linkClearBtn.disabled = ctx.busy();
    },
    refreshDisplay() {
      if (rows.length) drawTable();
    },
    report(): PanelReport {
      return {
        panelId: spec.panelId,
        kind: 'blotter',
        selection: {
          view: 'blotter',
          mode: 'trades',
          bookIds: activeBooks(),
          portfolioIds: activePortfolios(),
          groupBy: [],
          measures: [],
          tradeId: null,
          instrumentType: null,
          revision: null,
        },
        layout: {pane: {details: false, charts: false}, poppedOut: false},
        ...(selectedTrade ? {focus: {tradeIds: [selectedTrade.tradeId], pivotCell: null}} : {}),
      };
    },
    async focusSelection(selection) {
      if (!selection || Object.keys(selection).length === 0) return true;
      if (selection.view !== 'blotter' || selection.mode === 'pivot') return false;
      if (typeof selection.tradeId === 'string') {
        const found = rows.find(r => r.tradeId === selection.tradeId);
        if (found) {
          selectedTrade = found;
          status.textContent = `Showing ${rows.length} of ${total} positions · Selected ${found.tradeReference}`;
          ctx.onReportChanged();
        }
      }
      return true;
    },
    dispose() {
      disposed = true;
      controller?.abort();
      unsub?.();
    },
  };
}

function buildCurvesPanel(spec: PerspectiveDockPanel, ctx: ComposedPanelHostContext): MountedComposablePanel {
  const cfg = spec.config as CurvesPanelConfig;
  const label = spec.title ?? composablePanelLabels.curves;
  const body = el('div', 'composed-panel');
  body.dataset.panelId = spec.panelId;
  body.dataset.panelKind = spec.kind;

  const curveSelect = el('select', 'composed-panel-select');
  curveSelect.setAttribute('aria-label', `${label} curve`);
  const status = el('p', 'composed-panel-status', 'Choose a curve to read prices.');
  status.setAttribute('role', 'status');
  const summaryEl = el('div', 'composed-panel-kpis');
  const tableHost = el('div', 'composed-panel-table');

  let controller: AbortController | null = null;
  let generation = 0;
  let disposed = false;
  let selectedCurve: string | null = cfg.curve;
  let userSelectedCurve = false;
  let configuredCurveMissing = false;
  let activeTab: 'prices' | 'inputs' = cfg.tab;
  let evaluated: CurveResult | null = null;

  function curveLabel(code: string): string {
    const match = ctx.context().navigation?.curves.find(c => c.code === code);
    if (match?.name) return displayName(match.name);
    try {
      return curveName(code);
    } catch {
      return displayName(code);
    }
  }

  function clear(message = 'Context changed · choose Apply to refresh.') {
    controller?.abort();
    controller = null;
    generation++;
    evaluated = null;
    summaryEl.replaceChildren();
    tableHost.replaceChildren();
    status.textContent = message;
    ctx.onReportChanged();
  }

  function syncCurveChoices() {
    const curves = ctx.context().navigation?.curves ?? [];
    curveSelect.replaceChildren(new Option('Select a curve…', ''));
    for (const c of curves) {
      curveSelect.append(new Option(curveLabel(c.code), c.code));
    }
    configuredCurveMissing = false;
    if (userSelectedCurve) {
      if (!selectedCurve || !curves.some(c => c.code === selectedCurve)) {
        userSelectedCurve = false;
        selectedCurve = null;
      }
    }
    if (!userSelectedCurve) {
      if (cfg.curve !== null) {
        if (curves.some(c => c.code === cfg.curve)) {
          selectedCurve = cfg.curve;
        } else {
          selectedCurve = null;
          configuredCurveMissing = true;
        }
      } else if (!selectedCurve || !curves.some(c => c.code === selectedCurve)) {
        selectedCurve = curves[0]?.code ?? null;
      }
    }
    curveSelect.value = selectedCurve ?? '';
  }

  function selectedObservations(result: CurveResult): NonNullable<CurveResult['observations']> {
    const all = Array.isArray(result.observations) ? result.observations : [];
    const selectedIds = result.inputSelection?.observationIds;
    if (!Array.isArray(selectedIds) || selectedIds.length === 0) return all;
    const allowed = new Set(selectedIds);
    return all.filter(obs => typeof obs.id === 'string' && allowed.has(obs.id));
  }

  curveSelect.onchange = () => {
    if (ctx.busy()) return;
    selectedCurve = curveSelect.value || null;
    userSelectedCurve = selectedCurve !== null;
    configuredCurveMissing = false;
    if (selectedCurve && spec.linkChannel) {
      ctx.bus.publish(spec.linkChannel, spec.panelId, {kind: 'curve', curveCode: selectedCurve});
    }
    void load();
  };

  function drawResult() {
    summaryEl.replaceChildren();
    if (!evaluated) {
      tableHost.replaceChildren();
      return;
    }
    const zone = ctx.zone();
    if (evaluated.summary?.kind === 'contracts' && evaluated.summary.front) {
      const f = evaluated.summary.front;
      summaryEl.append(
        el('span', 'composed-kpi', `Front: ${deliveryLabel(f.deliveryFrom, f.deliveryTo, zone)}`),
        el('span', 'composed-kpi', `Price: ${f.price}`),
        el('span', 'composed-kpi', `${evaluated.summary.contractCount} contracts`),
      );
    } else if (evaluated.summary?.kind === 'rates') {
      summaryEl.append(
        el('span', 'composed-kpi', `${evaluated.summary.maturityCount} maturities`),
        ...(evaluated.summary.firstMark ? [el('span', 'composed-kpi', `First: ${evaluated.summary.firstMark} ${evaluated.summary.markUnitLabel}`)] : []),
      );
    }
    if (activeTab === 'inputs') {
      const obs = selectedObservations(evaluated);
      if (!obs.length) {
        tableHost.replaceChildren(el('p', 'empty-state', 'No source observations recorded for this close.'));
        return;
      }
      const labelsByObsId = new Map<string, string[]>();
      for (const point of evaluated.points) {
        const labelText = point.label
          || (point.deliveryFrom && point.deliveryTo ? deliveryLabel(point.deliveryFrom, point.deliveryTo, zone) : pointDate(point));
        for (const id of point.lineage ?? []) {
          const list = labelsByObsId.get(id) ?? [];
          if (!list.includes(labelText)) list.push(labelText);
          labelsByObsId.set(id, list);
        }
      }
      const rows = obs.map(item => {
        const id = typeof item.id === 'string' ? item.id : '';
        const contracts = labelsByObsId.get(id);
        const contractText = contracts && contracts.length > 0 ? contracts.join(', ') : 'All contracts';
        const sourceText = item.source_code ? friendly(String(item.source_code)) : '—';
        const roleText = item.role ? friendly(String(item.role)) : '—';
        const valueText = item.value !== null && item.value !== undefined ? String(item.value) : '—';
        const observedText = typeof item.observed_at === 'string' ? displayInstant(item.observed_at, zone) : '—';
        const recordedText = typeof item.received_at === 'string' ? displayInstant(item.received_at, zone) : '—';
        return [contractText, sourceText, roleText, valueText, observedText, recordedText];
      });
      renderRegularTable(
        tableHost,
        `composed-curves-inputs-${spec.panelId}`,
        JSON.stringify([spec.panelId, evaluated.snapshotId, evaluated.curve, 'inputs', zone, rows.length]),
        ['Contract / Tenor', 'Source', 'Role', 'Value', `Observed · ${zone}`, `Recorded · ${zone}`],
        rows,
        [3],
        ctx.busy,
      );
      return;
    }
    if (!evaluated.points.length) {
      tableHost.replaceChildren(el('p', 'empty-state', 'No priced contracts at this close.'));
      return;
    }
    const rows = evaluated.points.map(point => [
      point.label || (point.deliveryFrom && point.deliveryTo ? deliveryLabel(point.deliveryFrom, point.deliveryTo, zone) : pointDate(point)),
      String(point.value ?? point.mark ?? '—'),
      point.quote ?? evaluated!.markUnitLabel ?? '—',
      point.expiry ? displayInstant(point.expiry, zone) : '—',
    ]);
    renderRegularTable(
      tableHost,
      `composed-curves-${spec.panelId}`,
      JSON.stringify([spec.panelId, evaluated.snapshotId, evaluated.curve, 'prices', zone, evaluated.points.length]),
      ['Delivery / Tenor', 'Price', 'Unit', `Expiry · ${zone}`],
      rows,
      [1],
      ctx.busy,
    );
  }

  async function load() {
    if (disposed) return;
    if (ctx.contextDirty()) {
      clear('Context changed · choose Apply to refresh.');
      return;
    }
    controller?.abort();
    const abort = (controller = new AbortController());
    const gen = ++generation;
    syncCurveChoices();
    const market = ctx.context();
    if (!market.snapshotId) {
      clear('Choose a market date above to read curve prices.');
      return;
    }
    if (!selectedCurve) {
      clear(
        configuredCurveMissing
          ? 'Configured curve is not available at this close. Select an available curve to inspect.'
          : 'No readable curves in this workspace.',
      );
      return;
    }
    status.textContent = `Reading ${curveLabel(selectedCurve)}…`;
    try {
      const next = await ctx.api<CurveResult>(
        'evaluate',
        {
          snapshotId: market.snapshotId,
          curve: selectedCurve,
          contractDisplay: market.contractDisplay,
          ...(activeTab === 'inputs'
            ? {
                includeSources: true,
                sourceScope: 'curve_lineage_v1',
                definitionScope: 'curve_dependencies_v1',
              }
            : {includeSources: false}),
        },
        abort.signal,
      );
      if (disposed || gen !== generation) return;
      evaluated = next;
      if (activeTab === 'inputs') {
        const obsCount = selectedObservations(next).length;
        status.textContent = `${curveLabel(next.curve)} · ${obsCount} source ${obsCount === 1 ? 'observation' : 'observations'}`;
      } else {
        status.textContent = `${curveLabel(next.curve)} · ${next.points.length} priced ${next.points.length === 1 ? 'point' : 'points'}`;
      }
      drawResult();
      ctx.onReportChanged();
    } catch (error) {
      if (disposed || gen !== generation || isAbortError(error)) return;
      evaluated = null;
      summaryEl.replaceChildren();
      tableHost.replaceChildren();
      status.textContent = errorMessage(error, 'Curve prices could not be loaded.');
      ctx.onReportChanged();
    }
  }

  let unsub: (() => void) | null = null;
  if (spec.linkChannel) {
    unsub = ctx.bus.subscribe(spec.linkChannel, spec.panelId, (signal: SelectionSignal) => {
      if (disposed) return;
      const targetCode = signal.kind === 'curve' ? signal.curveCode : signal.kind === 'trade' ? signal.curveCode : null;
      if (!targetCode) return;
      const curves = ctx.context().navigation?.curves ?? [];
      if (!curves.some(c => c.code === targetCode)) return;
      if (selectedCurve === targetCode) return;
      selectedCurve = targetCode;
      userSelectedCurve = true;
      configuredCurveMissing = false;
      curveSelect.value = targetCode;
      if (!ctx.contextDirty()) void load();
    });
  }

  const header = panelHeader(
    spec,
    label,
    [curveSelect],
    'Open Curves',
    ctx.busy,
    () => ctx.openFullPage('market', selectedCurve ? {curve: selectedCurve} : undefined),
    () => void load(),
  );
  body.append(header.bar, status, summaryEl, tableHost);

  return {
    panelId: spec.panelId,
    kind: 'curves',
    label,
    body,
    available: true,
    load,
    clear,
    sync: header.sync,
    refreshDisplay() {
      if (evaluated) drawResult();
    },
    report(): PanelReport {
      const curves = ctx.context().navigation?.curves ?? [];
      const validCurve = selectedCurve && curveCodePattern.test(selectedCurve) && curves.some(c => c.code === selectedCurve)
        ? selectedCurve
        : null;
      return {
        panelId: spec.panelId,
        kind: 'curves',
        selection: validCurve
          ? {view: activeTab === 'inputs' ? 'observations' : 'curve', curve: validCurve}
          : {view: 'curves', curve: null},
      };
    },
    async focusSelection(selection) {
      if (!selection || Object.keys(selection).length === 0) return true;
      if (selection.view === 'curves') return true;
      if (
        (selection.view === 'curve' || selection.view === 'prices' || selection.view === 'observations')
        && typeof selection.curve === 'string'
        && selection.curve
      ) {
        const curves = ctx.context().navigation?.curves ?? [];
        if (!curves.some(c => c.code === selection.curve)) return false;
        const nextTab = selection.view === 'observations' ? 'inputs' : 'prices';
        const changed = selectedCurve !== selection.curve || activeTab !== nextTab;
        activeTab = nextTab;
        selectedCurve = selection.curve;
        userSelectedCurve = true;
        configuredCurveMissing = false;
        curveSelect.value = selection.curve;
        if (changed || !evaluated) await load();
        else ctx.onReportChanged();
        return true;
      }
      return false;
    },
    dispose() {
      disposed = true;
      controller?.abort();
      unsub?.();
    },
  };
}

function buildRiskJobsPanel(spec: PerspectiveDockPanel, ctx: ComposedPanelHostContext): MountedComposablePanel {
  const cfg = spec.config as RiskJobsPanelConfig;
  const label = spec.title ?? composablePanelLabels.risk_jobs;
  const body = el('div', 'composed-panel');
  body.dataset.panelId = spec.panelId;
  body.dataset.panelKind = spec.kind;

  const status = el('p', 'composed-panel-status', 'Loading recent risk runs…');
  status.setAttribute('role', 'status');
  const linkBar = el('div', 'composed-link-filter');
  linkBar.hidden = true;
  const tableHost = el('div', 'composed-panel-table');

  let controller: AbortController | null = null;
  let generation = 0;
  let disposed = false;
  let jobs: RiskJob[] = [];
  let linkedBookId: string | null = null;
  let linkClearBtn: HTMLButtonElement | null = null;

  function clear() {
    controller?.abort();
    controller = null;
    generation++;
  }

  function renderLinkBar() {
    linkBar.replaceChildren();
    linkClearBtn = null;
    if (!linkedBookId) {
      linkBar.hidden = true;
      return;
    }
    linkBar.hidden = false;
    const clearBtn = el('button', 'secondary', 'Show all runs');
    clearBtn.type = 'button';
    clearBtn.disabled = ctx.busy();
    clearBtn.onclick = () => {
      if (ctx.busy()) return;
      linkedBookId = null;
      renderLinkBar();
      drawTable();
    };
    linkClearBtn = clearBtn;
    linkBar.append(el('span', 'field-help', 'Filtered to runs covering the linked book.'), clearBtn);
  }

  function filteredJobs(): RiskJob[] {
    if (!linkedBookId) return jobs;
    return jobs.filter(j => {
      const books = j.scope?.bookIds;
      const portfolios = j.scope?.portfolioIds;
      if (books && books.length > 0) return books.includes(linkedBookId!);
      return !portfolios || portfolios.length === 0;
    });
  }

  function kindLabel(job: RiskJob): string {
    switch (job.kind) {
      case 'economic_lifecycle': return 'Economic VaR / ES';
      case 'hybrid_monte_carlo': return 'Hybrid Monte Carlo VaR / ES';
      case 'monte_carlo': return 'Monte Carlo VaR / ES';
      case 'historical': return 'Historical VaR / ES';
      case 'parametric': return 'Parametric VaR / ES';
      default: return 'Sensitivities';
    }
  }

  function drawTable() {
    const shown = filteredJobs();
    if (!shown.length) {
      tableHost.replaceChildren(el('p', 'empty-state', linkedBookId ? 'No recent risk runs match the linked book.' : 'No recent risk runs visible to this account.'));
      return;
    }
    const zone = ctx.zone();
    const rows = shown.map(j => [
      kindLabel(j),
      friendly(j.state),
      j.asOf ? displayInstant(j.asOf, zone) : 'Not recorded',
      j.finishedAt ? displayInstant(j.finishedAt, zone) : '—',
    ]);
    renderRegularTable(
      tableHost,
      `composed-risk-${spec.panelId}`,
      JSON.stringify([spec.panelId, linkedBookId, zone, shown.length]),
      ['Kind', 'State', `Market as of · ${zone}`, `Finished · ${zone}`],
      rows,
      [],
      ctx.busy,
      {
        onRowActivate: index => {
          const picked = shown[index];
          const firstBook = picked?.scope?.bookIds?.[0];
          if (firstBook && spec.linkChannel) {
            ctx.bus.publish(spec.linkChannel, spec.panelId, {
              kind: 'book',
              bookId: firstBook,
              portfolioId: picked.scope?.portfolioIds?.[0] ?? null,
            });
          }
        },
      },
    );
  }

  async function load() {
    if (disposed) return;
    controller?.abort();
    const abort = (controller = new AbortController());
    const gen = ++generation;
    status.textContent = 'Loading risk runs…';
    try {
      const loaded = await ctx.api<RiskJob[]>('portfolio/risk/jobs', undefined, abort.signal);
      if (disposed || gen !== generation) return;
      jobs = Array.isArray(loaded) ? loaded : [];
      const suffix = ctx.context().historical ? ' Operational run status remains current.' : '';
      status.textContent = `${jobs.length} recent risk ${jobs.length === 1 ? 'run' : 'runs'}.${suffix}`;
      drawTable();
      ctx.onReportChanged();
    } catch (error) {
      if (disposed || gen !== generation || isAbortError(error)) return;
      jobs = [];
      tableHost.replaceChildren();
      status.textContent = errorMessage(error, 'Risk runs could not be loaded.');
      ctx.onReportChanged();
    }
  }

  let unsub: (() => void) | null = null;
  if (spec.linkChannel) {
    unsub = ctx.bus.subscribe(spec.linkChannel, spec.panelId, (signal: SelectionSignal) => {
      if (disposed) return;
      if (signal.kind === 'book' || signal.kind === 'trade') {
        linkedBookId = signal.bookId;
        renderLinkBar();
        drawTable();
      } else if (signal.kind === 'clear') {
        linkedBookId = null;
        renderLinkBar();
        drawTable();
      }
    });
  }

  const header = panelHeader(
    spec,
    label,
    [],
    'Open Risk',
    ctx.busy,
    () => ctx.openFullPage(cfg.view === 'reports' ? 'risk' : 'risk-runs'),
    () => void load(),
  );
  body.append(header.bar, linkBar, status, tableHost);

  return {
    panelId: spec.panelId,
    kind: 'risk_jobs',
    label,
    body,
    available: true,
    load,
    clear,
    sync() {
      header.sync();
      if (linkClearBtn) linkClearBtn.disabled = ctx.busy();
    },
    refreshDisplay() {
      if (jobs.length) drawTable();
    },
    report(): PanelReport {
      return {panelId: spec.panelId, kind: 'risk_jobs', selection: {view: cfg.view}};
    },
    async focusSelection(selection) {
      if (!selection || Object.keys(selection).length === 0) return true;
      return (selection.view === 'reports' || selection.view === 'run_history') && !selection.operation;
    },
    dispose() {
      disposed = true;
      controller?.abort();
      unsub?.();
    },
  };
}

function buildJobsPanel(spec: PerspectiveDockPanel, ctx: ComposedPanelHostContext): MountedComposablePanel {
  const label = spec.title ?? composablePanelLabels.jobs;
  const body = el('div', 'composed-panel');
  body.dataset.panelId = spec.panelId;
  body.dataset.panelKind = spec.kind;

  const status = el('p', 'composed-panel-status', 'Loading jobs…');
  status.setAttribute('role', 'status');
  const tableHost = el('div', 'composed-panel-table');

  type JobRow = {
    id: string;
    name: string;
    operation: string;
    operationName?: string;
    state: string;
    dueAt: string;
    mine: boolean;
  };

  let controller: AbortController | null = null;
  let generation = 0;
  let disposed = false;
  let rows: JobRow[] = [];
  let selectedJobId: string | null = null;

  function clear() {
    controller?.abort();
    controller = null;
    generation++;
  }

  function drawTable() {
    if (!rows.length) {
      tableHost.replaceChildren(el('p', 'empty-state', 'No jobs are currently listed for this account.'));
      return;
    }
    const zone = ctx.zone();
    renderRegularTable(
      tableHost,
      `composed-jobs-${spec.panelId}`,
      JSON.stringify([spec.panelId, zone, rows.length]),
      ['Job', 'Operation', 'State', `Next due · ${zone}`],
      rows.map(j => [
        displayName(j.name),
        j.operationName ? displayName(j.operationName) : friendly(j.operation),
        friendly(j.state),
        displayInstant(j.dueAt, zone),
      ]),
      [],
      ctx.busy,
      {
        onRowActivate: index => {
          const picked = rows[index];
          if (!picked) return;
          selectedJobId = picked.mine ? picked.id : null;
          ctx.onReportChanged();
        },
      },
    );
  }

  async function load() {
    if (disposed) return;
    controller?.abort();
    const abort = (controller = new AbortController());
    const gen = ++generation;
    status.textContent = 'Loading jobs…';
    try {
      const dir = await ctx.api<{jobs: JobRow[]; total: number}>('jobs?page=0', undefined, abort.signal);
      if (disposed || gen !== generation) return;
      rows = Array.isArray(dir.jobs) ? dir.jobs : [];
      if (selectedJobId && !rows.some(j => j.id === selectedJobId)) selectedJobId = null;
      const suffix = ctx.context().historical ? ' Operational job status remains current.' : '';
      status.textContent = `${rows.length} of ${dir.total ?? rows.length} scheduled jobs.${suffix}`;
      drawTable();
      ctx.onReportChanged();
    } catch (error) {
      if (disposed || gen !== generation || isAbortError(error)) return;
      rows = [];
      tableHost.replaceChildren();
      status.textContent = errorMessage(error, 'Jobs could not be loaded.');
      ctx.onReportChanged();
    }
  }

  const header = panelHeader(
    spec,
    label,
    [],
    'Open Jobs',
    ctx.busy,
    () => ctx.openFullPage('jobs'),
    () => void load(),
  );
  body.append(header.bar, status, tableHost);

  return {
    panelId: spec.panelId,
    kind: 'jobs',
    label,
    body,
    available: true,
    load,
    clear,
    sync: header.sync,
    refreshDisplay() {
      if (rows.length) drawTable();
    },
    report(): PanelReport {
      return {
        panelId: spec.panelId,
        kind: 'jobs',
        selection: selectedJobId
          ? {view: 'history', job: selectedJobId, page: null, before: null}
          : {view: 'jobs', job: null, page: 0, before: null},
      };
    },
    async focusSelection(selection) {
      if (!selection || Object.keys(selection).length === 0) return true;
      return selection.view === 'jobs' && !selection.job;
    },
    dispose() {
      disposed = true;
      controller?.abort();
    },
  };
}

function buildPartiesPanel(spec: PerspectiveDockPanel, ctx: ComposedPanelHostContext): MountedComposablePanel {
  const cfg = spec.config as PartiesPanelConfig;
  const label = spec.title ?? composablePanelLabels.parties;
  const body = el('div', 'composed-panel');
  body.dataset.panelId = spec.panelId;
  body.dataset.panelKind = spec.kind;

  const kindSelect = el('select', 'composed-panel-select');
  kindSelect.setAttribute('aria-label', `${label} type`);
  kindSelect.append(new Option('Counterparties', 'counterparty'), new Option('Legal entities', 'legal_entity'));
  kindSelect.value = cfg.kind;

  const status = el('p', 'composed-panel-status', 'Choose a market date to read parties.');
  status.setAttribute('role', 'status');
  const tableHost = el('div', 'composed-panel-table');

  type PartyRow = {id: string; revision: number; code: string; name: string; effectiveAt: string};
  let controller: AbortController | null = null;
  let generation = 0;
  let disposed = false;
  let activeKind: 'counterparty' | 'legal_entity' = cfg.kind;
  let rows: PartyRow[] = [];

  function clear(message = 'Context changed · choose Apply to refresh.') {
    controller?.abort();
    controller = null;
    generation++;
    rows = [];
    tableHost.replaceChildren();
    status.textContent = message;
    ctx.onReportChanged();
  }

  function drawTable() {
    if (!rows.length) {
      tableHost.replaceChildren(el('p', 'empty-state', 'No party records in this scope.'));
      return;
    }
    const zone = ctx.zone();
    renderRegularTable(
      tableHost,
      `composed-parties-${spec.panelId}`,
      JSON.stringify([spec.panelId, activeKind, zone, rows.length]),
      ['Name', 'Code', 'Revision', `Effective · ${zone}`],
      rows.map(p => [displayName(p.name), p.code, String(p.revision), displayInstant(p.effectiveAt, zone)]),
      [2],
      ctx.busy,
      {
        onRowActivate: index => {
          const picked = rows[index];
          if (picked && spec.linkChannel) {
            ctx.bus.publish(spec.linkChannel, spec.panelId, {
              kind: 'party',
              partyId: picked.id,
              partyKind: activeKind,
            });
          }
        },
      },
    );
  }

  async function load() {
    if (disposed) return;
    if (ctx.contextDirty()) {
      clear('Context changed · choose Apply to refresh.');
      return;
    }
    controller?.abort();
    const abort = (controller = new AbortController());
    const gen = ++generation;
    const sid = ctx.context().snapshotId;
    if (!sid) {
      clear('Choose a market date above to read parties.');
      return;
    }
    status.textContent = 'Loading parties…';
    try {
      const dir = await ctx.api<{versions: PartyRow[]}>('parties/catalog', {snapshotId: sid, kind: activeKind}, abort.signal);
      if (disposed || gen !== generation) return;
      const latest = [...new Map([...(dir.versions ?? [])].reverse().map(p => [p.id, p])).values()];
      rows = latest;
      status.textContent = `${rows.length} ${activeKind === 'legal_entity' ? 'legal entities' : 'counterparties'}.`;
      drawTable();
      ctx.onReportChanged();
    } catch (error) {
      if (disposed || gen !== generation || isAbortError(error)) return;
      rows = [];
      tableHost.replaceChildren();
      status.textContent = errorMessage(error, 'Party records could not be loaded.');
      ctx.onReportChanged();
    }
  }

  kindSelect.onchange = () => {
    if (ctx.busy()) return;
    activeKind = kindSelect.value === 'legal_entity' ? 'legal_entity' : 'counterparty';
    void load();
  };

  let unsub: (() => void) | null = null;
  if (spec.linkChannel) {
    unsub = ctx.bus.subscribe(spec.linkChannel, spec.panelId, (signal: SelectionSignal) => {
      if (disposed || signal.kind !== 'party') return;
      if (signal.partyKind !== activeKind) {
        activeKind = signal.partyKind;
        kindSelect.value = activeKind;
        if (!ctx.contextDirty()) void load();
      }
    });
  }

  const header = panelHeader(
    spec,
    label,
    [kindSelect],
    'Open Parties',
    ctx.busy,
    () => ctx.openFullPage('parties'),
    () => void load(),
  );
  body.append(header.bar, status, tableHost);

  return {
    panelId: spec.panelId,
    kind: 'parties',
    label,
    body,
    available: true,
    load,
    clear,
    sync: header.sync,
    refreshDisplay() {
      if (rows.length) drawTable();
    },
    report(): PanelReport {
      return {panelId: spec.panelId, kind: 'parties', selection: {kind: activeKind}};
    },
    async focusSelection(selection) {
      if (!selection || Object.keys(selection).length === 0) return true;
      if (selection.kind === 'counterparty' || selection.kind === 'legal_entity') {
        activeKind = selection.kind;
        kindSelect.value = activeKind;
        await load();
        return true;
      }
      return false;
    },
    dispose() {
      disposed = true;
      controller?.abort();
      unsub?.();
    },
  };
}

export function mountComposablePanel(
  spec: PerspectiveDockPanel,
  ctx: ComposedPanelHostContext,
  unavailable?: UnavailablePerspectiveEntry,
): MountedComposablePanel {
  if (unavailable) return buildUnavailablePanel(spec, unavailable);
  const registered = registeredBuilders.get(spec.kind);
  if (registered) return registered(spec, ctx);
  switch (spec.kind) {
    case 'blotter':
      return buildBlotterPanel(spec, ctx);
    case 'curves':
      return buildCurvesPanel(spec, ctx);
    case 'risk_jobs':
      return buildRiskJobsPanel(spec, ctx);
    case 'jobs':
      return buildJobsPanel(spec, ctx);
    case 'parties':
      return buildPartiesPanel(spec, ctx);
    default:
      return buildUnavailablePanel(spec, {
        kind: 'dock_panel',
        id: spec.panelId,
        name: null,
        label: spec.title ?? composablePanelLabels[spec.kind] ?? friendly(spec.kind),
        reason: 'page_unavailable',
      });
  }
}
