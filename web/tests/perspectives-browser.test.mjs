import test from 'node:test';
import assert from 'node:assert/strict';
import {withBrowserPage, browserAvailable, browserTestTimeout} from './browser-page.mjs';

const browser = {skip: !browserAvailable, timeout: browserTestTimeout};

const sidebarHtml = `
<link rel="stylesheet" href="/app.css">
<aside id="app-sidebar" class="sidebar">
  <div id="perspective-bar" class="perspective-bar" hidden>
    <div class="perspective-head">
      <label for="perspective-select" class="perspective-label">Perspective</label>
      <button id="perspective-manage" type="button" class="perspective-manage">Edit</button>
    </div>
    <div class="perspective-controls">
      <select id="perspective-select" aria-label="Perspective"></select>
    </div>
    <p id="perspective-note" class="perspective-note" role="status" hidden></p>
  </div>
  <div id="perspective-menus" class="perspective-menus" hidden></div>
  <div id="sidebar-menus">
    <details id="nav-group-trading" class="nav-group" open><summary>Trading</summary><nav>
      <button id="nav-futures" class="nav-item"><span class="nav-icon">B</span><span class="nav-text">Blotter</span></button>
      <button id="nav-physical-power" class="nav-item"><span class="nav-icon">P</span><span class="nav-text">Operating facilities</span></button>
    </nav></details>
    <details id="nav-group-scheduling" class="nav-group" open><summary>Scheduling</summary><div id="scheduling-desks" class="nav-desks"></div><nav>
      <button id="nav-physical-operations" class="nav-item"><span class="nav-icon">T</span><span class="nav-text">Trade deliveries</span></button>
    </nav></details>
  </div>
</aside>
<dialog id="perspective-dialog" class="perspective-dialog"></dialog>
`;

const mockCatalogScript = `
window.catalog = {
  pages: [
    { id: 'futures', label: 'Blotter', group: 'Trading' },
    { id: 'physical-power', label: 'Operating facilities', group: 'Trading' },
    { id: 'physical-operations', label: 'Trade deliveries', group: 'Scheduling' },
  ],
  blotterViews: ['Power Positions'],
  presets: [
    {
      code: 'all', name: 'All', schedulingDesk: null, landing: null,
      sidebar: { groups: [{ label: 'Trading', entries: [{ kind: 'page', id: 'futures' }, { kind: 'page', id: 'physical-power' }] }] },
    },
    {
      code: 'power', name: 'Power & ISO', schedulingDesk: 'power',
      landing: { kind: 'page', target: 'physical-power' },
      sidebar: { groups: [{ label: 'Power', entries: [{ kind: 'page', id: 'physical-power' }, { kind: 'page', id: 'futures' }] }] },
    },
    {
      code: 'lng', name: 'LNG', schedulingDesk: 'lng',
      landing: { kind: 'page', target: 'physical-operations' },
      sidebar: { groups: [{ label: 'Scheduling', entries: [{ kind: 'page', id: 'physical-operations' }] }] },
    },
  ],
  perspectives: [],
  selection: { version: null, selectedKind: 'preset', presetCode: 'all', perspectiveId: null },
  selectionUnavailable: null,
  limits: { maxPerspectives: 20, maxGroups: 8, maxEntriesPerGroup: 16, maxNameLength: 60, maxGroupLabelLength: 40 },
};
`;

