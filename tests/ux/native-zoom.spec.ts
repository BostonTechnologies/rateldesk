import { checkBulkGeometry } from './bulk-selection';
import { selectOrganization } from './organization-lookup';
import { captureTables } from './table-evidence';
import { chromium, expect, test, type Page } from '@playwright/test';
import { copyFile, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import path from 'node:path';
const suite = process.env.HELPDESK_NATIVE_ZOOM_SUITE!;
const routes: Record<string, string[]> = {
  integrations: ['/account/integration-credentials?tab=credentials', '/account/integration-credentials?tab=connections&organizationId=org-b'],
  admin: ['/admin/roles', '/admin/resources/data-management', '/admin/support-routing', '/admin/tenant-sla-settings'],
  details: ['/incidents/incidents-1', '/requests/requests-1', '/changes/changes-1'],
  email: ['/incidents'],
  'ticket-filters': ['/incidents', '/requests', '/changes'],
  assignee: ['/incidents', '/requests', '/changes'],
  operations: ['/self-service', '/ops/slas', '/ops/workflows', '/ops/hangfire', '/tasks', '/notifications', '/admin/email-rules'],
  'pending-mail': ['/admin/pending-emails'],
  'request-editor': ['/admin/requests/services/service-1'],
  'self-service': ['/self-service', '/self-service/my-requests'],
  'premium-cards': ['/home', '/admin/requests/services', '/account/integration-credentials?tab=connections'],
  directories: ['/admin/users', '/admin/customers', '/admin/organizations', '/admin/categories']
};
const ports: Record<string, number> = { admin: 18500, integrations: 18505, details: 18600, email: 18304, 'ticket-filters': 18330, operations: 18400, 'pending-mail': 18700, assignee: 18300, 'request-editor': 18530, 'self-service': 18440, 'premium-cards': 18720, directories: 18500 };
async function settleFiniteAnimations(page: Page) {
  await page.evaluate(async () => {
    await document.fonts.ready;
    await new Promise<void>(resolve => requestAnimationFrame(() => requestAnimationFrame(() => resolve())));
  });
  // CDP capture does not perform Playwright's animation settlement. Await real
  // finite transitions (including preview opacity), without disabling them or
  // waiting forever for an intentionally looping loading indicator.
  await expect.poll(() => page.evaluate(() => document.getAnimations().filter(animation =>
    animation.playState !== 'finished' && animation.playState !== 'idle' &&
    Number.isFinite(animation.effect?.getComputedTiming().endTime)
  ).length)).toBe(0);
  await page.evaluate(() => new Promise<void>(resolve =>
    requestAnimationFrame(() => requestAnimationFrame(() => resolve()))));
}
for (const theme of ['light', 'dark']) for (const width of [1280, 1920]) {
  test(`${suite} ${theme} native browser zoom 200 percent at ${width}px`, async ({ baseURL, request }, info) => {
    await request.get(`http://127.0.0.1:${ports[suite]}/fixture/reset`);
    if (suite === 'operations') await request.get('http://127.0.0.1:18400/fixture/premium');
    if (suite === 'details') await request.post('http://127.0.0.1:18600/fixture/request-tasks', { data: { count: 30 } });
    if (suite === 'directories') {
      await request.get('http://127.0.0.1:18500/fixture/directories');
      await request.get('http://127.0.0.1:18500/fixture/team');
    }
    const profile = await mkdtemp(path.join(tmpdir(), 'rateldesk-zoom-'));
    const extension = path.resolve('tests/ux/native-zoom-extension');
    const context = await chromium.launchPersistentContext(profile, {
      channel: process.env.HELPDESK_E2E_CHROMIUM_PATH ? undefined : 'chromium',
      executablePath: process.env.HELPDESK_E2E_CHROMIUM_PATH, headless: true, ignoreHTTPSErrors: true,
      viewport: { width, height: 1000 },
      args: [`--disable-extensions-except=${extension}`, `--load-extension=${extension}`]
    });
    context.setDefaultTimeout(15_000);
    // Admin enters a transient Graph secret before capturing safe Test access evidence.
    const captureTrace = suite !== 'admin';
    if (captureTrace) await context.tracing.start({ screenshots: true, snapshots: true, sources: false });
    try {
      await expect.poll(() => context.serviceWorkers().length, {
        message: 'The isolated native zoom extension service worker must become available before opening the application.'
      }).toBeGreaterThan(0);
      const worker = context.serviceWorkers()[0];
      const page = await context.newPage();
      await context.addInitScript(value => localStorage.setItem('helpdesk.theme.preference', value), theme);
      await page.goto(`${baseURL}/auth/development`);
      for (const route of routes[suite]) {
        await page.goto(`${baseURL}${route}`);
        await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
        const zoom = await worker.evaluate(async origin => {
          const chrome = (globalThis as any).chrome;
          const tabs = await chrome.tabs.query({});
          const tab = tabs.find((item: any) => item.url.startsWith(origin));
          await chrome.tabs.setZoom(tab.id, 2);
          return chrome.tabs.getZoom(tab.id);
        }, baseURL!);
        expect(zoom).toBe(2);
        // This verifies browser layout zoom, not CSS zoom or deviceScaleFactor.
        await expect.poll(() => page.evaluate(() => innerWidth)).toBe(width / 2);
        // Both native test widths become narrower than the shell's Lg drawer
        // breakpoint after zoom. Wait for the real responsive close operation,
        // rather than capturing or interacting through a half-translated drawer.
        const drawer = page.getByTestId('app-navigation-drawer');
        await expect.poll(() => drawer.evaluate(element => element.getBoundingClientRect().right)).toBeLessThanOrEqual(1);
        await settleFiniteAnimations(page);
        await expect(page.locator('html')).toHaveAttribute('data-helpdesk-theme', theme);
        await expect(page.locator('#blazor-error-ui')).not.toBeVisible();
        if (suite === 'admin') {
          const workspace = route === '/admin/resources/data-management' ? 'Automation' : 'People & Organizations';
          const activeTab = page.getByRole('navigation', { name: workspace, exact: true }).locator('[aria-current=page]');
          await expect(activeTab).toBeInViewport({ ratio: 1 });
          await activeTab.focus();
          await expect(activeTab).toBeFocused();
        }
        const tabs = page.getByRole('tab');
        for (let index = 0; index < await tabs.count(); index++) {
          await tabs.nth(index).scrollIntoViewIfNeeded();
          await tabs.nth(index).focus();
          await expect(tabs.nth(index)).toBeFocused();
          await tabs.nth(index).press('Enter');
          await expect(tabs.nth(index)).toHaveAttribute('aria-selected', 'true');
        }
        if (suite === 'admin' && route === '/admin/support-routing') {
          const supportGroups = page.getByRole('tab', { name: 'Support groups', exact: true });
          await supportGroups.focus();
          await supportGroups.press('Enter');
          await expect(supportGroups).toHaveAttribute('aria-selected', 'true');
          await expect(page.getByRole('combobox', { name: /^Organization\*?$/ })).toHaveCount(1);
          await expect(page.getByRole('textbox', { name: 'Search groups', exact: true })).toBeVisible();
          await expect(page.getByRole('cell', { name: 'Atlas on-call', exact: true })).toBeVisible();
        }
        if (suite === 'operations' && ['/tasks', '/notifications', '/admin/email-rules'].includes(route)) {
          const pagers = page.locator('.premium-workspace .mud-table-pagination');
          if (route === '/admin/email-rules') {
            for (const [tab, selector] of [['Rules', '.email-rules-table'], ['Audit', '.email-audit-table']]) {
              await page.getByRole('tab', { name: tab, exact: true }).click();
              const table = page.locator(selector);
              await expect(table.locator('tbody tr').first()).toBeVisible();
              const pager = table.locator('.mud-table-pagination');
              await pager.scrollIntoViewIfNeeded();
              await expect(pager).toBeInViewport({ ratio: 1 });
            }
          } else {
            await pagers.scrollIntoViewIfNeeded();
            await expect(pagers).toBeInViewport({ ratio: 1 });
          }
        }
        if (suite === 'self-service') {
          const sections = page.getByRole('navigation', { name: 'Self Service sections' });
          await expect(sections.getByRole('link')).toHaveCount(2);
          if (route.endsWith('my-requests')) {
            await expect(page.locator('.my-requests-table tbody tr')).toHaveCount(25);
            await page.locator('.mud-table-pagination').scrollIntoViewIfNeeded();
            await expect(page.locator('.mud-table-pagination')).toBeInViewport({ ratio: 1 });
          } else {
            await expect(page.locator('.self-service-catalog-card')).toHaveCount(7);
            expect(await page.locator('.self-service-card-grid').evaluate(el => getComputedStyle(el).gridTemplateColumns.split(' ').length)).toBe(width / 2 <= 640 ? 1 : 2);
          }
        }
        if (suite === 'directories') {
          await expect(page.locator('.directory-workspace tbody tr')).toHaveCount(25);
          await page.locator('.directory-workspace .mud-table-pagination').scrollIntoViewIfNeeded();
          await expect(page.locator('.directory-workspace .mud-table-pagination')).toBeInViewport({ ratio: 1 });
        }
        if (suite === 'details' && route.startsWith('/requests/')) {
          await page.getByRole('tab', { name: /^Tasks/ }).click();
          await expect(page.locator('.request-task-state')).toHaveCount(30);
          await expect(page.getByRole('button', { name: 'Running', exact: true })).toHaveCount(0);
          const actionGroups = page.locator('.request-task-actions');
          await expect(actionGroups).toHaveCount(30);
          for (let index = 0; index < 30; index++) {
            const tops = await actionGroups.nth(index).locator('button').evaluateAll(buttons => buttons.map(button => button.getBoundingClientRect().top));
            expect(tops.length).toBeGreaterThan(0);
            expect(Math.max(...tops) - Math.min(...tops)).toBeLessThan(2);
          }
          const details = page.getByRole('button', { name: /^Task details/ }).first();
          await details.focus();
          await page.keyboard.press('Enter');
          await expect(details).toHaveAttribute('aria-expanded', 'true');
          const containment = await page.locator('.request-tasks-table').evaluate(table => {
            const bounds = table.getBoundingClientRect();
            return [...table.querySelectorAll('.request-task-name, .request-task-state, .request-task-details')]
              .every(element => { const box = element.getBoundingClientRect(); return box.left >= bounds.left - 2 && box.right <= bounds.right + 2; });
          });
          expect(containment).toBe(true);
          await page.getByRole('tab', { name: 'Workflow', exact: true }).click();
          await page.getByRole('tab', { name: /^Tasks/ }).click();
          await expect(details).toHaveAttribute('aria-expanded', 'true');
        }
        if (suite === 'premium-cards') {
          if (route === '/home') {
            await expect(page.getByTestId('operations-overview')).toBeVisible();
            await expect(page.getByTestId('operations-recent-panel')).toHaveCount(3);
            await expect(page.getByRole('heading', { name: 'Operations Overview', exact: true })).toBeVisible();
          } else if (route.includes('tab=connections')) {
            await page.getByRole('link', { name: 'Connections', exact: true }).click();
            const panel = page.getByTestId('system-connections-panel');
            await expect(panel.getByTestId('system-connection-row')).toHaveCount(6);
            const actions = panel.locator('.pairing-row-actions');
            await expect(actions).toHaveCount(6);
            for (let index = 0; index < 6; index++) {
              const centers = await actions.nth(index).locator('button').evaluateAll(buttons => buttons.map(button => {
                const box = button.getBoundingClientRect(); return box.y + box.height / 2;
              }));
              expect(centers.length).toBeGreaterThan(0);
              expect(Math.max(...centers) - Math.min(...centers)).toBeLessThan(2);
            }
          } else {
            const cards = page.getByTestId('service-explorer-card');
            await expect(cards).toHaveCount(4);
            const bounds = await cards.evaluateAll(elements => elements.map(element => {
              const box = element.getBoundingClientRect();
              return { y: box.y, height: box.height, footerY: element.querySelector('.svc-actions')!.getBoundingClientRect().y };
            }));
            const firstRow = bounds.filter(box => Math.abs(box.y - bounds[0].y) < 2);
            expect(firstRow.length).toBe(width / 2 >= 900 ? 2 : 1);
            expect(Math.max(...firstRow.map(box => box.height)) - Math.min(...firstRow.map(box => box.height))).toBeLessThan(2);
            expect(Math.max(...firstRow.map(box => box.footerY)) - Math.min(...firstRow.map(box => box.footerY))).toBeLessThan(2);
            const assignments = cards.nth(3).locator('.svc-assignments');
            expect(await assignments.evaluate(element => element.scrollHeight > element.clientHeight)).toBe(true);
            await assignments.focus();
            await page.keyboard.press('End');
            await expect.poll(() => assignments.evaluate(element => element.scrollTop)).toBeGreaterThan(0);
          }
        }
        if (suite === 'integrations')
          await expect(page.getByText('Netclaw settings could not be loaded.', { exact: true })).not.toBeVisible();
        if (suite === 'request-editor') {
          await page.getByRole('button', { name: 'Edit Example access request', exact: true }).click();
          const editor = page.locator('.request-form-builder-dialog');
          await expect(editor).toBeVisible();
          await expect(editor.getByRole('tab', { name: 'Form setup', exact: true })).toHaveAttribute('aria-selected', 'true');
          await editor.getByRole('tab', { name: 'Workflow (3)' }).click();
          await expect(editor.getByRole('tab', { name: 'Workflow (3)' })).toHaveAttribute('aria-selected', 'true');
          if (width / 2 <= 760) await editor.locator('[data-task-id]').first().click();
          await expect(editor.getByRole('textbox', { name: /^Task Name\*?$/ })).toHaveValue('Prepare access — synthetic automation');
          await expect(editor.getByTestId('task-automation')).toBeVisible();
          await expect(editor.getByRole('button', { name: 'Save', exact: true })).toBeInViewport();
          await expect(editor.getByRole('button', { name: 'Cancel', exact: true })).toBeInViewport();
          const bounds = await editor.boundingBox();
          expect(bounds!.x).toBeGreaterThanOrEqual(0); expect(bounds!.y).toBeGreaterThanOrEqual(0);
          expect(bounds!.x + bounds!.width).toBeLessThanOrEqual(width / 2 + 1);
          expect(bounds!.y + bounds!.height).toBeLessThanOrEqual(501);
          expect(await editor.evaluate(el => el.scrollWidth - el.clientWidth)).toBeLessThanOrEqual(2);
          for (const tab of ['Form fields (2)', 'Form setup', 'Workflow (3)']) {
            const section = editor.getByRole('tab', { name: tab, exact: true });
            await section.focus(); await page.keyboard.press('Enter');
            await expect(section).toHaveAttribute('aria-selected', 'true');
          }
          const state = await (await request.get('http://127.0.0.1:18530/fixture/state')).json();
          expect(state.saves).toEqual([]);
        }
        if (suite === 'integrations' && route.includes('tab=connections')) {
          await page.getByRole('link', { name: 'Connections', exact: true }).click();
          const panel = page.getByTestId('system-connections-panel');
          await expect(panel.getByTestId('system-connection-row')).toHaveCount(7);
          await panel.locator('[data-connection-id="mapping-1"]').getByRole('button', { name: 'View', exact: true }).click();
          const review = page.getByRole('dialog', { name: 'Connection configuration', exact: true });
          await expect(review).toBeVisible();
          await expect(review.getByTestId('connection-rateldesk-organization').getByRole('combobox', { name: /^RatelDesk organization\*?$/ })).toHaveValue('Synthetic Alpha');
          const bounds = await review.boundingBox();
          expect(bounds!.x).toBeGreaterThanOrEqual(0); expect(bounds!.y).toBeGreaterThanOrEqual(0);
          expect(bounds!.x + bounds!.width).toBeLessThanOrEqual(width / 2 + 1);
          expect(bounds!.y + bounds!.height).toBeLessThanOrEqual(501);
          const footer = await review.locator('footer').boundingBox();
          expect(footer!.y + footer!.height).toBeLessThanOrEqual(501);
          expect(await review.evaluate(el => el.scrollHeight - el.clientHeight)).toBeLessThanOrEqual(2);
          await expect(review.getByTestId('save-system-connection')).toBeVisible();
          await review.getByRole('button', { name: 'Back to connections', exact: true }).focus();
          await page.keyboard.press('Tab');
          expect(await review.evaluate(el => el.contains(document.activeElement))).toBe(true);
        }
        if (suite === 'integrations' && !route.includes('tab=connections')) {
          // Keyboard traversal deliberately leaves the final Integration tab
          // active. Restore the owning panel before exercising its consent flow.
          await page.getByRole('link', { name: 'API & MCP Credentials', exact: true }).click();
          await page.getByLabel('Client code', { exact: true }).fill('ABCD-TEST');
          await page.getByRole('button', { name: 'Review client', exact: true }).click();
          const review = page.getByRole('dialog', { name: 'Connection consent', exact: true });
          await expect(review).toBeVisible();
          await selectOrganization(page, review.getByLabel('Organization', { exact: true }), 'Synthetic Alpha');
          await review.getByRole('button', { name: /^Select \d+ displayed eligible permissions$/ }).click();
          const bounds = await review.boundingBox();
          expect(bounds!.x).toBeGreaterThanOrEqual(0);
          expect(bounds!.x + bounds!.width).toBeLessThanOrEqual(width / 2 + 1);
          const footer = await review.locator('footer').boundingBox();
          expect(footer!.y + footer!.height).toBeLessThanOrEqual(501);
          await expect(review.getByRole('button', { name: 'Approve connection', exact: true })).toBeVisible();
        }
        if (suite === 'pending-mail') {
          const pager = page.locator('.pending-mail .mud-table-pagination');
          await pager.scrollIntoViewIfNeeded();
          await expect(pager).toBeInViewport({ ratio: 1 });
          const nextPage = pager.getByRole('button', { name: 'Next page', exact: true });
          await nextPage.focus();
          await expect(nextPage).toBeFocused();
          await page.locator('.pending-mail tbody input[type="checkbox"]').first().check();
          await page.getByRole('button', { name: 'Cancel selected', exact: true }).click();
          const review = page.getByRole('dialog');
          await expect(review).toContainText('1 explicitly selected record(s)');
          await review.getByRole('textbox', { name: 'Reason' }).fill('Synthetic native zoom review');
          const confirm = review.getByRole('button', { name: 'Cancel deliveries', exact: true });
          await expect(confirm).toBeEnabled();
          await confirm.scrollIntoViewIfNeeded();
          const bounds = await review.boundingBox();
          expect(bounds!.x).toBeGreaterThanOrEqual(0); expect(bounds!.y).toBeGreaterThanOrEqual(0);
          expect(bounds!.x + bounds!.width).toBeLessThanOrEqual(width / 2 + 1);
          expect(bounds!.y + bounds!.height).toBeLessThanOrEqual(501);
          await confirm.focus(); await page.keyboard.press('Tab');
          expect(await review.evaluate(el => el.contains(document.activeElement))).toBe(true);
          const state = await (await request.get('http://127.0.0.1:18700/fixture/state')).json();
          expect(state.actions).toEqual([]); expect(state.retries).toEqual([]); expect(state.submissions).toEqual([]);
        }
        if (suite === 'assignee') {
          await page.getByRole('button', { name: 'Create', exact: true }).click();
          const create = page.getByRole('dialog').first();
          const organization = create.getByRole('combobox', { name: /^Organization\*?$/ });
          await organization.fill('Partner');
          const option = page.getByRole('option', { name: /Zulu Partner/ });
          await expect(option).toBeVisible();
          const popupBounds = await option.boundingBox();
          expect(popupBounds!.x).toBeGreaterThanOrEqual(0);
          expect(popupBounds!.x + popupBounds!.width).toBeLessThanOrEqual(width / 2 + 1);
          expect(popupBounds!.y).toBeGreaterThanOrEqual(0);
          expect(popupBounds!.y + popupBounds!.height).toBeLessThanOrEqual(501);
          await option.click();
          const participant = create.getByRole('combobox', { name: route === '/changes' ? /^Requested for\*?$/ : /^User the ticket is for\*?$/ });
          await participant.fill('remote-');
          await expect(page.getByRole('option', { name: /Zulu (Participant|Customer)/ })).toBeVisible();
          await participant.press('Escape');
          if (route === '/changes') {
            await create.getByRole('button', { name: /^3\. Schedule/ }).click();
            const approvers = create.getByRole('combobox', { name: 'Approvers', exact: true });
            await approvers.fill('Duplicate');
            await page.getByRole('option', { name: /one@example.test/ }).click();
            await expect(create.getByLabel('Selected approvers', { exact: true })).toContainText('one@example.test');
            for (const label of [/^1\. Overview/, /^2\. Plan/, /^3\. Schedule/, /^4\. Review/]) {
              await create.getByRole('button', { name: label }).click();
              await expect(create.locator('.mud-dialog-actions')).toBeInViewport({ ratio: 1 });
              await expect(create.getByRole('button', { name: 'Cancel', exact: true })).toBeInViewport({ ratio: 1 });
            }
            await expect(create.getByRole('button', { name: 'Create draft', exact: true })).toBeInViewport({ ratio: 1 });
          }
          const cancel = create.getByRole('button', { name: 'Cancel', exact: true });
          await cancel.scrollIntoViewIfNeeded();
          await expect(cancel).toBeVisible();
          const state = await (await request.get('http://127.0.0.1:18300/fixture/state')).json();
          expect(state.saves).toEqual([]);
        }
        if (suite === 'admin' && route === '/admin/resources/data-management') {
          await page.getByRole('button', { name: 'New dataset', exact: true }).click();
          const dataset = page.getByRole('dialog', { name: 'New custom dataset', exact: true });
          await dataset.getByRole('textbox', { name: /^Dataset name\*?$/ }).fill('Synthetic native zoom draft');
          await dataset.getByRole('button', { name: 'Continue', exact: true }).click();
          await expect(dataset.getByRole('heading', { name: 'Design schema', exact: true })).toBeVisible();
          await expect(dataset.getByRole('button', { name: 'Continue', exact: true })).toBeInViewport();
          const datasetBounds = await dataset.boundingBox();
          expect(datasetBounds!.x).toBeGreaterThanOrEqual(0); expect(datasetBounds!.y).toBeGreaterThanOrEqual(0);
          expect(datasetBounds!.x + datasetBounds!.width).toBeLessThanOrEqual(width / 2 + 1);
          expect(datasetBounds!.y + datasetBounds!.height).toBeLessThanOrEqual(501);
          await settleFiniteAnimations(page);
          const datasetCapture = await context.newCDPSession(page);
          try {
            const capture = await datasetCapture.send('Page.captureScreenshot', { format: 'png', fromSurface: true, captureBeyondViewport: false });
            await writeFile(info.outputPath(`dataset-wizard-${theme}-${width}-native-200.png`), Buffer.from(capture.data, 'base64'));
          } finally { await datasetCapture.detach(); }
          await dataset.getByRole('button', { name: 'Cancel', exact: true }).click();
          await page.getByRole('dialog').filter({ has: page.getByText('Discard dataset draft?', { exact: true }) }).getByRole('button', { name: 'Discard', exact: true }).click();
          await page.getByRole('button', { name: 'Set up Microsoft Graph', exact: true }).click();
          const graph = page.getByRole('dialog', { name: 'Microsoft Graph setup', exact: true });
          await graph.getByRole('textbox', { name: /^Tenant ID\*?$/ }).fill('synthetic-tenant');
          await graph.getByRole('textbox', { name: /^Application \/ client ID\*?$/ }).fill('synthetic-client');
          await graph.getByLabel('Client secret', { exact: true }).fill('synthetic-draft-only');
          await graph.getByRole('button', { name: 'Continue', exact: true }).click();
          await graph.getByRole('checkbox', { name: 'Users', exact: true }).check();
          await graph.getByRole('button', { name: 'Continue', exact: true }).click();
          await graph.getByRole('button', { name: 'Test connection', exact: true }).click();
          await expect(graph.getByText(/Authentication: Passed/)).toBeVisible();
          await expect(graph.getByRole('button', { name: 'Continue', exact: true })).toBeInViewport();
          const graphBounds = await graph.boundingBox();
          expect(graphBounds!.x).toBeGreaterThanOrEqual(0); expect(graphBounds!.y).toBeGreaterThanOrEqual(0);
          expect(graphBounds!.x + graphBounds!.width).toBeLessThanOrEqual(width / 2 + 1);
          expect(graphBounds!.y + graphBounds!.height).toBeLessThanOrEqual(501);
          const state = await (await request.get('http://127.0.0.1:18500/fixture/state')).json();
          expect(state.saves).toEqual([]); expect(state.graphTests).toHaveLength(1);
        }
        if (suite === 'ticket-filters' || (suite === 'operations' && route === '/tasks')) {
          await checkBulkGeometry(page);
        }
        if (suite === 'ticket-filters') {
          const trigger = page.locator('tbody tr').first().locator('button.state-trigger');
          await expect(trigger).toBeEnabled();
          await trigger.scrollIntoViewIfNeeded();
          await trigger.focus();
          await page.keyboard.press('Enter');
          const popup = page.locator('.ticket-state-popover.mud-popover-open');
          await expect(popup).toBeVisible();
          await expect(popup.getByText(route === '/changes' ? 'Current: Draft' : 'Current: New', { exact: true })).toBeVisible();
          const bounds = await popup.boundingBox();
          expect(bounds!.x).toBeGreaterThanOrEqual(0);
          expect(bounds!.x + bounds!.width).toBeLessThanOrEqual(width / 2 + 1);
          expect(bounds!.y + bounds!.height).toBeLessThanOrEqual(501);
          const state = await (await request.get('http://127.0.0.1:18330/fixture/state')).json();
          expect(state.mutations).toEqual([]);
        }
        if (suite === 'email') {
          await page.getByRole('button', { name: 'Preview email: Synthetic service notice' }).press('Enter');
          const preview = page.getByRole('dialog', { name: 'Email preview' });
          await expect(preview).toBeVisible();
          const bounds = await preview.boundingBox();
          expect(bounds!.x).toBeGreaterThanOrEqual(0);
          expect(bounds!.x + bounds!.width).toBeLessThanOrEqual(width / 2 + 1);
          await expect(page.frameLocator('iframe[title="Original email content"]').first().getByText('Readable original foreground')).toBeVisible();
        }
        await expect.poll(() => page.evaluate(() => document.documentElement.scrollWidth - innerWidth)).toBeLessThanOrEqual(2);
        // Playwright's fullPage screenshot supplies a CSS-pixel clip. Chromium
        // native zoom applies that clip to device pixels, truncating the right
        // half at 200%. Capture the physical viewport without a clip instead.
        await page.evaluate(() => scrollTo(0, 0));
        await expect.poll(() => page.evaluate(() => scrollY)).toBe(0);
        await settleFiniteAnimations(page);
        await expect.poll(() => drawer.evaluate(element => element.getBoundingClientRect().right)).toBeLessThanOrEqual(1);
        await captureTables(page);
        const cdp = await context.newCDPSession(page);
        let screenshot: Buffer;
        try {
          const capture = await cdp.send('Page.captureScreenshot', {
            format: 'png', fromSurface: true, captureBeyondViewport: false
          });
          screenshot = Buffer.from(capture.data, 'base64');
        } finally {
          await cdp.detach();
        }
        const captureWidth = screenshot.readUInt32BE(16);
        const captureHeight = screenshot.readUInt32BE(20);
        expect(captureWidth).toBe(width);
        expect(captureHeight).toBe(1000);
        // Route queries remain part of navigation and evidence, but artifact
        // paths must also be valid on Windows and GitHub's artifact service.
        const routeFileName = route.replace(/[^a-zA-Z0-9._-]+/g, '-');
        await writeFile(info.outputPath(`${routeFileName}-${theme}-${width}-native-200.png`), screenshot);
        if (suite === 'self-service') {
          const beforeRoute = route === '/self-service' ? 'catalog' : 'my-requests';
          await copyFile(path.resolve(`docs/implementation/assets/381-self-service/${beforeRoute}-${width}-${theme}-native200.png`),
            info.outputPath(`${routeFileName}-${theme}-${width}-before-native-200.png`));
          await copyFile(path.resolve('docs/implementation/assets/381-self-service/capture-receipt.json'), info.outputPath('baseline-source.json'));
        }
        if (suite === 'premium-cards') {
          const beforeRoute = route === '/home' ? 'home' : route.startsWith('/admin/requests/services') ? 'services' : 'connections';
          await copyFile(path.resolve(`docs/implementation/assets/381-premium-cards/${beforeRoute}-${width}-${theme}-native-200.png`),
            info.outputPath(`${routeFileName}-${theme}-${width}-before-native-200.png`));
        }
        await info.attach(`${route}-native-zoom`, { body: JSON.stringify({ zoom, physicalWidth: width, layoutWidth: await page.evaluate(() => innerWidth), theme,
          capture: 'physical viewport without CSS clip', captureWidth, captureHeight }), contentType: 'application/json' });
        if (suite === 'admin' && route === '/admin/resources/data-management') {
          const graph = page.getByRole('dialog', { name: 'Microsoft Graph setup', exact: true });
          await graph.getByRole('button', { name: 'Cancel', exact: true }).click();
          await page.getByRole('dialog').filter({ has: page.getByText('Discard Graph draft?', { exact: true }) })
            .getByRole('button', { name: 'Discard', exact: true }).click();
          await expect(graph).toBeHidden();
        }
      }
    } finally {
      if (captureTrace) await context.tracing.stop({ path: info.outputPath('native-zoom-trace.zip') });
      await context.close();
      await rm(profile, { recursive: true, force: true });
    }
  });
}
