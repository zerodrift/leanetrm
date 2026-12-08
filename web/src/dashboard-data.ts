import {cloneRead,retainedKnowledge} from './read-references.js';
import {readPositionFactsPage,type PositionFact,type PositionFacts} from './position-facts.js';
import {readPhysicalDelivery,type PhysicalDeliveryView} from './physical-delivery.js';
import type {DashboardMarket} from './dashboard-levels.js';
import {emptyTradeQuery} from './trade-query-picker.js';

export type DashboardApi=<T>(path:string,body?:unknown)=>Promise<T>;
export const dashboardPageSize=12;
export function dashboardReadContext(market:DashboardMarket){
 return {snapshotId:market.snapshotId,convention:'trading_workspace_v1',knowledgeMode:'current',...(market.navigation.context?retainedKnowledge(market.navigation.context):{})};
}
/** Subsequent pages and details retain the first page's knowledge, including its transport proof. */
export function positionQuery(market:DashboardMarket,offset:number,first?:PositionFacts,desk?:'gas'|'crude'|'lng'){
 const context={...dashboardReadContext(market),...(first?retainedKnowledge(first.context):{})};
 return desk?{context,bookIds:[],portfolioIds:[],offset,limit:dashboardPageSize,desk}:{context,query:emptyTradeQuery(),offset,limit:dashboardPageSize};
}
export function dashboardPositionPage(value:unknown,offset:number,first?:PositionFacts){
 const next=readPositionFactsPage(value,dashboardPageSize,offset);
 if(first&&(next.context.contextId!==first.context.contextId||next.context.effectiveOn!==first.context.effectiveOn||next.context.knownAt!==first.context.knownAt||next.asOf!==first.asOf||next.total!==first.total))
  throw Error('The trade selection changed. Reload this widget before continuing.');
 return next;
}
export async function readDashboardDelivery(api:DashboardApi,market:DashboardMarket,page:PositionFacts,position:PositionFact):Promise<PhysicalDeliveryView>{
 const context=cloneRead(positionQuery(market,0,page).context);
 let data:{delivery:unknown};
 if(position.instrumentType==='physical_gas')data=await api('gas/quantities/read',{context:{...context,convention:'physical_gas_fixed_quantity_v4'},tradeId:position.tradeId,bindingId:position.bindingId,selectionPolicy:'operational_projection_v1',includeHistory:false});
 else if(position.instrumentType==='physical_crude'||position.instrumentType==='physical_lng')data=await api(position.instrumentType==='physical_crude'?'trading/crude':'trading/lng',{context,tradeId:position.tradeId,bindingId:position.bindingId,revision:position.revision,instrumentType:position.instrumentType});
 else throw Error('This instrument has no supported delivery schedule in this widget.');
 return readPhysicalDelivery(data.delivery,position);
}
