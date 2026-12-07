import test from 'node:test';
import assert from 'node:assert/strict';
import {
  activePerspective,
  buildDockArrangement,
  clonePresetToDraft,
  defaultPanelConfig,
  dockUnavailablePanels,
  firstAvailableLanding,
  formatUnavailableReason,
  pageLabelForDesk,
  perspectiveSelectValue,
  parseSelectValue,
  reconcileLanding,
  slugifyDockId,
  visibleGroupsForPerspective,
} from '../dist/perspectives-model.js';
import {restoreArrangement} from '../dist/dock-model.js';

const sampleCatalog = {
  pages: [
    { id: 'dashboard', label: 'Dashboard', group: 'Overview' },
    { id: 'futures', label: 'Blotter', group: 'Trading' },
    { id: 'physical-power', label: 'Operating facilities', group: 'Trading' },
    { id: 'physical-operations', label: 'Trade deliveries', group: 'Scheduling' },
    { id: 'delivery', label: 'Delivery prices', group: 'Markets' },
    { id: 'risk-scenarios', label: 'Scenarios & Greeks', group: 'Risk' },
  ],
  composablePanels: [
    { kind: 'blotter', label: 'Positions & trades', group: 'Trading', supportsChannels: true },
    { kind: 'curves', label: 'Forward curves & prices', group: 'Markets', supportsChannels: true },
    { kind: 'risk_jobs', label: 'Risk reports & runs', group: 'Risk', supportsChannels: false },
  ],
  blotterViews: ['Power Positions'],
  presets: [
    {
      code: 'all',
      name: 'All',
      schedulingDesk: null,
      landing: null,
      sidebar: { groups: [{ label: 'Overview', entries: [{ kind: 'page', id: 'dashboard' }] }] },
    },
    {
      code: 'power',
      name: 'Power & ISO',
      schedulingDesk: 'power',
      landing: { kind: 'page', target: 'physical-power' },
      sidebar: {
        groups: [
          { label: 'Composed desk', entries: [{ kind: 'dock', dockId: 'power-desk' }] },
          { label: 'Trading', entries: [{ kind: 'page', id: 'physical-power' }, { kind: 'page', id: 'futures' }] },
          { label: 'Markets', entries: [{ kind: 'page', id: 'delivery' }] },
        ],
      },
      docks: [
        {
          id: 'power-desk',
          name: 'Power Trading Desk',
          panels: [
            { panelId: 'blotter', kind: 'blotter', title: null, linkChannel: 'a', config: defaultPanelConfig('blotter') },
            { panelId: 'curves', kind: 'curves', title: null, linkChannel: 'a', config: defaultPanelConfig('curves') },
          ],
          arrangement: buildDockArrangement(['blotter', 'curves'], 'primary_right'),
        },
      ],
    },
    {
      code: 'lng',
      name: 'LNG',
      schedulingDesk: 'lng',
      landing: { kind: 'page', target: 'physical-operations' },
      sidebar: {
        groups: [{ label: 'Scheduling', entries: [{ kind: 'page', id: 'physical-operations' }] }],
      },
    },
  ],
  perspectives: [
    {
      id: 'p1',
      version: 'v1',
      definition: {
        version: 1,
        name: 'Power Focus',
        basePreset: 'power',
        schedulingDesk: 'power',
        landing: { kind: 'page', target: 'physical-power' },
        sidebar: {
          groups: [
            {
              label: 'Desk',
              entries: [
                { kind: 'page', id: 'physical-power' },
                { kind: 'page', id: 'risk-scenarios' },
                { kind: 'blotter_view', name: 'Power Positions' },
                { kind: 'blotter_view', name: 'Deleted View' },
              ],
            },
          ],
        },
      },
      unavailableEntries: [
        { kind: 'page', id: 'risk-scenarios', label: 'Scenarios & Greeks', reason: 'permission_unavailable' },
        { kind: 'blotter_view', name: 'Deleted View', label: 'Deleted View', reason: 'blotter_view_missing' },
      ],
    },
  ],
  selection: { version: 's1', selectedKind: 'personal', presetCode: null, perspectiveId: 'p1' },
  selectionUnavailable: null,
  limits: {
    maxPerspectives: 20,
    maxGroups: 8,
    maxEntriesPerGroup: 16,
    maxNameLength: 60,
    maxGroupLabelLength: 40,
    maxDocks: 8,
    maxPanelsPerDock: 6,
    maxPanelTitleLength: 40,
    maxDockDepth: 3,
  },
};

