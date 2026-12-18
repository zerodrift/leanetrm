// FX markets, as each person of the synthetic preview sees it. Shared by the FX workspace browser acceptance suite and
// the feature video recording.
const page="document.querySelector('#fx-markets-page')";
const seen=selector=>`!!${page}.querySelector(${JSON.stringify(selector)})?.checkVisibility()`;
const status="document.querySelector('#status').textContent";
// The view of the selected tab, drawn once the page has read its workspace.
const view='[data-fx="tab-view"]';
// The synthetic market date the page is read at: without a selected snapshot the page reads today's date.
const frameOf="(async()=>{const w=await(await window.workspaceFetch('/api/workspace')).json();return w.frames.find(f=>f.at.startsWith('2020-12-18')&&w.initialFrameIds.includes(f.id)).id;})()";
// The four tabs and the heading that opens each one's view. Each tab but Dated cash FX holds a write form whose
// appearance depends on the person alone: the row to open where the form records against a chosen FX curve (the FX
// workspace check's synthetic EUR/USD curve), the card every reader is then shown, the button that submits the form and
// the permission it needs. Dated cash FX records nothing; its projection is offered to every reader.
const tabs=[
 {tab:'tables',tabName:'FX tables & converter',heading:'FX spot and forward tables',form:{card:'FX spot and forward tables',save:'[data-fx="table-save"]',name:'Record or revise FX table',needs:'write market definitions'}},
 {tab:'curves',tabName:'FX CIP curves & fixings',heading:'Covered interest parity FX curves',form:{row:'.tabulator-row[data-row-key$=":fx_eur_usd"]',card:'FX EUR USD (EUR/USD) fixings',save:'[data-fx="fixing-save"]',name:'Record fixing release',needs:'import observations'}},
 {tab:'defaults',tabName:'Currency discount defaults',heading:'Currency discount curve defaults',form:{card:'Currency discount curve defaults',save:'[data-fx="default-save"]',name:'Set currency discount default',needs:'seal market definitions'}},
 {tab:'dated-cash',tabName:'Dated cash FX',heading:'Dated cash FX projection',projection:'[data-fx="cash-run"]'},
];
// The headings of the cards on screen in the selected tab's view.
const cards=`[...${page}.querySelectorAll('${view} :is(h3,h4)')].filter(heading=>heading.checkVisibility()).map(heading=>heading.textContent)`;
// The people of the synthetic preview, and the tabs whose form each one's role allows.
const people=[{id:'viewer',offered:[]},{id:'editor',offered:['tables','curves']},{id:'approver',offered:['defaults']}];
// What a reader sees of each tab on screen within the element `scope` names: whether it is the selected one, and its
// colour, background, underline, weight and outline. Shared with the FX workspace page test.
export const tabLooks=scope=>`[...${scope}.querySelectorAll('[role=tab]')].filter(tab=>tab.checkVisibility()).map(tab=>{const s=getComputedStyle(tab);return{tab:tab.textContent,selected:tab.getAttribute('aria-selected')==='true',look:[s.color,s.backgroundColor,s.borderBottomColor,s.borderBottomStyle,s.borderBottomWidth,s.fontWeight,s.textDecorationLine,s.boxShadow,s.outlineStyle].join(' ')};})`;
// Exactly one tab is selected, it alone looks different, and the others all look alike.
export const oneTabMarked=scope=>`(tabs=>{const chosen=tabs.filter(t=>t.selected),others=tabs.filter(t=>!t.selected);return chosen.length===1&&others.length>0&&others.every(t=>t.look===others[0].look&&t.look!==chosen[0].look);})(${tabLooks(scope)})`;
// The widths every tab must fit without the page scrolling sideways.
const widths=[{name:'desktop',width:1440,height:1000,mobile:false},{name:'tablet',width:768,height:1024,mobile:false},{name:'phone',width:390,height:844,mobile:true}];
const overflowing=`[...${page}.querySelectorAll('*')].filter(n=>n.checkVisibility()&&n.getBoundingClientRect().right>document.documentElement.clientWidth+1).slice(0,8).map(n=>({tag:n.tagName,class:String(n.className),right:Math.round(n.getBoundingClientRect().right)}))`;

export async function openFxMarkets({command,wait,idle,url}){
 await command('Runtime.enable');await command('Page.enable');await command('Page.navigate',{url:url+'/'});
 await wait("document.querySelector('#nav-fx-markets')&&"+idle,30000);
}

