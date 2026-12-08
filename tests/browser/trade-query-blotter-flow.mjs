import {reloadPage} from './reload-page.mjs';

export async function openBlotterForTradeQuery({command,evaluate,wait,click,set,persona,idle,url},{width=1440,height=1000,seedSynthetic=false}={}){
 await command('Runtime.enable');await command('Page.enable');
 await command('Emulation.setDeviceMetricsOverride',{width,height,deviceScaleFactor:1,mobile:false});
 await command('Page.navigate',{url:url+'/'});
 await wait(idle);
 await persona('trader');
 const frame=await evaluate("(async()=>{const w=await(await window.workspaceFetch('/api/workspace')).json();return (w.frames.find(f=>f.at.startsWith('2020-12-18')&&w.initialFrameIds.includes(f.id))??w.frames[0]).id;})()");
 await set('#snapshot',frame);
 await wait(idle);
 if(seedSynthetic){
  await evaluate(`(async()=>{
   const boot=await(await window.workspaceFetch('/api/bootstrap')).json();
   const post=async(path,body)=>{const r=await window.workspaceFetch('/api/'+path,{method:'POST',headers:{'Content-Type':'application/json','X-Preview-CSRF':boot.csrfToken},body:JSON.stringify(body)});if(!r.ok)throw Error(path+': '+await r.text());return r.json();};
   const ctx={snapshotId:${JSON.stringify(frame)},convention:'trading_workspace_v1',knowledgeMode:'current'};
   const pos=await post('trading/positions',{context:ctx,query:{version:1,mode:'query',scope:{portfolioIds:[],bookIds:[]}},offset:0,limit:5});
   if(pos.total>=2)return;
   const w=await(await window.workspaceFetch('/api/workspace')).json();
   const fctx={snapshotId:${JSON.stringify(frame)},convention:w.futuresConvention,knowledgeMode:'current'};
   const cat=await post('futures/catalog',fctx);
   const books=cat.books.slice(0,2);
   const contract=cat.contracts[0];
   const entity=cat.legalEntities[0],party=cat.counterparties[0];
   const clearing=cat.counterparties.find(p=>p.id!==party.id)??party;
   for(const [i,book] of books.entries()){
    await post('futures/book',{...fctx,operationId:crypto.randomUUID(),bookId:book.id,curve:contract.curve,contractId:contract.id,
     definitionRevisionId:contract.definitionRevisionId,lots:i===0?'4':'-2',executionPrice:i===0?'3.10':'3.25',
     legalEntityId:entity.id,legalEntityRevision:entity.revision,counterpartyId:party.id,counterpartyRevision:party.revision,
     clearingBrokerId:clearing.id,clearingBrokerRevision:clearing.revision,executingBrokerId:null,executingBrokerRevision:null,positionEffect:null});
   }
  })()`);
 }
 await click('#nav-futures');
 await wait(`document.querySelectorAll('#desk-positions .tabulator-row:not(.tabulator-group)').length>=2&&document.querySelector('#blotter-books').options.length>=2&&${idle}`);
 return frame;
}