test('switching perspectives curates sidebar, enforces mayLeave, and aligns Scheduling desk', browser, () =>
  withBrowserPage(sidebarHtml, async evaluate => {
    await evaluate(`(async()=>{
      ${mockCatalogScript}
      window.calls = []; window.opened = []; window.blotterOpened = []; window.allowLeave = true; window.activePage = 'futures';
      window.api = async (path, body) => {
        calls.push({ path, body: structuredClone(body) });
        if (path === 'perspectives/catalog') return structuredClone(catalog);
        if (path === 'perspectives/select') {
          catalog.selection = { version: 'sel-2', selectedKind: body.selectedKind, presetCode: body.presetCode ?? null, perspectiveId: body.perspectiveId ?? null };
          return structuredClone(catalog.selection);
        }
        throw Error('Unexpected path: ' + path);
      };
      const mod = await import('/perspectives-view.js');
      window.perspectives = mod.setupPerspectives({
        api,
        act: async work => { await work(); },
        busy: () => false,
        mayLeave: async () => allowLeave,
        openPage: async (id, desk) => { opened.push({ id, desk }); activePage = id; },
        openBlotterView: async name => { blotterOpened.push(name); },
        currentState: () => ({ page: activePage, entering: false, blotterView: null, riskView: 'risk', facilityView: 'facilities', inReference: false }),
      });
      await perspectives.load();
    })()`);

    // Initially on All: #sidebar-menus visible, #perspective-menus hidden.
    assert.equal(await evaluate("document.getElementById('perspective-bar').hidden"), false);
    assert.equal(await evaluate("document.getElementById('sidebar-menus').hidden"), false);
    assert.equal(await evaluate("document.getElementById('perspective-menus').hidden"), true);

    // Refused mayLeave keeps All active and does not call perspectives/select.
    await evaluate(`(async()=>{
      allowLeave = false;
      const sel = document.getElementById('perspective-select');
      sel.value = 'preset:power';
      sel.dispatchEvent(new Event('change'));
      await new Promise(r => setTimeout(r, 20));
    })()`);
    assert.equal(await evaluate("document.getElementById('perspective-select').value"), 'preset:all');
    assert.equal(await evaluate("calls.filter(c => c.path === 'perspectives/select').length"), 0);

    // Allowed mayLeave switches to Power & ISO, hides #sidebar-menus, opens landing page.
    await evaluate(`(async()=>{
      allowLeave = true;
      const sel = document.getElementById('perspective-select');
      sel.value = 'preset:power';
      sel.dispatchEvent(new Event('change'));
      await new Promise(r => setTimeout(r, 30));
    })()`);
    assert.equal(await evaluate("document.getElementById('sidebar-menus').hidden"), true);
    assert.equal(await evaluate("document.getElementById('perspective-menus').hidden"), false);
    assert.deepEqual(await evaluate('opened'), [{ id: 'physical-power', desk: 'power' }]);

    // Switching to LNG renders Trade deliveries as Cargoes and passes desk='lng'.
    await evaluate(`(async()=>{
      const sel = document.getElementById('perspective-select');
      sel.value = 'preset:lng';
      sel.dispatchEvent(new Event('change'));
      await new Promise(r => setTimeout(r, 30));
    })()`);
    const lngLabels = await evaluate("[...document.querySelectorAll('#perspective-menus .nav-text')].map(n => n.textContent)");
    assert.deepEqual(lngLabels, ['Cargoes']);
    assert.deepEqual(await evaluate('opened[opened.length - 1]'), { id: 'physical-operations', desk: 'lng' });

    // Switching back to All restores #sidebar-menus without forcing navigation away.
    await evaluate(`(async()=>{
      const sel = document.getElementById('perspective-select');
      sel.value = 'preset:all';
      sel.dispatchEvent(new Event('change'));
      await new Promise(r => setTimeout(r, 30));
    })()`);
    assert.equal(await evaluate("document.getElementById('sidebar-menus').hidden"), false);
    assert.equal(await evaluate("document.getElementById('perspective-menus').hidden"), true);
    // Verify failed perspectives/select inside non-rethrowing act() still reverts #perspective-select.
    await evaluate(`(async()=>{
      window.failSelect = true;
      const origApi = window.api;
      window.api = async (path, body) => {
        if (path === 'perspectives/select' && window.failSelect) throw Error('Transient failure');
        return origApi(path, body);
      };
      const mod = await import('/perspectives-view.js');
      window.perspectives2 = mod.setupPerspectives({
        api: window.api,
        act: async work => { try { await work(); } catch {} },
        busy: () => false,
        mayLeave: async () => true,
        openPage: async () => {},
        openBlotterView: async () => {},
        currentState: () => ({ page: 'futures', entering: false, blotterView: null, riskView: 'risk', facilityView: 'facilities', inReference: false }),
      });
      await perspectives2.load();
      const sel = document.getElementById('perspective-select');
      sel.value = 'preset:power';
      sel.dispatchEvent(new Event('change'));
      await new Promise(r => setTimeout(r, 30));
    })()`);
    assert.equal(await evaluate("document.getElementById('perspective-select').value"), 'preset:all');
  }));

