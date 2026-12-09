import {displayName,friendly,publicText} from './market-view.js';
import {setupBookScopePicker,setupMultiSelect,type ScopeBook} from './scope-picker.js';

// Reusable server-side Trade Query contract, strict client validator, active-chip summarizer,
// and data-driven filter builder (D580). Strictly presentation-only and core-only: every
// instrument family, commodity, currency, party, trader, portfolio and book choice comes from
// /api/trading/query/catalog under the caller's active knowledge context and permissions.

export type TradeQueryScope={portfolioIds:string[];bookIds:string[]};
export type CommodityMatchOp='any_in'|'all_in';
export type TradeQueryCommoditiesFilter={op:CommodityMatchOp;codes:string[]};
export type TradeQueryReferencesFilter={op:'in';values:number[]}|{op:'range';from:number;to:number};
export type TradeQueryDateRange={from?:string;to?:string};
export type DeliveryWindowOp='overlaps'|'contained_within'|'starts_between'|'ends_between';
export type TradeQueryDeliveryWindow={op:DeliveryWindowOp;from:string;to:string};
export type LifecycleStatusCode='active'|'terminated'|'closed'|'expired';

export type TradeQueryFilters={
  instrumentTypes?:string[];
  legalEntityIds?:string[];
  counterpartyIds?:string[];
  traderIds?:string[];
  commodities?:TradeQueryCommoditiesFilter;
  currencies?:string[];
  tradeReferences?:TradeQueryReferencesFilter;
  tradeDate?:TradeQueryDateRange;
  deliveryWindow?:TradeQueryDeliveryWindow;
  maturityWindow?:TradeQueryDateRange;
  lifecycleStatuses?:LifecycleStatusCode[];
};

export type TradeQueryV1={
  version:1;
  mode:'query'|'explicit_trades';
  scope:TradeQueryScope;
  tradeIds?:string[];
  filters?:TradeQueryFilters;
};

export type OmittedTradeQueryProduct={product:string;label:string;reason:string};
export type TradeQueryCoverage={
  predicateDigest:string;
  resolvedSetSha256:string;
  isWholeBookScope:boolean;
  totalMatchedTrades:number;
  byProduct:Record<string,number>;
  omittedProducts:OmittedTradeQueryProduct[];
};

export type TradeQueryCatalogBook={id:string;name:string;portfolioId:string;portfolio:string};
export type TradeQueryCatalogNamed={id:string;code?:string;name:string};
export type TradeQueryCatalogCommodity={code:string;name:string};
export type TradeQueryCatalogCurrency={code:string;displayCode:string;name:string};
export type TradeQueryCatalogInstrumentType={code:string;label:string;module:string;available:boolean;unavailableReason:string|null};
export type TradeQueryCatalogLifecycle={code:LifecycleStatusCode;label:string};

export type TradeQueryCatalog={
  books:TradeQueryCatalogBook[];
  portfolios:{id:string;name:string}[];
  legalEntities:TradeQueryCatalogNamed[];
  counterparties:TradeQueryCatalogNamed[];
  traders:TradeQueryCatalogNamed[];
  commodities:TradeQueryCatalogCommodity[];
  currencies:TradeQueryCatalogCurrency[];
  instrumentTypes:TradeQueryCatalogInstrumentType[];
  lifecycleStatuses:TradeQueryCatalogLifecycle[];
  limits?:{maxSavedQueries:number;maxSavedBytes:number;maxSelectorItems:number;maxTradeReferenceValues:number;maxExplicitTrades:number;maxPreviewLimit:number};
  snapshotId?:string;
  contextId?:string;
  at?:string;
};

export type SavedTradeQueryItem={
  id:string;
  name:string;
  version:string;
  definition:{version:1;name:string;description?:string|null;query:TradeQueryV1};
  predicateDigest:string|null;
  unavailableSelectors:{kind:string;value:string;reason:string}[];
};

export type SavedTradeQueryCatalog={queries:SavedTradeQueryItem[]};

export type TradeQueryPreviewRow={
  tradeId:string;
  revision:number;
  tradeReference:string;
  bookId:string;
  book:string;
  product:string;
  productLabel:string;
  tradeDate:string|null;
  legalEntity:string|null;
  counterparty:string|null;
  trader:string|null;
  commodities:string[];
  currencies:string[];
  deliveryFrom:string|null;
  deliveryTo:string|null;
  maturityDate:string|null;
  lifecycleStatus:string;
};

export type TradeQueryPreviewResponse={
  predicateDigest:string;
  resolvedSetSha256:string;
  isWholeBookScope:boolean;
  totalTrades:number;
  byProduct:Record<string,number>;
  omittedProducts:OmittedTradeQueryProduct[];
  trades:TradeQueryPreviewRow[];
  nextOffset:number|null;
};

export type TradeQueryChip={
  kind:'portfolio'|'book'|'instrumentType'|'legalEntity'|'counterparty'|'trader'|'commodities'|'currency'|'tradeReferences'|'tradeDate'|'deliveryWindow'|'maturityWindow'|'lifecycleStatus'|'explicitTrades';
  label:string;
  value:string;
  key?:string;
};

const uuidPattern=/^[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}$/i;
const emptyUuid='00000000-0000-0000-0000-000000000000';
const codePattern=/^[a-z][a-z0-9_.-]{0,63}$/;
const isoDatePattern=/^\d{4}-\d{2}-\d{2}$/;
const lifecycleCodes:readonly LifecycleStatusCode[]=['active','terminated','closed','expired'];
const lifecycleLabels:Readonly<Record<LifecycleStatusCode,string>>={active:'Active',terminated:'Terminated',closed:'Closed',expired:'Expired'};
const commodityOpLabels:Readonly<Record<CommodityMatchOp,string>>={any_in:'Any of',all_in:'All of'};
const deliveryOpLabels:Readonly<Record<DeliveryWindowOp,string>>={overlaps:'Overlaps',contained_within:'Contained within',starts_between:'Starts between',ends_between:'Ends between'};
const rootKeys=new Set(['version','mode','scope','tradeIds','filters']);
const scopeKeys=new Set(['portfolioIds','bookIds']);
const filterKeys=new Set(['instrumentTypes','legalEntityIds','counterpartyIds','traderIds','commodities','currencies','tradeReferences','tradeDate','deliveryWindow','maturityWindow','lifecycleStatuses']);

const isObject=(value:unknown):value is Record<string,unknown>=>!!value&&typeof value==='object'&&!Array.isArray(value);
const sortOrdinal=(values:readonly string[])=>[...values].sort((a,b)=>a<b?-1:a>b?1:0);
function invalid(message:string):never{throw Error(message);}

