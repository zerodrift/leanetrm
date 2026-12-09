import {test} from 'node:test';
import assert from 'node:assert/strict';
import {blotterRiskScope,formatCapturedScope,outsideRunScope,reportMatchesRiskScope,sameRiskScope,scopeChangeNotice,tradeScopeNote} from '../dist/risk-scope.js';

const b1='11111111-1111-1111-1111-111111111111';
const p1='22222222-2222-2222-2222-222222222222';
const t1='33333333-3333-3333-3333-333333333333';
const t2='44444444-4444-4444-4444-444444444444';
const t9='99999999-9999-9999-9999-999999999999';
const view={tradeQuery:{version:1,mode:'query',scope:{bookIds:[b1],portfolioIds:[p1]}}},context={snapshotId:'s',knowledgeMode:'current'};

test('the Blotter passes its canonical TradeQueryV1 straight to Risk, and narrows to explicit_trades only when one trade is requested',()=>{
  const held=()=>true,desk=blotterRiskScope(context,view,null,held),one=blotterRiskScope(context,view,{tradeId:t1,reference:'TRD-7'},held);
  assert.deepEqual(desk,{context,query:{version:1,mode:'query',scope:{portfolioIds:[p1],bookIds:[b1]}}});
  assert.deepEqual(one,{context,query:{version:1,mode:'explicit_trades',scope:{portfolioIds:[p1],bookIds:[b1]},tradeIds:[t1]}});
  assert.notEqual(desk.context,context,'the scope is its own copy');
  assert.equal(sameRiskScope(desk,one),false,'a run for one trade is not the run for its books');
});

test('a filtered Blotter TradeQuery passes directly to Risk as TradeQueryV1 with no 256-trade client bridge',()=>{
  const filtered={tradeQuery:{version:1,mode:'query',scope:{bookIds:[b1],portfolioIds:[p1]},filters:{currencies:['usd'],commodities:{op:'all_in',codes:['ng','power']}}}};
  const scoped=blotterRiskScope(context,filtered,null,()=>true);
  assert.deepEqual(scoped,{context,query:{version:1,mode:'query',scope:{portfolioIds:[p1],bookIds:[b1]},filters:{commodities:{op:'all_in',codes:['ng','power']},currencies:['usd']}}});
  assert.equal(sameRiskScope(scoped,blotterRiskScope(context,view,null,()=>true)),false);
});

test('reportMatchesRiskScope validates post-cutover TradeQueryV1 digests and flags as well as pre-cutover retained jobs',()=>{
  const filteredQuery={version:1,mode:'query',scope:{portfolioIds:[],bookIds:[b1]},filters:{currencies:['usd']}};
  const scope={query:filteredQuery,predicateDigest:'a'.repeat(64),resolvedSetSha256:'b'.repeat(64)};
  const validCoverage={predicateDigest:'a'.repeat(64),resolvedSetSha256:'b'.repeat(64),isWholeBookScope:false,totalMatchedTrades:2,byProduct:{future:2},omittedProducts:[]};
  assert.equal(reportMatchesRiskScope({tradeIds:[t1,t2],queryCoverage:validCoverage},scope),true);
  assert.equal(reportMatchesRiskScope({tradeIds:null,queryCoverage:validCoverage},scope),false,'filtered query cannot match a whole-book null tradeIds report');
  assert.equal(reportMatchesRiskScope({tradeIds:[t1,t2],queryCoverage:{...validCoverage,predicateDigest:'c'.repeat(64)}},scope),false,'mismatched predicateDigest must fail');
  assert.equal(reportMatchesRiskScope({tradeIds:[t1,t2],queryCoverage:{...validCoverage,resolvedSetSha256:'d'.repeat(64)}},scope),false,'mismatched resolvedSetSha256 must fail');
  assert.equal(reportMatchesRiskScope({tradeIds:[t1,t2],queryCoverage:{...validCoverage,isWholeBookScope:true}},scope),false,'mismatched isWholeBookScope must fail');
  const wholeScope={query:{version:1,mode:'query',scope:{portfolioIds:[],bookIds:[b1]}}};
  assert.equal(reportMatchesRiskScope({tradeIds:null},wholeScope),true);
  assert.equal(reportMatchesRiskScope({tradeIds:[t1]},wholeScope),false);
  const explicitScope={query:{version:1,mode:'explicit_trades',scope:{portfolioIds:[],bookIds:[b1]},tradeIds:[t1]}};
  assert.equal(reportMatchesRiskScope({tradeIds:[t1]},explicitScope),true);
  assert.equal(reportMatchesRiskScope({tradeIds:[t2]},explicitScope),false);
  // Pre-cutover D541 retained job compatibility
  assert.equal(reportMatchesRiskScope({tradeIds:[t1]},{bookIds:[b1],portfolioIds:[],tradeIds:[t1]}),true);
  assert.equal(reportMatchesRiskScope({tradeIds:[t2]},{bookIds:[b1],portfolioIds:[],tradeIds:[t1]}),false);
});