// Shared acceptance and D558 feature-video workflow for server-side Blotter Trade Query filtering.
export async function runTradeQueryBlotterFlow({command,evaluate,wait,click,set,check,shot,idle},{frame,verifyReload=true,step=async()=>{}}={}){
 const openMenu=async id=>{if(!await evaluate(`document.querySelector(${JSON.stringify('#'+id)}).open`))await click('#'+id+'>summary');};
 const closeMenu=async id=>{if(await evaluate(`document.querySelector(${JSON.stringify('#'+id)}).open`))await click('#'+id+'>summary');};
 const rowCount="document.querySelectorAll('#desk-positions .tabulator-row:not(.tabulator-group)').length";
 const chipCount="document.querySelectorAll('#blotter-query-bar .tqp-chip').length";
 const initialRows=await evaluate(rowCount);
 await check('Blotter loads multiple authorized positions before filtering',
  `${initialRows}>=2&&${chipCount}===0&&!document.querySelector('#blotter-query-bar').textContent.includes('physical_gas_')&&document.querySelector('#error').hidden`,
  `({initialRows:${initialRows},chips:document.querySelectorAll('#blotter-query-bar .tqp-chip').length,bar:document.querySelector('#blotter-query-bar').textContent,err:document.querySelector('#error').textContent})`);
 await step('Open the Blotter with all authorized synthetic positions loaded.','#desk-positions');

 // 1. Open the server-side Trade Query panel and inspect the live filter catalog.
 await openMenu('blotter-scope');
 await wait("document.querySelectorAll('#blotter-query-instrument-types-picker .scope-option input').length>0&&document.querySelectorAll('#blotter-books-picker .scope-option input').length>=2");
 await check('Trade query panel exposes books, instrument types, and saved queries without raw wire enums',
  "document.querySelector('#blotter-query-instrument-types-picker .scope-option').textContent.trim().length>0&&!document.querySelector('#blotter-query-panel').textContent.includes('financial_swap')");
 await step('Open Trade query to build a server-side filter across books and instrument types.','#blotter-query-panel');

 // 2. Choose Book A and Futures, then preview exact server-side matches before applying.
 const firstBook=await evaluate("document.querySelector('#blotter-books').options[0].value");
 await click('#blotter-books-picker>summary');
 await click(`#blotter-books-picker input[type=checkbox][value="${firstBook}"]`);
 await click('#blotter-query-instrument-types-picker>summary');
 await click('#blotter-query-instrument-types-picker input[type=checkbox][value="future"]');
 await click('#blotter-query-preview');
 await wait("!document.querySelector('#blotter-query-preview-box').hidden&&document.querySelector('#blotter-query-preview-box tbody tr')&&"+idle);
 const previewMatches=await evaluate("document.querySelectorAll('#blotter-query-preview-box tbody tr').length");
 await check('Preview matches returns server-resolved rows before applying to the Blotter',
  `${previewMatches}>=1&&${previewMatches}<${initialRows}&&document.querySelector('#blotter-query-preview-box').textContent.includes('matching')&&document.querySelector('#error').hidden`);
 await step('Preview server-side matches for Book A futures before changing the Blotter.','#blotter-query-preview-box');

 // 3. Apply the server-side query and verify active removable chips and narrowed rows.
 await click('#blotter-scope-apply');
 await wait(`${chipCount}===2&&${rowCount}===${previewMatches}&&${idle}`);
 await closeMenu('blotter-scope');
 await check('Applying filters narrows the Blotter rows and shows removable active query chips',
  `${rowCount}===${previewMatches}&&${chipCount}===2&&document.querySelector('#error').hidden`);
 await shot('blotter-trade-query-applied');
 await step('Apply filters to narrow the Blotter and display removable active query chips.','#blotter-query-bar');

 // 4. Save the named Trade Query to the account (D238) and save a BlotterView v7 with it.
 await openMenu('blotter-scope');
 await click('#blotter-saved-query-save-toggle');
 await set('#blotter-saved-query-name','Book A futures');
 await set('#blotter-saved-query-desc','Synthetic futures held in the first book');
 await click('#blotter-saved-query-create');
 await wait("Array.from(document.querySelector('#blotter-saved-queries').options).some(o=>o.textContent.startsWith('Book A futures'))&&"+idle);
 await check('Saved trade query persists to the account catalog',
  "Array.from(document.querySelector('#blotter-saved-queries').options).some(o=>o.textContent==='Book A futures')&&document.querySelector('#error').hidden");
 await step('Save the named Trade Query to this account for reuse.','#blotter-saved-queries');

 // Close query menu and save a BlotterView v7 carrying this query.
 await closeMenu('blotter-scope');
 await openMenu('blotter-settings');
 await set('#blotter-name','Filtered futures desk');
 await click('#blotter-save');
 await wait("Array.from(document.querySelector('#blotter-saved').options).some(o=>o.value==='Filtered futures desk')&&"+idle);
 await closeMenu('blotter-settings');
 await check('Saved Blotter view stores the active server-side Trade Query',
  "document.querySelector('#blotter-saved').value==='Filtered futures desk'&&document.querySelector('#error').hidden");

 // 5. Clear the active query from the chips strip and confirm all positions return.
 await click('#blotter-query-bar .tqp-chip-clear');
 await wait(`${chipCount}===0&&${rowCount}===${initialRows}&&${idle}`);
 await check('Clearing the active query restores all authorized Blotter positions',
  `${rowCount}===${initialRows}&&${chipCount}===0&&document.querySelector('#error').hidden`);
 await step('Clear the active query to restore all authorized positions.','#desk-positions');

 // 6. Reload the saved Trade Query from the account catalog and re-apply it.
 await openMenu('blotter-scope');
 const savedId=await evaluate("Array.from(document.querySelector('#blotter-saved-queries').options).find(o=>o.textContent==='Book A futures')?.value??''");
 await set('#blotter-saved-queries',savedId);
 await click('#blotter-saved-query-load');
 await click('#blotter-scope-apply');
 await wait(`${chipCount}===2&&${rowCount}===${previewMatches}&&${idle}`);
 await closeMenu('blotter-scope');
 await check('Loading and applying the saved Trade Query reproduces the exact narrowed positions',
  `${rowCount}===${previewMatches}&&${chipCount}===2&&document.querySelector('#error').hidden`);
 await step('Reload and apply the saved Trade Query to reproduce the filtered Blotter.','#blotter-query-bar');

 // 7. Reload the browser and restore the saved BlotterView v7 to prove server-side persistence.
 if(verifyReload){
  await reloadPage({command,evaluate,wait});
  await wait(idle);
  if(frame){await set('#snapshot',frame);await wait(idle);}
  await click('#nav-futures');
  await wait(`document.querySelectorAll('#desk-positions .tabulator-row:not(.tabulator-group)').length>=1&&${idle}`);
  await openMenu('blotter-settings');
  await set('#blotter-saved','Filtered futures desk');
  await wait(`${chipCount}===2&&${rowCount}===${previewMatches}&&${idle}`);
  await closeMenu('blotter-settings');
  await check('Reloading the saved Blotter view after a page refresh restores the server-side Trade Query',
   `${rowCount}===${previewMatches}&&${chipCount}===2&&document.querySelector('#error').hidden`);
  await step('After a page reload, selecting the saved Blotter view restores its Trade Query.','#blotter-query-bar');
 }

 // Clean up the synthetic saved view and saved query so later suites see clean account state.
 await openMenu('blotter-settings');
 if(await evaluate("document.querySelector('#blotter-saved').value!=='Filtered futures desk'")){
  await set('#blotter-saved','Filtered futures desk');
  await wait(idle);
 }
 await wait("!document.querySelector('#blotter-delete').disabled&&"+idle);
 await click('#blotter-delete');
 await wait("!Array.from(document.querySelector('#blotter-saved').options).some(o=>o.value==='Filtered futures desk')&&"+idle);
 await closeMenu('blotter-settings');
 await openMenu('blotter-scope');
 await wait("Array.from(document.querySelector('#blotter-saved-queries').options).some(o=>o.textContent==='Book A futures')");
 const savedIdAfter=await evaluate("Array.from(document.querySelector('#blotter-saved-queries').options).find(o=>o.textContent==='Book A futures')?.value??''");
 await set('#blotter-saved-queries',savedIdAfter);
 await click('#blotter-saved-query-delete');
 await wait("!Array.from(document.querySelector('#blotter-saved-queries').options).some(o=>o.textContent==='Book A futures')&&"+idle);
 await click('#blotter-query-clear');
 await click('#blotter-scope-apply');
 await wait(`${chipCount}===0&&${rowCount}===${initialRows}&&${idle}`);
 await closeMenu('blotter-scope');
}
