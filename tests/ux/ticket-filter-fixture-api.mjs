// Synthetic transport for the actual Blazor list. Provider/authorization tests own SQL evidence.
import http from 'node:http';
let queueQueries = [], queries = [], details = [], mutations = [], fault = '', permissionMode = 'admin';
const createRows = () => Array.from({length: 65}, (_, i) => ({ id: `row-${i}`, title: `Synthetic ticket ${i}`, subject: `Synthetic ticket ${i}`,
  trackingId: `SYN-${String(i).padStart(3, '0')}`, description: 'Synthetic fixture', organizationId: i % 2 ? 'org-b' : 'org-a',
  assignedSupportGroupId: i % 3 === 0 ? 'app-vendor' : null,
  assignedSupportGroupName: i % 3 === 0 ? 'Application Vendor' : null,
  queueAssignmentVersion: i % 3 === 0 ? 1 : 0,
  customerOrgName: i % 2 ? 'Beta customer' : 'Alpha customer', customerId: 'contact', customerName: 'Contact', customerEmail: 'contact@example.test',
  requestedForUserId: 'contact', requestedForUserName: 'Contact', requestedForUserEmail: 'contact@example.test',
  state: i < 60 ? 0 : 6, lifecycleState: i < 60 ? 0 : 5, priority: i % 2 ? 0 : 2,
  assignedToId: null, implementorUserId: null, categoryIds: [], createdAt: '2026-01-01T00:00:00Z', updatedAt: '2026-10-15T00:00:00Z', isTemplateComplete: true, hasPendingApprovals: false }));
