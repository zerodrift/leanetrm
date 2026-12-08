import {withOwnedBrowser} from './owned-browser.mjs';
import {recordWorkflow} from './feature-video.mjs';
import {openBlotterForTradeQuery,runTradeQueryBlotterFlow} from './trade-query-blotter-flow.mjs';

await withOwnedBrowser(process.argv[2],process.argv[3],async browser=>{
 const frame=await openBlotterForTradeQuery(browser,{width:1440,height:1000,seedSynthetic:true});
 await recordWorkflow(browser,browser.fixture.frames,mark=>runTradeQueryBlotterFlow(browser,{frame,verifyReload:true,step:async(text,selector)=>{
  await browser.evaluate(`document.querySelector(${JSON.stringify(selector)})?.scrollIntoView({block:'center',behavior:'instant'})`);
  await mark(text);
 }}));
});