function checkKeys(obj:Record<string,unknown>,allowed:ReadonlySet<string>,section:string){
  for(const key of Object.keys(obj))if(!allowed.has(key))invalid(`The ${section} includes an unsupported field.`);
}
function parseUuidList(value:unknown,field:string,min:number,max:number):string[]{
  if(!Array.isArray(value)||value.length<min||value.length>max)invalid(`${field} must list between ${min} and ${max} choices.`);
  const normalized:string[]=[];
  const seen=new Set<string>();
  for(const entry of value){
    if(typeof entry!=='string'||!uuidPattern.test(entry))invalid(`${field} contains an invalid selection.`);
    const id=entry.toLowerCase();
    if(id===emptyUuid)invalid(`${field} contains an empty selection.`);
    if(seen.has(id))invalid(`${field} contains a duplicate selection.`);
    seen.add(id);normalized.push(id);
  }
  return sortOrdinal(normalized);
}
function parseCodeList(value:unknown,field:string,min:number,max:number):string[]{
  if(!Array.isArray(value)||value.length<min||value.length>max)invalid(`${field} must list between ${min} and ${max} choices.`);
  const normalized:string[]=[];
  const seen=new Set<string>();
  for(const entry of value){
    if(typeof entry!=='string'||!codePattern.test(entry))invalid(`${field} contains an unsupported choice.`);
    if(seen.has(entry))invalid(`${field} contains a duplicate choice.`);
    seen.add(entry);normalized.push(entry);
  }
  return sortOrdinal(normalized);
}
function parseIsoDate(value:unknown,field:string):string{
  if(typeof value!=='string'||!isoDatePattern.test(value))invalid(`${field} must be a calendar date (YYYY-MM-DD).`);
  const [y,m,d]=value.split('-').map(Number);
  if(y<1900||y>2150)invalid(`${field} must be between 1900 and 2150.`);
  const check=new Date(Date.UTC(y,m-1,d));
  if(check.getUTCFullYear()!==y||check.getUTCMonth()!==m-1||check.getUTCDate()!==d)invalid(`${field} is not a valid calendar date.`);
  return value;
}
function parseDateRange(value:unknown,field:string):TradeQueryDateRange{
  if(!isObject(value))invalid(`${field} must be a date range.`);
  checkKeys(value,new Set(['from','to']),field);
  const from=value.from==null?undefined:parseIsoDate(value.from,`${field} start date`);
  const to=value.to==null?undefined:parseIsoDate(value.to,`${field} end date`);
  if(!from&&!to)invalid(`${field} requires at least a start date or an end date.`);
  if(from&&to&&from>to)invalid(`${field} start date must not be after end date.`);
  return {...(from?{from}:{}),...(to?{to}:{})};
}

export const emptyTradeQuery=():TradeQueryV1=>({version:1,mode:'query',scope:{portfolioIds:[],bookIds:[]}});
export const wholeScopeTradeQuery=(bookIds:readonly string[],portfolioIds:readonly string[]):TradeQueryV1=>({
  version:1,
  mode:'query',
  scope:{
    portfolioIds:sortOrdinal([...new Set(portfolioIds.map(id=>id.toLowerCase()))]),
    bookIds:sortOrdinal([...new Set(bookIds.map(id=>id.toLowerCase()))]),
  },
});
export const explicitTradesQuery=(bookIds:readonly string[],portfolioIds:readonly string[],tradeIds:readonly string[]):TradeQueryV1=>parseTradeQueryV1({
  version:1,
  mode:'explicit_trades',
  scope:{
    portfolioIds:sortOrdinal([...new Set(portfolioIds.map(id=>id.toLowerCase()))]),
    bookIds:sortOrdinal([...new Set(bookIds.map(id=>id.toLowerCase()))]),
  },
  tradeIds:sortOrdinal([...new Set(tradeIds.map(id=>id.toLowerCase()))]),
});
export const isWholeBookScope=(query:TradeQueryV1):boolean=>query.mode==='query'&&(!query.filters||Object.keys(query.filters).length===0);
export const sameTradeQuery=(a:TradeQueryV1,b:TradeQueryV1):boolean=>JSON.stringify(parseTradeQueryV1(a))===JSON.stringify(parseTradeQueryV1(b));

export function parseTradeQueryV1(value:unknown):TradeQueryV1{
  if(!isObject(value))invalid('Trade query is invalid.');
  checkKeys(value,rootKeys,'trade query');
  if(value.version!==1)invalid('Only trade query version 1 is supported.');
  if(value.mode!=='query'&&value.mode!=='explicit_trades')invalid('Choose either dynamic filters or an explicit trade list.');
  let scope:TradeQueryScope={portfolioIds:[],bookIds:[]};
  if(value.scope!=null){
    if(!isObject(value.scope))invalid('Book and portfolio scope is invalid.');
    checkKeys(value.scope,scopeKeys,'scope');
    scope={
      portfolioIds:value.scope.portfolioIds==null?[]:parseUuidList(value.scope.portfolioIds,'Portfolios',0,128),
      bookIds:value.scope.bookIds==null?[]:parseUuidList(value.scope.bookIds,'Books',0,128),
    };
  }
  if(value.mode==='explicit_trades'){
    if(value.filters!=null)invalid('An explicit trade list cannot be combined with attribute filters.');
    const tradeIds=parseUuidList(value.tradeIds,'Explicit trades',1,100_000);
    return {version:1,mode:'explicit_trades',scope,tradeIds};
  }
  if(value.tradeIds!=null)invalid('Dynamic filters cannot also specify an explicit trade list.');
  if(value.filters==null)return {version:1,mode:'query',scope};
  if(!isObject(value.filters))invalid('Trade query filters are invalid.');
  checkKeys(value.filters,filterKeys,'filters');
  const f=value.filters,filters:TradeQueryFilters={};
  if(f.instrumentTypes!=null)filters.instrumentTypes=parseCodeList(f.instrumentTypes,'Instrument types',1,128);
  if(f.legalEntityIds!=null)filters.legalEntityIds=parseUuidList(f.legalEntityIds,'Legal entities',1,128);
  if(f.counterpartyIds!=null)filters.counterpartyIds=parseUuidList(f.counterpartyIds,'Counterparties',1,128);
  if(f.traderIds!=null)filters.traderIds=parseUuidList(f.traderIds,'Traders',1,128);
  if(f.commodities!=null){
    if(!isObject(f.commodities))invalid('Commodity filter is invalid.');
    checkKeys(f.commodities,new Set(['op','codes']),'commodity filter');
    if(f.commodities.op!=='any_in'&&f.commodities.op!=='all_in')invalid('Choose whether trades must match any or all selected commodities.');
    filters.commodities={op:f.commodities.op,codes:parseCodeList(f.commodities.codes,'Commodities',1,128)};
  }
  if(f.currencies!=null)filters.currencies=parseCodeList(f.currencies,'Currencies',1,128);
  if(f.tradeReferences!=null){
    if(!isObject(f.tradeReferences))invalid('Trade ID filter is invalid.');
    if(f.tradeReferences.op==='in'){
      checkKeys(f.tradeReferences,new Set(['op','values']),'Trade ID filter');
      if(!Array.isArray(f.tradeReferences.values)||f.tradeReferences.values.length<1||f.tradeReferences.values.length>256)invalid('Trade ID list must contain 1 to 256 numbers.');
      const seen=new Set<number>(),nums:number[]=[];
      for(const n of f.tradeReferences.values){
        if(typeof n!=='number'||!Number.isInteger(n)||n<=0||n>2_147_483_647)invalid('Trade ID list must contain positive whole numbers.');
        if(seen.has(n))invalid('Trade ID list must not contain duplicates.');
        seen.add(n);nums.push(n);
      }
      nums.sort((a,b)=>a-b);
      filters.tradeReferences={op:'in',values:nums};
    }else if(f.tradeReferences.op==='range'){
      checkKeys(f.tradeReferences,new Set(['op','from','to']),'Trade ID filter');
      const {from,to}=f.tradeReferences;
      if(typeof from!=='number'||!Number.isInteger(from)||from<=0||from>2_147_483_647||typeof to!=='number'||!Number.isInteger(to)||to<=0||to>2_147_483_647||from>to)invalid('Trade ID range requires positive whole numbers with the start ID not greater than the end ID.');
      filters.tradeReferences={op:'range',from,to};
    }else invalid('Choose either specific Trade IDs or a Trade ID range.');
  }
  if(f.tradeDate!=null)filters.tradeDate=parseDateRange(f.tradeDate,'Trade date');
  if(f.deliveryWindow!=null){
    if(!isObject(f.deliveryWindow))invalid('Delivery window filter is invalid.');
    checkKeys(f.deliveryWindow,new Set(['op','from','to']),'delivery window filter');
    if(!Object.hasOwn(deliveryOpLabels,String(f.deliveryWindow.op)))invalid('Choose a supported delivery window rule.');
    const from=parseIsoDate(f.deliveryWindow.from,'Delivery window start date');
    const to=parseIsoDate(f.deliveryWindow.to,'Delivery window end date');
    if(from>to)invalid('Delivery window start date must not be after end date.');
    filters.deliveryWindow={op:f.deliveryWindow.op as DeliveryWindowOp,from,to};
  }
  if(f.maturityWindow!=null)filters.maturityWindow=parseDateRange(f.maturityWindow,'Maturity date');
  if(f.lifecycleStatuses!=null){
    const codes=parseCodeList(f.lifecycleStatuses,'Lifecycle status',1,lifecycleCodes.length);
    for(const code of codes)if(!lifecycleCodes.includes(code as LifecycleStatusCode))invalid('Choose a supported lifecycle status.');
    filters.lifecycleStatuses=codes as LifecycleStatusCode[];
  }
  return Object.keys(filters).length?{version:1,mode:'query',scope,filters}:{version:1,mode:'query',scope};
}