// Opens FX markets as the person, read at the synthetic market date.
async function showFxMarketsAs({evaluate,wait,click,set,persona,idle},person){
 await persona(person);
 await set('#snapshot',await evaluate(frameOf));
 await wait(idle,20000);
 await click('#nav-fx-markets');
 await wait(`!!${page}.querySelector('${view} section')&&`+idle,20000);
}

// Chooses a tab and waits until the page has drawn it.
async function chooseTab({wait,click,idle},tab){
 const selector=`#fx-markets-page [data-fx-tab="${tab}"]`;
 await click(selector);
 await wait(`document.querySelector(${JSON.stringify(selector)}).getAttribute('aria-selected')==='true'&&`+idle,20000);
}

export async function runFxMarketsFlow(actions,step=async()=>{}){
 const {check,wait,click,idle}=actions;
 let synthetic=' All data shown is synthetic.';
 for(const person of people){
  await showFxMarketsAs(actions,person.id);
  await check(`FX markets is on screen and named in the status line for the ${person.id}`,
   `!document.querySelector('#nav-fx-markets').hidden&&${seen(view)}&&${status}.startsWith('FX markets')&&document.querySelector('#error').hidden`,
   `({navigationHidden:document.querySelector('#nav-fx-markets').hidden,pageHidden:${page}.hidden,status:${status},error:document.querySelector('#error').textContent})`);
  for(const tab of tabs){
   const others=JSON.stringify(tabs.filter(other=>other!==tab).map(other=>other.heading));
   await chooseTab(actions,tab.tab);
   await check(`${tab.tabName} is the one tab shown as selected for the ${person.id}`,oneTabMarked(page),tabLooks(page));
   await check(`${tab.tabName} shows its own view to the ${person.id}`,
    `(shown=>shown.includes(${JSON.stringify(tab.heading)})&&!${others}.some(heading=>shown.includes(heading)))(${cards})`,cards);
   const form=tab.form;
   if(!form){
    await check(`The ${person.id} is offered the dated cash projection`,seen(tab.projection),cards);
    await step(`The ${person.id} may project dated cash: ${tab.tabName} offers it to every reader of market data.`+synthetic,'#fx-markets-page '+tab.projection);
    synthetic='';
    continue;
   }
   const offered=person.offered.includes(tab.tab);
   if(form.row){
    const row='#fx-markets-page '+form.row;
    await wait(`!!document.querySelector(${JSON.stringify(row)})&&`+idle,20000);
    await click(row);
   }
   await check(`The ${person.id} reads ${tab.tabName} and ${offered?'is':'is not'} offered ${form.name}`,
    `${cards}.includes(${JSON.stringify(form.card)})&&${seen(form.save)}===${offered}`,cards);
   await step((offered
    ?`The ${person.id} may ${form.needs}: ${tab.tabName} offers ${form.name}.`
    :`The ${person.id} may not ${form.needs}: ${tab.tabName} offers no ${form.name} form.`)+synthetic,
    offered?'#fx-markets-page '+form.save:'#fx-markets-page [role=tablist]');
   synthetic='';
  }
 }
}

// Every tab, with each form the preview offers, fits desktop, tablet and phone widths. The editor is offered the FX
// table and fixing forms and the approver the discount-default form. Not recorded: the feature video keeps one
// desktop size.
export async function checkFxMarketsWidths(actions){
 const {command,evaluate,check,fitsWidth}=actions;
 for(const person of people.filter(p=>p.offered.length)){
  await command('Emulation.clearDeviceMetricsOverride');
  await showFxMarketsAs(actions,person.id);
  const tabs=await evaluate(`[...${page}.querySelectorAll('[data-fx-tab]')].map(tab=>[tab.dataset.fxTab,tab.textContent])`);
  for(const size of widths){
   await command('Emulation.setDeviceMetricsOverride',{width:size.width,height:size.height,deviceScaleFactor:1,mobile:size.mobile});
   for(const [tab,tabName] of tabs){
    await chooseTab(actions,tab);
    await check(`For the ${person.id}, ${tabName} fits a ${size.name} width of ${size.width} pixels`,fitsWidth,overflowing);
   }
  }
 }
 await command('Emulation.clearDeviceMetricsOverride');
}