test('personal perspective editor clones preset, recovers uncertain save with same requestId, rechecks mayLeave on retry, and renders assistant preview safely', browser, () =>
  withBrowserPage(sidebarHtml, async evaluate => {
    await evaluate(`(async()=>{
      ${mockCatalogScript}
      window.calls = []; window.failOnce = true; window.allowLeave = true; window.opened = [];
      window.api = async (path, body) => {
        calls.push({ path, body: structuredClone(body) });
        if (path === 'perspectives/catalog') return structuredClone(catalog);
        if (path === 'perspectives/save') {
          if (failOnce) { failOnce = false; throw Object.assign(Error('Network timeout'), { code: 'response_unknown' }); }
          const saved = { id: '11111111-1111-1111-1111-111111111111', version: '22222222-2222-2222-2222-222222222222', definition: body.definition, unavailableEntries: [] };
          catalog.perspectives = [saved];
          if (body.activate) catalog.selection = { version: 'sel-3', selectedKind: 'personal', presetCode: null, perspectiveId: saved.id };
          return { ...saved, activated: !!body.activate, selection: catalog.selection };
        }
        if (path === 'assistant/actions/review') {
          return {
            operation: 'perspectives.save_v1',
            page: 'perspectives',
            body: { requestId: '33333333-3333-3333-3333-333333333333', id: '11111111-1111-1111-1111-111111111111', definition: { name: '<img src=x onerror=alert(1)>' } },
            parameters: {},
            context: { mode: 'current', cutoff: null, frameId: null },
            status: 'awaiting_user_approval',
            perspectivePreview: {
              action: 'update',
              name: '<img src=x onerror=alert(1)>',
              existingName: 'Daily Gas Desk',
              targetFound: true,
              versionMatches: false,
              activate: true,
              schedulingDesk: 'Power',
              landing: 'Operating facilities',
              groups: [{ label: 'Trading', entries: ['Operating facilities', 'Blotter'] }],
              hiddenPages: ['Trade deliveries'],
              missingBlotterViews: [],
              unauthorizedPages: [],
              note: 'Perspectives only organize sidebar navigation and landing views. Permissions, market close, knowledge cutoff, and pricing policies are not changed.',
            },
          };
        }
        throw Error('Unexpected path: ' + path);
      };
      const mod = await import('/perspectives-view.js');
      window.perspectives = mod.setupPerspectives({
        api,
        act: async work => { await work(); },
        busy: () => false,
        mayLeave: async () => allowLeave,
        openPage: async (id, desk) => { opened.push({ id, desk }); },
        openBlotterView: async () => {},
        currentState: () => ({ page: 'futures', entering: false, blotterView: null, riskView: 'risk', facilityView: 'facilities', inReference: false }),
      });
      await perspectives.load();
      document.getElementById('perspective-manage').click();
      await new Promise(r => setTimeout(r, 20));
      document.getElementById('perspective-clone-source').value = 'power';
      document.getElementById('perspective-clone-btn').click();
      await new Promise(r => setTimeout(r, 20));
      const nameInput = document.getElementById('perspective-name');
      nameInput.value = 'My Power Desk';
      nameInput.dispatchEvent(new Event('input'));
      document.getElementById('perspective-editor-form').requestSubmit();
      await new Promise(r => setTimeout(r, 30));
    })()`);

    // Uncertain reply exposes retry banner and flags unconfirmed().
    assert.equal(await evaluate("document.getElementById('perspective-pending').hidden"), false);
    assert.equal(await evaluate("perspectives.unconfirmed()"), true);
    // Simulate user having new unsaved edits before retrying: retry still completes save with same requestId,
    // but respects mayLeave() === false and stays on the current page.
    await evaluate(`(async()=>{
      allowLeave = false;
      document.getElementById('perspective-pending-retry').click();
      await new Promise(r => setTimeout(r, 30));
    })()`);

    const saves = await evaluate("calls.filter(c => c.path === 'perspectives/save').map(c => c.body)");
    assert.equal(saves.length, 2);
    assert.equal(saves[0].requestId, saves[1].requestId, 'retry must preserve exact requestId (D238)');
    assert.equal(saves[0].definition.name, 'My Power Desk');
    assert.equal(await evaluate("perspectives.unconfirmed()"), false);
    assert.deepEqual(await evaluate('opened'), [], 'declined mayLeave on retry must not discard current page edits');
    assert.equal(await evaluate("document.getElementById('perspective-select').value"), 'personal:11111111-1111-1111-1111-111111111111');

    // Verify assistant-actions.ts renders plain-language perspectivePreview safely with existingName + stale warning and data-own-controls.
    await evaluate(`(async()=>{
      document.getElementById('perspective-dialog').close();
      const actionsMod = await import('/assistant-actions.js');
      window.actions = actionsMod.setupAssistantActions({ api, identity: () => 'trader', zone: () => 'UTC', changed: async () => {} });
      await actions.review({ turnId: 'a1000000-0000-0000-0000-000000000001', step: 1 });
    })()`);
    assert.equal(await evaluate("document.querySelector('dialog.assistant-action-review').hasAttribute('data-own-controls')"), true);
    assert.equal(await evaluate("document.querySelectorAll('dialog.assistant-action-review img').length"), 0, 'preview must not execute HTML');
    const previewText = await evaluate("document.querySelector('dialog.assistant-action-review .perspective-review-summary').textContent");
    assert.match(previewText, /Daily Gas Desk/);
    assert.match(previewText, /changed after the proposal was prepared/i);
    assert.match(previewText, /Operating facilities/);
    assert.match(previewText, /Trade deliveries/);
    assert.match(previewText, /Permissions, market close, knowledge cutoff, and pricing policies are not changed/);
  }));

