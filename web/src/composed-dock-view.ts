// Composed multi-pane dock host for Desk Perspectives Phase 2B (D579).
// Reuses web/src/dock.ts (split/tab groups, resize dividers, collapse, maximize) and the strict
// typed SelectionBus (identifiers only — never financial figures).

import type {PageReport, PanelReport} from './assistant-pages.js';
import {mountComposablePanel, type MountedComposablePanel, type PanelApi, type PanelMarketContext} from './composed-panels.js';
import {restoreArrangement, type Arrangement, type DockRules} from './dock-model.js';
import {setupDock, type Dock} from './dock.js';
import {
  buildDockArrangement,
  dockUnavailablePanels,
  type ActivePerspective,
  type PerspectiveDock,
} from './perspectives-model.js';
import {curveName, friendly, publicText} from './market-view.js';
import {
  channelIds,
  channelLabels,
  describeSelectionSignal,
  type SelectionBus,
  type SelectionSignal,
} from './selection-channel.js';

const dockRules: DockRules = {maxDepth: 3, fixed: [], ratioRange: [0.05, 0.95], minOpenGroups: 1};

export type ComposedDockOptions = {
  host: HTMLElement;
  api: PanelApi;
  busy: () => boolean;
  contextDirty: () => boolean;
  narrow: () => boolean;
  zone: () => string;
  context: () => PanelMarketContext;
  bus: () => SelectionBus;
  openFullPage: (pageId: string, opts?: {curve?: string; blotterView?: string}) => void;
  openPerspectiveEditor: () => void;
  saveDockArrangement: (perspectiveId: string, dockId: string, arrangement: Arrangement, requestId: string) => Promise<ActivePerspective | null>;
  onReportChanged: () => void;
  onUnsavedChanged?: () => void;
};

function el<K extends keyof HTMLElementTagNameMap>(tag: K, className = '', text?: string): HTMLElementTagNameMap[K] {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined) node.textContent = publicText(text);
  return node;
}

