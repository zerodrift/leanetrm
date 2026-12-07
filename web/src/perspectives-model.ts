import type {Arrangement, DockLayout} from './dock-model.js';
import type {DeskId} from './navigation-groups.js';
import type {ChannelId} from './selection-channel.js';

export type PerspectivePageSpec = {id: string; label: string; group: string};
export type ComposablePanelKind = 'blotter' | 'curves' | 'iso_auctions' | 'risk_jobs' | 'jobs' | 'parties';
export type ComposablePanelSpec = {
  kind: ComposablePanelKind;
  label: string;
  group: string;
  supportsChannels: boolean;
};

export type BlotterPanelConfig = {
  blotterView: string | null;
  mode: 'trades';
  bookIds: string[];
  portfolioIds: string[];
};
export type CurvesPanelConfig = {curve: string | null; tab: 'prices' | 'inputs'};
export type IsoAuctionsPanelConfig = {isoMarket: string | null; view: 'lmp' | 'clearing'};
export type RiskJobsPanelConfig = {view: 'reports' | 'run_history'};
export type JobsPanelConfig = Record<string, never>;
export type PartiesPanelConfig = {kind: 'counterparty' | 'legal_entity'};
export type ComposablePanelConfig =
  | BlotterPanelConfig
  | CurvesPanelConfig
  | IsoAuctionsPanelConfig
  | RiskJobsPanelConfig
  | JobsPanelConfig
  | PartiesPanelConfig;

export type PerspectiveDockPanel = {
  panelId: string;
  kind: ComposablePanelKind;
  title: string | null;
  config: ComposablePanelConfig;
  linkChannel: ChannelId | null;
};

export type PerspectiveDock = {
  id: string;
  name: string;
  panels: PerspectiveDockPanel[];
  arrangement: Arrangement;
};

export type PerspectiveEntry =
  | {kind: 'page'; id: string}
  | {kind: 'blotter_view'; name: string}
  | {kind: 'dock'; dockId: string};
export type PerspectiveGroup = {label: string; entries: PerspectiveEntry[]};
export type PerspectiveLanding =
  | {kind: 'page'; target: string}
  | {kind: 'blotter_view'; name: string}
  | {kind: 'dock'; dockId: string};
export type PerspectiveDefinition = {
  version: 1;
  name: string;
  basePreset: string | null;
  schedulingDesk: DeskId | null;
  landing: PerspectiveLanding;
  sidebar: {groups: PerspectiveGroup[]};
  docks?: PerspectiveDock[];
};
export type PerspectivePreset = {
  code: string;
  name: string;
  schedulingDesk: DeskId | null;
  landing: PerspectiveLanding | null;
  sidebar: {groups: PerspectiveGroup[]};
  docks?: PerspectiveDock[];
};
export type UnavailablePerspectiveEntry = {
  kind: 'page' | 'blotter_view' | 'dock_panel';
  id: string | null;
  name: string | null;
  label: string;
  reason: string;
};
export type PersonalPerspective = {
  id: string;
  version: string;
  definition: PerspectiveDefinition;
  unavailableEntries: UnavailablePerspectiveEntry[];
};
export type PerspectiveSelection = {
  version: string | null;
  selectedKind: 'preset' | 'personal';
  presetCode: string | null;
  perspectiveId: string | null;
};
export type PerspectiveLimits = {
  maxPerspectives: number;
  maxGroups: number;
  maxEntriesPerGroup: number;
  maxNameLength: number;
  maxGroupLabelLength: number;
  maxDocks?: number;
  maxPanelsPerDock?: number;
  maxPanelTitleLength?: number;
  maxDockDepth?: number;
};
export type PerspectiveCatalog = {
  pages: PerspectivePageSpec[];
  composablePanels?: ComposablePanelSpec[];
  blotterViews: string[];
  presets: PerspectivePreset[];
  perspectives: PersonalPerspective[];
  selection: PerspectiveSelection;
  selectionUnavailable: string | null;
  limits: PerspectiveLimits;
};
export type ActivePerspective =
  | {
      kind: 'preset';
      code: string;
      name: string;
      schedulingDesk: DeskId | null;
      landing: PerspectiveLanding | null;
      groups: PerspectiveGroup[];
      docks: PerspectiveDock[];
      unavailableEntries: UnavailablePerspectiveEntry[];
      unavailableNotice: string | null;
    }
  | {
      kind: 'personal';
      id: string;
      version: string;
      name: string;
      schedulingDesk: DeskId | null;
      landing: PerspectiveLanding;
      groups: PerspectiveGroup[];
      docks: PerspectiveDock[];
      unavailableEntries: UnavailablePerspectiveEntry[];
      unavailableNotice: string | null;
    };