export function formatTradeReference(num:number):string{return `TR-${String(num).padStart(6,'0')}`;}
export function parseSingleTradeReference(raw:string):number{
  const trimmed=raw.trim();
  const match=/^(?:TR-?)?(\d+)$/i.exec(trimmed);
  if(!match)throw Error(`"${trimmed}" is not a valid Trade ID. Enter a positive number or TR-000001.`);
  const num=Number(match[1]);
  if(!Number.isSafeInteger(num)||num<=0||num>2_147_483_647)throw Error('Trade IDs must be positive numbers.');
  return num;
}
export function parseTradeReferenceInput(raw:string):number[]{
  const tokens=raw.split(/[\s,;]+/).map(t=>t.trim()).filter(Boolean);
  if(!tokens.length)return [];
  const seen=new Set<number>(),result:number[]=[];
  for(const token of tokens){
    const num=parseSingleTradeReference(token);
    if(seen.has(num))throw Error(`Duplicate Trade ID ${formatTradeReference(num)}.`);
    seen.add(num);result.push(num);
  }
  if(result.length>256)throw Error('Enter at most 256 Trade IDs.');
  return result.sort((a,b)=>a-b);
}

export function countActiveTradeQueryFilters(query:TradeQueryV1):number{
  let count=query.scope.portfolioIds.length+query.scope.bookIds.length;
  if(query.mode==='explicit_trades')return count+1;
  const f=query.filters;
  if(!f)return count;
  if(f.instrumentTypes?.length)count+=f.instrumentTypes.length;
  if(f.legalEntityIds?.length)count+=f.legalEntityIds.length;
  if(f.counterpartyIds?.length)count+=f.counterpartyIds.length;
  if(f.traderIds?.length)count+=f.traderIds.length;
  if(f.commodities?.codes.length)count+=1;
  if(f.currencies?.length)count+=f.currencies.length;
  if(f.tradeReferences)count+=1;
  if(f.tradeDate)count+=1;
  if(f.deliveryWindow)count+=1;
  if(f.maturityWindow)count+=1;
  if(f.lifecycleStatuses?.length)count+=f.lifecycleStatuses.length;
  return count;
}

export function summarizeTradeQueryChips(query:TradeQueryV1,catalog?:Partial<TradeQueryCatalog>):TradeQueryChip[]{
  const chips:TradeQueryChip[]=[];
  const portfolioName=(id:string)=>displayName(catalog?.portfolios?.find(p=>p.id.toLowerCase()===id)?.name??catalog?.books?.find(b=>b.portfolioId.toLowerCase()===id)?.portfolio??'Selected portfolio');
  const bookName=(id:string)=>{const b=catalog?.books?.find(x=>x.id.toLowerCase()===id);return b?`${displayName(b.portfolio)} · ${displayName(b.name)}`:'Selected book';};
  const productLabel=(code:string)=>catalog?.instrumentTypes?.find(x=>x.code===code)?.label??'Selected instrument';
  const partyLabel=(items:readonly TradeQueryCatalogNamed[]|undefined,id:string,fallback:string)=>displayName(items?.find(x=>x.id.toLowerCase()===id)?.name??fallback);
  const commodityLabel=(code:string)=>displayName(catalog?.commodities?.find(x=>x.code===code)?.name??friendly(code));
  const currencyLabel=(code:string)=>catalog?.currencies?.find(x=>x.code===code)?.displayCode??code.toUpperCase();

  for(const id of query.scope.portfolioIds)chips.push({kind:'portfolio',key:id,label:'Portfolio',value:portfolioName(id)});
  for(const id of query.scope.bookIds)chips.push({kind:'book',key:id,label:'Book',value:bookName(id)});
  if(query.mode==='explicit_trades'){
    const n=query.tradeIds?.length??0;
    chips.push({kind:'explicitTrades',label:'Trades',value:`${n} selected ${n===1?'trade':'trades'}`});
    return chips;
  }
  const f=query.filters;
  if(!f)return chips;
  for(const code of f.instrumentTypes??[])chips.push({kind:'instrumentType',key:code,label:'Instrument',value:productLabel(code)});
  for(const id of f.legalEntityIds??[])chips.push({kind:'legalEntity',key:id,label:'Legal entity',value:partyLabel(catalog?.legalEntities,id,'Selected legal entity')});
  for(const id of f.counterpartyIds??[])chips.push({kind:'counterparty',key:id,label:'Counterparty',value:partyLabel(catalog?.counterparties,id,'Selected counterparty')});
  for(const id of f.traderIds??[])chips.push({kind:'trader',key:id,label:'Trader',value:partyLabel(catalog?.traders,id,'Selected trader')});
  if(f.commodities){
    chips.push({kind:'commodities',label:`Commodities (${commodityOpLabels[f.commodities.op]})`,value:f.commodities.codes.map(commodityLabel).join(', ')});
  }
  for(const code of f.currencies??[])chips.push({kind:'currency',key:code,label:'Currency',value:currencyLabel(code)});
  if(f.tradeReferences){
    const text=f.tradeReferences.op==='in'
      ?f.tradeReferences.values.slice(0,4).map(formatTradeReference).join(', ')+(f.tradeReferences.values.length>4?` +${f.tradeReferences.values.length-4}`:'')
      :`${formatTradeReference(f.tradeReferences.from)} to ${formatTradeReference(f.tradeReferences.to)}`;
    chips.push({kind:'tradeReferences',label:'Trade IDs',value:text});
  }
  if(f.tradeDate)chips.push({kind:'tradeDate',label:'Trade date',value:formatDateRangeText(f.tradeDate)});
  if(f.deliveryWindow)chips.push({kind:'deliveryWindow',label:`Delivery (${deliveryOpLabels[f.deliveryWindow.op]})`,value:`${f.deliveryWindow.from} to ${f.deliveryWindow.to}`});
  if(f.maturityWindow)chips.push({kind:'maturityWindow',label:'Maturity',value:formatDateRangeText(f.maturityWindow)});
  for(const status of f.lifecycleStatuses??[])chips.push({kind:'lifecycleStatus',key:status,label:'Status',value:lifecycleLabels[status]});
  return chips;
}

