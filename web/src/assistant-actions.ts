import {friendly} from './market-view.js';
import {evidenceText} from './evidence-display.js';
import {userTime} from './user-time-display.js';
type Api=<T>(path:string,body?:unknown)=>Promise<T>;
type Reference={turnId:string;step:number};
type PerspectivePreview = {
  action: 'create' | 'update' | 'select';
  name: string;
  existingName?: string;
  targetFound?: boolean;
  versionMatches?: boolean;
  activate?: boolean;
  kind?: string;
  available?: boolean;
  schedulingDesk?: string | null;
  landing?: string;
  groups?: {label: string; entries: string[]}[];
  docks?: {name: string; panels: string[]}[];
  hiddenPages?: string[];
  missingBlotterViews?: string[];
  unauthorizedPages?: string[];
  unauthorizedPanels?: string[];
  note?: string;
};
type Review={operation:string;page:string;issueReportDestination?:'local_database'|'public_repository'|'disabled'|'no_permission';publishesTo?:string|null;perspectivePreview?:PerspectivePreview;body:unknown;parameters:Record<string,string>;context:{mode:string;cutoff:string|null;frameId:string|null};status:string};

// Only explicit button activation sends an authorization. Nothing in a model response, stream event, automatic
// navigation, rendered request or earlier chat text can call it. The server re-reads the immutable proposal.
/** What authorizing a drafted issue report does: saves to the local database, posts publicly, or sends nothing when disabled. */
export function publicationNotice(review:{issueReportDestination?:string;publishesTo?:string|null}):string|null{
  if(review.issueReportDestination==='local_database')
    return 'Authorizing saves this report to this workspace’s local database. It is not posted to a public repository.';
  if(review.issueReportDestination==='no_permission')
    return 'You do not currently have permission to submit issue reports, so authorizing this report sends nothing.';
  if(review.issueReportDestination==='disabled')
    return 'Issue reporting is not enabled for this workspace, so authorizing this report sends nothing.';
  if(review.publishesTo===undefined)return null;
  return review.publishesTo===null?'This installation has no issue tracker connection, so authorizing this report sends nothing.'
    :`Authorizing posts this report to ${review.publishesTo}, where anyone can read it. Check that it leaves out trades, counterparties, prices and account details.`;
}

function renderPerspectivePreview(preview:PerspectivePreview):HTMLElement{
  const card=document.createElement('section');
  card.className='perspective-review-summary';
  const heading=document.createElement('h3');
  heading.textContent=preview.action==='select'
    ?`Switch perspective to "${preview.name}"`
    :preview.action==='update'
      ?preview.existingName&&preview.existingName!==preview.name
        ?`Update and rename "${preview.existingName}" to "${preview.name}"`
        :`Update personal perspective "${preview.existingName??preview.name}"`
      :`Create personal perspective "${preview.name}"`;
  card.append(heading);

  const meta=document.createElement('dl');
  meta.className='perspective-review-meta';
  const addMeta=(term:string,val:string)=>{const dt=document.createElement('dt');dt.textContent=term;const dd=document.createElement('dd');dd.textContent=val;meta.append(dt,dd);};
  if(preview.action==='update'&&preview.existingName)addMeta('Replaces existing perspective',preview.existingName);
  if(preview.kind)addMeta('Type',preview.kind);
  if(preview.activate!==undefined)addMeta('Switch immediately',preview.activate?'Yes':'No');
  if(preview.schedulingDesk)addMeta('Scheduling desk',preview.schedulingDesk);
  if(preview.landing)addMeta('Landing view',preview.landing);
  if(meta.childElementCount>0)card.append(meta);

  if(preview.groups&&preview.groups.length>0){
    const shownHeading=document.createElement('h4');shownHeading.textContent='Sidebar entries shown';card.append(shownHeading);
    const list=document.createElement('ul');list.className='perspective-review-groups';
    for(const group of preview.groups){
      const li=document.createElement('li');
      const strong=document.createElement('strong');strong.textContent=group.label+': ';
      li.append(strong,document.createTextNode(group.entries.join(', ')));
      list.append(li);
    }
    card.append(list);
  }
  if(preview.docks&&preview.docks.length>0){
    const docksHeading=document.createElement('h4');docksHeading.textContent='Composed docks';card.append(docksHeading);
    const list=document.createElement('ul');list.className='perspective-review-groups';
    for(const dock of preview.docks){
      const li=document.createElement('li');
      const strong=document.createElement('strong');strong.textContent=dock.name+': ';
      li.append(strong,document.createTextNode(dock.panels.join(', ')));
      list.append(li);
    }
    card.append(list);
  }
  if(preview.hiddenPages&&preview.hiddenPages.length>0){
    const hiddenNote=document.createElement('p');hiddenNote.className='field-help';
    hiddenNote.textContent=`Authorized pages hidden relative to All: ${preview.hiddenPages.join(', ')}.`;
    card.append(hiddenNote);
  }
  if(preview.targetFound===false){
    const warn=document.createElement('p');warn.className='mode-banner';
    warn.textContent='The target personal perspective no longer exists. Authorizing will be refused.';
    card.append(warn);
  }else if(preview.versionMatches===false){
    const warn=document.createElement('p');warn.className='mode-banner';
    warn.textContent='This personal perspective changed after the proposal was prepared. Authorizing will be refused until refreshed.';
    card.append(warn);
  }
  if(preview.unauthorizedPages&&preview.unauthorizedPages.length>0){
    const warn=document.createElement('p');warn.className='mode-banner';
    warn.textContent=`Not permitted under your current roles: ${preview.unauthorizedPages.join(', ')}.`;
    card.append(warn);
  }
  if(preview.unauthorizedPanels&&preview.unauthorizedPanels.length>0){
    const warn=document.createElement('p');warn.className='mode-banner';
    warn.textContent=`Dock panels not permitted under your current roles: ${preview.unauthorizedPanels.join(', ')}.`;
    card.append(warn);
  }
  if(preview.missingBlotterViews&&preview.missingBlotterViews.length>0){
    const warn=document.createElement('p');warn.className='mode-banner';
    warn.textContent=`Saved Blotter views not found: ${preview.missingBlotterViews.join(', ')}.`;
    card.append(warn);
  }
  if(preview.available===false){
    const warn=document.createElement('p');warn.className='mode-banner';
    warn.textContent='This perspective is no longer available under your current workspace access.';
    card.append(warn);
  }
  if(preview.note){
    const note=document.createElement('p');note.className='field-help';note.textContent=preview.note;card.append(note);
  }
  return card;
}