for (const failure of ['reply', 'refresh']) {
  test(`perspective ${failure} recovery retains the command and notifies the leave guard`, browser, () =>
    withBrowserPage(sidebarHtml, async evaluate => {
      await evaluate(`(async()=>{
        ${mockCatalogScript}
        window.calls=[]; window.pendingStates=[]; window.fail=true; window.saved=false;
        window.api=async(path,body)=>{
          calls.push({path,body:structuredClone(body)});
          if(path==='perspectives/catalog'){
            if(saved&&fail&&${JSON.stringify(failure)}==='refresh'){fail=false;throw Error('Refresh unavailable');}
            return structuredClone(catalog);
          }
          if(path==='perspectives/save'){
            const item={id:'11111111-1111-1111-1111-111111111111',version:'22222222-2222-2222-2222-222222222222',definition:body.definition,unavailableEntries:[]};
            catalog.perspectives=[item];saved=true;
            if(fail&&${JSON.stringify(failure)}==='reply'){fail=false;throw Error('Reply lost');}
            return {...item,activated:false};
          }
          throw Error('Unexpected request');
        };
        const mod=await import('/perspectives-view.js');
        window.perspectives=mod.setupPerspectives({api,act:async work=>work(),busy:()=>false,mayLeave:async()=>true,
          openPage:async()=>{},openBlotterView:async()=>{},onPendingChanged:()=>pendingStates.push(perspectives.unconfirmed()),
          currentState:()=>({page:'futures',entering:false,blotterView:null,riskView:'risk',facilityView:'facilities',inReference:false})});
        await perspectives.load();document.getElementById('perspective-manage').click();
        const name=document.getElementById('perspective-name');name.value='Recovery Desk';name.dispatchEvent(new Event('input'));
        document.getElementById('perspective-editor-form').requestSubmit();
        await new Promise(r=>setTimeout(r,40));
      })()`);
      assert.equal(await evaluate('perspectives.unconfirmed()'),true,'recovery keeps the first command');
      assert.equal(await evaluate('pendingStates.at(-1)'),true,'parent must arm its leave warning');
      assert.equal(await evaluate("document.getElementById('perspective-save-btn').disabled"),true);
      await evaluate(`(async()=>{document.getElementById('perspective-pending-retry').click();await new Promise(r=>setTimeout(r,40));})()`);
      const commands=await evaluate("calls.filter(c=>c.path==='perspectives/save').map(c=>c.body)");
      assert.equal(commands.length,2);assert.deepEqual(commands[0],commands[1]);
      assert.equal(await evaluate('perspectives.unconfirmed()'),false);
      assert.equal(await evaluate('pendingStates.at(-1)'),false,'parent clears its leave warning after recovery');
      assert.equal(await evaluate("document.getElementById('perspective-save-btn').textContent"),'Save changes');
    }));
}


test('a stale background catalog cannot replace a committed perspective selection', browser, () =>
  withBrowserPage(sidebarHtml, async evaluate => {
    await evaluate(`(async()=>{
      ${mockCatalogScript}
      window.delayCatalog = false; window.releaseCatalog = null;
      window.api = async (path, body) => {
        if (path === 'perspectives/catalog') {
          const captured = structuredClone(catalog);
          if (delayCatalog) return new Promise(resolve => { releaseCatalog = () => resolve(captured); });
          return captured;
        }
        if (path === 'perspectives/select') {
          catalog.selection = {version: 'sel-2', selectedKind: body.selectedKind,
            presetCode: body.presetCode ?? null, perspectiveId: body.perspectiveId ?? null};
          return structuredClone(catalog.selection);
        }
        throw Error('Unexpected path: ' + path);
      };
      const {setupPerspectives} = await import('/perspectives-view.js');
      window.perspectives = setupPerspectives({
        api, act: async work => { await work(); }, busy: () => false,
        mayLeave: async () => true, openPage: async () => {}, openBlotterView: async () => {},
        currentState: () => ({page: 'futures', entering: false, blotterView: null,
          riskView: 'risk', facilityView: 'facilities', inReference: false}),
      });
      await perspectives.load();
      delayCatalog = true;
      window.oldRefresh = perspectives.refresh(false);
      const select = document.getElementById('perspective-select');
      select.value = 'preset:power';
      select.dispatchEvent(new Event('change'));
      await new Promise(resolve => setTimeout(resolve, 30));
    })()`);
    assert.equal(await evaluate('catalog.selection.presetCode'), 'power');
    assert.equal(await evaluate("document.getElementById('perspective-select').value"), 'preset:power');
    await evaluate('(async()=>{releaseCatalog();await oldRefresh;})()');
    assert.equal(await evaluate("document.getElementById('perspective-select').value"), 'preset:power',
      'a catalog captured before the selection must not restore the previous sidebar');
    assert.equal(await evaluate("document.getElementById('sidebar-menus').hidden"), true);
  }));

