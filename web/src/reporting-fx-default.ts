type Api=<T>(path:string,body?:unknown)=>Promise<T>;
/** A person's saved default as the FX workspace read states it for its date and knowledge cutoff: the revision of the
 *  table in force there, or what keeps it from being offered. The backend resolves it; the page only shows it. */
export type OfferedReportingDefault={currency:string;tableId:string;revision:number|null;unavailable:'table'|'currency'|null}|null;
type Saved={currency:string;tableId:string}|null;
type Workspace={currencies:{code:string;displayCode:string;name:string}[];fxTables:{tableId:string;revision:number;name:string}[];reportingDefault:OfferedReportingDefault};

/** What a form starts on: the default's currency and exact table revision, as the option values the FX forms use. A
 *  default that cannot be offered starts nothing. The form sends what it shows; the default itself is never sent for it. */
export function reportingDefaultStart(offered:OfferedReportingDefault|undefined){
 return offered&&offered.unavailable===null&&offered.revision!==null?{currency:offered.currency,table:`${offered.tableId}:${offered.revision}`}:null;
}
/** Why a saved default is not preselected, as the end of a sentence; empty when it is offered or none is saved. */
export function reportingDefaultGap(offered:OfferedReportingDefault|undefined){
 return offered?.unavailable==='table'?'your default FX table has no revision in force in this view':offered?.unavailable==='currency'?'your default reporting currency is not defined in this view':'';
}
/** The sentence a form shows beside its FX fields: that it started on the default, or why it could not. `choosable` is
 *  false where no FX table is in force in the view, so there is nothing to choose there either. */
export function reportingDefaultNote(offered:OfferedReportingDefault|undefined,started:boolean,choosable=true){
 const gap=reportingDefaultGap(offered);
 if(gap)return gap[0].toUpperCase()+gap.slice(1)+', so nothing is preselected. '+
  (choosable?'Choose here, or change the default in your profile.':'No FX table is in force in this view, so reports here are in native currencies.');
 return offered&&started?'Starts on your default reporting currency and FX table. Change them here for this view, or change the default in your profile.':'';
}

const unconfirmed='The default reporting currency was not confirmed. Retry Save preferences.';
/** The profile's default reporting currency and FX table. The default names a table, not a revision: each form resolves it
 *  to the revision in force in its own view. Saving is the person's own record; no report reads it on the server. */
export function setupReportingDefaultFields(host:HTMLElement,o:{api:Api;snapshotId:()=>string|null}){
 const field=(name:string,control:HTMLSelectElement)=>{const label=document.createElement('label');label.append(name,control);return label;};
 const currency=document.createElement('select'),table=document.createElement('select'),help=document.createElement('p');
 const currencyField=field('Default reporting currency',currency),tableField=field('Default FX table',table);
 currency.dataset.reportingDefault='currency';table.dataset.reportingDefault='table';
 help.className='field-help';host.replaceChildren(currencyField,tableField,help);
 let saved:Saved=null,ready=false,epoch=0;
 const show=()=>{tableField.hidden=!currency.value;};
 currency.onchange=()=>{if(!currency.value)table.value='';show();};
 return {
  /** Reads the choices and the saved default. A person who cannot read market data has no FX table to default to. */
  async load(available:boolean){
   const version=++epoch;ready=false;saved=null;host.hidden=!available;if(!available)return;
   // FX tables are listed for a date. Without one, or when the read fails, the fields offer nothing and say why.
   const closed=(reason:string)=>{currency.replaceChildren(new Option('No default',''));table.replaceChildren(new Option('Choose an FX table…',''));show();help.textContent=reason;};
   const snapshot=o.snapshotId();
   if(!snapshot){closed('Choose a date in the header to see or change your default reporting currency.');return;}
   let workspace:Workspace;
   try{workspace=await o.api<Workspace>(`fx/workspace?snapshotId=${encodeURIComponent(snapshot)}`);}
   catch{if(version===epoch)closed('FX tables could not be read, so the default cannot be changed here. Your other preferences can still be saved.');return;}
   if(version!==epoch)return;
   const offered=workspace.reportingDefault;saved=offered?{currency:offered.currency,tableId:offered.tableId}:null;
   // Revisions arrive newest first: a table is listed once, under the name its newest revision carries.
   const tables=new Map<string,string>();for(const row of workspace.fxTables)if(!tables.has(row.tableId))tables.set(row.tableId,row.name);
   currency.replaceChildren(new Option('No default',''),...workspace.currencies.map(c=>new Option(`${c.displayCode} · ${c.name}`,c.code)));
   table.replaceChildren(new Option('Choose an FX table…',''),...[...tables].map(([id,name])=>new Option(name,id)));
   // A saved choice this view cannot list stays selected under its own words until the person picks another.
   if(saved&&!workspace.currencies.some(c=>c.code===saved!.currency))currency.add(new Option('Saved currency unavailable · choose another',saved.currency));
   if(saved&&!tables.has(saved.tableId))table.add(new Option('Saved table unavailable · choose another',saved.tableId));
   currency.value=saved?.currency??'';table.value=saved?.tableId??'';show();
   help.textContent='Trading P&L and the dated cash FX calculator start on this choice, with the revision of the table in force in the view. Each report still states the currency and table revision it used, and you can change them there.';
   ready=true;
  },
  /** Refuses a half-stated default before anything in the profile is saved. */
  check(){if(ready&&currency.value&&!table.value)throw Error('Choose a default FX table, or choose No default.');},
  /** Saves a changed default, or clears it, and says whether it changed. Nothing is sent when it is as it was saved, or when it could not be read. */
  async save(){
   if(!ready)return false;
   this.check();
   const next:Saved=currency.value?{currency:currency.value,tableId:table.value}:null;
   if(next?.currency===saved?.currency&&next?.tableId===saved?.tableId)return false;
   const version=epoch;let answer:{default:Saved};
   // Only a refusal says the choice was not saved. Any other failure leaves that unknown; saving the same choice again changes nothing.
   try{answer=await o.api<{default:Saved}>('fx/reporting-default',{currency:next?.currency??null,tableId:next?.tableId??null});}
   catch(error){const status=(error as {status?:number}).status;if(status===undefined||status>=500)throw Error(unconfirmed);throw error;}
   if(version!==epoch)throw Error('The profile was read again while the default reporting currency was being saved. Retry Save preferences.');
   if((answer.default?.currency??null)!==(next?.currency??null)||(answer.default?.tableId??null)!==(next?.tableId??null))throw Error(unconfirmed);
   saved=next;return true;
  },
 };
}
