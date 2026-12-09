import {
 explicitTradesQuery,
 formatTradeQuerySummary,
 isWholeBookScope,
 parseTradeQueryV1,
 sameTradeQuery,
 wholeScopeTradeQuery,
 type TradeQueryCatalog,
 type TradeQueryCoverage,
 type TradeQueryV1,
} from './trade-query-picker.js';

/**
 * Captured Risk scope identity (D580 Phase 3).
 * Post-cutover scopes carry canonical `query` (`trade_query_v1`), plus optional server digests/book projections.
 * Pre-cutover retained jobs (D541 read-only replay) carry `bookIds`, `portfolioIds`, and optional `tradeIds`.
 */
export type RiskScope={
 query?:TradeQueryV1|null;
 predicateDigest?:string|null;
 resolvedSetSha256?:string|null;
 isWholeBookScope?:boolean;
 bookIds?:readonly string[];
 portfolioIds?:readonly string[];
 tradeIds?:readonly string[]|null;
};

const sameIds=(a:readonly string[],b:readonly string[])=>{
 const x=[...a].map(id=>id.toLowerCase()).sort(),y=[...b].map(id=>id.toLowerCase()).sort();
 return x.length===y.length&&x.every((id,i)=>id===y[i]);
};

export function sameTradeSelection(a:readonly string[]|null|undefined,b:readonly string[]|null|undefined):boolean{
 if(a==null||b==null)return a==null&&b==null;
 return a.length>0&&b.length>0&&sameIds(a,b);
}

/** Normalize a post-cutover or pre-cutover RiskScope into its canonical TradeQueryV1 predicate. */
export function riskScopeQuery(scope:RiskScope):TradeQueryV1{
 if(scope.query)return parseTradeQueryV1(scope.query);
 const bookIds=scope.bookIds??[],portfolioIds=scope.portfolioIds??[];
 if(scope.tradeIds&&scope.tradeIds.length>0)return explicitTradesQuery(bookIds,portfolioIds,scope.tradeIds);
 return wholeScopeTradeQuery(bookIds,portfolioIds);
}

export function sameRiskScope(a:RiskScope,b:RiskScope):boolean{
 if(a.query||b.query){
  try{return sameTradeQuery(riskScopeQuery(a),riskScopeQuery(b));}
  catch{return false;}
 }
 return sameIds(a.bookIds??[],b.bookIds??[])&&sameIds(a.portfolioIds??[],b.portfolioIds??[])&&sameTradeSelection(a.tradeIds,b.tradeIds);
}

/** Verify a report's resolved trade set and coverage match its owning run or history scope (post-cutover or pre-cutover). */
export function reportMatchesRiskScope(
 report:{tradeIds?:readonly string[]|null;queryCoverage?:TradeQueryCoverage|null},
 scope:RiskScope|undefined,
):boolean{
 if(!scope)return true;
 if(scope.query){
  let q:TradeQueryV1;
  try{q=parseTradeQueryV1(scope.query);}catch{return false;}
  const whole=isWholeBookScope(q);
  if(report.queryCoverage){
   if(scope.predicateDigest&&report.queryCoverage.predicateDigest!==scope.predicateDigest)return false;
   if(scope.resolvedSetSha256&&report.queryCoverage.resolvedSetSha256!==scope.resolvedSetSha256)return false;
   if(report.queryCoverage.isWholeBookScope!==whole)return false;
  }
  if(whole)return report.tradeIds==null;
  if(q.mode==='explicit_trades')return sameTradeSelection(report.tradeIds,q.tradeIds);
  return Array.isArray(report.tradeIds)&&report.tradeIds.length>0;
 }
 return sameTradeSelection(report.tradeIds,scope.tradeIds);
}

// The scope bar's one line: an empty selection stated as what it means.
export function riskScopeSummary(scope:{portfolios:readonly string[];books:readonly string[];trades:number|null}):string{
 const named=(names:readonly string[],all:string,plural:string)=>names.length===0?all:names.length===1?names[0]:`${names.length} ${plural}`;
 const trades=scope.trades===null?'All trades in these books':scope.trades===0?'No trades chosen':scope.trades===1?'1 trade':`${scope.trades} trades`;
 return [named(scope.portfolios,'All portfolios','portfolios'),named(scope.books,'All readable books','books'),trades].join(' · ');
}