test('composed dock links Blotter and Curves via Channel A with independent reads, refuses unavailable panels, and emits composite PageReport', browser, () =>
  withBrowserPage('<link rel="stylesheet" href="/app.css"><main style="width:1280px"><section id="dock-page"></section></main>', async evaluate => {
    await evaluate(`(async()=>{
      const {setupComposedDock} = await import('/composed-dock-view.js');
      const {createSelectionBus} = await import('/selection-channel.js');
      const {buildDockArrangement, defaultPanelConfig} = await import('/perspectives-model.js');
      window.buildDockArrangement = buildDockArrangement;
      window.calls = [];
      window.saveCalls = [];
      window.reportCount = 0;
      window.bus = createSelectionBus('test-session-1');
      const tradeId = '11111111-1111-4111-8111-111111111111';
      const bindingId = '22222222-2222-4222-8222-222222222222';
      const bookId = '33333333-3333-4333-8333-333333333333';
      window.api = async (path, body) => {
        calls.push({path, body: structuredClone(body)});
        if (path === 'trading/positions') {
          return {
            context: {contextId: 'ctx-1', effectiveOn: '2026-10-30', knownAt: '2026-10-30T21:00:00Z'},
            asOf: '2026-10-30T21:00:00Z',
            total: 1,
            nextOffset: null,
            positions: [{
              tradeId,
              bindingId,
              tradeReference: 'PWR-1001',
              bookId,
              book: 'Power West',
              revision: 1,
              instrumentType: 'future',
              marketLabel: 'ERCOT Houston',
              deliveryFrom: '2026-11-01',
              deliveryTo: '2026-11-30',
              bookedQuantity: '100',
              bookedUnit: 'MWh',
            }],
          };
        }
        if (path === 'evaluate') {
          const code = body.curve;
          return {
            curve: code,
            at: '2026-10-30T21:00:00Z',
            unit: 'USD/MWh',
            points: [{
              contractId: code + '-2026-11',
              deliveryFrom: '2026-11-01',
              deliveryTo: '2026-11-30',
              value: code === 'ERCOT_HOUSTON' ? '48.25' : '3.40',
              unit: 'USD/MWh',
            }],
            sources: [],
          };
        }
        throw Error('Unexpected API path: ' + path);
      };
      const perspective = {
        kind: 'personal',
        id: '44444444-4444-4444-8444-444444444444',
        version: '55555555-5555-4555-8555-555555555555',
        name: 'Power Focus',
        schedulingDesk: 'power',
        landing: {kind: 'dock', dockId: 'power-desk'},
        groups: [{label: 'Composed desk', entries: [{kind: 'dock', dockId: 'power-desk'}]}],
        docks: [{
          id: 'power-desk',
          name: 'Power Trading Desk',
          panels: [
            {panelId: 'blotter', kind: 'blotter', title: 'Desk Blotter', linkChannel: 'a', config: defaultPanelConfig('blotter')},
            {panelId: 'curves', kind: 'curves', title: 'Desk Curves', linkChannel: 'a', config: {curve: 'HENRY_HUB', tab: 'prices'}},
            {panelId: 'risk-runs', kind: 'risk_jobs', title: 'Desk Risk', linkChannel: null, config: {view: 'run_history'}},
          ],
          arrangement: buildDockArrangement(['blotter', 'curves', 'risk-runs'], 'primary_right'),
        }],
        unavailableEntries: [{
          kind: 'dock_panel',
          id: 'power-desk/risk-runs',
          name: null,
          label: 'Power Trading Desk: Desk Risk',
          reason: 'permission_unavailable',
        }],
        unavailableNotice: null,
      };
      window.isDirty = false;
      window.dock = setupComposedDock({
        host: document.getElementById('dock-page'),
        api,
        busy: () => false,
        contextDirty: () => window.isDirty,
        narrow: () => false,
        zone: () => 'UTC',
        context: () => ({
          snapshotId: 'snap-1',
          convention: 'futures_v1',
          historical: null,
          navigation: {
            futuresConvention: 'futures_v1',
            frames: [{id: 'snap-1', at: '2026-10-30T21:00:00Z'}],
            curves: [
              {code: 'HENRY_HUB', name: 'Henry Hub', kind: 'futures', commodity: 'Natural gas'},
              {code: 'ERCOT_HOUSTON', name: 'ERCOT Houston', kind: 'futures', commodity: 'Power'},
            ],
          },
          contractDisplay: {version: 'curve_display_v1', contracts: 'eligible_contracts_v1'},
        }),
        bus: () => bus,
        openFullPage: () => {},
        openPerspectiveEditor: () => {},
        saveDockArrangement: async (pid, did, arr, reqId) => {
          saveCalls.push({pid, did, arr, reqId});
          return perspective;
        },
        onReportChanged: () => { reportCount++; },
      });
      await dock.open(perspective, 'power-desk');
      await new Promise(r => setTimeout(r, 40));
    })()`);

    // Unavailable risk_jobs panel shows refusal card and NEVER calls portfolio/risk/jobs.
    assert.equal(await evaluate("calls.some(c => c.path === 'portfolio/risk/jobs')"), false);
    assert.match(
      await evaluate("document.querySelector('.composed-panel-refusal')?.textContent ?? ''"),
      /Permission no longer held/i,
    );

    // Initial composite report has only the two available panels, focused on blotter.
    const initialReport = await evaluate('dock.report()');
    assert.equal(initialReport.focusedPanelId, 'blotter');
    assert.deepEqual(initialReport.panels.map(p => `${p.panelId}:${p.kind}`), ['blotter:blotter', 'curves:curves']);
    assert.equal(await evaluate('dock.hasAvailablePanels()'), true);

    // Clicking the Blotter row publishes Channel A trade signal and triggers an independent evaluate read for ERCOT_HOUSTON.
    await evaluate(`(async()=>{
      const row = document.querySelector('[data-panel-id="blotter"] tbody tr');
      row.click();
      await new Promise(r => setTimeout(r, 60));
    })()`);

    const pillText = await evaluate("document.getElementById('composed-dock-channels').textContent");
    assert.match(pillText, /Channel A: Trade PWR-1001/);
    const evalCurves = await evaluate("calls.filter(c => c.path === 'evaluate').map(c => c.body.curve)");
    assert.deepEqual(evalCurves, ['HENRY_HUB', 'ERCOT_HOUSTON']);

    // Focusing the Curves panel updates focusedPanelId while keeping both panels in composite PageReport.
    await evaluate(`(async()=>{
      const curvesPanel = document.querySelector('[data-panel-id="curves"]');
      curvesPanel.dispatchEvent(new Event('pointerdown', {bubbles: true}));
      await new Promise(r => setTimeout(r, 20));
    })()`);
    const focusedReport = await evaluate('dock.report()');
    assert.equal(focusedReport.focusedPanelId, 'curves');
    assert.equal(focusedReport.panels.length, 2);
    assert.equal(focusedReport.panels[1].selection.curve, 'ERCOT_HOUSTON');

    // Assistant Navigate focuses matching panel in-place when supported, and returns false when full page is required.
    assert.equal(await evaluate("dock.tryFocusTarget('curves', {view: 'curve', curve: 'HENRY_HUB'})"), true);
    assert.equal(await evaluate('dock.report().panels[1].selection.curve'), 'HENRY_HUB');
    assert.equal(await evaluate("dock.tryFocusTarget('curves', {view: 'curve', curve: 'UNLISTED_CURVE'})"), false);
    assert.equal(await evaluate("dock.tryFocusTarget('blotter', {view: 'trade', tradeId: '11111111-1111-4111-8111-111111111111'})"), false);
    assert.equal(await evaluate("dock.tryFocusTarget('blotter', {view: 'blotter', mode: 'pivot'})"), false);

    // Observations view focuses curves panel in inputs mode and renders source observations.
    assert.equal(await evaluate("dock.tryFocusTarget('curves', {view: 'observations', curve: 'HENRY_HUB'})"), true);
    assert.equal(await evaluate('dock.report().panels[1].selection.view'), 'observations');
    assert.match(
      await evaluate("document.querySelector('[data-panel-id=\"curves\"] .composed-panel-table').textContent"),
      /No source observations recorded for this close/i,
    );

    // Dirty context clears mounted panels without destroying the dock layout.
    await evaluate(`(async()=>{
      window.isDirty = true;
      dock.contextChanged();
      await new Promise(r => setTimeout(r, 20));
    })()`);
    assert.match(
      await evaluate("document.querySelector('[data-panel-id=\"blotter\"] .composed-panel-status').textContent"),
      /Context changed/i,
    );
    assert.equal(await evaluate('dock.isMounted()'), true);
    await evaluate('window.isDirty = false;');

    // Clearing Channel A pill clears active channel indicator.
    await evaluate(`(async()=>{
      document.querySelector('.composed-channel-clear').click();
      await new Promise(r => setTimeout(r, 20));
    })()`);
    assert.equal(await evaluate("document.getElementById('composed-dock-channels').hidden"), true);

    // Explicit configured curve that is unavailable at this close shows an explicit notice rather than silently substituting another curve.
    await evaluate(`(async()=>{
      const missingCurvePerspective = {
        kind: 'preset',
        code: 'custom',
        name: 'Missing Curve Check',
        schedulingDesk: null,
        landing: {kind: 'dock', dockId: 'missing-curve-dock'},
        groups: [{label: 'Composed desk', entries: [{kind: 'dock', dockId: 'missing-curve-dock'}]}],
        docks: [{
          id: 'missing-curve-dock',
          name: 'Missing Curve Dock',
          panels: [
            {panelId: 'curves', kind: 'curves', title: 'Configured Curve', linkChannel: null, config: {curve: 'RETIRED_CURVE', tab: 'prices'}},
          ],
          arrangement: buildDockArrangement(['curves'], 'tabs'),
        }],
        unavailableEntries: [],
        unavailableNotice: null,
      };
      await dock.open(missingCurvePerspective, 'missing-curve-dock');
      await new Promise(r => setTimeout(r, 30));
    })()`);
    assert.match(
      await evaluate("document.querySelector('[data-panel-id=\"curves\"] .composed-panel-status').textContent"),
      /Configured curve is not available at this close/i,
    );

    // Dock whose every panel is unavailable exposes hasAvailablePanels() === false and empty report (never dashboard).
    await evaluate(`(async()=>{
      const deniedPerspective = {
        kind: 'personal',
        id: '44444444-4444-4444-8444-444444444444',
        version: '55555555-5555-4555-8555-555555555555',
        name: 'Denied Focus',
        schedulingDesk: null,
        landing: {kind: 'dock', dockId: 'denied-dock'},
        groups: [{label: 'Composed desk', entries: [{kind: 'dock', dockId: 'denied-dock'}]}],
        docks: [{
          id: 'denied-dock',
          name: 'Denied Dock',
          panels: [{panelId: 'risk', kind: 'risk_jobs', title: null, linkChannel: null, config: {view: 'run_history'}}],
          arrangement: buildDockArrangement(['risk'], 'tabs'),
        }],
        unavailableEntries: [{kind: 'dock_panel', id: 'denied-dock/risk', name: null, label: 'Denied: Risk', reason: 'permission_unavailable'}],
        unavailableNotice: null,
      };
      await dock.open(deniedPerspective, 'denied-dock');
      await new Promise(r => setTimeout(r, 20));
    })()`);
    assert.equal(await evaluate('dock.hasAvailablePanels()'), false);
    assert.deepEqual(await evaluate('dock.report()'), {panels: [], focusedPanelId: ''});
    await evaluate('bus.destroy(); dock.reset();');
  }));

