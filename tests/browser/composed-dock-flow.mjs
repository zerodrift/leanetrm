export async function openComposedDockWorkspace({command, wait, click, set, submit, check, idle, url}) {
  await command('Runtime.enable');
  await command('Page.enable');
  await command('Page.navigate', {url: url + '/'});
  await wait("document.querySelectorAll('.curve-button').length>0&&" + idle);
  await click('#profile-open');
  await set('#profile', 'trader');
  await click('#open');
  await wait("!document.querySelector('#perspective-bar').hidden&&" + idle);
  await click('#nav-market');
  await click('#example');
  await wait("document.querySelector('#snapshot').value.length>0&&" + idle);
  await click('#profile-open');
  await set('#zone', 'UTC');
  await submit('#preferences-form');
  await check(
    'trader workspace loads perspective switcher and sample market close',
    "!document.querySelector('#perspective-bar').hidden&&document.querySelector('#snapshot').value.length>0&&[...document.querySelectorAll('#perspective-select option')].some(o=>o.value==='preset:power')",
  );
}

// Shared by browser verification and the feature video recording. Optional pauses are only
// for reading; the business operations and assertions are identical.
export async function exerciseComposedDock({click, set, submit, wait, check, evaluate, idle}, step = async () => {}) {
  await step('Switch to the Power and ISO desk perspective. All data shown is synthetic.', '#perspective-bar');
  await set('#perspective-select', 'preset:power');
  await wait("!document.querySelector('#perspective-menus').hidden&&!!document.querySelector('button[data-perspective-dock=\"power-desk\"]')&&" + idle);
  await check(
    'curated sidebar exposes the built-in Power and ISO Desk composed dock',
    "document.querySelector('button[data-perspective-dock=\"power-desk\"]')?.textContent?.includes('Power & ISO Desk')",
  );

  await step('Open the composed multi-pane Power and ISO Desk from the curated sidebar.', 'button[data-perspective-dock="power-desk"]');
  await click('button[data-perspective-dock="power-desk"]');
  await wait("!document.querySelector('#dock-page').hidden&&document.querySelectorAll('#composed-dock-stage .composed-panel').length>=2&&document.querySelectorAll('[data-panel-id=\"curves\"] tbody tr').length>0&&" + idle);
  await check(
    'composed dock mounts Positions, Forward curves, and ISO panels under the shared close',
    "document.querySelector('#composed-dock-title')?.textContent==='Power & ISO Desk'&&document.querySelectorAll('#composed-dock-stage .composed-panel').length>=2&&document.querySelectorAll('[data-panel-id=\"curves\"] tbody tr').length>0",
  );

  await step('Multi-pane dock displays Positions, Forward curves, and ISO panels sharing the header market close.', '#composed-dock-stage');
  const nextCurve = await evaluate(`(() => {
    const sel = document.querySelector('[data-panel-id="curves"] select.composed-panel-select');
    const opts = [...sel.options].map(o => o.value).filter(Boolean);
    return opts.find(v => v !== sel.value) ?? opts[0] ?? '';
  })()`);
  await set('[data-panel-id="curves"] select.composed-panel-select', nextCurve);
  await wait("!document.querySelector('#composed-dock-channels').hidden&&document.querySelector('#composed-dock-channels').textContent.includes('Channel A:')&&" + idle);
  await check(
    'selecting a curve publishes a typed Channel A identifier pill and reloads curve prices independently',
    "!document.querySelector('#composed-dock-channels').hidden&&document.querySelector('#composed-dock-channels').textContent.includes('Channel A:')&&document.querySelector('#error').hidden",
  );

  await step('Selecting a curve publishes a typed Channel A identifier without transferring financial figures.', '#composed-dock-channels');
  await click('#perspective-manage');
  await wait("document.querySelector('#perspective-dialog').open&&!!document.querySelector('#perspective-clone-btn')");
  await set('#perspective-clone-source', 'power');
  await click('#perspective-clone-btn');
  await wait("document.querySelectorAll('.perspective-dock-card').length>=1");
  await set('#perspective-name', 'Power Composed Custom');
  await set('.perspective-dock-card .perspective-add-row select', 'parties');
  await wait("document.querySelectorAll('.perspective-dock-card .perspective-panel-row').length>=3");
  await step('Clone the preset into a personal perspective and add a counterparties panel to the composed dock.', '.perspective-dock-card');

  await submit('#perspective-editor-form');
  await wait("!document.querySelector('#perspective-save-btn').disabled&&document.querySelector('#perspective-select').value.startsWith('personal:')&&" + idle);
  await click('#perspective-dialog .icon-button');
  await wait("!document.querySelector('#perspective-dialog').open&&" + idle);
  await click('button[data-perspective-dock="power-desk"]');
  await wait("!document.querySelector('#dock-page').hidden&&document.querySelectorAll('#composed-dock-stage .composed-panel').length>=3&&" + idle);
  await check(
    'personal perspective retains the customized composed dock with the added counterparties panel and no stale channel pill',
    "document.querySelector('#perspective-select').value.startsWith('personal:')&&!document.querySelector('#dock-page').hidden&&!!document.querySelector('[data-panel-id=\"parties\"]')&&document.querySelector('#composed-dock-channels').hidden&&document.querySelector('#error').hidden",
  );
  await step('Saved personal composed dock opens cleanly with the newly added counterparties panel.', '#dock-page');

  const customCurve = await evaluate(`(() => {
    const sel = document.querySelector('[data-panel-id="curves"] select.composed-panel-select');
    const opts = [...sel.options].map(o => o.value).filter(Boolean);
    return opts.find(v => v !== sel.value) ?? opts[0] ?? '';
  })()`);
  await set('[data-panel-id="curves"] select.composed-panel-select', customCurve);
  await wait("!document.querySelector('#composed-dock-channels').hidden&&!!document.querySelector('.composed-channel-clear')&&" + idle);
  await click('.composed-channel-clear');
  await wait("document.querySelector('#composed-dock-channels').hidden");
  await step('Clearing the channel pill resets linked panel filters while keeping every pane independent.', '#dock-page');
}