test('formatCapturedScope renders both post-cutover TradeQueryV1 and pre-cutover retained job scopes in plain language',()=>{
  const post=formatCapturedScope({query:{version:1,mode:'query',scope:{portfolioIds:[],bookIds:[]},filters:{currencies:['usd']}}});
  assert.match(post,/USD|Currencies/i);
  const pre=formatCapturedScope({bookIds:[b1],portfolioIds:[],tradeIds:[t1]});
  assert.match(pre,/1 selected book filter.*1 selected trade/);
});

test('a position is outside a run only when the run names trades or resolved filtered trade IDs and not this one',()=>{
  assert.equal(outsideRunScope({tradeIds:[t1]},t2),true);
  assert.equal(outsideRunScope({tradeIds:[t1]},t1),false);
  assert.equal(outsideRunScope({query:{version:1,mode:'query',scope:{portfolioIds:[],bookIds:[b1]},filters:{currencies:['usd']}}},t2,[t1]),true);
  assert.equal(outsideRunScope({query:{version:1,mode:'query',scope:{portfolioIds:[],bookIds:[b1]},filters:{currencies:['usd']}}},t1,[t1]),false);
  for(const whole of [undefined,{},{tradeIds:null}])assert.equal(outsideRunScope(whole,t2),false);
});

test('a run that names trades or a filtered query says what it covers, by the trade\'s reference where the page knows it',()=>{
  const reference=id=>id===t1?'TRD-7':undefined;
  assert.equal(tradeScopeNote({tradeIds:[t1]},reference),'This run covers trade TRD-7 only; no other position is in it.');
  assert.equal(tradeScopeNote({tradeIds:[t9]},reference),'This run covers one chosen trade only; no other position is in it.');
  assert.equal(tradeScopeNote({tradeIds:[t1,t2]},reference),'This run covers 2 chosen trades only; no other position is in it.');
  assert.equal(tradeScopeNote({query:{version:1,mode:'query',scope:{portfolioIds:[],bookIds:[b1]},filters:{currencies:['usd']}}},reference,[t1,t2]),'This run covers the active trade query (2 matched trades) only; no other position is in it.');
  for(const whole of [undefined,{},{tradeIds:null}])assert.equal(tradeScopeNote(whole,reference),null);
});

test('a trade that is no longer among the positions on screen is refused by name, never widened to its books',()=>{
  assert.throws(()=>blotterRiskScope(context,view,{tradeId:t1,reference:'TRD-7'},id=>id!==t1),/Trade TRD-7 is no longer among the positions on screen\. Choose Run risk to set up risk for the books on screen\./);
});

test('changing what risk is set up for says so when it takes a run off the desk, and says nothing when there was none',()=>{
  assert.equal(scopeChangeNotice(true,{reference:'TRD-7'}),'The risk run on the desk was cleared: risk is now set up for trade TRD-7 only.');
  assert.equal(scopeChangeNotice(true,null),'The risk run on the desk was cleared: risk is now set up for the trade query on screen.');
  assert.equal(scopeChangeNotice(false,{reference:'TRD-7'}),null);
});