export type VisibleSidebarEntry =
  | {kind: 'page'; id: string; label: string}
  | {kind: 'blotter_view'; name: string; label: string}
  | {kind: 'dock'; dockId: string; label: string};
export type VisibleSidebarGroup = {label: string; entries: VisibleSidebarEntry[]};

export const schedulingDeskLabels: Record<DeskId, string> = {
  gas: 'Gas',
  power: 'Power',
  crude: 'Crude',
  lng: 'LNG',
};

export const presetLabels: Record<string, string> = {
  all: 'All',
  power: 'Power & ISO',
  gas: 'Gas',
  crude: 'Crude',
  lng: 'LNG',
  risk_settlements: 'Risk & Settlements',
};

export const composablePanelLabels: Record<ComposablePanelKind, string> = {
  blotter: 'Positions & trades',
  curves: 'Forward curves & prices',
  iso_auctions: 'ISO LMPs & auctions',
  risk_jobs: 'Risk reports & runs',
  jobs: 'Jobs & activity',
  parties: 'Entities & counterparties',
};

export function defaultPanelConfig(kind: ComposablePanelKind): ComposablePanelConfig {
  switch (kind) {
    case 'blotter':
      return {blotterView: null, mode: 'trades', bookIds: [], portfolioIds: []};
    case 'curves':
      return {curve: null, tab: 'prices'};
    case 'iso_auctions':
      return {isoMarket: null, view: 'lmp'};
    case 'risk_jobs':
      return {view: 'run_history'};
    case 'jobs':
      return {};
    case 'parties':
      return {kind: 'counterparty'};
  }
}

export type DockLayoutPreset = 'primary_right' | 'side_by_side' | 'grid' | 'tabs';

export function buildDockArrangement(panelIds: readonly string[], style: DockLayoutPreset = 'primary_right'): Arrangement {
  if (panelIds.length === 0) throw Error('A composed dock requires at least one panel.');
  let layout: DockLayout;
  if (panelIds.length === 1 || style === 'tabs') {
    layout = {kind: 'group', tabs: [...panelIds], active: panelIds[0]};
  } else if (panelIds.length === 2 || style === 'side_by_side') {
    const mid = Math.ceil(panelIds.length / 2);
    const left = panelIds.slice(0, mid);
    const right = panelIds.slice(mid);
    layout = {
      kind: 'split',
      direction: 'row',
      ratio: 0.5,
      children: [
        {kind: 'group', tabs: [...left], active: left[0]},
        {kind: 'group', tabs: [...right], active: right[0]},
      ],
    };
  } else if (style === 'grid' && panelIds.length >= 4) {
    const topLeft = [panelIds[0]];
    const topRight = [panelIds[1]];
    const bottomLeft = [panelIds[2]];
    const bottomRight = panelIds.slice(3);
    layout = {
      kind: 'split',
      direction: 'column',
      ratio: 0.5,
      children: [
        {
          kind: 'split',
          direction: 'row',
          ratio: 0.5,
          children: [
            {kind: 'group', tabs: topLeft, active: topLeft[0]},
            {kind: 'group', tabs: topRight, active: topRight[0]},
          ],
        },
        {
          kind: 'split',
          direction: 'row',
          ratio: 0.5,
          children: [
            {kind: 'group', tabs: bottomLeft, active: bottomLeft[0]},
            {kind: 'group', tabs: [...bottomRight], active: bottomRight[0]},
          ],
        },
      ],
    };
  } else {
    layout = {
      kind: 'split',
      direction: 'row',
      ratio: 0.55,
      children: [
        {kind: 'group', tabs: [panelIds[0]], active: panelIds[0]},
        {
          kind: 'split',
          direction: 'column',
          ratio: 0.5,
          children: [
            {kind: 'group', tabs: [panelIds[1]], active: panelIds[1]},
            {kind: 'group', tabs: panelIds.slice(2), active: panelIds[2]},
          ],
        },
      ],
    };
  }
  return {layout, collapsed: []};
}