test('perspective select value round-trips presets and personal perspectives', () => {
  assert.equal(perspectiveSelectValue({ selectedKind: 'preset', presetCode: 'power', perspectiveId: null }), 'preset:power');
  assert.equal(perspectiveSelectValue({ selectedKind: 'personal', presetCode: null, perspectiveId: 'p1' }), 'personal:p1');
  assert.deepEqual(parseSelectValue('preset:gas'), { selectedKind: 'preset', presetCode: 'gas', perspectiveId: null });
  assert.deepEqual(parseSelectValue('personal:p1'), { selectedKind: 'personal', presetCode: null, perspectiveId: 'p1' });
  assert.throws(() => parseSelectValue('invalid:foo'));
});

test('activePerspective resolves personal selection and falls back to All only when preset is unavailable', () => {
  const active = activePerspective(sampleCatalog);
  assert.equal(active.kind, 'personal');
  assert.equal(active.name, 'Power Focus');
  assert.equal(active.schedulingDesk, 'power');

  const missingPreset = activePerspective({
    ...sampleCatalog,
    selection: { version: 's2', selectedKind: 'preset', presetCode: 'risk_settlements', perspectiveId: null },
    selectionUnavailable: 'preset_unavailable',
  });
  assert.equal(missingPreset.kind, 'preset');
  assert.equal(missingPreset.code, 'all');
  assert.equal(missingPreset.unavailableNotice, 'Your saved perspective preset is no longer available under your current permissions. Showing All.');
});

test('visibleGroupsForPerspective filters out unavailable pages and missing blotter views without substituting anything', () => {
  const active = activePerspective(sampleCatalog);
  const groups = visibleGroupsForPerspective(active, sampleCatalog);
  assert.equal(groups.length, 1);
  assert.deepEqual(
    groups[0].entries.map(e => (e.kind === 'page' ? `page:${e.id}:${e.label}` : `blotter:${e.name}`)),
    ['page:physical-power:Operating facilities', 'blotter:Power Positions'],
  );
});

test('LNG desk labels physical-operations as Cargoes while other desks label it Trade deliveries', () => {
  assert.equal(pageLabelForDesk('physical-operations', 'Trade deliveries', 'lng'), 'Cargoes');
  assert.equal(pageLabelForDesk('physical-operations', 'Trade deliveries', 'gas'), 'Trade deliveries');
  assert.equal(pageLabelForDesk('physical-operations', 'Trade deliveries', null), 'Trade deliveries');
  assert.equal(pageLabelForDesk('futures', 'Blotter', 'lng'), 'Blotter');
});

test('clonePresetToDraft creates a clean editable copy with a non-reserved name and preserves composed docks', () => {
  const draft = clonePresetToDraft(sampleCatalog.presets[1], ['Power & ISO (custom)']);
  assert.equal(draft.basePreset, 'power');
  assert.equal(draft.schedulingDesk, 'power');
  assert.notEqual(draft.name.toLowerCase(), 'power & iso');
  assert.notEqual(draft.name, 'Power & ISO (custom)');
  assert.deepEqual(draft.landing, { kind: 'page', target: 'physical-power' });
  assert.equal(draft.sidebar.groups.length, 3);
  assert.equal(draft.docks.length, 1);
  assert.equal(draft.docks[0].id, 'power-desk');
  assert.deepEqual(draft.docks[0].panels.map(p => p.kind), ['blotter', 'curves']);
});

