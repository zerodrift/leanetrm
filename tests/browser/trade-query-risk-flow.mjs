export async function openRiskForTradeQuery({command,evaluate,wait,click,set,persona,idle,url},{width=1440,height=1000,seedSynthetic=false}={}){
 await command('Runtime.enable');await command('Page.enable');
 await command('Emulation.setDeviceMetricsOverride',{width,height,deviceScaleFactor:1,mobile:false});
 await command('Page.addScriptToEvaluateOnNewDocument',{source:`(()=>{const send=window.fetch;window.__tqRiskCalls=[];window.fetch=async(...args)=>{const path=String(args[0]);const res=await send(...args);if(['/api/portfolio/risk','/api/portfolio/risk/catalog','/api/portfolio/risk/scope','/api/portfolio/pnl/run'].some(p=>path.endsWith(p))){let body=null,data=null;try{body=args[1]?.body?JSON.parse(args[1].body):null;}catch{}try{data=await res.clone().json();}catch{}window.__tqRiskCalls.push({path,status:res.status,body,data});}return res;};})();`});
 await command('Page.navigate',{url:url+'/'});
 await wait(idle);
 if(seedSynthetic){
  await persona('trader');
  const frames=await evaluate("(async()=>{const w=await(await window.workspaceFetch('/api/workspace')).json();const init=w.frames.filter(f=>w.initialFrameIds.includes(f.id)).sort((a,b)=>a.at.localeCompare(b.at));const close=init.find(f=>f.at.startsWith('2020-12-18'))??init.at(-1)??w.frames[0];const open=init.find(f=>f.at<close.at)??close;return {open:open.id,close:close.id};})()");
  await set('#snapshot',frames.close);
  await wait(idle);
  await evaluate(`(async()=>{
   const boot=await(await window.workspaceFetch('/api/bootstrap')).json();
   const post=async(path,body)=>{const r=await window.workspaceFetch('/api/'+path,{method:'POST',headers:{'Content-Type':'application/json','X-Preview-CSRF':boot.csrfToken},body:JSON.stringify(body)});if(!r.ok)throw Error(path+': '+await r.text());return r.json();};
   const ctx={snapshotId:${JSON.stringify(frames.close)},convention:'trading_workspace_v1',knowledgeMode:'current'};
   const pos=await post('trading/positions',{context:ctx,query:{version:1,mode:'query',scope:{portfolioIds:[],bookIds:[]}},offset:0,limit:20});
   const hasSwap=(pos.items??[]).some(x=>x.instrumentType==='financial_swap');
   if(pos.total>=2&&hasSwap)return;
   const w=await(await window.workspaceFetch('/api/workspace')).json();
   const sctx={snapshotId:${JSON.stringify(frames.open)},convention:'independent_side_financial_swap_v2',knowledgeMode:'current'};
   const scat=await post('swaps/catalog',sctx);
   const books=scat.books.slice(0,2);
   const idx=scat.indices.find(i=>i.curve==='base_forward')??scat.indices[0];
   const calRef=(scat.sideCalendars.find(c=>c.code==='test_utc_every_day')??scat.sideCalendars[0]).reference;
   const cal=obs=>({implementation:'side_calendar_policy_v1',delivery:{applicable:true,calendar:calRef},observation:{applicable:obs,calendar:obs?calRef:null},payment:{applicable:true,calendar:calRef}});
   const pay={frequency:'monthly',rule:'days_after_period_end',days:18,dayOfMonth:null,dayBasis:'calendar_days',shortMonth:null,adjustment:'unadjusted',calendar:null,implementation:'monthly_payment_date_rules_v1'};
   const delivery=idx.contracts.find(c=>c.deliveryFrom>='2021-01-01')??{deliveryFrom:'2021-01-01',deliveryTo:'2021-02-01'};
   const entity=scat.legalEntities[0],party=scat.counterparties[0];
   await post('swaps/book',{...sctx,operationId:crypto.randomUUID(),bookId:books[0].id,definitionRevisionId:idx.definitionRevisionId,commodity:idx.commodity,
    quantity:'100',swapType:'financial_fixed_floating',firstCoefficient:null,fixedCoefficient:'-1',firstFloating:null,discounting:false,
    legalEntityId:entity.id,legalEntityRevision:entity.revision,counterpartyId:party.id,counterpartyRevision:party.revision,
    fixed:{calendarPolicy:cal(false),price:'3.00',currency:idx.currencyCode,...delivery,paymentSchedule:pay},
    floating:{calendarPolicy:cal(true),spread:'0',settlement:{mode:'curve_target',index:null,projectionPolicy:null},curve:idx.curve,index:idx.index,currency:idx.currencyCode,...delivery,paymentSchedule:pay,resetFrequency:'monthly',averagingMethod:'none'}});
   const fctx={snapshotId:${JSON.stringify(frames.close)},convention:w.futuresConvention,knowledgeMode:'current'};
   const fcat=await post('futures/catalog',fctx);
   const contract=fcat.contracts[0];
   const clearing=fcat.counterparties.find(p=>p.id!==party.id)??party;
   await post('futures/book',{...fctx,operationId:crypto.randomUUID(),bookId:books[1].id,curve:contract.curve,contractId:contract.id,
    definitionRevisionId:contract.definitionRevisionId,lots:'-2',executionPrice:'3.25',
    legalEntityId:entity.id,legalEntityRevision:entity.revision,counterpartyId:party.id,counterpartyRevision:party.revision,
    clearingBrokerId:clearing.id,clearingBrokerRevision:clearing.revision,executingBrokerId:null,executingBrokerRevision:null,positionEffect:null});
  })()`);
 }
 await persona('risk');
 const frame=await evaluate("(async()=>{const w=await(await window.workspaceFetch('/api/workspace')).json();return (w.frames.find(f=>f.at.startsWith('2020-12-18')&&w.initialFrameIds.includes(f.id))??w.frames[0]).id;})()");
 await set('#snapshot',frame);
 await wait(idle);
 await click('#nav-risk');
 await wait(`document.querySelector('#risk-workspace-books').options.length>=2&&!document.querySelector('#risk-jobs-new').disabled&&${idle}`);
 return frame;
}

