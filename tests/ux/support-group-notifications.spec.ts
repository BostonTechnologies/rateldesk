import { expect as baseExpect, type Locator, type Page, test } from '@playwright/test';
import { assertNoHorizontalOverflow } from './auth';

const ajax = { 'X-Requested-With': 'XMLHttpRequest' };
const setting = 'Notify group members by email when a ticket is assigned to this group.';
const expect = baseExpect.configure({ timeout: 15_000 });

test.setTimeout(180_000);
test.use({ actionTimeout: 25_000 });

for (const mode of [
  { theme: 'Light' as const, width: 1440, height: 900 },
  { theme: 'Dark' as const, width: 390, height: 844 },
]) {
  test(`group assignment rules and timeline on a ${mode.width}px ${mode.theme.toLowerCase()} workspace`, async ({ page }, info) => {
    await page.setViewportSize({ width: mode.width, height: mode.height });
    await page.emulateMedia({ colorScheme: mode.theme === 'Light' ? 'light' : 'dark' });
    await signIn(page);
    const blocked = await page.request.get('/session/support-routing/groups', { headers: ajax });
    expect(blocked.status()).toBe(403);
    await expect(page.locator('html')).toHaveAttribute('data-helpdesk-theme', mode.theme.toLowerCase());
    const fixtureId = `${mode.width}-${info.retry}`;
    const organizationName = `Queue notification fixture ${fixtureId}`;
    const org = await post(page, '/api/v1/organizations/', {
      name: organizationName, dnsName: `queue-${fixtureId}.example.test`, isEnabled: true,
    });
    const other = await post(page, '/api/v1/organizations/', {
      name: `Other queue fixture ${fixtureId}`, dnsName: `otherqueue-${fixtureId}.example.test`, isEnabled: true,
    });
    const route = (id: string) => `/admin/support-routing?organizationId=${encodeURIComponent(id)}`;
    const rules = async () => {
      const response = await page.request.get(`/api/v1/support/notification-subscriptions/?customerOrganizationId=${org.id}`);
      expect(response.ok()).toBe(true);
      return await response.json() as Rule[];
    };
    const groupName = `Gardening ${mode.width}`;

    await open(page, route(org.id));
    await expect(page.getByText(organizationName, { exact: true }).last()).toBeVisible();
    await selectTab(page.getByRole('tab', { name: 'Support groups', exact: true }));
    await page.getByRole('button', { name: 'Add Group', exact: true }).click();
    let dialog = page.getByRole('dialog');
    await dialog.getByRole('textbox', { name: /^Name\s*\*?$/ }).fill(groupName);
    await expect(dialog.getByLabel(setting, { exact: true })).toBeChecked();
    await dialog.getByRole('button', { name: 'Save', exact: true }).press('Enter');
    const groupRow = page.getByRole('row', { name: new RegExp(groupName) });
    await expect(groupRow).toContainText('On');
    await showRules(page);
    const ruleRow = page.getByRole('row', { name: new RegExp(groupName) });
    await expect(ruleRow).toContainText('Enabled');
    const assignmentRules = (await rules()).filter(rule => rule.eventType === 2);
    expect(assignmentRules).toHaveLength(1);
    const initial = assignmentRules[0];

    await ruleRow.getByRole('button', { name: 'Disable', exact: true }).click();
    await expect(ruleRow).toContainText('Disabled');
    expect((await rules()).find(rule => rule.id === initial.id)?.isEnabled).toBe(false);
    await ruleRow.getByRole('button', { name: 'Edit', exact: true }).click();
    dialog = page.getByRole('dialog');
    await dialog.getByLabel('Enabled', { exact: true }).press('Space');
    await dialog.getByRole('button', { name: 'Save', exact: true }).click();
    await expect(ruleRow).toContainText('Enabled');
    await expect(page.getByText('Notification rule saved.', { exact: true }).last()).toBeVisible();
    await ruleRow.getByRole('button', { name: 'Delete', exact: true }).click();
    await page.getByRole('dialog').getByRole('button', { name: 'Delete', exact: true }).click();
    await expect(ruleRow).toHaveCount(0);
    expect((await rules()).some(rule => rule.id === initial.id)).toBe(false);

    await page.getByRole('button', { name: 'Add Rule', exact: true }).click();
    dialog = page.getByRole('dialog');
    await dialog.getByRole('combobox', { name: 'Event', exact: true }).click();
    await page.getByRole('option', { name: 'Ticket assigned to support group', exact: true }).click();
    await dialog.getByRole('combobox', { name: /^Support group\s*\*?$/ }).click();
    await page.getByRole('option', { name: groupName, exact: true }).click();
    const scopedRefresh = `**/session/support-routing/notification-subscriptions?customerOrganizationId=${org.id}`;
    await page.route(scopedRefresh, async route => {
      if (mode.width === 390) await route.fulfill({ json: [] });
      else await route.fulfill({ status: 503, json: { title: 'Synthetic refresh failure' } });
    }, { times: 1 });
    await dialog.getByRole('button', { name: 'Save', exact: true }).click();
    await expect(ruleRow).toContainText('Enabled');
    await expect(page.getByText('Notification rule saved. Use Refresh to confirm the rule list.', { exact: true })).toBeVisible();
    expect((await rules()).filter(rule => rule.eventType === 2).map(rule => rule.id)).toEqual([initial.id]);
    await page.getByRole('button', { name: 'Refresh', exact: true }).click();
    await expect(page.getByText(/The rule list has an older result|Notification rules could not be refreshed/)).toHaveCount(0);
    await expect(ruleRow).toContainText('Enabled');
    await assertNoHorizontalOverflow(page);
    await page.screenshot({ path: info.outputPath('notification-rule-saved.png') });

    await open(page, route(other.id));
    await showRules(page);
    await expect(ruleRow).toHaveCount(0);
    await open(page, route(org.id));
    await showRules(page);
    await expect(ruleRow).toContainText('Enabled');

    const customer = await post(page, '/api/v1/customers/', {
      organizationId: org.id, name: 'Synthetic requester', email: `requester-${fixtureId}@example.test`, isEnabled: true,
    });
    const ticket = await post(page, '/api/v1/incidents/', {
      organizationId: org.id, customerId: customer.id, title: `Synthetic gardening ticket ${mode.width}`,
      description: '<p>Fixture assignment without an individual assignee.</p>', priority: 0,
    });
    await open(page, `/incidents/${ticket.id}`);
    await selectTab(page.getByRole('tab', { name: /^Timeline/ }));
    await page.getByRole('button', { name: 'Move to queue', exact: true }).click();
    dialog = page.getByRole('dialog');
    await expect(dialog.locator('.mud-focus-trap > .fixed[tabindex="-1"]')).toBeFocused();
    const destination = dialog.getByRole('combobox', { name: /^Destination queue\s*\*?$/ });
    await destination.fill(groupName);
    await page.getByRole('option', { name: groupName, exact: true }).click();
    await expect(destination).toHaveValue(groupName);
    await dialog.getByRole('textbox', { name: 'Reason', exact: true }).fill('Synthetic gardening escalation');
    await dialog.getByRole('button', { name: 'Move ticket', exact: true }).click();
    await expect(page.getByText(new RegExp(`Main Queue to ${groupName}`))).toBeVisible({ timeout: 20_000 });
    await expect(page.getByText('No eligible recipients.', { exact: true })).toBeVisible({ timeout: 30_000 });
    await page.reload();
    await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
    await selectTab(page.getByRole('tab', { name: /^Timeline/ }));
    await expect(page.getByText(new RegExp(`Main Queue to ${groupName}`))).toBeVisible();
    await expect(page.getByText('No eligible recipients.', { exact: true })).toHaveCount(1);
    await page.screenshot({ path: info.outputPath('group-assignment-timeline.png') });

    await open(page, route(org.id));
    await selectTab(page.getByRole('tab', { name: 'Diagnostics', exact: true }));
    await page.getByRole('combobox', { name: 'Preview event', exact: true }).click();
    await page.getByRole('option', { name: 'Ticket assigned to support group', exact: true }).click();
    await page.getByRole('combobox', { name: 'Destination support group', exact: true }).click();
    await page.getByRole('option', { name: groupName, exact: true }).click();
    const emptyPreview = page.locator('.mud-alert-message').filter({
      hasText: /^No group members are eligible for email on this ticket module\.$/,
    });
    await expect(emptyPreview).toBeVisible();
    const attempt = page.getByRole('row').filter({ hasText: ticket.trackingId! });
    await expect(attempt).toContainText('Processed');
    await expect(attempt).toContainText('No eligible recipients.');
    await page.screenshot({ path: info.outputPath('group-assignment-diagnostics.png') });

    await open(page, '/notifications');
    await page.getByText('Support group assignment email', { exact: true }).click();
    await expect(page.getByRole('row').filter({ hasText: ticket.trackingId! })).toContainText('No eligible recipients.');
  });
}

