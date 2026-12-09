import {cloneRead,retainedKnowledge} from './read-references.js';
import {setupFactorHistory} from './factor-history-view.js';
import {setupRisk,type RiskJob,type RunView} from './risk-view.js';
import {setupRiskJobs} from './risk-jobs-view.js';
import {copyRiskEditor,setupRiskResults} from './risk-results-view.js';
import {opensAsCurrent,recentCompletedRuns,riskAddress} from './risk-results.js';
import {askInPanel} from './side-panel.js';
import {prepareAmountDisplay,riskReportRead} from './amount-display.js';
import {publicText,displayName,friendly} from './market-view.js';
import {sameRiskScope} from './risk-scope.js';
import type {RiskView} from './risk-views.js';
import {
 emptyTradeQuery,
 explicitTradesQuery,
 formatTradeQuerySummary,
 isWholeBookScope,
 parseTradeQueryV1,
 setupTradeQueryPicker,
 type TradeQueryCoverage,
 type TradeQueryV1,
} from './trade-query-picker.js';
import {setupPnlView} from './pnl-view.js';
import {setupEconomicRisk} from './economic-risk-view.js';
import type {EconomicJob} from './economic-risk.js';

type Source={snapshotId:string;context?:{contextId?:string}};
type Trade={tradeId:string;bookId:string;tradeReference:string;product:string;available:boolean};
type TradePage={trades:Trade[];selectedTrades:Trade[];total:number;allAvailable:boolean;nextOffset:number|null;contextId:string;snapshotId:string;maxSelectedTrades:number;queryCoverage?:TradeQueryCoverage|null};
type Directory={kind:string;asOf:string;context:{contextId:string;knownAt:string};books:{id:string;name:string;portfolio_id:string;portfolio:string}[]};
type PricingChoice={id:string;label:string;pricingPolicy:unknown;wholeBooksOnly:boolean};
type PricingSetup={pricingPolicies:PricingChoice[];selectedPricingPolicyId:string};
type Options={api:<T>(path:string,body?:unknown,signal?:AbortSignal)=>Promise<T>;act:(work:()=>Promise<void>)=>Promise<void>;busy:()=>boolean;zone:()=>string;
 failed?:(error:unknown)=>void;failureCleared?:()=>void;identity:()=>string;canRun:()=>boolean;canRecordShockDefaults:()=>boolean;instant:(value:string)=>string;source:()=>Source;convention:()=>string|null;frames:()=>{id:string;at:string;label:string;session:string|null}[];changed:()=>void;view:(view:RiskView)=>void};