test('perspective editor creates composed docks, cleans unavailable dock panels, and assistant preview renders docks safely', browser, () =>
  withBrowserPage(sidebarHtml, async evaluate => {
    await evaluate(`(async()=>{
      ${mockCatalogScript}
      catalog.composablePanels = [
        {kind: 'blotter', label: 'Positions & trades', group: 'Trading', supportsChannels: true},
        {kind: 'curves', label: 'Forward curves & prices', group: 'Markets', supportsChannels: true},
        {kind: 'risk_jobs', label: 'Risk reports & runs', group: 'Risk', supportsChannels: false},
      ];
      catalog.limits.maxDocks = 8;
      catalog.limits.maxPanelsPerDock = 6;
      catalog.limits.maxPanelTitleLength = 40;
      catalog.limits.maxDockDepth = 3;
      window.savedDefs = [];
      window.api = async (path, body) => {
        if (path === 'perspectives/catalog') return structuredClone(catalog);
        if (path === 'perspectives/save') {
          savedDefs.push(structuredClone(body.definition));
          const saved = {
            id: '66666666-6666-4666-8666-666666666666',
            version: '77777777-7777-4777-8777-777777777777',
            definition: body.definition,
            unavailableEntries: [
              {kind: 'dock_panel', id: body.definition.docks[0].id + '/blotter', name: 'Deleted View', label: 'Desk: Blotter', reason: 'blotter_view_missing'},
              {kind: 'dock_panel', id: body.definition.docks[0].id + '/curves', name: null, label: 'Desk: Curves', reason: 'permission_unavailable'},
            ],
          };
          catalog.perspectives = [saved];
          return {...saved, activated: false};
        }
        if (path === 'assistant/actions/review') {
          return {
            operation: 'perspectives.save_v1',
            page: 'perspectives',
            body: {requestId: '88888888-8888-4888-8888-888888888888', definition: {name: 'Composed Desk'}},
            parameters: {},
            context: {mode: 'current', cutoff: null, frameId: null},
            status: 'awaiting_user_approval',
            perspectivePreview: {
              action: 'create',
              name: 'Composed Desk',
              activate: true,
              landing: 'Composed dock: Power Trading Desk',
              groups: [{label: 'Composed desk', entries: ['Composed dock: Power Trading Desk']}],
              docks: [{name: 'Power Trading Desk', panels: ['Positions & trades (Channel A)', 'Forward curves & prices (Channel A)']}],
              unauthorizedPanels: ['Power Trading Desk: <img src=x onerror=alert(1)>'],
              hiddenPages: [],
              missingBlotterViews: [],
              unauthorizedPages: [],
              note: 'Perspectives only organize sidebar navigation, landing views, composed multi-pane docks, and selection channels.',
            },
          };
        }
        throw Error('Unexpected path: ' + path);
      };
      const mod = await import('/perspectives-view.js');
      window.perspectives = mod.setupPerspectives({
        api,
        act: async work => { await work(); },
        busy: () => false,
        mayLeave: async () => true,
        openPage: async () => {},
        openBlotterView: async () => {},
        openDock: async () => {},
        currentState: () => ({page: 'futures', entering: false, blotterView: null, dockId: null, riskView: 'risk', facilityView: 'facilities', inReference: false}),
      });
      await perspectives.load();
      document.getElementById('perspective-manage').click();
      await new Promise(r => setTimeout(r, 20));
      const nameInput = document.getElementById('perspective-name');
      nameInput.value = 'Composed Trading Desk';
      nameInput.dispatchEvent(new Event('input'));
      document.getElementById('perspective-add-dock-btn').click();
      await new Promise(r => setTimeout(r, 20));
      // Uncheck activate so save doesn't try to navigate.
      document.querySelector('.perspective-activate input').click();
      document.getElementById('perspective-editor-form').requestSubmit();
      await new Promise(r => setTimeout(r, 40));
    })()`);

    const saved = await evaluate('savedDefs[0]');
    assert.equal(saved.docks.length, 1);
    assert.equal(saved.docks[0].name, 'Desk workspace');
    assert.deepEqual(saved.docks[0].panels.map(p => `${p.kind}:${p.linkChannel}`), ['blotter:a', 'curves:a']);
    assert.ok(saved.sidebar.groups.some(g => g.entries.some(e => e.kind === 'dock' && e.dockId === saved.docks[0].id)));

    // Clicking "Remove unavailable entries" removes the permission_unavailable curves panel but keeps blotter panel with blotterView cleared.
    await evaluate(`(async()=>{
      document.querySelector('.perspective-unavailable-box button').click();
      await new Promise(r => setTimeout(r, 20));
    })()`);
    const remainingPanelKinds = await evaluate("[...document.querySelectorAll('.perspective-panel-kind')].map(n => n.textContent)");
    assert.deepEqual(remainingPanelKinds, ['Positions & trades']);

    // Verify assistant-actions renders docks and unauthorizedPanels safely.
    await evaluate(`(async()=>{
      document.getElementById('perspective-dialog').close();
      const actionsMod = await import('/assistant-actions.js');
      window.actions = actionsMod.setupAssistantActions({api, identity: () => 'trader', zone: () => 'UTC', changed: async () => {}});
      await actions.review({turnId: '99999999-9999-4999-8999-999999999999', step: 1});
    })()`);
    assert.equal(await evaluate("document.querySelectorAll('dialog.assistant-action-review img').length"), 0);
    const previewText = await evaluate("document.querySelector('dialog.assistant-action-review .perspective-review-summary').textContent");
    assert.match(previewText, /Composed docks/);
    assert.match(previewText, /Power Trading Desk: Positions & trades \(Channel A\), Forward curves & prices \(Channel A\)/);
    assert.match(previewText, /Dock panels not permitted under your current roles/);
  }));

