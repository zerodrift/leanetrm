// Power-module composable panel renderer for ISO LMPs & auctions (D570, D579).
// Registered into web/src/composed-panels.ts from the power module so core composed-panels stays free of power imports.

import type {PanelReport} from './assistant-pages.js';
import {
  composedEl as el,
  composedErrorMessage as errorMessage,
  composedPanelHeader as panelHeader,
  isComposedAbortError as isAbortError,
  registerComposablePanel,
  type ComposedPanelHostContext,
  type MountedComposablePanel,
} from './composed-panels.js';
import type {IsoAuctionClearingPricesResponse, IsoComponentPricesResponse, IsoTopologyResponse} from './iso-markets-model.js';
import {buildTopologyQuery} from './iso-markets-model.js';
import {displayInstant, displayName, friendly} from './market-view.js';
import {
  composablePanelLabels,
  type IsoAuctionsPanelConfig,
  type PerspectiveDockPanel,
} from './perspectives-model.js';
import {renderRegularTable} from './regular-table.js';
import type {SelectionSignal} from './selection-channel.js';

function isoMarketStageLabel(market: string): string {
  const normalized = market.trim().toLowerCase();
  if (normalized === 'da' || normalized === 'day_ahead') return 'Day-ahead';
  if (normalized === 'rt' || normalized === 'real_time') return 'Real-time';
  return friendly(market);
}