/** Risk owns its setup and report, while using the same editor, Trade Query Builder, request contracts and result widget as the Blotter. */
export function setupRiskWorkspace(o:Options){
 const get=<T extends HTMLElement=HTMLElement>(id:string)=>document.getElementById(id) as T;
 const prefix='workspace-',host=get('risk-page'),editor=get<HTMLDetailsElement>('risk-workspace-editor');
 copyRiskEditor(get('risk-workspace-editor-body'),prefix);
 const start=(view:RiskView)=>()=>{if(!o.busy())o.view(view);};
 const results=setupRiskResults(get('risk-workspace-results'),o.zone,undefined,[{label:'Run scenarios & Greeks',go:start('risk-scenarios')},{label:'Run VaR / ES',go:start('risk-var')}]);
 let epoch=0,directory:Directory|undefined,selection:Source|undefined,selectedJob:string|undefined,owner='',engine:ReturnType<typeof setupRisk>|undefined;
 let shown:RunView|undefined,question:AbortController|undefined,scope:TradeQueryV1=emptyTradeQuery(),unreadRecovery=false;
 let tradeChoices=new Map<string,Trade>(),tradesReady=false,allTradesAvailable=false,totalTrades=0,nextTradeOffset:number|null=null,maxTrades=100000;
 let lastQueryCoverage:TradeQueryCoverage|null=null;
 let scopeController:AbortController|undefined;
 let pricingChoices:PricingChoice[]=[],pricing:PricingChoice|undefined,pricingReady=false,pricingInitialized=false;
 let history:ReturnType<typeof setupFactorHistory>|undefined,economic:ReturnType<typeof setupEconomicRisk>|undefined,view:RiskView='risk',entering=false;
 const storedKey=()=>`openetrm.risk.workspace.submission.${o.identity()}`;
 const readContext=()=>directory&&selection?{snapshotId:selection.snapshotId,convention:'trading_workspace_v1',...retainedKnowledge(directory.context)}:undefined;
 const queryPicker=setupTradeQueryPicker({
  host:get('risk-workspace-query-picker'),
  chipsHost:get('risk-workspace-query-bar'),
  idPrefix:'risk-workspace',
  applyLabel:'Apply scope',
  api:o.api,
  busy:()=>o.busy()||!directory,
  readContext,
  readOnlySaved:()=>!!selection?.context?.contextId,
  onApply:next=>void o.act(()=>changeScope(next)),
  onStatus:text=>{get('risk-workspace-note').textContent=text;},
  onError:error=>{get('risk-workspace-note').textContent=publicText(error instanceof Error?error.message:'Trade query action failed.');},
 });
 const parentsValid=()=>!!directory&&directory.books.length>0&&scope.scope.bookIds.every(id=>directory!.books.some(b=>b.id===id&&(!scope.scope.portfolioIds.length||scope.scope.portfolioIds.includes(b.portfolio_id))))&&scope.scope.portfolioIds.every(id=>directory!.books.some(b=>b.portfolio_id===id));
 const pricingValid=()=>pricingReady&&!!pricing&&pricingChoices.some(choice=>choice.id===pricing!.id&&JSON.stringify(choice.pricingPolicy)===JSON.stringify(pricing!.pricingPolicy))&&(!pricing.wholeBooksOnly||isWholeBookScope(scope));
 const pnlScopeValid=()=>parentsValid()&&tradesReady&&allTradesAvailable&&(scope.mode==='query'?true:(scope.tradeIds?.length??0)>0&&(scope.tradeIds?.length??0)<=maxTrades);
 const scopeValid=()=>pnlScopeValid()&&pricingValid();
 function drawPricing(){
  const control=get<HTMLSelectElement>('risk-workspace-pricing-policy');
  control.replaceChildren(new Option('Choose a pricing policy…',''),...pricingChoices.map(choice=>new Option(choice.label,choice.id)));
  control.value=pricingValid()?pricing!.id:'';
  get('risk-workspace-pricing-help').textContent=!pricingReady?'Read the selected scope to choose its pricing policy.':pricingValid()?'Scenarios and static VaR / ES retain this exact pricing policy.':
   pricing?.wholeBooksOnly&&!isWholeBookScope(scope)?'This pricing policy requires whole books without trade filters. Choose another policy or clear trade filters.':'The previous pricing policy is unavailable. Choose an offered policy before a new calculation.';
 }
 const catalogApi=async<T>(path:string,body?:unknown,signal?:AbortSignal):Promise<T>=>{
  if(path!=='portfolio/risk/catalog')return o.api<T>(path,body,signal);
  if(!pricingValid())throw Error('Choose an available pricing policy for this exact Risk scope.');
  const selected=cloneRead(pricing!.pricingPolicy),value=await o.api<T>(path,{...body as Record<string,unknown>,pricingPolicy:selected},signal);
  if(JSON.stringify((value as {pricingPolicy?:unknown}).pricingPolicy)!==JSON.stringify(selected))throw Error('The Risk catalog did not retain the selected pricing policy. Refresh and choose it again.');
  return value;
 };
 function retain(){
  if(!engine||owner!==o.identity()||unreadRecovery)return;
  const command=engine.handOff();
  try{if(command)sessionStorage.setItem(storedKey(),JSON.stringify(command));else sessionStorage.removeItem(storedKey());}
  catch{if(command)get('risk-workspace-note').textContent='This browser could not retain the unconfirmed submission across reload. Keep this page open and reconcile it.';}
 }
 // Risk shows its reports' amounts at the display precision, so its own reads of them prepare that text before they are drawn. A report
 // whose display text cannot be prepared is still drawn, with its exact amounts: formatting never hides a result.
 const reportApi=async<T>(path:string,body?:unknown,signal?:AbortSignal):Promise<T>=>{
  const value=await catalogApi<T>(path,body,signal);
  if(riskReportRead(path))await prepareAmountDisplay(value,request=>o.api<string[]>('amounts/display',request)).catch(()=>undefined);
  return value;
 };
 function changed(){
  if(!engine)return;retain();const run=engine.current();
  if(economic?.shown()){
   selectedJob=economic.jobId();
   get<HTMLButtonElement>('risk-workspace-export').disabled=o.busy()||!economic.canDownload();o.changed();return;
  }
  const idsOfJobs=run?.retained?run.parts.flatMap(p=>p.job?.id?[p.job.id]:[]):[];
  const next=selectedJob&&idsOfJobs.includes(selectedJob)?selectedJob:idsOfJobs[0];
  if(next!==selectedJob){const before=selectedJob;selectedJob=next;if(!host.hidden&&(next||location.hash==='#risk/job/'+before))window.history.replaceState(window.history.state,'',location.pathname+location.search+(next?'#risk/job/'+encodeURIComponent(next):''));}
  const different=run?.key!==shown?.key||run?.running!==shown?.running||run?.parts.some((p,i)=>{
   const before=shown?.parts[i];return p.report!==before?.report||p.job?.state!==before?.job?.state||p.failure!==before?.failure||p.unknown!==before?.unknown||p.unlisted!==before?.unlisted;
  });
  const finished=!!shown?.running&&!!run&&!run.running&&!engine.unconfirmed();
  // A report on the page answers the scope status that asked for one.
  if(different){shown=run;if(run){economic?.clearReport();get('risk-workspace-results').hidden=false;}results.show(run);if(run&&!engine.unconfirmed())get('risk-workspace-note').textContent='';}
  if(finished)o.view('risk');
  const first=run?.parts.find(p=>p.report)?.report;
  const differentScope=run?.scope&&!sameRiskScope(run.scope,{query:scope});
  get('risk-workspace-context-note').textContent=first&&selection&&first.snapshotId!==selection.snapshotId?'Retained report from a different close than the header. Its captured inputs are shown below. Run a new calculation to use the header selection.':differentScope?'Retained report from a different trade query scope. Its captured query is shown in the report; the query above applies to a new run.':run?.retained?'Retained report: values use the captured context below, independently of the current header.':'';
  get<HTMLButtonElement>('risk-workspace-export').disabled=o.busy()||!economic?.canDownload()&&(!run||!run.parts.every(p=>p.report));o.changed();
 }
 function requestScope(){
  if(!directory||!selection||!scopeValid()||JSON.stringify(o.source())!==JSON.stringify(selection))throw Error('Choose a market close and refresh the Risk scope first.');
  return {context:{snapshotId:selection.snapshotId,convention:'trading_workspace_v1',...retainedKnowledge(directory.context)},query:parseTradeQueryV1(scope)};
 }
 function pnlRequestScope(){
  if(!directory||!selection||!pnlScopeValid()||JSON.stringify(o.source())!==JSON.stringify(selection))throw Error('Choose a market close and refresh the Risk scope first.');
  return {query:parseTradeQueryV1(scope)};
 }
 const pnl=setupPnlView(get('risk-pnl-view'),{...o,scope:pnlRequestScope,scopeMode:()=>scope.mode,
  knownAt:()=>directory?.context.knownAt??'',
  // The header's close, when it can be read: the P&L page starts its comparison from it.
  selected:()=>{try{return o.source().snapshotId;}catch{return undefined;}}});
 economic=setupEconomicRisk(get('risk-economic-body'),get('risk-economic-results'),{...o,scope:requestScope,
  unconfirmed:()=>!!engine?.unconfirmed()||unreadRecovery,onShow(id){
   // Stop the prior static run's view polling; its accepted native job remains
   // in Run history. Unknown submissions stay in the engine's actor custody.
   engine?.reset();
   results.reset();get('risk-workspace-results').hidden=true;shown=undefined;selectedJob=id;
   window.history.replaceState(window.history.state,'',location.pathname+location.search+(id?'#risk/job/'+encodeURIComponent(id):''));
   get('risk-workspace-note').textContent='';
   get('risk-workspace-context-note').textContent='Event-aware report: its captured opening source, knowledge cutoff and common horizon are shown below.';
   o.view('risk');get<HTMLButtonElement>('risk-workspace-export').disabled=o.busy()||!economic?.canDownload();
  }});
 engine=setupRisk({api:reportApi,act:o.act,busy:o.busy,failed:o.failed,failureCleared:o.failureCleared,zone:o.zone,profile:o.identity,canRun:o.canRun,canRecordShockDefaults:o.canRecordShockDefaults,prefix,onDenied:reset,onChange:changed,ranNow:()=>{if(!host.hidden&&(view==='risk-var'||view==='risk-scenarios'))o.view('risk');},edited:o.changed,scope:requestScope});
 history=setupFactorHistory({api:catalogApi,act:o.act,busy:o.busy,identity:o.identity,scope:requestScope,instant:o.instant,zone:o.zone,unconfirmed:()=>!!engine?.unconfirmed()||!!economic?.unconfirmed()||unreadRecovery,async calculate(request,metadata,queued,signal){
  const version=epoch,startedView=view;
  if(unreadRecovery)throw Error('Inspect Reports and runs before resolving the unreadable retained submission.');
  if(!await leave()||version!==epoch||signal?.aborted)return;
  economic?.clearReport();get('risk-workspace-results').hidden=false;
  editor.open=true;engine!.mountInto(get('risk-workspace-editor-body'));
  await engine!.calculate({...requestScope(),pricingPolicy:metadata.pricingPolicy,convention:metadata.convention,numericalPolicy:metadata.numericalPolicy,detail:request.historical||request.monteCarlo?'holdings':'books',bumps:[],stress:[],...request},queued,metadata.context,metadata.asOf,signal);
  if(version!==epoch||signal?.aborted)return;
  changed();if(!host.hidden&&view===startedView){o.view('risk');get('risk-workspace-results').scrollIntoView({block:'start'});}
 }});
 const jobs=setupRiskJobs({api:o.api,act:o.act,instant:o.instant,openReport:openJob});
 function clear(){
  epoch++;scopeController?.abort();scopeController=undefined;question?.abort();question=undefined;directory=undefined;selection=undefined;selectedJob=undefined;shown=undefined;
  history?.reset();economic?.reset();results.reset();get('risk-workspace-results').hidden=false;engine?.reset();jobs.reset();editor.open=false;get('risk-workspace-note').textContent='';get('risk-workspace-context-note').textContent='';
  tradesReady=false;tradeChoices=new Map();totalTrades=0;nextTradeOffset=null;lastQueryCoverage=null;pricingReady=false;pricingChoices=[];
  queryPicker.reset();drawPricing();drawTrades();
 }
 function reset(){clear();pnl.reset();scope=emptyTradeQuery();pricing=undefined;pricingInitialized=false;queryPicker.setQuery(scope);drawPricing();drawTrades();owner='';unreadRecovery=false;}
 async function leave(){
  if(!engine!.edited()&&!economic?.edited())return true;if(question)return false;
  const asking=question=new AbortController();host.tabIndex=-1;
  try{const go=await askInPanel(host,{text:'The risk setup has unsaved choices. Leaving discards those edits. An unconfirmed submission stays available for reconciliation.',keep:'Keep editing',go:'Discard setup edits'})(asking.signal);if(go){engine!.dropEdits();economic?.dropEdits();}return go;}
  finally{if(question===asking)question=undefined;host.removeAttribute('tabindex');}
 }
 async function newRun(){
  o.view('risk-scenarios');
  if(unreadRecovery)throw Error('Inspect Reports and runs before resolving the unreadable retained submission.');
  if(economic?.unconfirmed())throw Error('Resolve the unconfirmed event-aware submission before starting another risk run.');
  economic?.clearReport();get('risk-workspace-results').hidden=false;
  // A setup with choices holds the run being prepared: show it, rather than ask to discard them.
  editor.open=true;
  if(!engine!.edited()){
   if(!engine!.unconfirmed()){engine!.reset();selectedJob=undefined;window.history.replaceState(window.history.state,'',location.pathname+location.search);}
   engine!.mountInto(get('risk-workspace-editor-body'));await engine!.open();
  }
  // The run setup sits below the report; bring it to the person who asked for it.
  editor.scrollIntoView({block:'start',behavior:'smooth'});editor.querySelector<HTMLElement>('summary')?.focus({preventScroll:true});
 }
 async function openJob(id:string,anchor?:RiskJob,chosen=true){
  const version=epoch;if(!await leave()||version!==epoch)return;
  economic?.clearReport();get('risk-workspace-results').hidden=false;
  results.reset();shown=undefined;selectedJob=undefined;
  try{
   const receipt=anchor??await reportApi<RiskJob>('portfolio/risk/jobs/'+encodeURIComponent(id));if(version!==epoch)return;
   if(receipt.kind==='economic_lifecycle'){
    await economic!.openJob(id,receipt as unknown as EconomicJob);return;
   }
   await engine!.reviewJob(id,receipt);if(version!==epoch)return;
   selectedJob=id;editor.open=true;engine!.mountInto(get('risk-workspace-editor-body'));
   window.history.replaceState(window.history.state,'',location.pathname+location.search+'#risk/job/'+encodeURIComponent(id));changed();if(chosen)o.view('risk');
  }catch(error){if(version===epoch){results.reset();get('risk-workspace-note').textContent='The retained report could not be read under current authority. Refresh to try again.';}throw error;}
 }
 function drawSummary(){
  const fallback=directory?{books:directory.books.map(b=>({id:b.id,name:b.name,portfolioId:b.portfolio_id,portfolio:b.portfolio})),portfolios:[...new Map(directory.books.map(b=>[b.portfolio_id,{id:b.portfolio_id,name:b.portfolio}])).values()]}:undefined;
  const label=formatTradeQuerySummary(scope,queryPicker.catalog()??fallback);
  const matched=tradesReady?` · ${totalTrades} matched ${totalTrades===1?'trade':'trades'}`:'';
  get('risk-scope-summary').textContent=label+matched;
  queryPicker.renderChips(scope,lastQueryCoverage);
 }
 function drawScope(){
  queryPicker.setBooksFallback(directory?.books??[]);
  queryPicker.setQuery(scope);
  drawSummary();
 }
 function drawTrades(){
  drawSummary();
  const groups=new Map<string,HTMLOptGroupElement>();
  const products:Record<string,string>={operating_right:'Operating right',rec_forward:'REC forward',iso_ftr_obligation:'ISO FTR/CRR obligation',iso_ftr_option:'ISO FTR/CRR option',iso_arr:'ISO ARR',iso_virtual:'ISO virtual / UTC',heat_rate:'Heat-rate swap',heat_rate_call:'Heat-rate call option',gas_storage:'Gas storage',future:'Futures',financial_swap:'Swap',ppa:'PPA',physical_gas:'Gas',physical_gas_park_loan:'Park and loan',physical_gas_park_custody:'Park custody',physical_gas_transport:'Gas transport',physical_crude:'Crude',physical_lng:'LNG',futures_option:'Futures option',fx_forward:'FX forward',fx_swap:'FX swap'};
  const selectedIds=scope.mode==='explicit_trades'?(scope.tradeIds??[]):[];
  for(const trade of tradeChoices.values()){
   let group=groups.get(trade.bookId);
   if(!group){group=document.createElement('optgroup');const book=directory?.books.find(b=>b.id===trade.bookId);group.label=book?`${displayName(book.portfolio)} · ${displayName(book.name)}`:'Selected book';groups.set(trade.bookId,group);}
   const option=new Option(`${trade.tradeReference} · ${products[trade.product]??friendly(trade.product)}`,trade.tradeId);option.selected=selectedIds.includes(trade.tradeId);option.disabled=!trade.available;group.append(option);
  }
  get<HTMLSelectElement>('risk-workspace-trades').replaceChildren(...groups.values());
  get('risk-workspace-trade-help').textContent=!tradesReady?'Refresh Risk to list trades matching this scope.':!allTradesAvailable?'Some matched trade identities are unavailable under current authority. Adjust the query or restore access before running risk.':
   scope.mode==='explicit_trades'?`${selectedIds.length} selected ${selectedIds.length===1?'trade':'trades'} (explicit trade list · up to ${maxTrades}). Every instrument binding of each selected trade is included.`:
    `${totalTrades} ${totalTrades===1?'trade matches':'trades match'} the active trade query. Select rows below and click "Use selected trades" to freeze an explicit trade list.`;
  get('risk-workspace-trades-more').hidden=nextTradeOffset===null;
 }
 async function readTrades(resetPage:boolean){
  if(!directory||!selection||!parentsValid()){tradesReady=false;tradeChoices.clear();nextTradeOffset=null;lastQueryCoverage=null;drawTrades();return;}
  const version=epoch,offset=resetPage?0:nextTradeOffset;if(offset===null)return;
  tradesReady=false;get('risk-workspace-trade-help').textContent='Resolving trades matching this query…';
  try{
   const page=await o.api<TradePage>('portfolio/risk/scope',{context:{snapshotId:selection.snapshotId,convention:'trading_workspace_v1',...retainedKnowledge(directory.context)},
    query:parseTradeQueryV1(scope),offset,limit:100},scopeController?.signal);if(version!==epoch)return;
   if(page.contextId!==directory.context.contextId||page.snapshotId!==selection.snapshotId||!Array.isArray(page.trades)||!Array.isArray(page.selectedTrades))throw Error('The trade directory does not match the selected context.');
   if(resetPage)tradeChoices.clear();for(const trade of [...page.trades,...page.selectedTrades])tradeChoices.set(trade.tradeId,trade);
   totalTrades=page.total;nextTradeOffset=page.nextOffset;maxTrades=page.maxSelectedTrades;allTradesAvailable=page.allAvailable;lastQueryCoverage=page.queryCoverage??null;tradesReady=true;drawTrades();
  }catch(error){if(version!==epoch)return;tradesReady=false;tradeChoices.clear();nextTradeOffset=null;lastQueryCoverage=null;drawTrades();get('risk-workspace-trade-help').textContent='The trade query scope could not be resolved. Adjust the query or refresh; the scope has not been widened.';if((error as {code?:string}).code==='access_denied')throw error;}
 }
 async function readPricing(){
  if(!directory||!selection||!parentsValid())return;
  const version=epoch,setup=await o.api<PricingSetup>('portfolio/risk/setup',{query:parseTradeQueryV1(scope),context:{snapshotId:selection.snapshotId,convention:'trading_workspace_v1',...retainedKnowledge(directory.context)}},scopeController?.signal);
  if(version!==epoch)return;
  if(!Array.isArray(setup.pricingPolicies)||!setup.pricingPolicies.length||new Set(setup.pricingPolicies.map(choice=>choice.id)).size!==setup.pricingPolicies.length||
   setup.pricingPolicies.some(choice=>!choice.id||!choice.label||typeof choice.wholeBooksOnly!=='boolean'||!choice.pricingPolicy||typeof choice.pricingPolicy!=='object')||!setup.pricingPolicies.some(choice=>choice.id===setup.selectedPricingPolicyId))throw Error('The Risk pricing choices are incomplete. Refresh the scope.');
  pricingChoices=setup.pricingPolicies;
  if(!pricingInitialized){pricing=pricingChoices.find(choice=>choice.id===setup.selectedPricingPolicyId);pricingInitialized=true;}
  pricingReady=true;drawPricing();
 }
 async function load(selectedAddress?:string){
  if(owner!==o.identity()){scope=emptyTradeQuery();pricing=undefined;pricingInitialized=false;}
  // Local loading renders before recovery can adopt the saved command. Until
  // that read succeeds, an empty engine must not erase the command's custody.
  unreadRecovery=true;
  // The scope is read again: a P&L result, and the cutoff it was read at, belong to the scope as it was.
  clear();pnl.reset();owner=o.identity();const version=epoch,openingView=view,controller=scopeController=new AbortController();
  results.show(undefined);get('risk-workspace-note').textContent='Reading the selected scope and recent reports…';
  // A retained report does not depend on the current header being priceable.
  const jobsRead=jobs.load();void jobsRead.catch(()=>{});
  try{
   selection=cloneRead(o.source());const source=selection;
   const read=await o.api<Directory>('trading/directory',{snapshotId:source.snapshotId,convention:'trading_workspace_v1',knowledgeMode:source.context?'retained':'current',...(source.context?retainedKnowledge(source.context):{})},controller.signal);
   if(version!==epoch)return;
   if(read.kind!=='directory'||!read.context?.contextId||!Array.isArray(read.books))throw Error('The selected scope directory is inconsistent.');
   directory=read;drawScope();
   await queryPicker.loadCatalog(true).catch(()=>undefined);if(version!==epoch)return;
   await readTrades(true);if(version!==epoch)return;
   await readPricing();if(version!==epoch)return;
   get('risk-workspace-note').textContent=scopeValid()?'Filter by portfolio, book, product, commodity, currency, party, trader, Trade ID or dates. Reports retain their exact query snapshot.':'Choose an available scope before running risk.';
  }catch(error){
   if(version!==epoch)return;if((error as {code?:string}).code==='access_denied'){clear();throw error;}
   directory=undefined;get('risk-workspace-note').textContent=publicText(`Run setup unavailable: ${error instanceof Error?error.message:'Choose a market close.'} Retained reports can still be opened.`);
  }
  try{await jobsRead;}catch(error){if(version!==epoch)return;if((error as {code?:string}).code==='access_denied'){clear();throw error;}}
  if(version!==epoch)return;
  try{const kept=sessionStorage.getItem(storedKey());if(kept&&!engine!.unconfirmed())engine!.adopt(JSON.parse(kept));unreadRecovery=false;}catch(error){get('risk-workspace-note').textContent='A retained submission could not be read. Inspect Reports and runs before submitting another request.';throw error;}
  if(engine!.unconfirmed()){
   editor.open=true;engine!.mountInto(get('risk-workspace-editor-body'));await engine!.open();if(version!==epoch)return;
   const recovered=engine!.current();
   if(!host.hidden&&view===openingView)o.view(recovered&&!recovered.running&&recovered.parts.some(part=>part.report)?'risk':'risk-scenarios');
   return;
  }
  // Opening a retained report ends the load without entering the view; P&L explain still reads its closes for the header now shown.
  const openRetained=async(open:()=>Promise<void>)=>{await open();if(version===epoch&&view==='risk-pnl')await pnl.load();};
  const address=selectedAddress??riskAddress(location.hash);if(address){await openRetained(()=>openJob(address));return;}
  if(directory&&selection&&scopeValid()){
   for(const candidate of recentCompletedRuns(jobs.recent(),{query:scope},directory.asOf)){
    const job=await o.api<RiskJob>('portfolio/risk/jobs/'+encodeURIComponent(candidate.id));if(version!==epoch)return;
    if(!opensAsCurrent(job,selection.snapshotId,pricing!.id))continue;
    await openRetained(()=>openJob(job.id,job,false));return;
   }
   get('risk-workspace-note').textContent='No completed recent report matches this query and close. Run risk here, or open a retained report from Reports and runs.';
  }
  entering=true;
 }
 async function changeScope(next:TradeQueryV1){
  const normalized=parseTradeQueryV1(next);
  if(!await leave()){drawScope();drawTrades();return;}scopeController?.abort();scopeController=new AbortController();const version=++epoch;scope=normalized;pricingReady=false;pricingChoices=[];lastQueryCoverage=null;drawPricing();pnl.reset();history?.reset();economic?.reset();engine!.inputsChanged(false);results.show(undefined);shown=undefined;selectedJob=undefined;
  window.history.replaceState(window.history.state,'',location.pathname+location.search);get('risk-workspace-note').textContent='Trade query scope changed. Run risk for this selection or open a retained report.';
  drawScope();await readTrades(true);if(version!==epoch)return;await readPricing();if(version!==epoch)return;if(editor.open&&scopeValid())await engine!.open();o.changed();
 }
 get('risk-workspace-pricing-policy').onchange=()=>void o.act(async()=>{
  const id=get<HTMLSelectElement>('risk-workspace-pricing-policy').value;
  if(!await leave()){drawPricing();return;}
  if(engine!.unconfirmed()||economic?.unconfirmed()||unreadRecovery){drawPricing();throw Error('Reconcile the retained Risk submission before choosing another pricing policy.');}
  pricing=pricingChoices.find(choice=>choice.id===id);pricingInitialized=true;
  history?.reset();economic?.reset();engine!.inputsChanged(false);results.reset();shown=undefined;selectedJob=undefined;
  window.history.replaceState(window.history.state,'',location.pathname+location.search);drawPricing();
  if(pricingValid()){if(view==='risk-var')history?.prepare();else if(editor.open)await engine!.open();}o.changed();
 });
 get('risk-workspace-trades-apply').onclick=()=>void o.act(async()=>{
  const chosen=Array.from(get<HTMLSelectElement>('risk-workspace-trades').selectedOptions).map(opt=>opt.value);
  if(!chosen.length)throw Error('Select at least one trade before applying an explicit trade list.');
  await changeScope(explicitTradesQuery(scope.scope.bookIds,scope.scope.portfolioIds,chosen));
 });
 get('risk-workspace-trades-more').onclick=()=>void o.act(()=>readTrades(false));
 get('risk-jobs-new').onclick=()=>void o.act(newRun);
 // The view shows its panels at once; what it opens waits for the scope and for the application to be free.
 function enterView(){entering=false;if(view==='risk-pnl')void o.act(()=>pnl.load());else if(view==='risk-var')history?.prepare();else if(view==='risk-scenarios'&&!editor.open&&!get<HTMLButtonElement>('risk-jobs-new').disabled)void o.act(newRun);}
 function showView(next:RiskView){view=next;for(const part of host.querySelectorAll<HTMLElement>('[data-risk-view]'))part.classList.toggle('risk-view-off',part.dataset.riskView!==next);entering=true;if(!o.busy()&&directory)enterView();}
 get('risk-workspace-refresh').onclick=()=>void (async()=>{if(!o.busy()&&await leave())await o.act(load);})();
 get('risk-workspace-export').onclick=()=>void o.act(async()=>{if(economic?.shown())economic.download();else await engine!.download();});
 return {load,reset,leave,openJob,refresh:()=>{if(!host.hidden)results.refresh();engine!.refresh();economic?.refresh();void pnl.refresh();},
  showView,sync(){pnl.sync(pnlScopeValid());history?.sync(scopeValid()&&o.canRun());economic?.sync(scopeValid()&&o.canRun());engine!.sync();get<HTMLButtonElement>('risk-jobs-new').disabled=o.busy()||!o.canRun()||!scopeValid()||unreadRecovery||!!economic?.unconfirmed();if(entering&&!o.busy()&&directory)enterView();
   get<HTMLSelectElement>('risk-workspace-pricing-policy').disabled=o.busy()||!pricingReady||unreadRecovery||!!engine!.unconfirmed()||!!economic?.unconfirmed();
   get<HTMLButtonElement>('risk-workspace-export').disabled=o.busy()||!(economic?.shown()?economic.canDownload():engine!.current()?.parts.every(p=>p.report));
   get<HTMLSelectElement>('risk-workspace-trades').disabled=o.busy()||!directory;
   get<HTMLButtonElement>('risk-workspace-trades-apply').disabled=o.busy()||!directory||!tradesReady;
   get<HTMLButtonElement>('risk-workspace-trades-more').disabled=o.busy()||!tradesReady;queryPicker.sync();},
  financialChanged(){
   epoch++;history?.reset();economic?.financialChanged();
   if(!engine!.current()?.retained){engine!.inputsChanged(engine!.edited());results.reset();shown=undefined;}
   directory=undefined;selection=undefined;tradesReady=false;tradeChoices.clear();lastQueryCoverage=null;pricingReady=false;pricingChoices=[];drawPricing();drawTrades();
   get('risk-workspace-note').textContent='Lifecycle facts changed. Refresh Risk scope before a new run. Captured reports and original submissions retain their inputs.';
   get('risk-workspace-context-note').textContent=shown?.retained||economic?.shown()?'This captured report predates the lifecycle change and retains its original source.':'';
   o.changed();
  },
  contextChanged(){epoch++;pnl.reset();history?.reset();economic?.reset();engine!.inputsChanged(engine!.edited());results.reset();shown=undefined;directory=undefined;selection=undefined;queryPicker.reset();tradesReady=false;tradeChoices.clear();lastQueryCoverage=null;pricingReady=false;pricingChoices=[];drawPricing();drawTrades();get('risk-workspace-note').textContent='The selected market context changed. Refresh Risk to read the new scope.';},
  edited:()=>engine!.edited()||!!economic?.edited(),unconfirmed:()=>engine!.unconfirmed()||pnl.unconfirmed()||!!economic?.unconfirmed(),
  address:()=>selectedJob?'#risk/job/'+encodeURIComponent(selectedJob):'',
  pnlAssistant:()=>pnl.assistant(),
  assistant:()=>selectedJob&&(economic?.jobId()===selectedJob||engine!.current()?.retained&&engine!.current()?.parts.some(p=>p.job?.id===selectedJob))?{operation:'portfolio.risk.jobs.id_v1',inputJson:JSON.stringify({body:null,parameters:{id:selectedJob}})}:undefined};
}