test('reconcileLanding preserves valid landing (including dock) and moves to first remaining entry when removed', () => {
  const groups = [
    { label: 'Desk', entries: [{ kind: 'dock', dockId: 'power-desk' }, { kind: 'blotter_view', name: 'Power Positions' }, { kind: 'page', id: 'delivery' }] },
  ];
  assert.deepEqual(reconcileLanding({ kind: 'dock', dockId: 'power-desk' }, groups), { kind: 'dock', dockId: 'power-desk' });
  assert.deepEqual(reconcileLanding({ kind: 'page', target: 'delivery' }, groups), { kind: 'page', target: 'delivery' });
  assert.deepEqual(reconcileLanding({ kind: 'page', target: 'physical-power' }, groups), { kind: 'dock', dockId: 'power-desk' });
  assert.equal(reconcileLanding({ kind: 'page', target: 'physical-power' }, []), null);
});

test('formatUnavailableReason uses plain domain language without raw wire codes', () => {
  const perm = formatUnavailableReason('permission_unavailable');
  const view = formatUnavailableReason('blotter_view_missing');
  const panel = formatUnavailableReason('panel_unavailable');
  for (const text of [perm, view, panel]) {
    assert.doesNotMatch(text, /_/);
  }
  assert.match(perm, /permission/i);
  assert.match(view, /Blotter view/i);
  assert.match(panel, /panel/i);
});

test('buildDockArrangement generates valid restoreArrangement-accepted trees for every layout preset and 1..6 panels', () => {
  const styles = ['primary_right', 'side_by_side', 'grid', 'tabs'];
  const rules = { maxDepth: 3, fixed: ['p1'], ratioRange: [0.05, 0.95] };
  for (const count of [1, 2, 3, 4, 5, 6]) {
    const ids = Array.from({ length: count }, (_, i) => `p${i + 1}`);
    for (const style of styles) {
      const arr = buildDockArrangement(ids, style);
      const restored = restoreArrangement(arr, ids, rules, buildDockArrangement(ids, 'tabs'));
      assert.deepEqual(restored, arr, `layout ${style} with ${count} panels must pass dock-model validation unchanged`);
    }
  }
});

test('slugifyDockId generates unique lowercase slugs and dockUnavailablePanels maps dock/panel reasons cleanly', () => {
  assert.equal(slugifyDockId('Power Trading Desk!', []), 'power-trading-desk');
  assert.equal(slugifyDockId('Power Trading Desk!', ['power-trading-desk']), 'power-trading-desk-2');
  assert.match(slugifyDockId('   ', []), /^[a-z0-9][a-z0-9-]{0,39}$/);

  const map = dockUnavailablePanels('desk-1', [
    { kind: 'dock_panel', id: 'desk-1/risk', name: null, label: 'Desk: Risk', reason: 'permission_unavailable' },
    { kind: 'dock_panel', id: 'desk-2/blotter', name: null, label: 'Other: Blotter', reason: 'blotter_view_missing' },
    { kind: 'page', id: 'futures', name: null, label: 'Blotter', reason: 'permission_unavailable' },
  ]);
  assert.equal(map.size, 1);
  assert.equal(map.get('risk')?.reason, 'permission_unavailable');
});

test('visibleGroupsForPerspective and firstAvailableLanding include composed docks cleanly', () => {
  const powerCatalog = {
    ...sampleCatalog,
    selection: { version: 's3', selectedKind: 'preset', presetCode: 'power', perspectiveId: null },
  };
  const active = activePerspective(powerCatalog);
  const groups = visibleGroupsForPerspective(active, powerCatalog);
  assert.equal(groups[0].label, 'Composed desk');
  assert.deepEqual(groups[0].entries, [{ kind: 'dock', dockId: 'power-desk', label: 'Power Trading Desk' }]);

  const dockLanding = firstAvailableLanding(
    { ...active, landing: { kind: 'dock', dockId: 'power-desk' } },
    powerCatalog,
  );
  assert.deepEqual(dockLanding, { kind: 'dock', dockId: 'power-desk' });
});