export function slugifyDockId(name: string, existingIds: readonly string[], maxLength = 40): string {
  const taken = new Set(existingIds);
  const cleaned = name
    .trim()
    .toLowerCase()
    .replace(/[^a-z0-9]+/g, '-')
    .replace(/^-+|-+$/g, '')
    .slice(0, maxLength);
  const base = cleaned || 'desk-dock';
  if (!taken.has(base)) return base;
  for (let i = 2; i <= 99; i++) {
    const suffix = `-${i}`;
    const candidate = `${base.slice(0, Math.max(1, maxLength - suffix.length))}${suffix}`;
    if (!taken.has(candidate)) return candidate;
  }
  return `dock-${Date.now().toString(36)}`.slice(0, maxLength);
}

export function presetLabel(code: string): string {
  return presetLabels[code] ?? 'Custom preset';
}

export function pageLabelForDesk(pageId: string, baseLabel: string, schedulingDesk: DeskId | null): string {
  return pageId === 'physical-operations' && schedulingDesk === 'lng' ? 'Cargoes' : baseLabel;
}

export function perspectiveSelectValue(selection: Pick<PerspectiveSelection, 'selectedKind' | 'presetCode' | 'perspectiveId'>): string {
  return selection.selectedKind === 'personal'
    ? `personal:${selection.perspectiveId ?? ''}`
    : `preset:${selection.presetCode ?? 'all'}`;
}

export function parseSelectValue(value: string): {selectedKind: 'preset' | 'personal'; presetCode: string | null; perspectiveId: string | null} {
  if (value.startsWith('preset:') && value.length > 7) {
    return {selectedKind: 'preset', presetCode: value.slice(7), perspectiveId: null};
  }
  if (value.startsWith('personal:') && value.length > 9) {
    return {selectedKind: 'personal', presetCode: null, perspectiveId: value.slice(9)};
  }
  throw Error('Choose a valid perspective.');
}

export function formatUnavailableReason(reason: string): string {
  switch (reason) {
    case 'permission_unavailable':
      return 'Permission no longer held for this account';
    case 'blotter_view_missing':
      return 'Saved Blotter view no longer exists';
    case 'page_unavailable':
      return 'Page is not available in this installation';
    case 'panel_unavailable':
      return 'Panel is not available in this installation';
    default:
      return 'Unavailable under current workspace access';
  }
}

export function dockUnavailablePanels(
  dockId: string,
  unavailableEntries: readonly UnavailablePerspectiveEntry[],
): Map<string, UnavailablePerspectiveEntry> {
  const prefix = `${dockId}/`;
  const map = new Map<string, UnavailablePerspectiveEntry>();
  for (const item of unavailableEntries) {
    if (item.kind === 'dock_panel' && item.id?.startsWith(prefix)) {
      map.set(item.id.slice(prefix.length), item);
    }
  }
  return map;
}