export function setupComposedDock(o: ComposedDockOptions) {
  let activePerspective: ActivePerspective | null = null;
  let activeDock: PerspectiveDock | null = null;
  let dockUi: Dock | null = null;
  let mounted: MountedComposablePanel[] = [];
  let focusedPanelId: string | null = null;
  let savedArrangement: Arrangement | null = null;
  let layoutDirty = false;
  let savingLayout = false;
  let pendingSaveRequestId: string | null = null;
  let unsubBusAny: (() => void) | null = null;

  let channelsEl: HTMLElement | null = null;
  let refreshBtn: HTMLButtonElement | null = null;
  let saveBtn: HTMLButtonElement | null = null;
  let resetBtn: HTMLButtonElement | null = null;
  let editBtn: HTMLButtonElement | null = null;
  let layoutNote: HTMLElement | null = null;

  function canSaveLayout(): boolean {
    return activePerspective?.kind === 'personal' && activeDock !== null;
  }

  function controlsLocked(): boolean {
    return savingLayout || o.busy();
  }

  function syncToolbar() {
    const locked = controlsLocked();
    if (refreshBtn) refreshBtn.disabled = locked;
    if (saveBtn) {
      saveBtn.hidden = !canSaveLayout() || !layoutDirty;
      saveBtn.disabled = locked;
    }
    if (resetBtn) {
      resetBtn.hidden = !layoutDirty;
      resetBtn.disabled = locked;
    }
    if (editBtn) editBtn.disabled = locked;
    if (channelsEl) {
      for (const btn of channelsEl.querySelectorAll<HTMLButtonElement>('button.composed-channel-clear')) {
        btn.disabled = locked;
      }
    }
    for (const panel of mounted) panel.sync();
  }

  function formatChannelSignal(sig: SelectionSignal): string {
    if (sig.kind === 'curve') {
      try {
        return `Curve · ${curveName(sig.curveCode)}`;
      } catch {
        return `Curve · ${friendly(sig.curveCode)}`;
      }
    }
    return describeSelectionSignal(sig);
  }

  function renderChannels() {
    if (!channelsEl) return;
    const bus = o.bus();
    const locked = controlsLocked();
    const pills: HTMLElement[] = [];
    for (const ch of channelIds) {
      const sig = bus.latest(ch);
      if (!sig || sig.kind === 'clear') continue;
      const pill = el('span', 'composed-channel-pill');
      pill.dataset.channel = ch;
      const text = el('span', '', `${channelLabels[ch]}: ${formatChannelSignal(sig)}`);
      const clear = el('button', 'composed-channel-clear', '×');
      clear.type = 'button';
      clear.disabled = locked;
      clear.setAttribute('aria-label', `Clear ${channelLabels[ch]} selection`);
      clear.onclick = () => {
        if (!controlsLocked()) bus.publish(ch, 'dock-toolbar', {kind: 'clear'});
      };
      pill.append(text, clear);
      pills.push(pill);
    }
    channelsEl.replaceChildren(...pills);
    channelsEl.hidden = pills.length === 0;
  }

  function setFocused(panelId: string) {
    if (focusedPanelId === panelId) return;
    if (!mounted.some(p => p.panelId === panelId)) return;
    focusedPanelId = panelId;
    for (const panel of mounted) {
      panel.body.toggleAttribute('data-panel-focused', panel.panelId === panelId);
    }
    o.onReportChanged();
  }

  function cleanupMounted() {
    unsubBusAny?.();
    unsubBusAny = null;
    dockUi?.destroy();
    dockUi = null;
    for (const panel of mounted) panel.dispose();
    mounted = [];
    focusedPanelId = null;
    layoutDirty = false;
    savingLayout = false;
    pendingSaveRequestId = null;
    savedArrangement = null;
    channelsEl = null;
    refreshBtn = null;
    saveBtn = null;
    resetBtn = null;
    editBtn = null;
    layoutNote = null;
    o.host.replaceChildren();
  }

  async function open(perspective: ActivePerspective, dockId: string): Promise<void> {
    const found = perspective.docks.find(d => d.id === dockId);
    if (!found) {
      cleanupMounted();
      const empty = el('div', 'card');
      empty.append(
        el('h2', '', 'Composed dock unavailable'),
        el('p', 'field-help', 'This composed dock is no longer present in the selected perspective.'),
      );
      o.host.replaceChildren(empty);
      o.onReportChanged();
      return;
    }

    cleanupMounted();
    activePerspective = perspective;
    activeDock = structuredClone(found);
    const unavailableMap = dockUnavailablePanels(found.id, perspective.unavailableEntries);
    const bus = o.bus();
    const hasOperationalPanel = found.panels.some(p => p.kind === 'jobs' || p.kind === 'risk_jobs');

    const header = el('div', 'composed-dock-header');
    const titleBox = el('div', 'composed-dock-heading');
    const title = el('h2', '', found.name);
    title.id = 'composed-dock-title';
    const sub = el(
      'p',
      'field-help',
      `${perspective.name} · ${found.panels.length} ${found.panels.length === 1 ? 'panel' : 'panels'} sharing the header market close and knowledge cutoff.${hasOperationalPanel ? ' Operational job status remains current.' : ''}`,
    );
    titleBox.append(title, sub);

    const actions = el('div', 'composed-dock-actions');
    refreshBtn = el('button', 'secondary', 'Refresh all');
    refreshBtn.type = 'button';
    refreshBtn.onclick = () => {
      if (!controlsLocked()) void refresh();
    };

    saveBtn = el('button', '', 'Save layout');
    saveBtn.id = 'composed-dock-save-layout';
    saveBtn.type = 'button';
    saveBtn.hidden = true;
    saveBtn.onclick = () => {
      if (!controlsLocked()) void persistLayout();
    };

    resetBtn = el('button', 'secondary', 'Reset layout');
    resetBtn.id = 'composed-dock-reset-layout';
    resetBtn.type = 'button';
    resetBtn.hidden = true;
    resetBtn.onclick = () => {
      if (controlsLocked() || !savedArrangement || !dockUi) return;
      dockUi.set(structuredClone(savedArrangement));
      layoutDirty = false;
      pendingSaveRequestId = null;
      if (layoutNote) layoutNote.textContent = '';
      syncToolbar();
      o.onUnsavedChanged?.();
    };

    editBtn = el('button', 'secondary', 'Edit perspective');
    editBtn.type = 'button';
    editBtn.onclick = () => {
      if (!controlsLocked()) o.openPerspectiveEditor();
    };

    actions.append(refreshBtn, saveBtn, resetBtn, editBtn);
    header.append(titleBox, actions);

    layoutNote = el('p', 'field-help composed-dock-note');
    layoutNote.setAttribute('role', 'status');

    channelsEl = el('div', 'composed-dock-channels');
    channelsEl.id = 'composed-dock-channels';
    channelsEl.hidden = true;

    const stage = el('div', 'composed-dock-stage');
    stage.id = 'composed-dock-stage';

    o.host.replaceChildren(header, layoutNote, channelsEl, stage);

    const panelHostCtx = {
      api: o.api,
      busy: controlsLocked,
      contextDirty: o.contextDirty,
      zone: o.zone,
      context: o.context,
      bus,
      openFullPage: o.openFullPage,
      onReportChanged: o.onReportChanged,
    };

    mounted = found.panels.map(spec => {
      const panel = mountComposablePanel(spec, panelHostCtx, unavailableMap.get(spec.panelId));
      panel.body.addEventListener('pointerdown', () => setFocused(panel.panelId));
      panel.body.addEventListener('focusin', () => setFocused(panel.panelId));
      return panel;
    });

    const panelIds = mounted.map(p => p.panelId);
    const rules: DockRules = {...dockRules};
    const fallback = buildDockArrangement(panelIds);
    const initial = restoreArrangement(found.arrangement, panelIds, rules, fallback);
    savedArrangement = structuredClone(initial);

    const firstAvailable = mounted.find(p => p.available) ?? mounted[0];
    focusedPanelId = firstAvailable?.panelId ?? null;
    if (focusedPanelId) {
      firstAvailable.body.setAttribute('data-panel-focused', '');
    }

    dockUi = setupDock(stage, {
      tabs: mounted.map(p => ({id: p.panelId, label: p.label, body: p.body})),
      narrow: o.narrow,
      rules,
      initial,
      maximizable: true,
      editable: () => !controlsLocked(),
      label: found.name,
      changed: () => {
        layoutDirty = true;
        pendingSaveRequestId = null;
        if (layoutNote) {
          layoutNote.textContent = canSaveLayout()
            ? 'Layout changed. Save layout to keep this arrangement on your perspective.'
            : 'Layout adjusted for this visit. Clone this built-in preset to save custom arrangements.';
        }
        syncToolbar();
        o.onUnsavedChanged?.();
      },
      shown: id => {
        setFocused(id);
      },
    });

    unsubBusAny = bus.onAny(() => renderChannels());
    renderChannels();
    syncToolbar();
    o.onReportChanged();

    await Promise.all(mounted.filter(p => p.available).map(p => p.load()));
  }

  async function persistLayout() {
    if (!canSaveLayout() || !activePerspective || activePerspective.kind !== 'personal' || !activeDock || !dockUi || savingLayout) {
      return;
    }
    const nextArrangement = structuredClone(dockUi.arrangement());
    pendingSaveRequestId ??= crypto.randomUUID();
    savingLayout = true;
    if (layoutNote) layoutNote.textContent = 'Saving dock layout…';
    syncToolbar();
    try {
      const updated = await o.saveDockArrangement(activePerspective.id, activeDock.id, nextArrangement, pendingSaveRequestId);
      if (updated) {
        activePerspective = updated;
        const refreshedDock = updated.docks.find(d => d.id === activeDock?.id);
        if (refreshedDock) activeDock = structuredClone(refreshedDock);
      }
      savedArrangement = structuredClone(nextArrangement);
      layoutDirty = false;
      pendingSaveRequestId = null;
      if (layoutNote) layoutNote.textContent = 'Dock layout saved.';
      o.onUnsavedChanged?.();
    } catch (error) {
      if (layoutNote) {
        const base = error instanceof Error ? publicText(error.message) : 'Dock layout could not be saved.';
        const code = (error as {code?: string} | null)?.code;
        layoutNote.textContent = code === 'perspective_invalid'
          ? `${base} Open Edit perspective to remove unavailable entries before saving layout.`
          : base;
      }
    } finally {
      savingLayout = false;
      syncToolbar();
    }
  }

  async function refresh() {
    if (!activeDock) return;
    await Promise.all(mounted.filter(p => p.available).map(p => p.load()));
  }

  function contextChanged() {
    for (const panel of mounted) {
      if (panel.available) panel.clear('Context changed · choose Apply to refresh.');
    }
  }

  function refreshDisplay() {
    for (const panel of mounted) {
      if (panel.available) panel.refreshDisplay();
    }
  }

  function relayout() {
    dockUi?.relayout();
  }

  function hasAvailablePanels(): boolean {
    return mounted.some(p => p.available);
  }

  function report(): PageReport {
    const reports: PanelReport[] = [];
    for (const panel of mounted) {
      const r = panel.report();
      if (r) reports.push(r);
    }
    if (reports.length === 0) {
      return {panels: [], focusedPanelId: ''};
    }
    const chosenFocus = focusedPanelId && reports.some(r => r.panelId === focusedPanelId)
      ? focusedPanelId
      : reports[0].panelId;
    return {panels: reports, focusedPanelId: chosenFocus};
  }

  async function tryFocusTarget(reportKind: string, selection: Record<string, unknown> | null): Promise<boolean> {
    if (!activeDock || !dockUi) return false;
    const candidates = mounted.filter(p => p.available && p.kind === reportKind);
    for (const target of candidates) {
      const accepted = await target.focusSelection(selection);
      if (accepted) {
        dockUi.reveal(target.panelId);
        setFocused(target.panelId);
        return true;
      }
    }
    return false;
  }

  function leave() {
    // Release active panel reads and clear transient channel selections when navigating away; reopen reloads cleanly.
    o.bus().clearAll('dock-leave');
    for (const panel of mounted) panel.dispose();
    unsubBusAny?.();
    unsubBusAny = null;
    dockUi?.destroy();
    dockUi = null;
    mounted = [];
    focusedPanelId = null;
    layoutDirty = false;
    savingLayout = false;
    pendingSaveRequestId = null;
    channelsEl = null;
    refreshBtn = null;
    saveBtn = null;
    resetBtn = null;
    editBtn = null;
    layoutNote = null;
    o.host.replaceChildren();
    o.onUnsavedChanged?.();
  }

  function reset() {
    cleanupMounted();
    activePerspective = null;
    activeDock = null;
    o.onUnsavedChanged?.();
  }

  return {
    open,
    refresh,
    contextChanged,
    refreshDisplay,
    relayout,
    report,
    hasAvailablePanels,
    isMounted: () => dockUi !== null,
    activePerspective: () => activePerspective,
    tryFocusTarget,
    leave,
    reset,
    sync: syncToolbar,
    activeDockId: () => activeDock?.id ?? null,
    activeDockName: () => activeDock?.name ?? null,
    unsaved: () => canSaveLayout() && layoutDirty,
  };
}