/** Plain practitioner summary of a captured Risk scope (supports both post-cutover TradeQueryV1 and pre-cutover jobs). */
export function formatCapturedScope(scope:RiskScope,catalog?:Partial<TradeQueryCatalog>):string{
 if(scope.query){
  try{return formatTradeQuerySummary(parseTradeQueryV1(scope.query),catalog);}
  catch{return 'Captured trade query';}
 }
 const portfolios=scope.portfolioIds??[],books=scope.bookIds??[];
 return `${portfolios.length?`${portfolios.length} selected portfolio filter${portfolios.length===1?'':'s'}`:'no portfolio filter'} · ${books.length?`${books.length} selected book filter${books.length===1?'':'s'}`:'all readable books at submission'} · ${scope.tradeIds==null?'all trades in those books':`${scope.tradeIds.length} selected trade${scope.tradeIds.length===1?'':'s'}`}`;
}

/**
 * The scope the Blotter's risk report asks for: the active TradeQueryV1 on screen,
 * narrowed to an explicit single-trade query when the person asked for one trade's risk.
 * No 256-trade client bridge: filtered dynamic queries pass straight through to Risk as TradeQueryV1.
 */
export function blotterRiskScope(
 context:Record<string,unknown>,
 view:{tradeQuery:TradeQueryV1},
 trade:{tradeId:string;reference:string}|null,
 held:(tradeId:string)=>boolean,
){
 // A trade the read on screen no longer holds is refused by name: its books are never asked for in its place.
 if(trade&&!held(trade.tradeId))throw Error(`Trade ${trade.reference} is no longer among the positions on screen. Choose Run risk to set up risk for the books on screen.`);
 const {bookIds,portfolioIds}=view.tradeQuery.scope;
 if(trade)return {context:{...context},query:explicitTradesQuery(bookIds,portfolioIds,[trade.tradeId])};
 return {context:{...context},query:parseTradeQueryV1(view.tradeQuery)};
}

function effectiveScopedTradeIds(scope:RiskScope|undefined,reportTradeIds?:readonly string[]|null):readonly string[]|null{
 if(reportTradeIds!=null)return reportTradeIds;
 if(scope?.query){
  if(scope.query.mode==='explicit_trades'&&scope.query.tradeIds?.length)return scope.query.tradeIds;
  return null;
 }
 return scope?.tradeIds??null;
}

/** Whether a run's scope names trades (or a filtered query) and this one is not among them: such a position is not in the run, which is not the same as unvalued. */
export const outsideRunScope=(scope:RiskScope|undefined,tradeId:string,reportTradeIds?:readonly string[]|null):boolean=>{
 const ids=effectiveScopedTradeIds(scope,reportTradeIds);
 return ids!=null&&!ids.some(id=>id.toLowerCase()===tradeId.toLowerCase());
};

/** What a run that names trades or a filtered trade query says it covers; nothing for a run of whole books. `reference` names a trade the page can name. */
export function tradeScopeNote(scope:RiskScope|undefined,reference:(tradeId:string)=>string|undefined,reportTradeIds?:readonly string[]|null):string|null{
 if(scope?.query&&scope.query.mode==='query'&&!isWholeBookScope(scope.query)){
  const count=reportTradeIds?.length;
  return `This run covers the active trade query${count!==undefined?` (${count} matched ${count===1?'trade':'trades'})`:''} only; no other position is in it.`;
 }
 const ids=effectiveScopedTradeIds(scope,reportTradeIds);
 if(ids==null)return null;
 const named=ids.length===1?reference(ids[0]):undefined;
 return `This run covers ${named?`trade ${named}`:ids.length===1?'one chosen trade':`${ids.length} chosen trades`} only; no other position is in it.`;
}

/** What the page says when what risk is set up for changes and that takes a run off the desk; nothing when the desk held none. */
export const scopeChangeNotice=(hadRun:boolean,trade:{reference:string}|null):string|null=>
 hadRun?`The risk run on the desk was cleared: risk is now set up for ${trade?`trade ${trade.reference} only`:'the trade query on screen'}.`:null;
