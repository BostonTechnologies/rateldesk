import { captureTables } from './table-evidence';
import { reviewCapture, reviewPage } from './owner-review-matrix';
import {test,expect} from '@playwright/test';
test.use({ timezoneId: 'Africa/Johannesburg' });
const fixture='http://127.0.0.1:18330/fixture';
const vendorWeb = 'https://127.0.0.1:5202';
test.beforeEach(async({page,request,baseURL})=>{
 page.on('pageerror',error=>console.error('Browser error:',error.message));
 page.on('console',message=>{if(message.type()==='error')console.error('Browser console:',message.text());});
 await request.get(fixture+'/reset');
 if (baseURL === vendorWeb) await request.get(fixture + '/permissions?mode=vendor');
 await page.goto('/auth/development',{waitUntil:'domcontentloaded'});
});
test.describe('restricted vendor', () => {
 test.use({ baseURL: vendorWeb });

 test('can claim an incident in the authorized queue', async ({ page, request }, info) => {
  await page.goto('/incidents?sort=trackingId&descending=false');
  await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
  await expect(page.getByText('1-20 of 20')).toBeVisible();
  await expect(page.getByText('Main Queue', { exact: true })).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Move to queue', exact: true })).toHaveCount(0);
  const row = page.getByRole('row').filter({ has: page.getByRole('cell', { name: 'SYN-000', exact: true }) });
  await expect(row.getByTestId('ticket-assigned-queue')).toHaveText('Application Vendor');
  const claim = row.getByRole('button', { name: 'Claim ticket', exact: true });
  await page.screenshot({ path: info.outputPath('vendor-queue.png'), fullPage: true });
  await claim.click();
  await expect.poll(async () => (await (await request.get(fixture + '/state')).json()).mutations)
   .toEqual([{ path: '/api/v1/ticket-queues/incident/row-0/claim', version: 1 }]);
  await expect(row.getByTestId('ticket-assigned-queue')).toHaveText('Application Vendor');
  await expect(claim).toHaveCount(0);
 });
});
for(const module of ['incidents','requests','changes']) {
 test(module+' queue selection filters before paging and restores from the URL',async({page},info)=>{
  await page.goto('/'+module);
  await expect(page.getByText('1-25 of 60')).toBeVisible();
  const queue=page.getByLabel('Queue',{exact:true});
  await queue.fill('Application');
  await page.getByRole('option',{name:'Application Vendor',exact:true}).click();
  await expect(page).toHaveURL(url=>url.searchParams.get('supportGroupId')==='app-vendor');
  await expect(page.getByText('1-20 of 20')).toBeVisible();
  await expect(page.getByTestId('ticket-assigned-queue')).toHaveCount(20);
  await expect(page.getByTestId('ticket-assigned-queue').first()).toHaveText('Application Vendor');
  await page.screenshot({path:info.outputPath('queue-filter.png'),fullPage:true});
  await page.reload();
  await expect(queue).toHaveValue('Application Vendor');
  await expect(page.getByText('1-20 of 20')).toBeVisible();
  await expect(page.locator('#blazor-error-ui')).not.toBeVisible();
 });
 test(`${module} moves a Main Queue ticket using its current version`, async ({ page, request }, info) => {
  await page.goto(`/${module}?sort=trackingId&descending=false`);
  const row = page.getByRole('row').filter({ has: page.getByRole('cell', { name: 'SYN-001', exact: true }) });
  await expect(row.getByTestId('ticket-assigned-queue')).toHaveText('Main Queue');
  await row.getByRole('button', { name: 'Move to queue', exact: true }).click();
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('combobox', { name: 'Destination queue' }).fill('Application');
  await page.getByRole('option', { name: 'Application Vendor', exact: true }).click();
  await dialog.getByRole('textbox', { name: 'Reason' }).fill('Synthetic handover');
  await page.screenshot({ path: info.outputPath('move-queue.png'), fullPage: true });
  await dialog.getByRole('button', { name: 'Move ticket', exact: true }).click();
  await expect(row.getByTestId('ticket-assigned-queue')).toHaveText('Application Vendor');
  const state = await (await request.get(fixture + '/state')).json();
  expect(state.mutations).toEqual([{
   path: `/api/v1/ticket-queues/${module.slice(0, -1)}/assignment`,
   body: { tickets: [{ id: 'row-1', expectedVersion: 0 }], supportGroupId: 'app-vendor', assigneeAction: 0, assigneeId: null, reason: 'Synthetic handover' }
  }]);
 });
 test(`${module} opening a ticket and browser Back restores the exact filtered page`,async({page,request})=>{
  const listUrl=`/${module}?customerOrgId=org-b&q=Synthetic&page=2&pageSize=25&sort=trackingId&descending=false`;
  await page.goto(listUrl);
  await expect(page.getByText('26-30 of 30')).toBeVisible();
  await expect(page.getByRole('textbox',{name:'Search tickets'})).toHaveValue('Synthetic');
  await expect(page.getByRole('button',{name:'Remove Customer: Beta customer',exact:true})).toBeVisible();
  const originalUrl=page.url();
  const originalRows=await page.locator('tbody tr').allTextContents();
  await page.locator('tbody input[type=checkbox]').first().check();
  await expect(page.getByRole('button', { name: 'Bulk actions, 1 selected', exact: true })).toBeVisible();
  await page.getByRole('cell',{name:'SYN-051',exact:true}).click();
  await expect(page).toHaveURL(new RegExp(`/${module}/row-51\\?`));
  expect(new URL(page.url()).searchParams.get('returnUrl')).toBe(new URL(originalUrl).pathname+new URL(originalUrl).search);
  await expect(page.getByText('SYN-051',{exact:true})).toBeVisible();
  await expect(page.getByText('Synthetic ticket 51',{exact:true})).toBeVisible();
  await expect.poll(async()=>(await(await request.get(fixture+'/state')).json()).details).toContain(`/api/v1/${module}/row-51`);
  await expect(page.locator('#blazor-error-ui')).not.toBeVisible();
  await page.goBack();
  await expect(page).toHaveURL(originalUrl);
  await expect(page.getByText('26-30 of 30')).toBeVisible();
  await expect(page.getByRole('textbox',{name:'Search tickets'})).toHaveValue('Synthetic');
  await expect(page.getByRole('button',{name:'Remove Customer: Beta customer',exact:true})).toBeVisible();
  expect(await page.locator('tbody tr').allTextContents()).toEqual(originalRows);
  await expect(page.getByRole('button', { name: 'Bulk actions, 1 selected', exact: true })).toHaveCount(0);
  await expect(page.locator('tbody input[type=checkbox]:checked')).toHaveCount(0);
 });
 test(`${module} filters the full dataset, clears selection and restores URL with Back`,async({page,request})=>{
  await page.goto('/'+module);
  await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive','true');
  await expect(page.getByText('1-25 of 60')).toBeVisible();
  await expect(page.getByText(/AI (involved|origin) only/)).toHaveCount(0);
  await page.locator('tbody input[type=checkbox]').first().check();
  await expect(page.getByRole('button', { name: 'Bulk actions, 1 selected', exact: true })).toBeVisible();
  await page.getByRole('button',{name:'Filters (0)'}).click();
  await page.getByLabel('Tenant', {exact:true}).fill('Beta');
  await page.getByRole('option',{name:'Beta customer',exact:true}).click();
  await expect(page.getByText('1-25 of 30')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Bulk actions, 1 selected', exact: true })).toHaveCount(0);
  await expect(page).toHaveURL(/customerOrgId=org-b/);
  await page.getByRole('textbox',{name:'Search tickets'}).fill('59');
  await expect(page.getByText('1-1 of 1')).toBeVisible();
  await expect(page.getByText('Synthetic ticket 59',{exact:true})).toBeVisible();
  await page.goBack();
  await expect(page.getByText('1-25 of 30')).toBeVisible();
  await page.goForward();
  await expect(page.getByText('Synthetic ticket 59',{exact:true})).toBeVisible();
  await page.reload();
  await expect(page.getByText('Synthetic ticket 59',{exact:true})).toBeVisible();
  await page.getByRole('button',{name:'Remove Customer: Beta customer',exact:true}).focus();
  await page.keyboard.press('Enter');
  await expect(page).not.toHaveURL(/customerOrgId/);
  await page.getByRole('button',{name:'Clear all',exact:true}).click();
  await expect(page.getByText('1-25 of 60')).toBeVisible();
  const state=await(await request.get(fixture+'/state')).json();
  expect(state.queries.every((q:string)=>!q.includes('aiOnly')&&!q.includes('aiInvolved'))).toBeTruthy();
  await expect(page.locator('#blazor-error-ui')).not.toBeVisible();
 });
}
test('Back during pending search preserves the restored page and URL',async({page})=>{
 await page.goto('/incidents?page=2');await expect(page.getByText('26-50 of 60')).toBeVisible();
 const search=page.getByRole('textbox',{name:'Search tickets'});
 await search.fill('59');await expect(page.getByText('Synthetic ticket 59',{exact:true})).toBeVisible();
 await search.fill('pending');await page.goBack();
 await expect(page.getByText('26-50 of 60')).toBeVisible();
 await page.waitForTimeout(500);
 await expect(page).toHaveURL(/page=2/);await expect(search).toHaveValue('');
 await expect(page.getByText('26-50 of 60')).toBeVisible();
});
test('cancelled search cannot replace newer data; error differs from no matches',async({page,request})=>{
 await page.goto('/incidents');
 await expect(page.getByText('1-25 of 60')).toBeVisible();
 const search=page.getByRole('textbox',{name:'Search tickets'});
 await search.fill('slow');
 await expect.poll(async()=>JSON.stringify(await(await request.get(fixture+'/state')).json())).toContain('q=slow');
 await search.fill('59');await expect(page.getByText('Synthetic ticket 59',{exact:true})).toBeVisible();
 await page.waitForTimeout(1300);await expect(page.getByText('Synthetic ticket 59',{exact:true})).toBeVisible();
 await request.get(fixture+'/fault?mode=error');await search.fill('58');
 await expect(page.getByText('Unable to load tickets. Check the filters and try again.')).toBeVisible();
 await page.getByRole('button',{name:'Retry',exact:true}).click();await expect(page.getByText('Synthetic ticket 58',{exact:true})).toBeVisible();
 await search.fill('missing');await expect(page.getByText('No tickets match these filters.')).toBeVisible();
});
for(const module of ['incidents','requests','changes']) for(const width of [320,768,1440,1920]) for(const theme of ['light','dark']) {
 test(`responsive ${module} filter panel ${width}px ${theme}`,async({page},info)=>{
  await page.addInitScript(value=>localStorage.setItem('helpdesk.theme.preference',value),theme);
  await page.setViewportSize({width,height:900});
  await page.goto('/'+module);await expect(page.getByText('1-25 of 60')).toBeVisible();
  await expect(page.locator('html')).toHaveAttribute('data-helpdesk-theme',theme);
  await page.getByRole('button',{name:'Filters (0)'}).click();
  await expect(page.getByLabel('From date', {exact:true})).toBeVisible();
  expect(await page.evaluate(()=>document.documentElement.scrollWidth<=window.innerWidth+1)).toBeTruthy();
  await page.locator('.ticket-filters').screenshot({path:info.outputPath(`filters-panel-${width}-${theme}.png`)});
  await captureTables(page); await page.screenshot({path:info.outputPath(`filters-${width}-${theme}.png`),fullPage:true});
 });
}

test('multi-dimension controls, time validation, sorting and page size use server query state',async({page,request})=>{
 await page.goto('/incidents');await expect(page.getByText('1-25 of 60')).toBeVisible();
 await page.getByRole('button',{name:'Filters (0)'}).click();
 await page.getByLabel('For',{exact:true}).fill('Contact');await page.getByRole('option',{name:'Contact (contact@example.test)',exact:true}).click();
 await page.getByLabel('Priority',{exact:true}).click();await page.getByRole('option',{name:'High',exact:true}).click();await page.keyboard.press('Escape');
 await expect(page.getByText('1-25 of 30')).toBeVisible();
 await page.getByLabel('State',{exact:true}).click();await page.getByRole('option',{name:'New',exact:true}).click();await page.keyboard.press('Escape');
 await page.getByLabel('Unassigned',{exact:true}).check();
 await page.getByLabel('Assignee',{exact:true}).fill('technician');await page.getByRole('option',{name:'Synthetic technician',exact:true}).click();
 // Wait for the URL-driven filter state to hydrate before editing its time draft.
 await expect(page).toHaveURL(url=>url.searchParams.get('assigneeId')==='staff');
 await expect(page.getByRole('button',{name:'Remove Assignee: Synthetic technician',exact:true})).toBeVisible();
 await page.getByLabel('From date', {exact:true}).fill('2026-10-16');await page.getByLabel('To date', {exact:true}).fill('2026-10-14');
 await page.getByRole('button',{name:'Apply time range'}).click();await expect(page.getByText('From must be earlier than To.')).toBeVisible();
 await page.getByLabel('From date', {exact:true}).fill('2026-10-15');await page.getByLabel('To date', {exact:true}).fill('2026-10-15');
 await expect(page.getByLabel('Timezone',{exact:true})).toHaveCount(0);await page.getByRole('button',{name:'Apply time range'}).click();
 await expect(page.getByText('1-25 of 30')).toBeVisible();
 await page.getByRole('combobox',{name:'Sort by',exact:true}).click();await page.getByRole('option',{name:'Tracking ID',exact:true}).click();
 await page.getByLabel('Descending',{exact:true}).uncheck();
 await expect(page.getByText('SYN-000',{exact:true})).toBeVisible();
 await page.locator('.mud-table-pagination-select').click();await page.getByRole('option',{name:'50',exact:true}).click();
 await expect(page.getByText('1-30 of 30')).toBeVisible();
 const queries=(await(await request.get(fixture+'/state')).json()).queries;const last=new URL(queries.at(-1),'http://fixture.test');
 expect(last.searchParams.get('pageSize')).toBe('50');expect(last.searchParams.get('page')).toBe('1');
 expect(last.searchParams.get('forId')).toBe('contact');expect(last.searchParams.get('assigneeId')).toBe('staff');
 expect(last.searchParams.get('stateValues')).toBe('New');expect(last.searchParams.get('priority')).toBe('High');
 expect(last.searchParams.get('from')).toContain('2026-10-14T22:00:00');expect(last.searchParams.get('to')).toContain('2026-10-15T22:00:00');
});

for (const module of ['incidents','requests','changes']) {
 if(module!=='changes')test(`${module} denied state write stays unavailable after readable refresh and filters`,async({page,request})=>{
  await page.goto('/'+module);await expect(page.getByText('1-25 of 60')).toBeVisible();
  const trigger=page.locator('tbody tr').first().locator('button.state-trigger');
  await trigger.click();await request.get(fixture+'/permissions?mode=reader');
  await page.getByRole('menuitem',{name:'In Progress',exact:true}).click();
  await expect(page.getByRole('alert').filter({hasText:'Reload this page to refresh access'})).toBeVisible();
  await expect(page.getByRole('menuitem',{name:'In Progress',exact:true})).toHaveCount(0);
  await page.getByRole('menuitem',{name:'Reload current state',exact:true}).click();
  await expect(trigger).toHaveAttribute('aria-expanded','false');await trigger.click();
  await expect(page.getByRole('alert').filter({hasText:'Reload this page to refresh access'})).toBeVisible();
  await expect(page.locator('.ticket-state-popover.mud-popover-open .state-popup-choice')).toHaveCount(0);
  await page.keyboard.press('Escape');await expect(trigger).toBeFocused();
  await page.getByRole('textbox',{name:'Search tickets'}).fill('Synthetic');
  await expect(page).toHaveURL(url=>url.searchParams.get('search')==='Synthetic');await expect(trigger).toHaveAttribute('aria-expanded','false');
  await trigger.click();await expect(page.getByRole('alert').filter({hasText:'Reload this page to refresh access'})).toBeVisible();
  await expect(page.locator('.ticket-state-popover.mud-popover-open .state-popup-choice')).toHaveCount(0);
  const state=await(await request.get(fixture+'/state')).json();expect(state.mutations).toHaveLength(1);expect(state.details).toHaveLength(1);
  expect(state.rows.find(item=>item.id==='row-59').state).toBe(0);
 });
 test(`${module} state destination is reachable and applied with only the keyboard`,async({page,request})=>{
  await page.goto('/'+module);await expect(page.getByText('1-25 of 60')).toBeVisible();
  const trigger=page.locator('tbody tr').first().locator('button.state-trigger');
  await expect(trigger).toBeEnabled();
  await trigger.focus();await page.keyboard.press('ArrowDown');
  const first=page.getByRole('menuitem',{name:module==='changes'?'Submit':'Waiting Reply',exact:true});
  await expect(first).toBeFocused();
  expect((await(await request.get(fixture+'/state')).json()).mutations).toHaveLength(0);
  await page.keyboard.press('Enter');
  await expect(trigger).toHaveText(module==='changes'?/Pending Approval/:/Waiting Reply/);
  expect((await(await request.get(fixture+'/state')).json()).mutations).toHaveLength(1);
 });
 test(`${module} state popup supports keyboard dismissal, one confirmed write and persisted readback`,async({page,request})=>{
  await page.goto('/'+module);
  await expect(page.getByText('1-25 of 60')).toBeVisible();
  const row=page.locator('tbody tr').filter({has:page.getByText('SYN-059',{exact:true})});
  const trigger=row.locator('button.state-trigger');
  const original=page.url();
  await expect(trigger).toBeEnabled();
  await page.evaluate(()=>{
   const events={keys:[] as {key:string;prevented:boolean}[],clicks:[] as number[]};
   (window as any).__stateActivationEvents=events;
   window.addEventListener('keydown',event=>{if((event.key==='Enter'||event.key===' ')&&(event.target as Element).closest('button.state-trigger')) events.keys.push({key:event.key,prevented:event.defaultPrevented});});
   window.addEventListener('click',event=>{if((event.target as Element).closest('button.state-trigger')) events.clicks.push(event.detail);});
  });
  // Assistive-technology clicks remain valid; keyboard opening must not also
  // dispatch the native button click and toggle the newly opened menu closed.
  await trigger.evaluate(element=>(element as HTMLButtonElement).click());
  await expect(page.getByText(module==='changes'?'Current: Draft':'Current: New',{exact:true})).toBeVisible();
  await page.keyboard.press('Escape');
  await expect(trigger).toHaveAttribute('aria-expanded','false');
  await expect(trigger).toBeFocused();
  await trigger.focus();await page.keyboard.press('Enter');
  await expect(trigger).toHaveAttribute('aria-expanded','true');
  await expect(page.getByText(module==='changes'?'Current: Draft':'Current: New',{exact:true})).toBeVisible();
  await expect(page.getByRole('menuitem',{name:module==='changes'?'Submit':'In Progress',exact:true})).toBeVisible();
  await expect(page.locator('.ticket-state-popover').getByRole('alert')).toHaveCount(0);
  expect((await(await request.get(fixture+'/state')).json()).mutations).toHaveLength(0);
  await page.keyboard.press('Escape');
  await expect(trigger).toHaveAttribute('aria-expanded','false');
  await expect(trigger).toBeFocused();
  expect(page.url()).toBe(original);
  await page.keyboard.press('Space');
  await expect(page.getByRole('menuitem',{name:module==='changes'?'Submit':'Waiting Reply',exact:true})).toBeFocused();
  expect(await page.evaluate(()=>(window as any).__stateActivationEvents)).toEqual({keys:[{key:'Enter',prevented:true},{key:' ',prevented:true}],clicks:[0]});
  await page.keyboard.press('Escape');
  await expect(trigger).toHaveAttribute('aria-expanded','false');
  await expect(trigger).toBeFocused();
  await trigger.click();
  const outside=await page.getByRole('heading',{name:module[0].toUpperCase()+module.slice(1),exact:true}).boundingBox();
  const outsidePoint={x:outside!.x+outside!.width/2,y:outside!.y+outside!.height/2};
  await expect.poll(()=>page.evaluate(point=>document.elementFromPoint(point.x,point.y)?.classList.contains('ticket-state-overlay'),outsidePoint)).toBe(true);
  await page.mouse.click(outsidePoint.x,outsidePoint.y);
  await expect(trigger).toHaveAttribute('aria-expanded','false');
  await expect(trigger).toBeFocused();
  expect((await(await request.get(fixture+'/state')).json()).mutations).toHaveLength(0);
  await trigger.click();
  await expect.poll(()=>page.evaluate(()=>document.elementFromPoint(1,1)?.classList.contains('ticket-state-overlay'))).toBe(true);
  const layers=await page.evaluate(()=>({
   popup:parseInt(getComputedStyle(document.querySelector('.ticket-state-popover.mud-popover-open')!).zIndex),
   overlay:parseInt(getComputedStyle(document.querySelector('.ticket-state-overlay')!).zIndex),
   appbar:parseInt(getComputedStyle(document.querySelector('.mud-appbar')!).zIndex),
   dialog:parseInt(getComputedStyle(document.documentElement).getPropertyValue('--mud-zindex-dialog'))
  }));
  expect(layers.overlay).toBeGreaterThan(layers.appbar);expect(layers.popup).toBeGreaterThan(layers.overlay);expect(layers.popup).toBeLessThan(layers.dialog);
  await page.mouse.click(1,1);
  await expect(trigger).toHaveAttribute('aria-expanded','false');await expect(trigger).toBeFocused();
  expect((await(await request.get(fixture+'/state')).json()).mutations).toHaveLength(0);
  await trigger.click();
  await request.get(fixture+'/fault?mode=state-slow');
  const action=page.getByRole('menuitem',{name:module==='changes'?'Submit':'In Progress',exact:true});
  await action.dblclick();
  await expect(trigger).toBeDisabled();
  await expect(trigger).toHaveText(module==='changes'?/Pending Approval/:/In Progress/);
  await expect(trigger).toBeEnabled();
  let state=await(await request.get(fixture+'/state')).json();
  expect(state.mutations).toHaveLength(1);
  expect(state.mutations[0].path).toBe(`/api/v1/${module}/row-59/${module==='changes'?'lifecycle':'state'}`);
  expect(state.details).toEqual([]);
  expect(page.url()).toBe(original);
  await page.reload();
  await expect(page.locator('tbody tr').filter({has:page.getByText('SYN-059',{exact:true})}).locator('button.state-trigger')).toHaveText(module==='changes'?/Pending Approval/:/In Progress/);
  state=await(await request.get(fixture+'/state')).json();expect(state.mutations).toHaveLength(1);
  await expect(page.locator('#blazor-error-ui')).not.toBeVisible();
 });
 test(`${module} rejected state update retains state and requires reload before retry`,async({page,request})=>{
  await page.goto('/'+module);await expect(page.getByText('1-25 of 60')).toBeVisible();
  const trigger=page.locator('tbody tr').first().locator('button.state-trigger');
  await trigger.click();await request.get(fixture+'/fault?mode=state-conflict');
  await page.getByRole('menuitem',{name:module==='changes'?'Submit':'In Progress',exact:true}).click();
  await expect(page.getByRole('alert').filter({hasText:/changed while|updated during/})).toBeVisible();
  await expect(trigger).toHaveText(module==='changes'?/Draft/:/New/);
  await expect(page.getByRole('menuitem',{name:module==='changes'?'Submit':'In Progress',exact:true})).toHaveCount(0);
  expect((await(await request.get(fixture+'/state')).json()).mutations).toHaveLength(1);
  await page.getByRole('menuitem',{name:'Reload current state',exact:true}).click();
  // The authoritative read refreshes the list and replaces its row component.
  await expect(trigger).toHaveAttribute('aria-expanded','false');
  await trigger.click();
  await page.getByRole('menuitem',{name:module==='changes'?'Submit':'In Progress',exact:true}).click();
  await expect(trigger).toHaveText(module==='changes'?/Pending Approval/:/In Progress/);
  expect((await(await request.get(fixture+'/state')).json()).mutations).toHaveLength(2);
 });
 test(`${module} lost mutation response sends once and requires authoritative readback`,async({page,request})=>{
  await page.goto('/'+module);await expect(page.getByText('1-25 of 60')).toBeVisible();
  const trigger=page.locator('tbody tr').first().locator('button.state-trigger');
  await trigger.click();await request.get(fixture+'/fault?mode=state-lost');
  const destination=module==='changes'?'Submit':'In Progress';
  await page.getByRole('menuitem',{name:destination,exact:true}).click();
  await expect(page.locator('.ticket-state-popover').getByRole('alert')).toContainText(/could not be (updated|confirmed)/);
  await expect(trigger).toHaveText(module==='changes'?/Draft/:/New/);
  await expect(page.getByRole('menuitem',{name:destination,exact:true})).toHaveCount(0);
  let state=await(await request.get(fixture+'/state')).json();expect(state.mutations).toHaveLength(1);
  const saved=state.rows.find(item=>item.id==='row-59');expect(module==='changes'?saved.lifecycleState:saved.state).toBe(module==='changes'?2:3);
  await page.getByRole('menuitem',{name:'Reload current state',exact:true}).click();
  await expect(trigger).toHaveText(module==='changes'?/Pending Approval/:/In Progress/);
  state=await(await request.get(fixture+'/state')).json();expect(state.mutations).toHaveLength(1);expect(state.details).toHaveLength(1);
  await page.reload();await expect(trigger).toHaveText(module==='changes'?/Pending Approval/:/In Progress/);
  expect((await(await request.get(fixture+'/state')).json()).mutations).toHaveLength(1);
 });
 test(`${module} completion refreshes filtered counts without losing valid search sort or page`,async({page,request})=>{
  if(module==='changes') await request.get(fixture+'/row?id=row-51&lifecycle=3');
  const url=`/${module}?customerOrgId=org-b&q=Synthetic&page=2&pageSize=25&sort=trackingId&descending=false`;
  await page.goto(url);await expect(page.getByText('26-30 of 30')).toBeVisible();
  const original=page.url();
  const row=page.locator('tbody tr').filter({has:page.getByText('SYN-051',{exact:true})});
  await row.locator('input[type=checkbox]').check();
  await expect(page.getByRole('button', { name: 'Bulk actions, 1 selected', exact: true })).toBeVisible();
  await row.locator('button.state-trigger').click();
  await page.getByRole('menuitem',{name:module==='changes'?'Implemented - Success':'Resolved',exact:true}).click();
  await expect(page.getByText('26-29 of 29')).toBeVisible();
  await expect(page.getByText('SYN-051',{exact:true})).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Bulk actions, 1 selected', exact: true })).toHaveCount(0);
  expect(page.url()).toBe(original);
  await expect(page.getByRole('textbox',{name:'Search tickets'})).toHaveValue('Synthetic');
  await expect(page.getByRole('region',{name:'Ticket results'})).toBeFocused();
  await page.getByRole('button',{name:`Show historic ${module}`,exact:true}).click();
  await expect(page.getByText('SYN-051',{exact:true})).toBeVisible();
  await expect(page.locator('#blazor-error-ui')).not.toBeVisible();
 });
}

for(const module of ['incidents','requests','changes']) for(const width of [320,1440]) for(const theme of ['light','dark']) {
 test(`state popup ${module} ${width}px ${theme}`,async({page},info)=>{
  await page.addInitScript(value=>localStorage.setItem('helpdesk.theme.preference',value),theme);
  await page.setViewportSize({width,height:900});await page.goto('/'+module);
  await expect(page.getByText('1-25 of 60')).toBeVisible();
  const trigger=page.locator('tbody tr').first().locator('button.state-trigger');
  await trigger.click();
   const popup=page.locator('.ticket-state-popover.mud-popover-open');
  await expect(popup).toBeVisible();
  await expect(page.getByText(module==='changes'?'Current: Draft':'Current: New',{exact:true})).toBeVisible();
  const bounds=await popup.boundingBox();expect(bounds).not.toBeNull();
  expect(bounds!.x).toBeGreaterThanOrEqual(0);expect(bounds!.x+bounds!.width).toBeLessThanOrEqual(width+1);
  expect(await page.evaluate(()=>document.documentElement.scrollWidth<=window.innerWidth+1)).toBeTruthy();
  await popup.screenshot({path:info.outputPath(`state-popup-${module}-${width}-${theme}.png`)});
  await page.keyboard.press('Escape');await expect(trigger).toBeFocused();
 });
}

test('change popup explains outstanding approvals and template prerequisites',async({page,request})=>{
 await request.get(fixture+'/row?id=row-59&lifecycle=2&pending=true');
 await page.goto('/changes');await expect(page.getByText('1-25 of 60')).toBeVisible();
 const trigger=page.locator('tbody tr').first().locator('button.state-trigger');
 await trigger.click();
 await expect(page.getByText('Outstanding approvals must be completed in the change details.')).toBeVisible();
 await expect(page.getByRole('menuitem',{name:/Approved For Implementation/})).toHaveAttribute('aria-disabled','true');
 await expect(page.getByRole('menuitem',{name:'Open details and approvals',exact:true})).toBeVisible();
 await page.keyboard.press('Escape');
 await request.get(fixture+'/row?id=row-59&lifecycle=4&pending=false&template=false');await page.reload();
 await trigger.click();
 await expect(page.getByText('Complete the change template in the details before implementing.')).toHaveCount(3);
 expect((await(await request.get(fixture+'/state')).json()).mutations).toHaveLength(0);
});

test('read-only actors have state indicators without an update affordance',async({page,context,request})=>{
 await request.get(fixture+'/permissions?mode=reader');await context.clearCookies();await page.goto('/auth/development');
 for(const module of ['incidents','requests','changes']) {
  await page.goto('/'+module);await expect(page.getByText('1-25 of 60')).toBeVisible();
  await expect(page.locator('button.state-trigger')).toHaveCount(0);
 }
 expect((await(await request.get(fixture+'/state')).json()).mutations).toHaveLength(0);
});

test('legacy change cancellation preserves explanation through conflict and reconciles a lost response', async ({ page, request }, info) => {
  await request.get(fixture + '/row?id=row-0&template=false');
  await page.goto('/changes?sort=trackingId&descending=false');
  const row = page.getByRole('row').filter({ has: page.getByText('SYN-000', { exact: true }) });
  const trigger = row.getByLabel('Update change state: Draft', { exact: true });
  await expect(trigger).toBeEnabled();
  await trigger.press('Enter');
  await expect(page.getByRole('menuitem', { name: 'Submit', exact: true })).toBeVisible();
  await page.getByRole('menuitem', { name: 'Cancel', exact: true }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog).toContainText('SYN-000 · Synthetic ticket 0');
  await expect(dialog.getByRole('textbox', { name: 'Explanation' })).toBeFocused();
  await page.keyboard.press('Escape');
  await expect(dialog).toBeHidden();
  await expect(trigger).toBeFocused();
  expect((await (await request.get(fixture + '/state')).json()).mutations).toEqual([]);

  await trigger.click();
  await page.getByRole('menuitem', { name: 'Cancel', exact: true }).click();
  const explanation = dialog.getByRole('textbox', { name: 'Explanation' });
  await explanation.fill('Synthetic plan discontinued');
  await dialog.screenshot({ path: info.outputPath('draft-cancellation-dialog.png') });
  await request.get(fixture + '/fault?mode=state-conflict');
  await dialog.getByRole('button', { name: 'Confirm cancellation' }).click();
  await dialog.getByRole('button', { name: 'Reload current state' }).click();
  await expect(explanation).toHaveValue('Synthetic plan discontinued');

  await request.get(fixture + '/fault?mode=state-lost');
  await dialog.getByRole('button', { name: 'Confirm cancellation' }).click();
  await dialog.getByRole('button', { name: 'Reload current state' }).click();
  await expect(dialog).toBeHidden();
  await expect(row).toHaveCount(0);
  await page.getByRole('button', { name: 'Show historic changes' }).click();
  await expect(row).toContainText('Cancelled');
  await expect(page.locator('#blazor-error-ui')).toBeHidden();
  expect((await (await request.get(fixture + '/state')).json()).mutations).toHaveLength(2);
  await row.screenshot({ path: info.outputPath('cancelled-change-history.png') });
});

test('a legacy draft can be cancelled from the table without an explanation', async ({ page, request }) => {
  await request.get(fixture + '/row?id=row-0&template=false');
  await page.goto('/changes?sort=trackingId&descending=false');
  const row = page.getByRole('row').filter({ has: page.getByText('SYN-000', { exact: true }) });
  await row.getByLabel('Update change state: Draft', { exact: true }).click();
  await page.getByRole('menuitem', { name: 'Cancel', exact: true }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByRole('textbox', { name: 'Explanation' })).toHaveValue('');
  await dialog.getByRole('button', { name: 'Confirm cancellation' }).click();
  await expect(row).toHaveCount(0);
  await page.getByRole('button', { name: 'Show historic changes' }).click();
  await expect(page).toHaveURL(/view=historic/);
  await page.reload();
  await expect(row).toContainText('Cancelled');
});

test('cancel selected submits exactly one full page and leaves the remaining changes active', async ({ page, request }, info) => {
  await page.goto('/changes?view=active&q=Synthetic&sort=trackingId&descending=false');
  await expect(page.getByText('1-25 of 60')).toBeVisible();
  await page.locator('thead input[type=checkbox]').check();
  await expect(page.getByRole('button', { name: 'Bulk actions, 25 selected', exact: true })).toBeVisible();
  await page.getByRole('button', { name: /^Bulk actions/ }).click();
  await page.locator('.helpdesk-bulk-action-picker').click();
  await page.getByRole('option', { name: 'Cancel selected' }).click();
  await page.getByRole('button', { name: 'Run', exact: true }).click();
  await expect(page.locator('.bulk-options')).toHaveCount(0);
  const dialog = page.getByRole('dialog');
  await expect(dialog).toContainText('Cancel 25 selected changes?');
  await dialog.getByRole('button', { name: 'Confirm cancellation' }).dblclick();
  await expect(dialog.getByText(/SYN-000.*Cancelled/)).toBeVisible();
  await dialog.screenshot({ path: info.outputPath('cancel-selected-results.png') });
  await dialog.getByRole('button', { name: 'Done' }).click();
  await expect(page.getByText('1-25 of 35')).toBeVisible();
  await expect(page.getByRole('button', { name: 'Bulk actions, 25 selected', exact: true })).toHaveCount(0);
  await expect(page.getByRole('textbox', { name: 'Search tickets' })).toHaveValue('Synthetic');
  const state = await (await request.get(fixture + '/state')).json();
  expect(state.mutations).toHaveLength(1);
  expect(state.mutations[0].body.selection).toHaveLength(25);
  expect(state.rows.filter(row => row.lifecycleState === 7)).toHaveLength(25);
  expect(state.rows.find(row => row.id === 'row-25').lifecycleState).toBe(0);
});

test('cancel selected moves off an emptied last page and keeps search and sort', async ({ page }) => {
  await page.goto('/changes?view=active&q=Synthetic&page=3&sort=trackingId&descending=false');
  await expect(page.getByText('51-60 of 60')).toBeVisible();
  await page.locator('thead input[type=checkbox]').check();
  await expect(page.getByRole('button', { name: 'Bulk actions, 10 selected', exact: true })).toBeVisible();
  await page.getByRole('button', { name: /^Bulk actions/ }).click();
  await page.locator('.helpdesk-bulk-action-picker').click();
  await page.getByRole('option', { name: 'Cancel selected' }).click();
  await page.getByRole('button', { name: 'Run', exact: true }).click();
  await expect(page.locator('.bulk-options')).toHaveCount(0);
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('button', { name: 'Confirm cancellation' }).click();
  await dialog.getByRole('button', { name: 'Done' }).click();
  await expect(page.getByText('26-50 of 50')).toBeVisible();
  await expect(page).toHaveURL(/search=Synthetic/);
  await expect(page).toHaveURL(/sort=trackingId/);
  await expect(page).toHaveURL(/page=2/);
});

test('cancel selected retains the conflicted row and explanation after cancelling a valid row', async ({ page, request }) => {
  await page.goto('/changes?q=Synthetic&sort=trackingId&descending=false');
  await expect(page.getByText('1-25 of 60')).toBeVisible();
  const rows = page.locator('tbody input[type=checkbox]');
  await rows.nth(0).check();
  await rows.nth(1).check();
  await request.get(fixture + '/row?id=row-1&lifecycle=3');
  await page.getByRole('button', { name: /^Bulk actions/ }).click();
  await page.locator('.helpdesk-bulk-action-picker').click();
  await page.getByRole('option', { name: 'Cancel selected' }).click();
  await page.getByRole('button', { name: 'Run', exact: true }).click();
  await expect(page.locator('.bulk-options')).toHaveCount(0);
  const dialog = page.getByRole('dialog');
  await dialog.getByRole('textbox', { name: 'Explanation' }).fill('Synthetic shared explanation');
  await dialog.getByRole('button', { name: 'Confirm cancellation' }).click();
  await expect(dialog.getByText(/SYN-000.*Cancelled/)).toBeVisible();
  await expect(dialog.getByText(/SYN-001.*Review the current change/)).toBeVisible();
  await dialog.getByRole('button', { name: 'Done' }).click();
  await expect(page.getByRole('button', { name: 'Bulk actions, 1 selected', exact: true })).toBeVisible();
  await page.getByRole('button', { name: /^Bulk actions/ }).click();
  await page.locator('.helpdesk-bulk-action-picker').click();
  await page.getByRole('option', { name: 'Cancel selected' }).click();
  await page.getByRole('button', { name: 'Run', exact: true }).click();
  await expect(page.locator('.bulk-options')).toHaveCount(0);
  await expect(dialog.getByRole('textbox', { name: 'Explanation' })).toHaveValue('Synthetic shared explanation');
  await dialog.getByRole('button', { name: 'Dismiss' }).click();
  await expect(page.getByText('1-25 of 59')).toBeVisible();
});

test('failed implementation requires an explanation and works at native 200% zoom', async ({ browser, request }, info) => {
  await request.get(fixture + '/row?id=row-0&lifecycle=3');
  const mode = { theme: 'dark', width: 1366, height: 900, zoom: 2, custom: false };
  await reviewPage(browser, 'https://127.0.0.1:5200', mode,
    async page => {
      await page.goto('/changes?sort=trackingId&descending=false');
      const row = page.getByRole('row').filter({ has: page.getByText('SYN-000', { exact: true }) });
      await row.getByLabel(/^Update change state: Approved/).click();
      await page.getByRole('menuitem', { name: 'Implemented - Failed', exact: true }).click();
      const dialog = page.getByRole('dialog');
      const confirm = dialog.getByRole('button', { name: 'Record failed implementation' });
      await expect(confirm).toBeDisabled();
      await dialog.getByRole('textbox', { name: 'Explanation' }).fill('Synthetic validation failed');
      await expect(confirm).toBeInViewport();
      await reviewCapture(page, info, mode, 'failed-implementation-200-percent', []);
      await confirm.click();
      await expect(row).toHaveCount(0);
      await page.getByRole('button', { name: 'Show historic changes' }).click();
      await expect(row).toContainText('Implemented - Failed');
      await expect(page.locator('#blazor-error-ui')).toBeHidden();
    });
});

// Opt-in geometry and synthetic screenshots for the owner table inventory.
test.afterEach(async ({ page }) => { await captureTables(page); });

import { verifyBulkSelection } from './bulk-selection';
for (const module of ['incidents', 'requests', 'changes']) for (const width of [1440, 1024, 390]) {
 test(`${module} stationary bulk selection at ${width}`, async ({page}) => {
  await verifyBulkSelection(page, module, width);
 });
}

for (const module of ['incidents','requests','changes']) {
 test(module + ' shares a confirmed queue assignment across header and details', async ({page,request}) => {
  test.setTimeout(90000);
  await page.goto('/'+module+'/row-1');
  await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
  const header = page.locator('.ticket-header-actions');
  const pair = page.locator('.ticket-assignment-pair');
  const labels = page.getByTestId('ticket-assigned-queue');
  await expect(labels).toHaveText(['Main Queue','Main Queue']);
  await expect(pair.locator('.assignee-selector')).toBeVisible();
  const dialog = page.getByRole('dialog');
  const destination = dialog.getByRole('combobox', {name:'Destination queue'});
  await header.getByRole('button', {name:'Move to queue'}).click();
  await expect(destination).toBeFocused();
  await destination.fill('Application');
  await page.getByRole('option',{name:'Application Vendor'}).click();
  await dialog.getByRole('button',{name:'Cancel', exact:true}).click();
  await expect(labels).toHaveText(['Main Queue','Main Queue']);
  expect((await (await request.get(fixture+'/state')).json()).mutations).toEqual([]);
  for (const [surface, name] of [[pair,'Application Vendor'],[header,'Infrastructure'],[pair,'Main Queue']] as const) {
   await surface.getByRole('button',{name:/^(Choose queue|Move to queue)/}).click();
   await expect(destination).toBeFocused();
   await destination.fill(name);
   await page.getByRole('option',{name,exact:true}).click();
   await dialog.getByRole('button',{name:'Move ticket',exact:true}).click();
   await expect(labels).toHaveText([name,name]);
   await page.reload();
   await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
   await expect(labels).toHaveText([name,name]);
  }
  const writes = (await (await request.get(fixture+'/state')).json()).mutations;
  expect(writes.map((x:any)=>[x.body.supportGroupId,x.body.tickets[0].expectedVersion])).toEqual([
   ['app-vendor',0], ['infrastructure',1], [null,2]
  ]);
 });
}

for (const module of ['incidents', 'requests']) {
 test(module + ' denies a bulk state change without losing selection, then retries', async ({page,request})=>{
  await page.goto('/'+module+'?sort=trackingId&descending=false');
  await page.locator('tbody input[type=checkbox]').first().check();
  const trigger = page.getByRole('button',{name:'Bulk actions, 1 selected'});
  for (const mode of ['deny-bulk','']) {
   await request.get(fixture+'/fault?mode='+mode);
   await trigger.click();
   await page.locator('.helpdesk-bulk-state-picker').click();
   await page.getByRole('option',{name:'InProgress',exact:true}).click();
   await page.locator('.bulk-options').getByRole('button',{name:'Update'}).click();
   if (mode) {
    await expect(page.getByText('Bulk update failed')).toBeVisible();
    await expect(trigger).toBeEnabled();
   }
  }
  await expect(page.getByRole('button',{name:'Bulk actions, 0 selected'})).toBeDisabled();
  expect((await (await request.get(fixture+'/state')).json()).mutations).toEqual([
    {path:'/api/v1/'+module+'/bulk/state',body:{ids:['row-0'],newState:3,comment:null}}
  ]);
 });
}

for (const [action, endpoint] of [['Delete','delete'],['Mark as Marketing/Spam','marketing-spam']]) {
 test('incident ' + action + ' requires explicit confirmation', async ({page,request})=>{
  await page.goto('/incidents?sort=trackingId&descending=false');
  await page.locator('tbody input[type=checkbox]').first().check();
  for (const confirm of ['Cancel',action]) {
   await page.getByRole('button',{name:'Bulk actions, 1 selected'}).click();
   await page.locator('.helpdesk-bulk-action-picker').click();
   await page.getByRole('option',{name:action,exact:true}).click();
   await page.getByRole('button',{name:'Run',exact:true}).click();
   await page.getByRole('dialog').getByRole('button',{name:confirm,exact:true}).click();
   if (confirm === 'Cancel') expect((await (await request.get(fixture+'/state')).json()).mutations).toEqual([]);
  }
  await expect(page.getByRole('button',{name:'Bulk actions, 0 selected'})).toBeDisabled();
  expect((await (await request.get(fixture+'/state')).json()).mutations).toEqual([
    {path:'/api/v1/incidents/bulk/'+endpoint,body:{ids:['row-0']}}
  ]);
 });
}

test('request closure and multi-ticket queue moves keep separate confirmations', async ({page,request})=>{
 test.setTimeout(60000);
 await page.goto('/requests?sort=trackingId&descending=false');
 const boxes = page.locator('tbody input[type=checkbox]');
 await boxes.nth(0).check();
 await boxes.nth(2).check();
 const trigger = page.getByRole('button',{name:'Bulk actions, 2 selected'});
 await trigger.click();
 await page.getByRole('button',{name:'Close selected requests'}).click();
 await page.getByRole('textbox',{name:/Reason/}).fill('Synthetic closure');
 await page.getByRole('button',{name:'Confirm closure'}).click();
 await page.getByRole('button',{name:'Done'}).click();
 await expect(trigger).toHaveCount(0);
 await boxes.nth(0).check();
 await boxes.nth(2).check();
 await trigger.click();
 await page.locator('.bulk-options').getByRole('button',{name:'Move to queue'}).click();
 const destination = page.getByRole('combobox',{name:'Destination queue'});
 await expect(destination).toBeFocused();
 await destination.fill('Infrastructure');
 await page.getByRole('option',{name:'Infrastructure'}).click();
 await page.getByRole('button',{name:'Move 2 tickets'}).click();
 await expect(trigger).toHaveCount(0);
 const writes = (await (await request.get(fixture+'/state')).json()).mutations;
 expect(writes.map((x:any)=>x.path)).toEqual(['/api/v1/requests/bulk/close','/api/v1/ticket-queues/request/assignment']);
 expect(writes[0].body.selection.map((x:any)=>x.id)).toEqual(['row-0','row-2']);
 expect(writes[1].body.tickets).toEqual([{id:'row-0',expectedVersion:1},{id:'row-2',expectedVersion:0}]);
});

test('queue lookup is lazy, retries denial and ignores superseded results', async ({page,request})=>{
 test.setTimeout(60000);
 await page.goto('/incidents?sort=trackingId&descending=false');
 await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive','true');
 await expect(page.getByTestId('ticket-assigned-queue')).toHaveCount(25);
 const state = async () => (await request.get(fixture+'/state')).json();
 expect((await state()).queueQueries).toEqual([]);
 const row = page.locator('tbody tr').nth(1);
 await request.get(fixture+'/fault?mode=queue-denied');
 await row.getByRole('button',{name:'Move to queue'}).click();
 const destination = page.getByRole('combobox',{name:'Destination queue'});
 await expect(destination).toBeFocused();
 await destination.fill('A');
 await expect(page.getByText('Access to queues is unavailable.')).toBeVisible();
 await expect(page.getByText('Internal fixture detail')).toHaveCount(0);
 await request.get(fixture+'/fault?mode=queue-empty');
 await page.getByRole('button',{name:'Retry destination queue'}).click();
 await expect(page.getByText('No eligible queues.').first()).toBeVisible();
 await request.get(fixture+'/fault?mode=');
 await destination.fill('Nonexistent');
 await expect(page.getByText('No matching queues.')).toBeVisible();
 await destination.fill('Application');
 await expect.poll(async () => (await state()).queueQueries.some((q:string)=>new URLSearchParams(q).get('q')==='Application')).toBe(true);
 await destination.fill('Infra');
 await expect(page.getByRole('option',{name:'Infrastructure'})).toBeVisible();
 await page.waitForTimeout(700);
 await expect(page.getByRole('option')).toHaveCount(1);
 await page.getByRole('option',{name:'Infrastructure'}).click();
 const move = page.getByRole('button',{name:'Move ticket',exact:true});
 for (const [fault, message] of [['queue-conflict',/An assignment changed/],['transfer-denied',/unavailable for transfer/]] as const) {
  await request.get(fixture+'/fault?mode='+fault);
  await move.click();
  await expect(page.getByText(message)).toBeVisible();
  await expect(page.getByText('Internal fixture detail')).toHaveCount(0);
  await expect(row.getByTestId('ticket-assigned-queue')).toHaveText('Main Queue');
  expect((await state()).mutations).toEqual([]);
 }
 await page.getByRole('button',{name:'Cancel',exact:true}).click();
 await expect(row.getByRole('button',{name:'Move to queue'})).toBeFocused();
});

test.describe('mobile ticket assignment',()=>{
 test.use({hasTouch:true,viewport:{width:390,height:844}});
 test('long subject and queue fit custom palette and touch controls', async ({page,request})=>{
  const ticket = await (await request.get(fixture+'/long-queue')).json();
  await page.goto('/incidents/row-0');
  await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive','true');
  await page.addStyleTag({content:':root { --mud-palette-primary:#6868aa; --mud-palette-lines-inputs:#9381aa; }'});
  await expect(page.getByTestId('ticket-assigned-queue')).toHaveText([ticket.assignedSupportGroupName,ticket.assignedSupportGroupName]);
  expect(await page.evaluate(()=>document.documentElement.scrollWidth)).toBeLessThanOrEqual(391);
  for (const surface of ['.ticket-header-actions','.ticket-assignment-pair']) {
   const button = page.locator(surface+' button.queue-choice');
   await button.tap();
   await expect(page.getByRole('combobox',{name:'Destination queue'})).toBeVisible();
   const bounds = (await page.getByRole('dialog').boundingBox())!;
   expect(bounds.x).toBeGreaterThanOrEqual(0);
   expect(bounds.x+bounds.width).toBeLessThanOrEqual(391);
   await page.getByRole('button',{name:'Cancel',exact:true}).tap();
   await expect(page.getByRole('dialog')).toHaveCount(0);
  }
  expect((await (await request.get(fixture+'/state')).json()).mutations).toEqual([]);
 });
});

test('changing rows and filtering dispose the previous preview', async ({page})=>{
 await page.goto('/incidents?sort=trackingId&descending=false');
 await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive','true');
 const eyes = page.getByRole('button',{name:/^Preview email:/});
 const preview = page.getByRole('dialog',{name:'Email preview'});
 await eyes.first().press('Enter');
 await expect(preview).toContainText('Please help with my laptop');
 await eyes.nth(1).press('Enter');
 await expect(eyes.nth(1)).toHaveAttribute('aria-expanded','true');
 await expect(eyes.first()).toHaveAttribute('aria-expanded','false');
 await expect(preview).toHaveCount(1);
 await page.getByRole('textbox',{name:'Search tickets'}).fill('59');
 await expect(page.getByText('1-1 of 1')).toBeVisible();
 await expect(preview).toHaveCount(0);
 await expect(page.locator('#blazor-error-ui')).toBeHidden();
});