export function activePerspective(catalog: PerspectiveCatalog): ActivePerspective {
  const allPreset = catalog.presets.find(p => p.code === 'all') ?? catalog.presets[0];
  if (catalog.selection.selectedKind === 'personal' && catalog.selection.perspectiveId) {
    const found = catalog.perspectives.find(p => p.id === catalog.selection.perspectiveId);
    if (found) {
      const count = found.unavailableEntries.length;
      return {
        kind: 'personal',
        id: found.id,
        version: found.version,
        name: found.definition.name,
        schedulingDesk: found.definition.schedulingDesk,
        landing: found.definition.landing,
        groups: found.definition.sidebar.groups,
        docks: found.definition.docks ?? [],
        unavailableEntries: found.unavailableEntries,
        unavailableNotice: count > 0
          ? `${count === 1 ? '1 entry is' : `${count} entries are`} unavailable — open Edit for details.`
          : null,
      };
    }
  }
  if (catalog.selection.selectedKind === 'preset' && catalog.selection.presetCode) {
    const preset = catalog.presets.find(p => p.code === catalog.selection.presetCode);
    if (preset) {
      return {
        kind: 'preset',
        code: preset.code,
        name: preset.name,
        schedulingDesk: preset.schedulingDesk,
        landing: preset.landing,
        groups: preset.sidebar.groups,
        docks: preset.docks ?? [],
        unavailableEntries: [],
        unavailableNotice: null,
      };
    }
  }
  return {
    kind: 'preset',
    code: allPreset?.code ?? 'all',
    name: allPreset?.name ?? 'All',
    schedulingDesk: null,
    landing: null,
    groups: allPreset?.sidebar.groups ?? [],
    docks: allPreset?.docks ?? [],
    unavailableEntries: [],
    unavailableNotice: catalog.selectionUnavailable === 'preset_unavailable'
      ? 'Your saved perspective preset is no longer available under your current permissions. Showing All.'
      : null,
  };
}

export function visibleGroupsForPerspective(active: ActivePerspective, catalog: PerspectiveCatalog): VisibleSidebarGroup[] {
  const pagesById = new Map(catalog.pages.map(p => [p.id, p]));
  const blotterViews = new Set(catalog.blotterViews);
  const docksById = new Map(active.docks.map(d => [d.id, d]));
  const unavailablePages = new Set(active.unavailableEntries.filter(u => u.kind === 'page' && u.id).map(u => u.id!));
  const unavailableViews = new Set(active.unavailableEntries.filter(u => u.kind === 'blotter_view' && u.name).map(u => u.name!));
  const canBlotter = pagesById.has('futures');
  const groups: VisibleSidebarGroup[] = [];
  for (const group of active.groups) {
    const entries: VisibleSidebarEntry[] = [];
    for (const entry of group.entries) {
      if (entry.kind === 'page') {
        if (unavailablePages.has(entry.id)) continue;
        const page = pagesById.get(entry.id);
        if (!page) continue;
        entries.push({kind: 'page', id: page.id, label: pageLabelForDesk(page.id, page.label, active.schedulingDesk)});
      } else if (entry.kind === 'blotter_view' && canBlotter && blotterViews.has(entry.name) && !unavailableViews.has(entry.name)) {
        entries.push({kind: 'blotter_view', name: entry.name, label: entry.name});
      } else if (entry.kind === 'dock') {
        const dock = docksById.get(entry.dockId);
        if (!dock) continue;
        entries.push({kind: 'dock', dockId: dock.id, label: dock.name});
      }
    }
    if (entries.length) groups.push({label: group.label, entries});
  }
  return groups;
}

