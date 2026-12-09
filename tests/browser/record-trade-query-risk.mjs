import {withOwnedBrowser} from './owned-browser.mjs';
import {recordWorkflow} from './feature-video.mjs';
import {openRiskForTradeQuery,runTradeQueryRiskFlow} from './trade-query-risk-flow.mjs';

await withOwnedBrowser(process.argv[2],process.argv[3],async browser=>{
 const frame=await openRiskForTradeQuery(browser,{width:1440,height:1000,seedSynthetic:true});
 await recordWorkflow(browser,browser.fixture.frames,mark=>runTradeQueryRiskFlow(browser,{frame,step:async(text,selector)=>{
  await browser.evaluate(`document.querySelector(${JSON.stringify(selector)})?.scrollIntoView({block:'center',behavior:'instant'})`);
  await mark(text);
 }}));
});