let rows = createRows();
const terminal = state => [5, 6, 7, 8].includes(state);
const needsExplanation = (from, to) => to === 8 || to === 7 && (from ?? 0) !== 0;
function closeChange(row, state, comment) {
  Object.assign(row, { lifecycleState: state, state: 6, lifecycleExplanation: comment?.trim() || null, updatedAt: new Date().toISOString() });
}
const layoutCustomers = [
 {id:'layout-short',name:'Example Person',email:'person@example.test'},
 {id:'layout-spaced',name:'Example Person — Example Company Regional Recruitment and Customer Services Centre',email:'regional@example.test'},
 {id:'layout-token',name:'SyntheticUnbrokenCustomerName'.repeat(8),email:'token@example.test'},
 {id:'layout-email',name:'',email:'synthetic.long.email.fallback.'.repeat(5)+'person@example.test'},
 {id:'layout-unicode',name:'例示のお客様 — Žluťoučký zákazník — فريق خدمة العملاء الإقليمي',email:'unicode@example.test'}
];
const options = { customer: [{id:'org-a',label:'Alpha customer'}, {id:'org-b',label:'Beta customer'}], for: [{id:'contact',label:'Contact (contact@example.test)'}], assignee: [{id:'staff',label:'Synthetic technician'}] };
http.createServer(async (req,res) => {
 const url = new URL(req.url, 'http://127.0.0.1'); const q = url.searchParams;
 const reply = (body,status=200) => {res.writeHead(status,{'Content-Type':'application/json'});res.end(JSON.stringify(body));};
 if (url.pathname === '/fixture/health') return reply({ok:true});
 if (url.pathname === '/fixture/reset') { queueQueries=[];queries=[];details=[];mutations=[];fault='';permissionMode='admin';rows=createRows();return reply({ok:true}); }
 if (url.pathname === '/fixture/state') return reply({queries,details,mutations,rows,queueQueries});
 if (url.pathname === '/fixture/long-queue') {
  rows[0].assignedSupportGroupName='RegionalSupportTeam'.repeat(6);
  rows[0].title=rows[0].subject='VeryLongTicketSubject'.repeat(8);
  return reply(rows[0]);
 }
 if (url.pathname === '/fixture/customer-layout') {
  rows.forEach((row,i)=>{
   const customer=layoutCustomers[i%layoutCustomers.length];
   Object.assign(row,{customerId:customer.id,customerName:customer.name,customerEmail:customer.email,
    requestedForUserId:customer.id,requestedForUserName:customer.name,requestedForUserEmail:customer.email});
  });
  // One editable blank exercises the picker inside the same constrained cell.
  Object.assign(rows[0],{customerId:null,customerName:null,customerEmail:null});
  return reply({customers:layoutCustomers});
 }
 if (url.pathname === '/fixture/permissions') { permissionMode=q.get('mode')??'admin';return reply({ok:true}); }
 if (url.pathname === '/fixture/row') { const row=rows.find(item=>item.id===q.get('id')); if(!row)return reply({},404); if(q.has('lifecycle'))row.lifecycleState=Number(q.get('lifecycle')); if(q.has('state'))row.state=Number(q.get('state')); if(q.has('pending'))row.hasPendingApprovals=q.get('pending')==='true'; if(q.has('template'))row.isTemplateComplete=q.get('template')==='true'; return reply(row); }
 if (url.pathname === '/fixture/fault') { fault=q.get('mode');return reply({ok:true}); }
 if (url.pathname.endsWith('/system/token')) {
  const enc=v=>Buffer.from(JSON.stringify(v)).toString('base64url');
  const vendor = req.headers['x-system-secret'] === 'filter-vendor';
  const roles=vendor?['Incident.Read','Incident.Write']:
   req.headers['x-system-secret']==='filter-reader'||permissionMode==='reader'?['Incident.Read','Request.Read','Change.Read']:['HelpdeskAdmin'];
  const queueClaims = vendor ? { permission_scope_mode: 'scoped', ticket_workforce_scope: 'restricted',
   ticket_queue_permission: ['org-a', 'org-b'].flatMap(org => roles.map(role => `${role}|${org}|app-vendor|org-a`)) } : {};
  return reply({token:`${enc({alg:'none'})}.${enc({sub:'filter-operator',auth_mode:'development',preferred_username:vendor?'Synthetic vendor':'Synthetic operator',roles,allowed_organization_id:['org-a','org-b'],...queueClaims,exp:Math.floor(Date.now()/1000)+3600})}.fixture`});
 }
 if (url.pathname === '/api/v1/auth/me' && permissionMode === 'vendor') {
  const permissions = ['Incident.Read', 'Incident.Write'];
  return reply({ isAuthenticated: true, name: 'Synthetic vendor', email: 'Synthetic vendor', userId: 'filter-operator',
   primaryOrganizationId: null, customerId: null, isHelpdeskAdmin: false,
   roleBundles: [], permissions, allowedOrganizationIds: ['org-a', 'org-b'], managedOrganizationIds: [], usesScopedPermissions: true,
   scopedPermissionGrants: [], hasRestrictedWorkforceAccess: true,
   ticketQueuePermissionGrants: ['org-a', 'org-b'].flatMap(organizationId => permissions.map(permission =>
    ({ permission, organizationId, supportGroupId: 'app-vendor', ownerOrganizationId: 'org-a' }))) });
 }
 if(url.pathname==='/api/v1/auth/me') return reply({isAuthenticated:true,name:'Synthetic operator',email:'Synthetic operator',userId:'filter-operator',customerId:null,primaryOrganizationId:null,primaryOrganizationName:null,isHelpdeskAdmin:permissionMode!=='reader',roleBundles:permissionMode==='reader'?[]:['HelpdeskAdmin'],permissions:permissionMode==='reader'?['Incident.Read','Request.Read','Change.Read']:[],allowedOrganizationIds:['org-a','org-b'],managedOrganizationIds:[]});
 if(url.pathname==='/api/v1/branding') return reply({applicationName:'RatelDesk'});
 if (/^\/api\/v1\/ticket-queues\/(incident|request|change)\/?$/.test(url.pathname)) {
  queueQueries.push(url.search);
  if (fault === 'queue-denied') return reply({error:'Internal fixture detail'},403);
  if (fault === 'queue-empty') return reply({items:[],totalEligible:0,hasMore:false});
  if (q.get('q') === 'Application') await new Promise(resolve=>setTimeout(resolve,650));
  const queues = [{id:'app-vendor',name:'Application Vendor'}];
  if (permissionMode !== 'vendor' && q.get('transfer') === 'true') queues.push({id:'infrastructure',name:'Infrastructure'});
  if (permissionMode !== 'vendor') queues.unshift({id:null,name:'Main Queue'});
  const choices = queues.filter(queue => (!q.has('id') || q.get('id') === (queue.id ?? 'main')) &&
   queue.name.toLowerCase().includes((q.get('q') ?? '').toLowerCase()));
  return reply(q.get('picker') === 'true' ? {items:choices,totalEligible:queues.length,hasMore:false} : choices);
 }
 if (req.method === 'POST' && /^\/api\/v1\/ticket-queues\/(incident|request|change)\/assignment$/.test(url.pathname)) {
  let raw = '';
  for await (const chunk of req) raw += chunk;
  const body = JSON.parse(raw);
  if (fault === 'queue-conflict') return reply({error:'Internal fixture detail'},409);
  if (fault === 'transfer-denied') return reply({error:'Internal fixture detail'},403);
  const selection = body.tickets.map(ticket => ({ request: ticket, row: rows.find(row => row.id === ticket.id) }));
  if (selection.some(item => !item.row || item.row.queueAssignmentVersion !== item.request.expectedVersion)) return reply({}, 409);
  mutations.push({ path: url.pathname, body });
  for (const { row } of selection) {
   if (row.assignedSupportGroupId !== body.supportGroupId) row.queueAssignmentVersion++;
   row.assignedSupportGroupId = body.supportGroupId;
   row.assignedSupportGroupName = body.supportGroupId === 'app-vendor' ? 'Application Vendor' : body.supportGroupId === 'infrastructure' ? 'Infrastructure' : null;
  }
  res.writeHead(204);
  return res.end();
 }
 const bulk = url.pathname.match(/^\/api\/v1\/(incidents|requests)\/bulk\/(state|close|delete|marketing-spam)$/);
 if (req.method === 'POST' && bulk) {
  let raw = '';
  for await (const chunk of req) raw += chunk;
  const body = JSON.parse(raw);
  if (permissionMode !== 'admin' || fault === 'deny-bulk') return reply({},403);
  mutations.push({path:url.pathname,body});
  if (bulk[2] === 'close') return reply(body.selection.map(item => ({id:item.id,outcome:'closed'})));
  for (const row of rows.filter(row => body.ids.includes(row.id))) row.state = body.newState ?? 6;
  return reply({updated:body.ids.length,blocked:[]});
 }
 const claim = url.pathname.match(/^\/api\/v1\/ticket-queues\/incident\/(row-\d+)\/claim$/);
 if (claim && req.method === 'POST') {
  const row = rows.find(ticket => ticket.id === claim[1] && ticket.assignedSupportGroupId === 'app-vendor');
  if (permissionMode !== 'vendor' || !row) return reply({}, 404);
  if (row.assignedToId !== null || String(row.queueAssignmentVersion) !== q.get('expectedVersion')) return reply({}, 409);
  row.assignedToId = 'filter-operator';
  mutations.push({ path: url.pathname, version: Number(q.get('expectedVersion')) });
  res.writeHead(204);
  return res.end();
 }
 if(url.pathname==='/api/v1/ticketing/filter-options') return reply({totalEligible:(options[q.get('dimension')]??[]).length,items:(options[q.get('dimension')]??[]).filter(o=>(!q.has('selectedId')||q.getAll('selectedId').includes(o.id))&&o.label.toLowerCase().includes((q.get('q')??'').toLowerCase())),hasMore:false});
 if(url.pathname.endsWith('/assignees/current')) return reply(null);
 if(url.pathname==='/api/v1/ticketing/organizations') return reply(options.customer.map(o=>({id:o.id,name:o.label,state:0})));
 if(url.pathname==='/api/v1/ticketing/customers') return reply(layoutCustomers.map(customer=>({...customer,organizationId:q.get('organizationId'),isEnabled:true})));
 if (url.pathname === '/api/v1/ticketing/customers/search') {
  const id = q.get('id');
  const search = (q.get('q') ?? '').trim().toLowerCase();
  const limit = Number(q.get('limit') ?? 20);
  const matches = layoutCustomers.filter(customer => id ? customer.id === id :
   `${customer.name} ${customer.email}`.toLowerCase().includes(search));
  return reply({ items: matches.slice(0, limit).map(customer => ({ ...customer, organizationId: q.get('organizationId'), state: 0 })),
   totalEligible: layoutCustomers.length, hasMore: matches.length > limit });
 }
 const customerMutation=url.pathname.match(/^\/api\/v1\/(incidents|requests)\/(row-\d+)\/customer$/);
 if(customerMutation&&req.method==='POST') {
  let raw='';for await(const chunk of req)raw+=chunk;
  const body=JSON.parse(raw),customer=layoutCustomers.find(item=>item.id===(body.customerId??body.CustomerId));
  const row=rows.find(item=>item.id===customerMutation[2]);
  if(!customer||!row)return reply({},404);
  mutations.push({path:url.pathname,body});Object.assign(row,{customerId:customer.id,customerName:customer.name,customerEmail:customer.email});
  return reply(row);
 }
 if(url.pathname.endsWith('/change-participants')) return reply({organizationId:'org-b',requestedForUsers:[],approverUsers:[],implementorUsers:[]});
 const lifecycleOptions=url.pathname.match(/^\/api\/v1\/changes\/(row-\d+)\/lifecycle-options$/);
 if(lifecycleOptions) {
  const row=rows.find(item=>item.id===lifecycleOptions[1]);if(!row)return reply({},404);
  const choices={0:[1,7],1:[7],2:[0,3,7],3:[4,5,6,7,8],4:[5,6,7,8]}[row.lifecycleState ?? 0]??[];
  return reply({
    id:row.id,lifecycleState:row.lifecycleState ?? 0,updatedAt:row.updatedAt,
    choices:choices.map(state=>({
      state,requiresComment:needsExplanation(row.lifecycleState,state),
      unavailableReason:state===3&&row.hasPendingApprovals?'Outstanding approvals must be completed in the change details.':
        [5,6,8].includes(state)&&!row.isTemplateComplete?'Complete the change template in the details before implementing.':null
    })),
    guidance:row.lifecycleState===0?'Submit evaluates the saved template and approvals. The change may remain Draft until its template is complete.':null
  });
 }
 if(url.pathname==='/api/v1/changes/bulk/cancel'&&req.method==='POST') {
  let raw='';for await(const chunk of req)raw+=chunk;
  const body=JSON.parse(raw);
  mutations.push({path:url.pathname,body});
  if(permissionMode==='reader')return reply({},403);
  const selection=Array.from(new Map(body.selection.map(item=>[item.id,item])).values());
  if(!body.comment?.trim()&&selection.some(item=>{
    const row=rows.find(candidate=>candidate.id===item.id);
    return row&&!terminal(row.lifecycleState)&&needsExplanation(row.lifecycleState,7);
  }))return reply({error:'Explanation required'},400);
  return reply(selection.map(item=>{
    const row=rows.find(candidate=>candidate.id===item.id);
    if(!row)return {id:item.id,outcome:'not-found'};
    if(row.lifecycleState===7)return {id:item.id,outcome:'already-cancelled'};
    if((row.lifecycleState??0)!==item.expectedLifecycleState)return {id:item.id,outcome:'conflict'};
    if(terminal(row.lifecycleState))return {id:item.id,outcome:'ineligible'};
    closeChange(row,7,body.comment);
    return {id:item.id,outcome:'cancelled'};
  }));
 }
 const mutation=url.pathname.match(/^\/api\/v1\/(incidents|requests|changes)\/(row-\d+)\/(state|lifecycle)$/);
 if(mutation&&req.method==='POST') {
  const row=rows.find(item=>item.id===mutation[2]);if(!row)return reply({},404);
  let raw='';for await(const chunk of req)raw+=chunk;
  const body=JSON.parse(raw);mutations.push({path:url.pathname,body});
  if(permissionMode==='reader')return reply({error:'Synthetic write permission revoked'},403);
  if(fault==='state-conflict'){fault='';return reply({error:'Synthetic concurrent edit'},409);}
  if(fault==='state-slow'){fault='';await new Promise(resolve=>setTimeout(resolve,800));}
  const lost=fault==='state-lost';if(lost)fault='';
  if(mutation[3]==='lifecycle') {
   const requested=body.lifecycleState??body.LifecycleState;
   if(body.expectedLifecycleState!=null && body.expectedLifecycleState!==(row.lifecycleState??0))
    return reply({error:'Synthetic stale lifecycle'},409);
   if(needsExplanation(row.lifecycleState,requested)&&!body.comment?.trim())
    return reply({error:'Explanation required'},400);
   if(terminal(requested))closeChange(row,requested,body.comment);
   else row.lifecycleState=requested===1?(row.isTemplateComplete?2:0):requested;
   return reply(lost?{error:'Synthetic lost lifecycle response after commit'}:row,lost?503:200);
  }
  row.state=body.newState??body.NewState;return reply(lost?{error:'Synthetic lost state response after commit'}:{id:row.id,state:row.state},lost?503:200);
 }
 if (url.pathname.endsWith('/peek')) return reply({text:'Please help with my laptop configuration.',from:'requester@example.test'});
 const detail=url.pathname.match(/^\/api\/v1\/(incidents|requests|changes)\/(row-\d+)$/);
 if(detail) {
  const row=rows.find(r=>r.id===detail[2]);
  if(!row) return reply({error:'Synthetic ticket not found'},404);
  if (permissionMode === 'vendor' && (detail[1] !== 'incidents' || row.assignedSupportGroupId !== 'app-vendor')) return reply({}, 404);
  details.push(url.pathname);
  return reply({...row,approverUserIds:[],approvers:[],approvals:[],changeTemplate:{},templateValidationErrors:[],isTemplateComplete:false,ccRecipients:[]});
 }
 if(url.pathname.endsWith('/workflow-timeline')) return reply({items:[],totalCount:0});
 if(url.pathname.endsWith('/chat-capabilities')) return reply({enabled:false,reason:'Synthetic fixture'});
 if(url.pathname.match(/^\/api\/v1\/(incidents|requests|changes)\/?$/)) {
  queries.push(url.pathname+url.search);
  if(fault==='error'){fault='';return reply({error:'Synthetic rejected query'},400);}
  if(q.get('q')==='slow') await new Promise(resolve=>setTimeout(resolve,1200));
  const changes=url.pathname.includes('/changes');
  const closed=row=>changes?terminal(row.lifecycleState):row.state===6;
  let filtered=rows.filter(r=>q.get('view')==='all'||(q.get('view')==='historic'?closed(r):!closed(r)));
  if (permissionMode === 'vendor') filtered = url.pathname.includes('/incidents')
   ? filtered.filter(row => row.assignedSupportGroupId === 'app-vendor') : [];
  if(q.get('q')) filtered=q.get('q')==='slow'?filtered.filter(row => row.id === 'row-0'):filtered.filter(r=>r.title.toLowerCase().includes(q.get('q').toLowerCase()));
  if(q.has('customerOrgId')) filtered=filtered.filter(r=>q.getAll('customerOrgId').includes(r.organizationId));
  if(q.has('supportGroupId') || q.get('mainQueue') === 'true')
   filtered=filtered.filter(r=>r.assignedSupportGroupId === null ? q.get('mainQueue') === 'true' : q.getAll('supportGroupId').includes(r.assignedSupportGroupId));
  if(q.has('forId')) filtered=filtered.filter(r=>q.getAll('forId').includes(r.customerId));
  if(q.has('assigneeId')&&!q.has('unassigned')) filtered=[];
  if(q.has('priority')) filtered=filtered.filter(r=>q.getAll('priority').includes(r.priority===2?'High':'Low'));
  if(q.has('stateValues')) filtered=filtered.filter(r=>q.getAll('stateValues').includes(r.state===6?(url.pathname.endsWith('changes')?'ImplementedSuccess':'Resolved'):(url.pathname.endsWith('changes')?'Draft':'New')));
  if(q.has('from')) filtered=filtered.filter(r=>new Date(r[q.get('timeField')==='created'?'createdAt':'updatedAt'])>=new Date(q.get('from')));
  if(q.has('to')) filtered=filtered.filter(r=>new Date(r[q.get('timeField')==='created'?'createdAt':'updatedAt'])<new Date(q.get('to')));
  filtered.sort((a,b)=>a.trackingId.localeCompare(b.trackingId)*(q.get('descending')==='false'?1:-1));
  const page=Number(q.get('page')??1),size=Number(q.get('pageSize')??25);return reply({items:filtered.slice((page-1)*size,page*size),totalCount:filtered.length,page,pageSize:size});
 }
 if(url.pathname.endsWith('/count'))return reply(0);
 if(url.pathname.includes('/stream')){res.writeHead(200,{'Content-Type':'text/event-stream'});return res.end();}
 if(url.pathname.includes('summary')||url.pathname.includes('status'))return reply({});
 return reply([]);
}).listen(18330,'127.0.0.1',()=>console.log('Ticket filter fixture on loopback :18330'));