function formatDateRangeText(range:TradeQueryDateRange):string{
  if(range.from&&range.to)return `${range.from} to ${range.to}`;
  if(range.from)return `From ${range.from}`;
  return `Up to ${range.to}`;
}

export function removeTradeQueryChip(query:TradeQueryV1,chip:TradeQueryChip):TradeQueryV1{
  const next:TradeQueryV1=JSON.parse(JSON.stringify(parseTradeQueryV1(query)));
  const drop=(list:string[]|undefined,key:string|undefined)=>{const kept=(list??[]).filter(x=>x!==key);return kept.length?kept:undefined;};
  switch(chip.kind){
    case 'portfolio':next.scope.portfolioIds=next.scope.portfolioIds.filter(x=>x!==chip.key);return parseTradeQueryV1(next);
    case 'book':next.scope.bookIds=next.scope.bookIds.filter(x=>x!==chip.key);return parseTradeQueryV1(next);
    case 'explicitTrades':return {version:1,mode:'query',scope:next.scope};
    case 'instrumentType':if(next.filters)next.filters.instrumentTypes=drop(next.filters.instrumentTypes,chip.key);break;
    case 'legalEntity':if(next.filters)next.filters.legalEntityIds=drop(next.filters.legalEntityIds,chip.key);break;
    case 'counterparty':if(next.filters)next.filters.counterpartyIds=drop(next.filters.counterpartyIds,chip.key);break;
    case 'trader':if(next.filters)next.filters.traderIds=drop(next.filters.traderIds,chip.key);break;
    case 'commodities':if(next.filters)delete next.filters.commodities;break;
    case 'currency':if(next.filters)next.filters.currencies=drop(next.filters.currencies,chip.key);break;
    case 'tradeReferences':if(next.filters)delete next.filters.tradeReferences;break;
    case 'tradeDate':if(next.filters)delete next.filters.tradeDate;break;
    case 'deliveryWindow':if(next.filters)delete next.filters.deliveryWindow;break;
    case 'maturityWindow':if(next.filters)delete next.filters.maturityWindow;break;
    case 'lifecycleStatus':if(next.filters){const kept=(next.filters.lifecycleStatuses??[]).filter(x=>x!==chip.key);if(kept.length)next.filters.lifecycleStatuses=kept;else delete next.filters.lifecycleStatuses;}break;
  }
  if(next.filters){
    for(const key of Object.keys(next.filters) as (keyof TradeQueryFilters)[])if(next.filters[key]===undefined)delete next.filters[key];
    if(!Object.keys(next.filters).length)delete next.filters;
  }
  return parseTradeQueryV1(next);
}

export function formatTradeQuerySummary(query:TradeQueryV1,catalog?:Partial<TradeQueryCatalog>):string{
  const chips=summarizeTradeQueryChips(query,catalog);
  if(!chips.length)return 'All authorized books and products';
  return chips.map(c=>`${c.label}: ${c.value}`).join(' · ');
}

export function formatOmittedProductsNotice(omitted:readonly OmittedTradeQueryProduct[]|undefined):string|null{
  if(!omitted||!omitted.length)return null;
  const items=omitted.map(o=>`${publicText(o.label)} (${publicText(o.reason)})`);
  return `Omitted product families under current access: ${items.join('; ')}.`;
}

export function readTradeQueryCoverage(value:unknown):TradeQueryCoverage|undefined{
  if(value==null)return undefined;
  if(!isObject(value)||typeof value.predicateDigest!=='string'||typeof value.resolvedSetSha256!=='string'||typeof value.isWholeBookScope!=='boolean'||typeof value.totalMatchedTrades!=='number'||!Array.isArray(value.omittedProducts))return undefined;
  return value as TradeQueryCoverage;
}

export type TradeQueryPickerOptions={
  host:HTMLElement;
  chipsHost?:HTMLElement;
  idPrefix:string;
  busy:()=>boolean;
  readOnlySaved?:()=>boolean;
  applyLabel?:string;
  api:<T>(path:string,body?:unknown)=>Promise<T>;
  readContext:()=>Record<string,unknown>|undefined;
  onApply:(query:TradeQueryV1)=>void;
  onStatus?:(message:string)=>void;
  onError?:(error:unknown)=>void;
};