export function buildIsoAuctionsPanel(spec: PerspectiveDockPanel, ctx: ComposedPanelHostContext): MountedComposablePanel {
  const cfg = spec.config as IsoAuctionsPanelConfig;
  const label = spec.title ?? composablePanelLabels.iso_auctions;
  const body = el('div', 'composed-panel');
  body.dataset.panelId = spec.panelId;
  body.dataset.panelKind = spec.kind;

  const viewSelect = el('select', 'composed-panel-select');
  viewSelect.setAttribute('aria-label', `${label} view`);
  viewSelect.append(new Option('LMPs', 'lmp'), new Option('Auction clearing', 'clearing'));
  viewSelect.value = cfg.view;

  const targetSelect = el('select', 'composed-panel-select');
  targetSelect.setAttribute('aria-label', `${label} source or auction`);

  const status = el('p', 'composed-panel-status', 'Loading ISO topology…');
  status.setAttribute('role', 'status');
  const tableHost = el('div', 'composed-panel-table');

  let controller: AbortController | null = null;
  let generation = 0;
  let disposed = false;
  let activeView: 'lmp' | 'clearing' = cfg.view;
  let topology: IsoTopologyResponse | null = null;
  let selectedSourceId: string | null = null;
  let selectedAuctionId: string | null = null;
  let lmpData: IsoComponentPricesResponse | null = null;
  let clearingData: IsoAuctionClearingPricesResponse | null = null;
  let pendingSignal: Extract<SelectionSignal, {kind: 'iso_node' | 'iso_auction'}> | null = null;

  function filteredSources() {
    const all = topology?.componentSources ?? [];
    return cfg.isoMarket ? all.filter(s => s.isoMarketCode === cfg.isoMarket) : all;
  }

  function filteredAuctions() {
    const all = topology?.auctions ?? [];
    return cfg.isoMarket ? all.filter(a => a.isoMarketCode === cfg.isoMarket) : all;
  }

  function clear(message = 'Context changed · choose Apply to refresh.') {
    controller?.abort();
    controller = null;
    generation++;
    topology = null;
    lmpData = null;
    clearingData = null;
    tableHost.replaceChildren();
    status.textContent = message;
    ctx.onReportChanged();
  }

  function applyIsoSignal(signal: Extract<SelectionSignal, {kind: 'iso_node' | 'iso_auction'}>): boolean {
    if (signal.kind === 'iso_node') {
      const match = filteredSources().find(s => s.nodeId === signal.nodeId);
      if (!match) return false;
      activeView = 'lmp';
      viewSelect.value = 'lmp';
      selectedSourceId = match.id;
      return true;
    }
    const match = filteredAuctions().find(a => a.id === signal.auctionId);
    if (!match) return false;
    activeView = 'clearing';
    viewSelect.value = 'clearing';
    selectedAuctionId = match.id;
    return true;
  }

  function syncTargets() {
    targetSelect.replaceChildren();
    if (activeView === 'lmp') {
      const sources = filteredSources();
      if (!sources.length) {
        targetSelect.append(new Option('No LMP sources', ''));
        selectedSourceId = null;
        return;
      }
      for (const s of sources) {
        targetSelect.append(
          new Option(`${s.isoMarketCode} · ${displayName(s.nodeDisplayName || s.nodeCode)} (${isoMarketStageLabel(s.market)})`, s.id),
        );
      }
      if (!selectedSourceId || !sources.some(s => s.id === selectedSourceId)) {
        selectedSourceId = sources[0].id;
      }
      targetSelect.value = selectedSourceId;
    } else {
      const auctions = filteredAuctions();
      if (!auctions.length) {
        targetSelect.append(new Option('No ISO auctions', ''));
        selectedAuctionId = null;
        return;
      }
      for (const a of auctions) {
        targetSelect.append(new Option(`${a.isoMarketCode} · ${a.auctionCode} R${a.roundNumber}`, a.id));
      }
      if (!selectedAuctionId || !auctions.some(a => a.id === selectedAuctionId)) {
        selectedAuctionId = auctions[0].id;
      }
      targetSelect.value = selectedAuctionId;
    }
  }

  function drawTable() {
    const zone = ctx.zone();
    if (activeView === 'lmp') {
      if (!lmpData || !lmpData.rows.length) {
        tableHost.replaceChildren(el('p', 'empty-state', 'No LMP component rows recorded for this source.'));
        return;
      }
      const rows = lmpData.rows.map(r => [
        displayInstant(r.startsAtUtc, zone),
        r.totalLmp ?? r.settlementPointPrice ?? '—',
        r.energyComponent ?? '—',
        r.congestionComponent ?? '—',
        r.lossComponent ?? '—',
      ]);
      renderRegularTable(
        tableHost,
        `composed-iso-lmp-${spec.panelId}`,
        JSON.stringify([spec.panelId, lmpData.source.id, zone, lmpData.rows.length]),
        [`Interval start · ${zone}`, 'Total LMP', 'Energy', 'Congestion', 'Loss'],
        rows,
        [1, 2, 3, 4],
        ctx.busy,
      );
    } else {
      if (!clearingData || !clearingData.rows.length) {
        tableHost.replaceChildren(el('p', 'empty-state', 'No clearing prices recorded for this auction.'));
        return;
      }
      const rows = clearingData.rows.map(r => [
        r.nodeDisplayName ?? r.nodeCode ?? `${r.sourceDisplayName ?? r.sourceNodeCode ?? '—'} → ${r.sinkDisplayName ?? r.sinkNodeCode ?? '—'}`,
        r.touClassCode,
        friendly(r.rightType),
        `${r.clearingPrice} ${r.currencyCode}`,
        friendly(r.priceUnitBasis),
      ]);
      renderRegularTable(
        tableHost,
        `composed-iso-clearing-${spec.panelId}`,
        JSON.stringify([spec.panelId, clearingData.auction.id, clearingData.rows.length]),
        ['Node / Path', 'TOU class', 'Right', 'Clearing price', 'Basis'],
        rows,
        [3],
        ctx.busy,
      );
    }
  }

  async function loadSeries(abort: AbortController, gen: number) {
    lmpData = null;
    clearingData = null;
    if (activeView === 'lmp') {
      if (!selectedSourceId) {
        status.textContent = 'No LMP sources configured in this scope.';
        drawTable();
        return;
      }
      const q = new URLSearchParams({sourceId: selectedSourceId, limit: '50', offset: '0'});
      const sid = ctx.context().snapshotId;
      if (sid) q.set('snapshotId', sid);
      const data = await ctx.api<IsoComponentPricesResponse>(`iso/lmp/prices?${q.toString()}`, undefined, abort.signal);
      if (disposed || gen !== generation) return;
      lmpData = data;
      status.textContent = `${data.source.isoMarketCode} · ${displayName(data.source.nodeDisplayName || data.source.nodeCode)} · ${data.rows.length} of ${data.total} intervals`;
      drawTable();
    } else {
      if (!selectedAuctionId) {
        status.textContent = 'No ISO auctions configured in this scope.';
        drawTable();
        return;
      }
      const q = new URLSearchParams({auctionId: selectedAuctionId, limit: '50', offset: '0'});
      const sid = ctx.context().snapshotId;
      if (sid) q.set('snapshotId', sid);
      const data = await ctx.api<IsoAuctionClearingPricesResponse>(`iso/auctions/clearing-prices?${q.toString()}`, undefined, abort.signal);
      if (disposed || gen !== generation) return;
      clearingData = data;
      status.textContent = `${data.auction.isoMarketCode} · ${data.auction.auctionCode} R${data.auction.roundNumber} · ${data.rows.length} of ${data.total} clearing marks`;
      drawTable();
    }
  }

  async function reloadSeriesOnly() {
    if (disposed) return;
    if (ctx.contextDirty()) {
      clear('Context changed · choose Apply to refresh.');
      return;
    }
    if (!topology) {
      await load();
      return;
    }
    controller?.abort();
    const abort = (controller = new AbortController());
    const gen = ++generation;
    status.textContent = 'Loading ISO prices…';
    try {
      await loadSeries(abort, gen);
      if (disposed || gen !== generation) return;
      ctx.onReportChanged();
    } catch (error) {
      if (disposed || gen !== generation || isAbortError(error)) return;
      tableHost.replaceChildren();
      status.textContent = errorMessage(error, 'ISO market data could not be loaded.');
      ctx.onReportChanged();
    }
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
    status.textContent = 'Loading ISO markets…';
    try {
      const sid = ctx.context().snapshotId;
      topology = await ctx.api<IsoTopologyResponse>(
        buildTopologyQuery({limit: 100, offset: 0, snapshotId: sid ?? undefined}),
        undefined,
        abort.signal,
      );
      if (disposed || gen !== generation) return;
      if (pendingSignal) {
        applyIsoSignal(pendingSignal);
        pendingSignal = null;
      }
      syncTargets();
      await loadSeries(abort, gen);
      if (disposed || gen !== generation) return;
      ctx.onReportChanged();
    } catch (error) {
      if (disposed || gen !== generation || isAbortError(error)) return;
      tableHost.replaceChildren();
      status.textContent = errorMessage(error, 'ISO market data could not be loaded.');
      ctx.onReportChanged();
    }
  }

  viewSelect.onchange = () => {
    if (ctx.busy()) return;
    activeView = viewSelect.value === 'clearing' ? 'clearing' : 'lmp';
    syncTargets();
    void reloadSeriesOnly();
  };

  targetSelect.onchange = () => {
    if (ctx.busy()) return;
    if (activeView === 'lmp') {
      selectedSourceId = targetSelect.value || null;
      const src = filteredSources().find(s => s.id === selectedSourceId);
      if (src && spec.linkChannel) {
        ctx.bus.publish(spec.linkChannel, spec.panelId, {
          kind: 'iso_node',
          isoMarketCode: src.isoMarketCode,
          nodeId: src.nodeId,
        });
      }
    } else {
      selectedAuctionId = targetSelect.value || null;
      const auc = filteredAuctions().find(a => a.id === selectedAuctionId);
      if (auc && spec.linkChannel) {
        ctx.bus.publish(spec.linkChannel, spec.panelId, {
          kind: 'iso_auction',
          isoMarketCode: auc.isoMarketCode,
          auctionId: auc.id,
        });
      }
    }
    void reloadSeriesOnly();
  };

  let unsub: (() => void) | null = null;
  if (spec.linkChannel) {
    unsub = ctx.bus.subscribe(spec.linkChannel, spec.panelId, (signal: SelectionSignal) => {
      if (disposed) return;
      if (signal.kind !== 'iso_node' && signal.kind !== 'iso_auction') return;
      if (!topology) {
        pendingSignal = signal;
        return;
      }
      if (applyIsoSignal(signal)) {
        syncTargets();
        if (!ctx.contextDirty()) void reloadSeriesOnly();
      }
    });
  }

  const header = panelHeader(
    spec,
    label,
    [viewSelect, targetSelect],
    'Open ISO Auctions',
    ctx.busy,
    () => ctx.openFullPage('iso-auctions'),
    () => void load(),
  );
  body.append(header.bar, status, tableHost);

  return {
    panelId: spec.panelId,
    kind: 'iso_auctions',
    label,
    body,
    available: true,
    load,
    clear,
    sync: header.sync,
    refreshDisplay() {
      if (lmpData || clearingData) drawTable();
    },
    report(): PanelReport {
      return {panelId: spec.panelId, kind: 'iso_auctions', selection: {}};
    },
    async focusSelection(selection) {
      return !selection || Object.keys(selection).length === 0;
    },
    dispose() {
      disposed = true;
      controller?.abort();
      unsub?.();
    },
  };
}

registerComposablePanel('iso_auctions', buildIsoAuctionsPanel);