async function signIn(page: Page) {
  await page.goto('/login');
  await expect(page.getByTestId('local-login-form')).toHaveAttribute('data-interactive', 'true', { timeout: 20_000 });
  await page.getByRole('textbox', { name: 'Email' }).fill(process.env.HELPDESK_E2E_LOCAL_EMAIL!);
  await page.getByLabel('Password').fill(process.env.HELPDESK_E2E_LOCAL_PASSWORD!);
  await page.getByRole('button', { name: /^Sign in$/ }).click();
  await expect(page.getByRole('heading', { name: 'Operations Overview' })).toBeVisible();
  await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true', { timeout: 20_000 });
}

async function showRules(page: Page) {
  await selectTab(page.getByRole('tab', { name: 'Routing', exact: true }));
  await page.getByRole('combobox', { name: 'Routing concern', exact: true }).click();
  await page.getByRole('option', { name: 'Notification rules', exact: true }).click();
}

async function selectTab(tab: Locator) {
  await tab.evaluate(item => item.scrollIntoView({ block: 'center', inline: 'nearest' }));
  await tab.click();
}

async function open(page: Page, url: string) {
  try {
    await page.goto(url);
  } catch (error) {
    // Starting isolated database containers can briefly change Chromium's network.
    if (!(error instanceof Error) || !error.message.includes('net::ERR_NETWORK_CHANGED')) throw error;
    await page.goto(url);
  }
  await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true', { timeout: 20_000 });
}

async function post(page: Page, url: string, data: object) {
  const response = await page.request.post(url, { headers: ajax, data });
  expect(response.status(), await response.text()).toBe(201);
  return await response.json() as { id: string; trackingId?: string };
}

type Rule = { id: string; eventType: number; isEnabled: boolean };