/** Reusable server-side Trade Query panel for Blotter and Risk screens. */
export function setupTradeQueryPicker(o:TradeQueryPickerOptions){
  const el=<K extends keyof HTMLElementTagNameMap>(tag:K,className='',text?:string,id?:string)=>{
    const n=document.createElement(tag);if(className)n.className=className;if(text!==undefined)n.textContent=text;if(id)n.id=`${o.idPrefix}-${id}`;return n;
  };
  const fieldWrap=(labelText:string,control:HTMLElement,className='tqp-field')=>{
    const wrap=el('div',className),lbl=el('label','',labelText);if(control.id)lbl.htmlFor=control.id;wrap.append(lbl,control);return wrap;
  };
  const root=el('div','trade-query-picker',undefined,'query-panel');

  // 1. Saved queries toolbar
  const savedBar=el('div','tqp-saved-bar');
  const savedSelect=el('select','tqp-saved-select',undefined,'saved-queries');
  savedSelect.setAttribute('aria-label','Saved trade queries');
  savedSelect.append(new Option('Saved queries · none chosen',''));
  const savedLoad=el('button','secondary','Load','saved-query-load');savedLoad.type='button';
  const savedSaveToggle=el('button','secondary','Save query','saved-query-save-toggle');savedSaveToggle.type='button';
  const savedDelete=el('button','secondary','Delete','saved-query-delete');savedDelete.type='button';
  const savedReload=el('button','secondary','Reload','saved-query-reload');savedReload.type='button';
  savedBar.append(savedSelect,savedLoad,savedSaveToggle,savedDelete,savedReload);

  const saveForm=el('div','tqp-save-form');saveForm.hidden=true;
  const saveName=el('input','',undefined,'saved-query-name');saveName.type='text';saveName.maxLength=60;saveName.placeholder='Query name';
  const saveDesc=el('input','',undefined,'saved-query-desc');saveDesc.type='text';saveDesc.maxLength=240;saveDesc.placeholder='Optional description';
  const saveCreateBtn=el('button','secondary','Save as new','saved-query-create');saveCreateBtn.type='button';
  const saveUpdateBtn=el('button','secondary','Update selected','saved-query-update');saveUpdateBtn.type='button';
  const saveCancelBtn=el('button','secondary','Cancel','saved-query-cancel');saveCancelBtn.type='button';
  const saveRowActions=el('div','tqp-save-actions');saveRowActions.append(saveCreateBtn,saveUpdateBtn,saveCancelBtn);
  const saveNote=el('p','field-help');
  saveForm.append(fieldWrap('Saved query name',saveName),fieldWrap('Description',saveDesc),saveRowActions,saveNote);

  // 2. Explicit trades banner (when current query is explicit_trades)
  const explicitBanner=el('div','tqp-explicit-banner');explicitBanner.hidden=true;
  const explicitText=el('span');
  const explicitSwitch=el('button','secondary','Switch to dynamic filters','query-switch-dynamic');explicitSwitch.type='button';
  explicitBanner.append(explicitText,explicitSwitch);

  // 3. Scope section (preserves #<prefix>-portfolios and #<prefix>-books for Blotter compatibility)
  const scopeSection=el('div','tqp-section tqp-scope-grid');
  const portfoliosSelect=el('select','',undefined,'portfolios');portfoliosSelect.multiple=true;portfoliosSelect.size=4;
  const booksSelect=el('select','',undefined,'books');booksSelect.multiple=true;booksSelect.size=4;
  scopeSection.append(fieldWrap('Portfolios · none selected means all',portfoliosSelect),fieldWrap('Books · none selected means all',booksSelect));

  // 4. Filter selectors
  const filtersGrid=el('div','tqp-section tqp-filters-grid');
  const mkMulti=(id:string)=>{const s=el('select','',undefined,id);s.multiple=true;s.size=4;return s;};
  const instrumentSelect=mkMulti('query-instrument-types');
  const commoditySelect=mkMulti('query-commodities');
  const commodityOp=el('select','',undefined,'query-commodity-op');
  commodityOp.append(new Option('Any selected commodity','any_in'),new Option('All selected commodities','all_in'));
  const currencySelect=mkMulti('query-currencies');
  const legalEntitySelect=mkMulti('query-legal-entities');
  const counterpartySelect=mkMulti('query-counterparties');
  const traderSelect=mkMulti('query-traders');
  const lifecycleSelect=mkMulti('query-lifecycle-statuses');

  const commodityBox=el('div','tqp-field tqp-commodity-box');
  commodityBox.append(fieldWrap('Commodities',commoditySelect,'tqp-subfield'),fieldWrap('Commodity match rule',commodityOp,'tqp-subfield tqp-op-field'));

  const legalEntityWrap=fieldWrap('Legal entities',legalEntitySelect);
  const counterpartyWrap=fieldWrap('Counterparties',counterpartySelect);
  const partyNotice=el('p','field-help');partyNotice.hidden=true;

  filtersGrid.append(
    fieldWrap('Instrument types',instrumentSelect),
    commodityBox,
    fieldWrap('Currencies',currencySelect),
    legalEntityWrap,
    counterpartyWrap,
    fieldWrap('Traders',traderSelect),
    fieldWrap('Lifecycle status',lifecycleSelect),
  );

  // 5. Trade references and date windows
  const rangesGrid=el('div','tqp-section tqp-ranges-grid');
  const refOp=el('select','',undefined,'query-ref-op');
  refOp.append(new Option('Any Trade ID',''),new Option('Specific Trade IDs','in'),new Option('Trade ID range','range'));
  const refList=el('input','',undefined,'query-ref-values');refList.type='text';refList.placeholder='TR-000001, TR-000002';
  const refFrom=el('input','',undefined,'query-ref-from');refFrom.type='text';refFrom.placeholder='TR-000001';
  const refTo=el('input','',undefined,'query-ref-to');refTo.type='text';refTo.placeholder='TR-000100';
  const refListWrap=fieldWrap('Trade IDs (comma-separated)',refList,'tqp-subfield');refListWrap.hidden=true;
  const refRangeWrap=el('div','tqp-date-pair');refRangeWrap.hidden=true;
  refRangeWrap.append(fieldWrap('From ID',refFrom,'tqp-subfield'),fieldWrap('To ID',refTo,'tqp-subfield'));
  const refBox=el('div','tqp-field');refBox.append(fieldWrap('Trade ID filter',refOp,'tqp-subfield'),refListWrap,refRangeWrap);

  const tradeDateFrom=el('input','',undefined,'query-trade-date-from');tradeDateFrom.type='date';
  const tradeDateTo=el('input','',undefined,'query-trade-date-to');tradeDateTo.type='date';
  const tradeDateBox=el('div','tqp-field');
  const tradeDatePair=el('div','tqp-date-pair');tradeDatePair.append(fieldWrap('From',tradeDateFrom,'tqp-subfield'),fieldWrap('To',tradeDateTo,'tqp-subfield'));
  tradeDateBox.append(el('span','scope-label','Trade date'),tradeDatePair);

  const deliveryOp=el('select','',undefined,'query-delivery-op');
  deliveryOp.append(new Option('Any delivery window',''),new Option('Overlaps window','overlaps'),new Option('Contained within window','contained_within'),new Option('Starts between','starts_between'),new Option('Ends between','ends_between'));
  const deliveryFrom=el('input','',undefined,'query-delivery-from');deliveryFrom.type='date';
  const deliveryTo=el('input','',undefined,'query-delivery-to');deliveryTo.type='date';
  const deliveryPair=el('div','tqp-date-pair');deliveryPair.hidden=true;
  deliveryPair.append(fieldWrap('From',deliveryFrom,'tqp-subfield'),fieldWrap('To',deliveryTo,'tqp-subfield'));
  const deliveryBox=el('div','tqp-field');deliveryBox.append(fieldWrap('Delivery window',deliveryOp,'tqp-subfield'),deliveryPair);

  const maturityFrom=el('input','',undefined,'query-maturity-from');maturityFrom.type='date';
  const maturityTo=el('input','',undefined,'query-maturity-to');maturityTo.type='date';
  const maturityBox=el('div','tqp-field');
  const maturityPair=el('div','tqp-date-pair');maturityPair.append(fieldWrap('From',maturityFrom,'tqp-subfield'),fieldWrap('To',maturityTo,'tqp-subfield'));
  maturityBox.append(el('span','scope-label','Maturity date'),maturityPair);

  rangesGrid.append(refBox,tradeDateBox,deliveryBox,maturityBox);

  // 6. Preview output + validation error + actions
  const messageEl=el('p','tqp-message',undefined,'query-message');messageEl.hidden=true;messageEl.setAttribute('role','status');
  const previewBox=el('div','tqp-preview',undefined,'query-preview-box');previewBox.hidden=true;
  const footer=el('div','tqp-footer');
  const helpEl=el('p','field-help','All chosen filters are combined with AND; multiple selections within one field match any chosen value.');
  const actions=el('div','tqp-actions');
  const previewBtn=el('button','secondary','Preview matches','query-preview');previewBtn.type='button';
  const clearBtn=el('button','secondary','Clear filters','query-clear');clearBtn.type='button';
  const applyBtn=el('button','',o.applyLabel??'Apply filters','scope-apply');applyBtn.type='button';
  actions.append(previewBtn,clearBtn,applyBtn);
  footer.append(helpEl,actions);

  root.append(savedBar,saveForm,explicitBanner,scopeSection,filtersGrid,partyNotice,rangesGrid,messageEl,previewBox,footer);
  o.host.replaceChildren(root);

  let catalogData:TradeQueryCatalog|undefined;
  let savedQueries:SavedTradeQueryItem[]=[];
  let currentQuery:TradeQueryV1=emptyTradeQuery();
  let explicitTradeIds:string[]|undefined;
  let working=false;
  let catalogStamp='';
  let fallbackBooks:readonly ScopeBook[]=[];
  let generation=0;
  let catalogReq=0;
  let previewReq=0;

  const isBusy=()=>o.busy()||working;

  // Mount multi-select pickers after DOM attachment so labels convert cleanly.
  const scopePicker=setupBookScopePicker({books:booksSelect,portfolios:portfoliosSelect,busy:isBusy});
  const instrumentPicker=setupMultiSelect(instrumentSelect,{label:'Instrument types',all:()=>'All authorized instruments',busy:isBusy});
  const commodityPicker=setupMultiSelect(commoditySelect,{label:'Commodities',all:()=>'All commodities',busy:isBusy});
  const currencyPicker=setupMultiSelect(currencySelect,{label:'Currencies',all:()=>'All currencies',busy:isBusy});
  const legalEntityPicker=setupMultiSelect(legalEntitySelect,{label:'Legal entities',all:()=>'All legal entities',busy:isBusy});
  const counterpartyPicker=setupMultiSelect(counterpartySelect,{label:'Counterparties',all:()=>'All counterparties',busy:isBusy});
  const traderPicker=setupMultiSelect(traderSelect,{label:'Traders',all:()=>'All traders',busy:isBusy});
  const lifecyclePicker=setupMultiSelect(lifecycleSelect,{label:'Lifecycle status',all:()=>'All statuses',busy:isBusy});

  const selectedValues=(select:HTMLSelectElement)=>Array.from(select.selectedOptions,opt=>opt.value);
  const showMsg=(text:string|null,isError=false)=>{
    if(!text){messageEl.hidden=true;messageEl.textContent='';messageEl.dataset.error='false';return;}
    messageEl.hidden=false;messageEl.textContent=publicText(text);messageEl.dataset.error=String(isError);
  };

  function syncConditionalFields(){
    refListWrap.hidden=refOp.value!=='in';
    refRangeWrap.hidden=refOp.value!=='range';
    deliveryPair.hidden=!deliveryOp.value;
    const isExplicit=explicitTradeIds!==undefined;
    explicitBanner.hidden=!isExplicit;
    if(isExplicit){
      const n=explicitTradeIds!.length;
      explicitText.textContent=`Explicit trade list (${n} ${n===1?'trade':'trades'}). Filters are inactive while an explicit list is active.`;
    }
    filtersGrid.hidden=isExplicit;
    rangesGrid.hidden=isExplicit;
    partyNotice.hidden=isExplicit||!partyNotice.textContent;
  }

  function fillSelect(select:HTMLSelectElement,rows:{value:string;label:string;disabled?:boolean}[],selected:readonly string[],missingLabel:string){
    select.replaceChildren(
      ...rows.map(row=>{const opt=new Option(row.label,row.value,false,selected.includes(row.value));opt.disabled=!!row.disabled;return opt;}),
      ...selected.filter(v=>!rows.some(r=>r.value===v)).map(v=>{const opt=new Option(missingLabel,v,false,true);opt.disabled=true;return opt;}),
    );
  }

  function populateOptions(query:TradeQueryV1,preserveSelections=false){
    const pick=(select:HTMLSelectElement,fallback:readonly string[])=>preserveSelections&&select.options.length?selectedValues(select):fallback;
    const books:ScopeBook[]=catalogData
      ?catalogData.books.map(b=>({id:b.id,name:b.name,portfolio_id:b.portfolioId,portfolio:b.portfolio}))
      :[...fallbackBooks];
    const selectedBooks=pick(booksSelect,query.scope.bookIds);
    const selectedPortfolios=pick(portfoliosSelect,query.scope.portfolioIds);
    scopePicker.set(books,{bookIds:[...selectedBooks],portfolioIds:[...selectedPortfolios]});
    const f=query.filters;
    const selectedInstruments=pick(instrumentSelect,f?.instrumentTypes??[]);
    const selectedCommodities=pick(commoditySelect,f?.commodities?.codes??[]);
    const selectedCurrencies=pick(currencySelect,f?.currencies??[]);
    const selectedLegalEntities=pick(legalEntitySelect,f?.legalEntityIds??[]);
    const selectedCounterparties=pick(counterpartySelect,f?.counterpartyIds??[]);
    const selectedTraders=pick(traderSelect,f?.traderIds??[]);
    const selectedStatuses=pick(lifecycleSelect,f?.lifecycleStatuses??[]);
    fillSelect(instrumentSelect,(catalogData?.instrumentTypes??[]).map(t=>({value:t.code,label:t.available?t.label:`${t.label} · ${t.unavailableReason??'Unavailable'}`,disabled:!t.available})),selectedInstruments,'Unavailable instrument');
    fillSelect(commoditySelect,(catalogData?.commodities??[]).map(c=>({value:c.code,label:displayName(c.name)})),selectedCommodities,'Unavailable commodity');
    fillSelect(currencySelect,(catalogData?.currencies??[]).map(c=>({value:c.code,label:`${c.displayCode} · ${displayName(c.name)}`})),selectedCurrencies,'Unavailable currency');
    fillSelect(legalEntitySelect,(catalogData?.legalEntities??[]).map(x=>({value:x.id.toLowerCase(),label:displayName(x.name)})),selectedLegalEntities,'Unavailable legal entity');
    fillSelect(counterpartySelect,(catalogData?.counterparties??[]).map(x=>({value:x.id.toLowerCase(),label:displayName(x.name)})),selectedCounterparties,'Unavailable counterparty');
    fillSelect(traderSelect,(catalogData?.traders??[]).map(x=>({value:x.id.toLowerCase(),label:displayName(x.name)})),selectedTraders,'Unavailable trader');
    const statuses=catalogData?.lifecycleStatuses??lifecycleCodes.map(code=>({code,label:lifecycleLabels[code]}));
    fillSelect(lifecycleSelect,statuses.map(s=>({value:s.code,label:s.label})),selectedStatuses,'Unavailable status');

    const hasParties=!!catalogData&&(catalogData.legalEntities.length>0||catalogData.counterparties.length>0);
    legalEntityWrap.hidden=!!catalogData&&!hasParties&&!selectedLegalEntities.length;
    counterpartyWrap.hidden=!!catalogData&&!hasParties&&!selectedCounterparties.length;
    partyNotice.textContent=catalogData&&!hasParties?'Legal entity and counterparty filters are hidden because no visible parties are available under your current workspace access.':'';
    syncAllPickers();
  }

  function syncAllPickers(){
    scopePicker.sync();instrumentPicker.sync();commodityPicker.sync();currencyPicker.sync();
    legalEntityPicker.sync();counterpartyPicker.sync();traderPicker.sync();lifecyclePicker.sync();
  }

  function setQuery(query:TradeQueryV1){
    currentQuery=parseTradeQueryV1(query);
    explicitTradeIds=currentQuery.mode==='explicit_trades'?[...(currentQuery.tradeIds??[])]:undefined;
    populateOptions(currentQuery,false);
    const f=currentQuery.filters;
    commodityOp.value=f?.commodities?.op??'any_in';
    if(f?.tradeReferences?.op==='in'){
      refOp.value='in';refList.value=f.tradeReferences.values.map(formatTradeReference).join(', ');refFrom.value='';refTo.value='';
    }else if(f?.tradeReferences?.op==='range'){
      refOp.value='range';refFrom.value=formatTradeReference(f.tradeReferences.from);refTo.value=formatTradeReference(f.tradeReferences.to);refList.value='';
    }else{
      refOp.value='';refList.value='';refFrom.value='';refTo.value='';
    }
    tradeDateFrom.value=f?.tradeDate?.from??'';
    tradeDateTo.value=f?.tradeDate?.to??'';
    if(f?.deliveryWindow){
      deliveryOp.value=f.deliveryWindow.op;deliveryFrom.value=f.deliveryWindow.from;deliveryTo.value=f.deliveryWindow.to;
    }else{
      deliveryOp.value='';deliveryFrom.value='';deliveryTo.value='';
    }
    maturityFrom.value=f?.maturityWindow?.from??'';
    maturityTo.value=f?.maturityWindow?.to??'';
    syncConditionalFields();
    sync();
  }

  function readDraft():TradeQueryV1{
    const scope:TradeQueryScope={
      portfolioIds:portfoliosSelect.options.length?selectedValues(portfoliosSelect):[...currentQuery.scope.portfolioIds],
      bookIds:booksSelect.options.length?selectedValues(booksSelect):[...currentQuery.scope.bookIds],
    };
    if(explicitTradeIds!==undefined){
      return parseTradeQueryV1({version:1,mode:'explicit_trades',scope,tradeIds:explicitTradeIds});
    }
    const filters:TradeQueryFilters={};
    const inst=selectedValues(instrumentSelect);if(inst.length)filters.instrumentTypes=inst;
    const les=selectedValues(legalEntitySelect);if(les.length)filters.legalEntityIds=les;
    const cps=selectedValues(counterpartySelect);if(cps.length)filters.counterpartyIds=cps;
    const trs=selectedValues(traderSelect);if(trs.length)filters.traderIds=trs;
    const comms=selectedValues(commoditySelect);if(comms.length)filters.commodities={op:commodityOp.value as CommodityMatchOp,codes:comms};
    const curs=selectedValues(currencySelect);if(curs.length)filters.currencies=curs;
    if(refOp.value==='in'){
      const values=parseTradeReferenceInput(refList.value);
      if(!values.length)throw Error('Enter at least one Trade ID, or set Trade ID filter to Any Trade ID.');
      filters.tradeReferences={op:'in',values};
    }else if(refOp.value==='range'){
      if(!refFrom.value.trim()||!refTo.value.trim())throw Error('Enter both From ID and To ID for a Trade ID range.');
      filters.tradeReferences={op:'range',from:parseSingleTradeReference(refFrom.value),to:parseSingleTradeReference(refTo.value)};
    }
    if(tradeDateFrom.value||tradeDateTo.value)filters.tradeDate={...(tradeDateFrom.value?{from:tradeDateFrom.value}:{}),...(tradeDateTo.value?{to:tradeDateTo.value}:{})};
    if(deliveryOp.value){
      if(!deliveryFrom.value||!deliveryTo.value)throw Error('Enter both start and end dates for the delivery window filter.');
      filters.deliveryWindow={op:deliveryOp.value as DeliveryWindowOp,from:deliveryFrom.value,to:deliveryTo.value};
    }
    if(maturityFrom.value||maturityTo.value)filters.maturityWindow={...(maturityFrom.value?{from:maturityFrom.value}:{}),...(maturityTo.value?{to:maturityTo.value}:{})};
    const statuses=selectedValues(lifecycleSelect) as LifecycleStatusCode[];if(statuses.length)filters.lifecycleStatuses=statuses;
    return parseTradeQueryV1(Object.keys(filters).length?{version:1,mode:'query',scope,filters}:{version:1,mode:'query',scope});
  }

  function populateSavedSelect(keepId?:string){
    const chosen=keepId??savedSelect.value;
    savedSelect.replaceChildren(new Option('Saved queries · none chosen',''),...savedQueries.map(item=>{
      const suffix=item.unavailableSelectors.length?' · unavailable under current access':'';
      return new Option(`${item.name}${suffix}`,item.id,false,item.id===chosen);
    }));
    sync();
  }

  async function loadCatalog(force=false){
    const ctx=o.readContext();
    const stamp=ctx?JSON.stringify(ctx):'';
    if(!force&&catalogData&&stamp===catalogStamp)return;
    const gen=generation,req=++catalogReq;
    const savedPromise=o.api<SavedTradeQueryCatalog>('trading/queries/catalog').then(res=>{
      if(gen!==generation||req!==catalogReq)return;
      savedQueries=res.queries??[];populateSavedSelect();
    }).catch(()=>{/* Keep existing saved list on transient failure. */});
    if(ctx){
      const cat=await o.api<TradeQueryCatalog>('trading/query/catalog',{context:ctx});
      if(gen!==generation||req!==catalogReq)return;
      catalogData=cat;catalogStamp=stamp;
      populateOptions(currentQuery,true);
    }
    await savedPromise;
    if(gen!==generation||req!==catalogReq)return;
    sync();
  }

  function renderPreview(result:TradeQueryPreviewResponse){
    previewBox.hidden=false;
    const head=el('div','tqp-preview-head');
    const summary=el('strong','',`${result.totalTrades} ${result.totalTrades===1?'matching trade':'matching trades'}`);
    const byProd=Object.entries(result.byProduct).map(([code,n])=>`${catalogData?.instrumentTypes.find(t=>t.code===code)?.label??friendly(code)}: ${n}`).join(' · ');
    head.append(summary);
    if(byProd)head.append(el('span','tqp-preview-counts',byProd));
    const nodes:HTMLElement[]=[head];
    const omittedText=formatOmittedProductsNotice(result.omittedProducts);
    if(omittedText){const warn=el('p','tqp-omitted-notice',omittedText);nodes.push(warn);}
    if(result.trades.length){
      const tableWrap=el('div','tqp-preview-table-wrap');
      const table=el('table','tqp-preview-table');
      const thead=document.createElement('thead'),hr=document.createElement('tr');
      for(const col of ['Trade ID','Book','Instrument','Counterparty','Delivery','Status'])hr.append(el('th','',col));
      thead.append(hr);
      const tbody=document.createElement('tbody');
      for(const row of result.trades){
        const tr=document.createElement('tr');
        const delivery=row.deliveryFrom&&row.deliveryTo?`${row.deliveryFrom} to ${row.deliveryTo}`:row.deliveryFrom??row.deliveryTo??'—';
        const status=lifecycleLabels[row.lifecycleStatus as LifecycleStatusCode]??publicText(row.lifecycleStatus);
        for(const cell of [row.tradeReference,displayName(row.book),publicText(row.productLabel),row.counterparty?displayName(row.counterparty):'—',delivery,status])tr.append(el('td','',cell));
        tbody.append(tr);
      }
      table.append(thead,tbody);tableWrap.append(table);nodes.push(tableWrap);
      if(result.nextOffset!==null)nodes.push(el('p','field-help',`Showing first ${result.trades.length} of ${result.totalTrades} matching trades.`));
    }else{
      nodes.push(el('p','field-help','No visible trades match this query under the current market context.'));
    }
    previewBox.replaceChildren(...nodes);
  }

  function renderChips(query:TradeQueryV1,coverage?:TradeQueryCoverage|null){
    if(!o.chipsHost)return;
    const chips=summarizeTradeQueryChips(query,catalogData);
    const omittedText=formatOmittedProductsNotice(coverage?.omittedProducts);
    if(!chips.length&&!omittedText){o.chipsHost.hidden=true;o.chipsHost.replaceChildren();return;}
    o.chipsHost.hidden=false;
    const nodes:HTMLElement[]=[];
    if(chips.length){
      const row=el('div','tqp-active-chips');
      row.append(el('span','tqp-active-label','Trade query:'));
      for(const chip of chips){
        const pill=el('span','tqp-chip');
        pill.append(el('span','',`${chip.label}: ${chip.value}`));
        const remove=el('button','tqp-chip-remove','×');
        remove.type='button';remove.setAttribute('aria-label',`Remove ${chip.label}: ${chip.value}`);
        remove.disabled=isBusy();
        remove.onclick=()=>{if(isBusy())return;o.onApply(removeTradeQueryChip(query,chip));};
        pill.append(remove);row.append(pill);
      }
      if(chips.length>1){
        const clearAll=el('button','tqp-chip-clear','Clear query');clearAll.type='button';clearAll.disabled=isBusy();
        clearAll.onclick=()=>{if(isBusy())return;o.onApply(emptyTradeQuery());};
        row.append(clearAll);
      }
      nodes.push(row);
    }
    if(omittedText){
      const notice=el('p','tqp-omitted-banner',omittedText);notice.setAttribute('role','status');
      nodes.push(notice);
    }
    o.chipsHost.replaceChildren(...nodes);
  }

  function sync(){
    const disabled=isBusy();
    const readOnly=o.readOnlySaved?.()??false;
    if(readOnly)saveForm.hidden=true;
    for(const control of [savedSelect,savedLoad,savedReload,commodityOp,refOp,refList,refFrom,refTo,tradeDateFrom,tradeDateTo,deliveryOp,deliveryFrom,deliveryTo,maturityFrom,maturityTo,explicitSwitch,previewBtn,clearBtn,applyBtn])control.disabled=disabled;
    const chosen=savedQueries.find(q=>q.id===savedSelect.value);
    savedLoad.disabled=disabled||!chosen;
    savedSaveToggle.disabled=disabled||readOnly;
    savedDelete.disabled=disabled||readOnly||!chosen;
    saveName.disabled=saveDesc.disabled=saveCreateBtn.disabled=disabled||readOnly;
    saveCancelBtn.disabled=disabled;
    saveUpdateBtn.disabled=disabled||readOnly||!chosen;
    saveNote.textContent=readOnly?'Return to working data to save or delete saved queries.':'Saved queries are stored on your account and can be reused on Blotter and Risk views.';
    syncAllPickers();
  }

  async function runLocal(work:()=>Promise<void>){
    if(isBusy())return;
    const gen=generation;
    working=true;showMsg(null);sync();
    try{await work();}
    catch(error){
      if(gen!==generation)return;
      const msg=error instanceof Error?error.message:'Trade query action failed.';
      showMsg(msg,true);o.onError?.(error);
    }finally{working=false;sync();}
  }

  refOp.onchange=syncConditionalFields;
  deliveryOp.onchange=syncConditionalFields;
  explicitSwitch.onclick=()=>{explicitTradeIds=undefined;syncConditionalFields();showMsg('Switched to dynamic query filters. Click Apply to update.');};

  savedSelect.onchange=()=>{
    const chosen=savedQueries.find(q=>q.id===savedSelect.value);
    if(chosen){saveName.value=chosen.name;saveDesc.value=chosen.definition.description??'';}
    sync();
  };
  savedLoad.onclick=()=>{
    const chosen=savedQueries.find(q=>q.id===savedSelect.value);if(!chosen)return;
    if(chosen.unavailableSelectors.length){
      showMsg(`Saved query "${chosen.name}" includes unavailable choices: ${chosen.unavailableSelectors.map(u=>u.reason).join('; ')}`,true);
      return;
    }
    try{
      const parsed=parseTradeQueryV1(chosen.definition.query);
      setQuery(parsed);previewBox.hidden=true;
      showMsg(`Loaded saved query "${chosen.name}". Click ${o.applyLabel??'Apply filters'} to run it.`);
    }catch(error){showMsg(error instanceof Error?error.message:'Saved query could not be read.',true);}
  };
  savedSaveToggle.onclick=()=>{
    if(o.readOnlySaved?.()){sync();return;}
    saveForm.hidden=!saveForm.hidden;
    if(!saveForm.hidden){
      const chosen=savedQueries.find(q=>q.id===savedSelect.value);
      if(chosen){saveName.value=chosen.name;saveDesc.value=chosen.definition.description??'';}
      saveName.focus();
    }
    sync();
  };
  saveCancelBtn.onclick=()=>{saveForm.hidden=true;sync();};

  async function saveQuery(updateExisting:boolean){
    await runLocal(async()=>{
      if(o.readOnlySaved?.())throw Error('Return to working data to save or delete saved queries.');
      const gen=generation;
      const draft=readDraft();
      const name=saveName.value.trim();
      if(!name)throw Error('Enter a name for the saved query.');
      const chosen=updateExisting?savedQueries.find(q=>q.id===savedSelect.value):undefined;
      if(updateExisting&&!chosen)throw Error('Choose a saved query to update.');
      const desc=saveDesc.value.trim();
      const definition={version:1 as const,name,...(desc?{description:desc}:{}),query:draft};
      const saved=await o.api<{id:string;version:string;name:string}>('trading/queries/save',{
        requestId:crypto.randomUUID(),
        ...(chosen?{id:chosen.id,expectedVersion:chosen.version}:{}),
        definition,
      });
      if(gen!==generation)return;
      const refreshed=await o.api<SavedTradeQueryCatalog>('trading/queries/catalog');
      if(gen!==generation)return;
      savedQueries=refreshed.queries??[];populateSavedSelect(saved.id);
      saveForm.hidden=true;
      showMsg(`Saved query "${saved.name}" to your account.`);
      o.onStatus?.(`Saved query "${saved.name}".`);
    });
  }
  saveCreateBtn.onclick=()=>void saveQuery(false);
  saveUpdateBtn.onclick=()=>void saveQuery(true);
  savedDelete.onclick=()=>void runLocal(async()=>{
    if(o.readOnlySaved?.())throw Error('Return to working data to save or delete saved queries.');
    const gen=generation;
    const chosen=savedQueries.find(q=>q.id===savedSelect.value);
    if(!chosen)throw Error('Choose a saved query to delete.');
    await o.api('trading/queries/delete',{requestId:crypto.randomUUID(),id:chosen.id,expectedVersion:chosen.version});
    if(gen!==generation)return;
    const refreshed=await o.api<SavedTradeQueryCatalog>('trading/queries/catalog');
    if(gen!==generation)return;
    savedQueries=refreshed.queries??[];populateSavedSelect('');
    saveName.value='';saveDesc.value='';saveForm.hidden=true;
    showMsg(`Deleted saved query "${chosen.name}".`);
    o.onStatus?.(`Deleted saved query "${chosen.name}".`);
  });
  savedReload.onclick=()=>void runLocal(async()=>{
    const gen=generation;
    await loadCatalog(true);
    if(gen!==generation)return;
    showMsg('Reloaded trade query catalog and saved queries.');
  });

  previewBtn.onclick=()=>void runLocal(async()=>{
    const gen=generation,req=++previewReq;
    const ctx=o.readContext();
    if(!ctx)throw Error('Choose a market date before previewing matches.');
    const draft=readDraft();
    const result=await o.api<TradeQueryPreviewResponse>('trading/query/preview',{context:ctx,query:draft,offset:0,limit:25});
    if(gen!==generation||req!==previewReq)return;
    renderPreview(result);
  });

  clearBtn.onclick=()=>{
    explicitTradeIds=undefined;
    setQuery(emptyTradeQuery());
    previewBox.hidden=true;
    showMsg('Cleared draft filters. Click Apply to reload all authorized trades.');
  };

  applyBtn.onclick=()=>{
    if(isBusy())return;
    showMsg(null);
    try{
      const draft=readDraft();
      currentQuery=draft;
      o.onApply(draft);
    }catch(error){
      showMsg(error instanceof Error?error.message:'Check the query fields above.',true);
    }
  };

  setQuery(emptyTradeQuery());
  return {
    element:root,
    setQuery,
    readDraft,
    setBooksFallback(books:readonly ScopeBook[]){
      fallbackBooks=books;
      if(!catalogData)scopePicker.set(books,{bookIds:[...currentQuery.scope.bookIds],portfolioIds:[...currentQuery.scope.portfolioIds]});
    },
    loadCatalog,
    renderChips,
    sync,
    catalog:()=>catalogData,
    reset(){
      generation++;catalogReq++;previewReq++;
      catalogData=undefined;catalogStamp='';savedQueries=[];fallbackBooks=[];
      saveForm.hidden=true;previewBox.hidden=true;showMsg(null);populateSavedSelect('');
    },
  };
}