export function firstAvailableLanding(active: ActivePerspective, catalog: PerspectiveCatalog): PerspectiveLanding | null {
  const groups = visibleGroupsForPerspective(active, catalog);
  const allEntries = groups.flatMap(g => g.entries);
  if (!allEntries.length) return null;
  const landing = active.landing;
  if (landing) {
    if (landing.kind === 'page' && allEntries.some(e => e.kind === 'page' && e.id === landing.target)) {
      return landing;
    }
    if (landing.kind === 'blotter_view' && allEntries.some(e => e.kind === 'blotter_view' && e.name === landing.name)) {
      return landing;
    }
    if (landing.kind === 'dock' && allEntries.some(e => e.kind === 'dock' && e.dockId === landing.dockId)) {
      return landing;
    }
  }
  const first = allEntries[0];
  return first.kind === 'page'
    ? {kind: 'page', target: first.id}
    : first.kind === 'dock'
      ? {kind: 'dock', dockId: first.dockId}
      : {kind: 'blotter_view', name: first.name};
}

export function reconcileLanding(current: PerspectiveLanding | null, groups: PerspectiveGroup[]): PerspectiveLanding | null {
  const entries = groups.flatMap(g => g.entries);
  if (!entries.length) return null;
  if (current) {
    if (current.kind === 'page' && entries.some(e => e.kind === 'page' && e.id === current.target)) return current;
    if (current.kind === 'blotter_view' && entries.some(e => e.kind === 'blotter_view' && e.name === current.name)) return current;
    if (current.kind === 'dock' && entries.some(e => e.kind === 'dock' && e.dockId === current.dockId)) return current;
  }
  const first = entries[0];
  return first.kind === 'page'
    ? {kind: 'page', target: first.id}
    : first.kind === 'dock'
      ? {kind: 'dock', dockId: first.dockId}
      : {kind: 'blotter_view', name: first.name};
}

export function uniqueCopyName(baseName: string, existingNames: readonly string[], maxLength = 60): string {
  const taken = new Set(existingNames.map(n => n.trim().toLowerCase()));
  const base = `${baseName} (custom)`.slice(0, maxLength).trim();
  if (!taken.has(base.toLowerCase())) return base;
  for (let i = 2; i <= 99; i++) {
    const suffix = ` (custom ${i})`;
    const candidate = `${baseName.slice(0, Math.max(1, maxLength - suffix.length)).trim()}${suffix}`;
    if (!taken.has(candidate.toLowerCase())) return candidate;
  }
  return `Custom perspective ${Date.now()}`.slice(0, maxLength);
}

export function clonePresetToDraft(preset: PerspectivePreset, existingNames: readonly string[]): PerspectiveDefinition {
  const docks = preset.docks?.length ? structuredClone(preset.docks.slice(0, 8)) : [];
  const validDockIds = new Set(docks.map(d => d.id));
  const groups: PerspectiveGroup[] = preset.sidebar.groups.slice(0, 8).map(g => ({
    label: g.label,
    entries: g.entries.slice(0, 16).flatMap((e): PerspectiveEntry[] => {
      if (e.kind === 'page') return [{kind: 'page', id: e.id}];
      if (e.kind === 'blotter_view') return [{kind: 'blotter_view', name: e.name}];
      return validDockIds.has(e.dockId) ? [{kind: 'dock', dockId: e.dockId}] : [];
    }),
  })).filter(g => g.entries.length > 0);
  const firstEntry = groups[0]?.entries[0];
  const fallbackLanding: PerspectiveLanding = firstEntry?.kind === 'page'
    ? {kind: 'page', target: firstEntry.id}
    : firstEntry?.kind === 'dock'
      ? {kind: 'dock', dockId: firstEntry.dockId}
      : firstEntry?.kind === 'blotter_view'
        ? {kind: 'blotter_view', name: firstEntry.name}
        : {kind: 'page', target: 'jobs'};
  const landing = reconcileLanding(preset.landing, groups) ?? fallbackLanding;
  return {
    version: 1,
    name: uniqueCopyName(preset.name, existingNames),
    basePreset: preset.code,
    schedulingDesk: preset.schedulingDesk,
    landing,
    sidebar: {groups},
    ...(docks.length > 0 ? {docks} : {}),
  };
}