// Shared acceptance and D558 feature-video workflow for server-side Risk and Trading P&L Trade Query filtering.
export async function runTradeQueryRiskFlow({evaluate,wait,click,set,check,shot,idle},{step=async()=>{}}={}){
 const openEditor=async()=>{if(!await evaluate("document.querySelector('#risk-scope-editor').open"))await click('#risk-scope-editor>summary');};
 const closeEditor=async()=>{if(await evaluate("document.querySelector('#risk-scope-editor').open"))await click('#risk-scope-editor>summary');};
 const chipCount="document.querySelectorAll('#risk-workspace-query-bar .tqp-chip').length";

 // 1. Inspect the initial Risk scope summary with all authorized positions before filtering.
 const initialScope=await evaluate("window.__tqRiskCalls.findLast(c=>c.path==='/api/portfolio/risk/scope'&&c.status===200)?.data");
 await check('Risk workspace resolves all authorized trades before filtering without raw wire enums',
  `(${initialScope?.total??0})>=2&&${chipCount}===0&&!document.querySelector('#risk-scope-summary').textContent.includes('financial_swap')&&document.querySelector('#error').hidden`,
  `({total:${initialScope?.total??0},summary:document.querySelector('#risk-scope-summary').textContent,err:document.querySelector('#error').textContent})`);
 await step('Open the Risk workspace with the shared Trade Query scope summary.','#risk-scope-summary');

 // 2. Open Change scope, filter by Book A and Futures, preview matches, and apply scope.
 await openEditor();
 await wait("document.querySelectorAll('#risk-workspace-query-instrument-types-picker .scope-option input').length>0&&document.querySelectorAll('#risk-workspace-books-picker .scope-option input').length>=2");
 await check('Risk Trade Query Builder exposes books, instrument types, and saved queries in plain domain language',
  "document.querySelector('#risk-workspace-query-instrument-types-picker .scope-option').textContent.trim().length>0&&!document.querySelector('#risk-workspace-query-picker').textContent.includes('financial_swap')");
 const firstBook=await evaluate("document.querySelector('#risk-workspace-books').options[0].value");
 await click('#risk-workspace-books-picker>summary');
 await click(`#risk-workspace-books-picker input[type=checkbox][value="${firstBook}"]`);
 await click('#risk-workspace-query-instrument-types-picker>summary');
 await click('#risk-workspace-query-instrument-types-picker input[type=checkbox][value="financial_swap"]');
 await click('#risk-workspace-query-preview');
 await wait("!document.querySelector('#risk-workspace-query-preview-box').hidden&&document.querySelector('#risk-workspace-query-preview-box tbody tr')&&"+idle);
 const previewRows=await evaluate("document.querySelectorAll('#risk-workspace-query-preview-box tbody tr').length");
 await check('Risk Trade Query Preview matches narrows trades server-side before applying',
  `${previewRows}>=1&&${previewRows}<${initialScope.total}&&document.querySelector('#risk-workspace-query-preview-box').textContent.includes('matching')&&document.querySelector('#error').hidden`);
 await step('Preview Book A financial swap matches inside the Risk Trade Query Builder.','#risk-workspace-query-preview-box');

 await click('#risk-workspace-scope-apply');
 await wait(`${chipCount}===2&&${idle}`);
 await closeEditor();
 await check('Applying Risk Trade Query updates active removable chips and narrows matched trades',
  `${chipCount}===2&&window.__tqRiskCalls.findLast(c=>c.path==='/api/portfolio/risk/scope'&&c.status===200).data.total===${previewRows}&&document.querySelector('#error').hidden`);
 await shot('risk-trade-query-applied');
 await step('Apply the Risk Trade Query to show active removable chips and narrowed scope.','#risk-workspace-query-bar');

 // 3. Save the named Trade Query to the account for reuse across Blotter and Risk.
 await openEditor();
 await click('#risk-workspace-saved-query-save-toggle');
 await set('#risk-workspace-saved-query-name','Risk Book A swaps');
 await set('#risk-workspace-saved-query-desc','Synthetic financial swaps in Book A for Risk and P&L');
 await click('#risk-workspace-saved-query-create');
 await wait("Array.from(document.querySelector('#risk-workspace-saved-queries').options).some(o=>o.textContent==='Risk Book A swaps')&&"+idle);
 await closeEditor();
 await check('Saved Risk Trade Query persists to the account catalog',
  "Array.from(document.querySelector('#risk-workspace-saved-queries').options).some(o=>o.textContent==='Risk Book A swaps')&&document.querySelector('#error').hidden");
 await step('Save the named Trade Query to the account for reuse across workbenches.','#risk-scope-summary');

 // 4. Run a Risk scenario on the filtered Trade Query and verify backend scope and query coverage.
 await click('#nav-risk-scenarios');
 await wait("!document.querySelector('#workspace-risk-fields').disabled&&"+idle,60000);
 const target=await evaluate("window.__tqRiskCalls.findLast(c=>c.path==='/api/portfolio/risk/catalog'&&c.status===200)?.data.scenarioTargets.find(t=>t.kind==='contract')?.id??''");
 await click('#workspace-risk-form input[value=custom]');
 await set('#workspace-risk-factor',target);
 await set('#workspace-risk-bump','0.05');
 await click('#workspace-risk-run');
 await wait("document.querySelector('#risk-workspace-results .risk-coverage')&&"+idle,60000);
 await check('Filtered Risk run submits canonical trade_query_v1 and evaluates only matched holdings',
  `(()=>{const c=window.__tqRiskCalls.findLast(x=>x.path==='/api/portfolio/risk'&&x.status===200);return !!c&&c.body?.query?.mode==='query'&&JSON.stringify(c.body?.query?.scope?.bookIds)===${JSON.stringify(JSON.stringify([firstBook]))}&&JSON.stringify(c.body?.query?.filters?.instrumentTypes)==='["financial_swap"]'&&c.data.inputs.positions.length>0&&c.data.inputs.positions.every(p=>p.bookId===${JSON.stringify(firstBook)}&&p.instrumentType==='financial_swap')&&document.querySelector('#error').hidden;})()`);
 await shot('risk-trade-query-report');
 await step('Run a filtered Risk scenario and inspect holdings scoped strictly to Book A swaps.','#risk-workspace-results');

 // 5. Switch to Trading P&L and verify explicit endpoint membership policy (Decision #3: zero silent default).
 await click('#nav-risk-pnl');
 await wait("document.querySelector('#pnl-endpoint-query-policy')&&document.querySelector('#pnl-endpoint-query-policy').options.length>=3&&"+idle,60000);
 const pnlCallsBefore=await evaluate("window.__tqRiskCalls.filter(x=>x.path==='/api/portfolio/pnl/run').length");
 await click('#risk-pnl-view > .pnl-controls > button');
 await wait(idle);
 await check('Trading P&L refuses dynamic query without an explicit endpoint membership choice (zero silent default)',
  `document.querySelector('#pnl-endpoint-query-policy').value===''&&window.__tqRiskCalls.filter(x=>x.path==='/api/portfolio/pnl/run').length===${pnlCallsBefore}&&!document.querySelector('#error').hidden&&document.querySelector('#error').textContent.includes('endpoint membership')&&!document.querySelector('#risk-pnl-view').textContent.includes('union_with_reclassified')`);
 await step('Open Trading P&L where dynamic Trade Queries require an explicit endpoint membership choice.','#pnl-endpoint-query-policy');

 await set('#pnl-endpoint-query-policy','union_with_reclassified');
 await evaluate("(()=>{const pick=(val)=>{const s=Array.from(document.querySelectorAll('#risk-pnl-view select')).find(x=>Array.from(x.options).some(o=>o.value===val));if(s){s.value=val;s.dispatchEvent(new Event('change',{bubbles:true}));}};pick('opening_to_closing_clock_v1');pick('ticks');})()");
 await click('#risk-pnl-view > .pnl-controls > button');
 await wait("document.querySelector('#risk-pnl-view .pnl-hero')&&"+idle,60000);
 await check('Trading P&L runs with canonical trade_query_v1 and renders plain domain coverage labels',
  `(()=>{const c=window.__tqRiskCalls.findLast(x=>x.path==='/api/portfolio/pnl/run'&&x.status===200),t=document.querySelector('#risk-pnl-view').textContent;return !!c&&c.body?.query?.mode==='query'&&c.body?.endpointQueryPolicy==='union_with_reclassified'&&t.includes('Union with reclassified trades')&&!t.includes('union_with_reclassified')&&!t.includes('reclassified_in')&&document.querySelector('#error').hidden;})()`);
 await shot('risk-trade-query-pnl');
 await step('Run Trading P&L with Union with reclassified trades and inspect query coverage.','#risk-pnl-view .pnl-hero');

 // 6. Clear the active query from the chips bar, restore full authorized scope, and clean up the saved query.
 await click('#nav-risk');
 await wait(idle);
 await click('#risk-workspace-query-bar .tqp-chip-clear');
 await wait(`${chipCount}===0&&${idle}`);
 await check('Clearing the active Risk Trade Query restores all authorized trades',
  `${chipCount}===0&&window.__tqRiskCalls.findLast(c=>c.path==='/api/portfolio/risk/scope'&&c.status===200).data.total===${initialScope.total}&&document.querySelector('#error').hidden`);
 await openEditor();
 const savedId=await evaluate("Array.from(document.querySelector('#risk-workspace-saved-queries').options).find(o=>o.textContent==='Risk Book A swaps')?.value??''");
 if(savedId){
  await set('#risk-workspace-saved-queries',savedId);
  await click('#risk-workspace-saved-query-delete');
  await wait("!Array.from(document.querySelector('#risk-workspace-saved-queries').options).some(o=>o.textContent==='Risk Book A swaps')&&"+idle);
 }
 await closeEditor();
 await step('Clear the active Trade Query to restore full authorized Risk scope.','#risk-scope-summary');
}