export function setupAssistantActions(options:{api:Api;identity:()=>string;zone:()=>string;changed:()=>Promise<void>}){
  let active:HTMLDialogElement|undefined;
  function close(){active?.close();active?.remove();active=undefined;}
  async function review(reference:Reference,signal?:AbortSignal,available:()=>boolean=()=>true){
    if(!available())throw Error('The page changed before Review opened.');
    const identity=options.identity();
    const value=await options.api<Review>('assistant/actions/review',reference);signal?.throwIfAborted();
    if(identity!==options.identity())return;
    if(!available())throw Error('The page changed before Review opened.');
    close();const dialog=document.createElement('dialog');dialog.className='assistant-action-review';dialog.setAttribute('data-own-controls','');active=dialog;
    const title=document.createElement('h2');title.textContent='Review assistant proposal';
    const summary=document.createElement('p');summary.textContent=`${value.operation.split('.').map(friendly).join(' › ')} · awaiting your authorization`;
    const frame=document.createElement('p');
    if(value.context.cutoff===null)frame.textContent='This proposal used no financial context. The backend checks current permissions and versions when you authorize.';
    else frame.append(userTime(value.context.cutoff,options.zone(),'Prepared using knowledge through ','. The backend checks current permissions and versions when you authorize.'));
    const payload=document.createElement('pre');payload.textContent=evidenceText({body:value.body,parameters:value.parameters},{exactValues:true});
    const consent=document.createElement('input');consent.type='checkbox';const label=document.createElement('label');label.append(consent,document.createTextNode(' I authorize this exact change.'));
    const authorize=document.createElement('button');authorize.type='button';authorize.textContent='Authorize change';authorize.disabled=true;
    const cancel=document.createElement('button');cancel.type='button';cancel.className='secondary';cancel.textContent='Close';cancel.onclick=close;
    const status=document.createElement('p');status.setAttribute('role','status');
    consent.onchange=()=>{authorize.disabled=!consent.checked;};
    let sending=false;
    authorize.onclick=async()=>{
      if(sending||!consent.checked||identity!==options.identity())return;
      sending=true;authorize.disabled=true;consent.disabled=true;cancel.disabled=true;
      status.textContent='Submitting the authorized command…';
      try{
        const result=await options.api('assistant/actions/authorize',reference);
        if(identity!==options.identity()){close();return;}
        status.textContent='The backend confirmed the command outcome.';payload.textContent=evidenceText(result,{exactValues:true});
        authorize.hidden=true;label.hidden=true;
        try{await options.changed();}catch{status.textContent='The backend confirmed the command. Refresh the page to see its updated data.';}
      }catch(error){
        if(identity!==options.identity()){close();return;}
        status.textContent=(error instanceof Error?error.message:'The outcome could not be confirmed.')+' Retry sends the same proposal and request identity.';
        authorize.textContent='Retry same authorized change';authorize.disabled=false;
      }finally{sending=false;cancel.disabled=false;}
    };
    const notice=publicationNotice(value),publication=document.createElement('p');publication.textContent=notice??'';publication.hidden=notice===null;
    if(value.perspectivePreview){
      const previewCard=renderPerspectivePreview(value.perspectivePreview);
      const technical=document.createElement('details');technical.className='perspective-tech-details';
      const techSummary=document.createElement('summary');techSummary.textContent='Audit & technical details';
      technical.append(techSummary,payload);
      dialog.append(title,summary,frame,previewCard,technical,label,authorize,cancel,status);
    }else{
      dialog.append(title,summary,frame,publication,payload,label,authorize,cancel,status);
    }
    document.body.append(dialog);dialog.showModal();
  }
  return {review,reset:close};
}
