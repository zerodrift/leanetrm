import test from 'node:test';
import assert from 'node:assert/strict';
import {positionQuery,dashboardPositionPage,readDashboardDelivery} from '../dist/dashboard-data.js';
import {attachReadReferences,readReferenceHeaders} from '../dist/read-references.js';
const contextId='c1000000-0000-4000-8000-000000000001';
const market={snapshotId:'selected-close',navigation:{context:null}};
const fact={tradeId:'trade',bindingId:'binding',revision:2,tradeReference:'TR-000001',bookId:'book',book:'Synthetic',instrumentType:'physical_gas',marketLabel:'Gas',deliveryFrom:'2020-12-01',deliveryTo:'2021-01-01',bookedQuantity:'1',bookedUnit:'unit'};
const first=attachReadReferences({context:{contextId,effectiveOn:'2020-12-18',knownAt:'2020-12-19T00:00:00Z'},asOf:'2020-12-18T16:00:00Z',positions:[fact],total:2,nextOffset:1},{[contextId]:'certificate'});
test('paging pins the first response knowledge and proof, keeping the selected financial close',()=>{
 const query=positionQuery(market,1,first,'gas');
 assert.equal(query.context.snapshotId,'selected-close');assert.equal(query.context.knowledgeMode,'retained');assert.equal(query.context.contextId,contextId);
 assert.deepEqual(JSON.parse(readReferenceHeaders(query)['X-OpenETRM-Read-References']),{[contextId]:'certificate'});
 assert.equal(query.desk,'gas');assert.equal(query.limit,12);assert.deepEqual(query.bookIds,[]);
 const trading=positionQuery(market,0);
 assert.deepEqual(trading.query,{version:1,mode:'query',scope:{portfolioIds:[],bookIds:[]}});
 assert.equal('bookIds' in trading,false);
});
test('changed pages cannot be mixed with an earlier total or cutoff',()=>{
 const next={...first,positions:[{...fact,tradeId:'next'}],nextOffset:null};
 assert.equal(dashboardPositionPage(next,1,first).total,2);
 for(const bad of [{...next,context:{...next.context,knownAt:'2020-12-20T00:00:00Z'}},{...next,asOf:'2020-12-19T16:00:00Z'},{...next,total:3,nextOffset:2}])assert.throws(()=>dashboardPositionPage(bad,1,first));
});
test('gas delivery reads preserve retained knowledge and select the native gas contract explicitly',async()=>{
 let sent;const delivery={version:'physical_delivery_view_v1',tradeId:'trade',bindingId:'binding',revision:2,periodLabel:'Gas day',selectionPolicy:'operational_projection_v1',tracks:[],attributes:[],capabilities:[],rows:[]};
 const result=await readDashboardDelivery(async(path,body)=>{sent={path,body};return {delivery};},market,first,fact);
 assert.equal(result,delivery);assert.equal(sent.path,'gas/quantities/read');assert.equal(sent.body.context.convention,'physical_gas_fixed_quantity_v4');assert.equal(sent.body.context.contextId,contextId);assert.equal(sent.body.selectionPolicy,'operational_projection_v1');
 assert.ok(readReferenceHeaders(sent.body)['X-OpenETRM-Read-References']);
 await assert.rejects(readDashboardDelivery(async()=>({delivery:{...delivery,revision:3}}),market,first,fact),/does not match/);
});
