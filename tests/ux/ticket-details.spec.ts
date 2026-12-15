import { captureTables } from './table-evidence';
import { reviewPage } from './owner-review-matrix';
import { expect, test, Page } from '@playwright/test';

const fixture = process.env.HELPDESK_DETAILS_FIXTURE_URL ?? 'http://127.0.0.1:18600/fixture';
const selected = (page: Page) => page.locator('.selected-categories');
const categorySearch = (page: Page) => page.getByRole('combobox', { name: 'Add service category' });
async function open(page: Page, module = 'incidents', origin = process.env.HELPDESK_DETAILS_WEB_URL ?? 'https://127.0.0.1:5190') {
  await page.goto(`${origin}/auth/development`);
  await page.goto(`${origin}/${module}/${module}-1`);
  await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true', { timeout: 30_000 });
  await expect(page.getByRole('region', { name: 'Ticket details' })).toBeVisible();
  await expect(selected(page)).toContainText('Network Operations');
  await expect(selected(page)).toContainText('Historical selection (inactive)');
}
async function addLiteral(page: Page) {
  await categorySearch(page).fill('R&D + 100%_\\');
  // An option from the initial empty search can remain visible during debounce.
  // Wait for the literal query to reach the API before choosing that option.
  await expect.poll(async () => (await (await page.request.get(`${fixture}/state`)).json()).categorySearches).toContain('R&D + 100%_\\');
  await page.getByRole('option', { name: /R&D/ }).click();
  await expect(selected(page)).toContainText('R&D');
}
async function noOverflow(page: Page) {
  expect(await page.evaluate(() => document.documentElement.scrollWidth <= window.innerWidth + 1)).toBe(true);
  await expect(page.locator('#blazor-error-ui')).not.toBeVisible();
}

test.beforeEach(async ({ request }) => { await request.get(`${fixture}/reset`); });

test('category refresh between pointer down and click retains the visible selection without saving', async ({ page, request }) => {
  await open(page, 'changes');
  await categorySearch(page).fill('R&D');
  await expect(page.getByRole('option')).toHaveCount(1);
  await expect(page.locator('.category-create')).toContainText('R&D');
  await request.get(`${fixture}/fault?mode=hold-category-search`);
  await categorySearch(page).fill('R&D +');
  await expect.poll(async () => (await (await request.get(`${fixture}/state`)).json()).held).toContain('category-search');
  await page.getByRole('option', { name: /R&D/ }).hover();
  await page.mouse.down();
  await request.get(`${fixture}/release`);
  await expect(page.locator('.category-create')).toContainText('R&D +');
  await page.mouse.up();
  await expect(selected(page)).toContainText('R&D');
  expect((await (await request.get(`${fixture}/state`)).json()).saves).toEqual([]);
});

for (const theme of ['light', 'dark']) for (const [width, height] of [[1440, 900], [1366, 768], [390, 844]]) {
  test(`change record and shared editor ${theme} ${width}x${height}`, async ({ page }, info) => {
    await page.setViewportSize({ width, height });
    await page.addInitScript(value => localStorage.setItem('helpdesk.theme.preference', value), theme);
    await open(page, 'changes');
    await expect(page.getByRole('button', { name: 'Edit plan', exact: true })).toBeVisible();
    await noOverflow(page);
    await captureTables(page); await page.screenshot({ path: info.outputPath(`change-record-${theme}-${width}.png`) });
    await page.getByRole('button', { name: 'Edit plan', exact: true }).click();
    await expect(page.getByRole('textbox', { name: 'Scope of Change', exact: true })).toBeVisible();
    await noOverflow(page);
    await captureTables(page); await page.screenshot({ path: info.outputPath(`change-editor-${theme}-${width}.png`) });
  });
}

for (const module of ['incidents', 'requests', 'changes']) {
  test(`${module} selected categories can be removed with Tab Enter and Space then reverted`, async ({ page, request }) => {
    await open(page, module);
    for (const [label, key] of [['Historical selection', 'Enter'], ['Network Operations', 'Space']]) {
      const remove = selected(page).getByRole('button', { name: `Remove category ${label}`, exact: true });
      await categorySearch(page).focus();
      for (let step = 0; step < 6 && !await remove.evaluate(el => el === document.activeElement); step++) {
        await page.keyboard.press('Tab');
      }
      await expect(remove).toBeFocused();
      await page.keyboard.press(key);
      await expect(remove).toHaveCount(0);
      await expect(page.getByRole('button', { name: 'Save Changes', exact: true })).toBeEnabled();
    }
    expect((await (await request.get(`${fixture}/state`)).json()).saves).toHaveLength(0);
    await page.getByRole('button', { name: 'Revert', exact: true }).click();
    await expect(selected(page).getByRole('button', { name: 'Remove category Historical selection', exact: true })).toBeVisible();
    await expect(selected(page).getByRole('button', { name: 'Remove category Network Operations', exact: true })).toBeVisible();
    await expect(page.getByRole('button', { name: 'Save Changes', exact: true })).toBeDisabled();
  });

  test(`${module} saved multiple IDs survive add remove save reload and revert`, async ({ page, request }) => {
    await open(page, module);
    await addLiteral(page);
    expect((await (await request.get(`${fixture}/state`)).json()).saves).toHaveLength(0);
    await selected(page).locator('.mud-chip').filter({ hasText: 'Network Operations' }).locator('.mud-chip-close-button').click();
    await page.getByRole('button', { name: 'Save Changes', exact: true }).click();
    await expect(page.getByRole('button', { name: 'Save Changes', exact: true })).toBeDisabled();
    let state = await (await request.get(`${fixture}/state`)).json();
    expect(state.tickets[module].categoryIds).toEqual(expect.arrayContaining(['79000000-0000-0000-0000-000000000002', '79000000-0000-0000-0000-000000000003']));
    expect(state.tickets[module].categoryIds).toHaveLength(2);
    expect(state.categorySearches).toContain('R&D + 100%_\\');
    await page.reload();
    await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true', { timeout: 30_000 });
    await expect(selected(page)).toContainText('R&D');
    await selected(page).locator('.mud-chip').filter({ hasText: 'Historical selection' }).locator('.mud-chip-close-button').click();
    await page.getByRole('button', { name: 'Revert', exact: true }).click();
    await expect(selected(page)).toContainText('Historical selection');
    await expect(selected(page)).toContainText('R&D');
    await noOverflow(page);
  });
}

test('explicit catalogue creation is confirmed and remains a draft assignment', async ({ page, request }) => {
  await open(page);
  await categorySearch(page).fill('New service name');
  await page.getByRole('button', { name: 'Add “New service name”', exact: true }).click();
  await expect(page.getByRole('dialog')).toContainText('applied when you save the ticket');
  await page.getByRole('button', { name: 'Create category', exact: true }).click();
  await expect(selected(page)).toContainText('New service name');
  const state = await (await request.get(`${fixture}/state`)).json();
  expect(state.categories.some(x => x.name === 'New service name')).toBe(true);
  expect(state.saves).toHaveLength(0);
  await page.getByRole('button', { name: 'Revert', exact: true }).click();
  await expect(selected(page)).not.toContainText('New service name');
});

test('save failure retains edits and dirty navigation can be cancelled', async ({ page, request }) => {
  await open(page);
  await addLiteral(page);
  await request.get(`${fixture}/fault?mode=save`);
  await page.getByRole('button', { name: 'Save Changes', exact: true }).click();
  await expect(page.getByText(/Error saving incident/)).toBeVisible();
  await expect(selected(page)).toContainText('R&D');
  await page.getByRole('link', { name: 'Home', exact: true }).click();
  await page.getByRole('button', { name: 'Keep editing', exact: true }).click();
  await expect(page).toHaveURL(/incidents\/incidents-1/);
  await expect(selected(page)).toContainText('R&D');
  await page.getByRole('button', { name: 'Revert', exact: true }).click();
});

test('read-only incident selects and restores a populated Timeline with a live circuit', async ({ page }) => {
  await open(page, 'incidents', 'https://127.0.0.1:5191');
  const messages = page.getByRole('tab', { name: 'Messages', exact: true });
  const timeline = page.getByRole('tab', { name: /^Timeline/ });
  const timelinePanel = page.getByRole('tabpanel', { name: /^Timeline/ });
  const statusUpdate = timelinePanel.getByText('Synthetic incidents status update', { exact: true });
  const internalNote = timelinePanel.getByText('Synthetic incidents internal note', { exact: true });
  const errorBanner = page.locator('#blazor-error-ui');

  await expect(messages).toHaveAttribute('aria-selected', 'true');
  await expect(page.getByRole('tabpanel', { name: 'Messages', exact: true })).toBeVisible();
  await timeline.click();
  await expect(timeline).toHaveAttribute('aria-selected', 'true');
  await expect(statusUpdate).toBeVisible();
  await expect(internalNote).toBeVisible();
  await expect(timelinePanel.getByRole('button', { name: 'Add Note', exact: true })).toBeDisabled();
  await expect(errorBanner).toBeHidden();

  await page.getByRole('tab', { name: /^Attachments/ }).click();
  await expect(page.getByRole('tabpanel', { name: /^Attachments/ })
    .getByText('No attachments have been uploaded.')).toBeVisible();

  await timeline.click();
  await expect.poll(() => page.evaluate(() =>
    localStorage.getItem('ticket-tabs-selection:v2:incidents:incidents-1'))).toBe('timeline');
  await page.reload();
  await expect(timeline).toHaveAttribute('aria-selected', 'true');
  await expect(statusUpdate).toBeVisible();
  await expect(internalNote).toBeVisible();
  await timelinePanel.getByRole('button', { name: 'Switch to Readable View', exact: true }).click();
  await expect(timelinePanel.getByRole('button', { name: 'Switch to Conversational View', exact: true })).toBeVisible();
  await messages.click();
  await expect(messages).toHaveAttribute('aria-selected', 'true');
  await expect(errorBanner).toBeHidden();
});

test('semantic selection ignores legacy indices and retains a visited panel while switching', async ({ page }) => {
  await page.goto('/auth/development');
  await page.evaluate(() => localStorage.setItem('ticket-tabs-index:incidents:incidents-1', '5'));
  await open(page);
  await expect(page.getByRole('tab', { name: 'Messages', exact: true })).toHaveAttribute('aria-selected', 'true');
  const attachments = page.getByRole('tab', { name: /Attachments/ });
  await expect(attachments).toContainText('999+');
  await expect(attachments.locator('.activity-count')).toHaveAttribute('aria-label', '1200 items');
  await attachments.click();
  await expect(attachments).toHaveAttribute('aria-selected', 'true');
  await page.getByRole('tab', { name: 'Messages', exact: true }).click();
  await expect(page.getByRole('tab', { name: 'Messages', exact: true })).toHaveAttribute('aria-selected', 'true');
  await expect(page.locator('[role=tabpanel][hidden]')).toHaveCount(1);
  await page.getByRole('tab', { name: /Listeners/ }).click();
  await expect(page.getByRole('tab', { name: /Listeners/ })).toHaveAttribute('aria-selected', 'true');
  await expect.poll(() => page.evaluate(() => localStorage.getItem('ticket-tabs-selection:v2:incidents:incidents-1'))).toBe('listeners');
  await page.reload();
  await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true', { timeout: 30_000 });
  await expect(page.getByRole('tab', { name: /Listeners/ })).toHaveAttribute('aria-selected', 'true');
});

test('unavailable count does not become zero and tab keyboard operation reaches relations', async ({ page, request }) => {
  await request.get(`${fixture}/fault?mode=counts`);
  await open(page);
  await expect(page.getByRole('tab', { name: /Listeners/ }).locator('.activity-count')).toHaveAttribute('aria-label', 'Count unavailable');
  const messages = page.getByRole('tab', { name: 'Messages', exact: true });
  const automation = page.getByRole('tab', { name: 'Automation', exact: true });
  const relations = page.getByRole('tab', { name: /Relations/ });
  await messages.press('End');
  await expect(automation).toBeFocused();
  await automation.press('ArrowLeft');
  await expect(relations).toBeFocused();
  await expect(relations).toHaveAttribute('aria-selected', 'true');
  await relations.press('Home');
  await expect(messages).toBeFocused();
});

for (const module of ['incidents', 'requests', 'changes']) {
  test(`${module} reader sees hydrated categories and no mutation or AI controls`, async ({ page }) => {
    await open(page, module, 'https://127.0.0.1:5191');
    await expect(categorySearch(page)).toBeDisabled();
    await expect(selected(page).locator('.mud-chip-close-button')).toHaveCount(0);
    await expect(page.getByRole('button', { name: 'Save Changes', exact: true })).toBeDisabled();
    await expect(page.getByRole('tab', { name: 'AI Assistant' })).toHaveCount(0);
    await page.getByRole('tab', { name: /^Timeline/ }).click();
    const timeline = page.getByRole('tabpanel', { name: /^Timeline/ });
    await expect(timeline.getByText(`Synthetic ${module} status update`, { exact: true })).toBeVisible();
    await expect(timeline.getByRole('button', { name: 'Add Note', exact: true })).toBeDisabled();
    await page.getByRole('tab', { name: /Listeners/ }).click();
    await expect(page.getByRole('tabpanel', { name: /Listeners/ }).locator('.mud-chip-close-button')).toHaveCount(0);
    await noOverflow(page);
  });
}

for (const width of [320, 768, 1920]) {
  test(`detail controls and inline count bounds at ${width}px in dark theme and zoom`, async ({ page }, testInfo) => {
    await page.setViewportSize({ width, height: 1000 });
    await page.addInitScript(() => localStorage.setItem('helpdesk.theme.preference', 'dark'));
    await open(page);
    await noOverflow(page);
    for (const pill of await page.locator('.activity-count').all()) {
      const bounds = await pill.evaluate(el => { const p = el.getBoundingClientRect(); const t = el.closest('[role=tab]')!.getBoundingClientRect(); return { left: p.left >= t.left, right: p.right <= t.right, top: p.top >= t.top, bottom: p.bottom <= t.bottom }; });
      expect(Object.values(bounds).every(Boolean)).toBe(true);
    }
    await captureTables(page); await page.screenshot({ path: testInfo.outputPath(`details-${width}-dark.png`), fullPage: true });
    // Keep the effective CSS viewport at least 320px while exercising 200% reflow.
    await page.setViewportSize({ width: Math.max(width, 640), height: 1000 });
    await page.evaluate(() => { document.documentElement.style.zoom = '2'; });
    await noOverflow(page);
    await page.getByRole('tab', { name: /Relations/ }).scrollIntoViewIfNeeded();
    await page.getByRole('tab', { name: /Relations/ }).click();
    await expect(page.getByRole('tab', { name: /Relations/ })).toHaveAttribute('aria-selected', 'true');
  });
}

for (const module of ['incidents', 'requests', 'changes']) {
  test(`${module} authorized SLA pause and resume remain available`, async ({ page }) => {
    await open(page, module);
    await addLiteral(page);
    await page.getByRole('button', { name: 'Pause SLA', exact: true }).click();
    await page.getByRole('textbox', { name: /^Reason/ }).fill('Synthetic pause reason');
    await page.getByRole('button', { name: 'Pause', exact: true }).click();
    await expect(page.getByRole('button', { name: 'Resume SLA', exact: true })).toBeVisible();
    await expect(page.getByText('Pause reason: Synthetic pause reason')).toBeVisible();
    await page.getByRole('button', { name: 'Resume SLA', exact: true }).click();
    await expect(page.getByRole('button', { name: 'Pause SLA', exact: true })).toBeVisible();
    await expect(selected(page)).toContainText('R&D');
    await expect(page.getByRole('button', { name: 'Save Changes', exact: true })).toBeEnabled();
  });
}

for (const module of ['incidents', 'requests', 'changes']) {
  test(`${module} changing ticket during an outstanding search hydrates the new selection`, async ({ page, request }) => {
    await open(page, module);
    await categorySearch(page).fill('slow');
    await expect.poll(async () => (await (await request.get(`${fixture}/state`)).json()).categorySearches.includes('slow')).toBe(true);
    // Use a real intercepted anchor to exercise same-component parameter navigation.
    const link = page.getByRole('link', { name: 'Home', exact: true });
    await link.evaluate((element, href) => element.setAttribute('href', href), `/${module}/${module}-2`);
    await link.click();
    await expect(page).toHaveURL(new RegExp(`${module}/${module}-2$`));
    await expect(selected(page)).toContainText('R&D');
    await expect(selected(page)).not.toContainText('Network Operations');
    await expect(selected(page)).not.toContainText('Historical selection');
    await expect(selected(page)).not.toContainText('Stale result');
  });
}

test('submitted changes retain lifecycle assignment restrictions', async ({ page, request }) => {
  await request.get(`${fixture}/fault?mode=locked`);
  await open(page, 'changes');
  await expect(categorySearch(page)).toBeDisabled();
  await expect(selected(page).locator('.mud-chip-close-button')).toHaveCount(0);
  await expect(page.locator('.ticket-header-category-chip .mud-chip-close-button')).toHaveCount(0);
});


test('change template draft survives activity tab switches', async ({ page }) => {
  await open(page, 'changes');
  await page.getByRole('button', { name: 'Edit plan', exact: true }).click();
  const draft = page.getByRole('textbox', { name: 'Scope of Change', exact: true });
  await draft.fill('Synthetic draft retained while reading activity');
  await page.getByRole('tab', { name: /Timeline/ }).click();
  await expect(draft).toBeHidden();
  await page.getByRole('tab', { name: 'Change Template', exact: true }).click();
  await expect(draft).toHaveValue('Synthetic draft retained while reading activity');
  await expect(page.getByRole('button', { name: 'Save Changes', exact: true })).toBeEnabled();
});

test('change details cancel an incomplete draft and retain unsaved plan edits on a narrow screen', async ({ page, request }, info) => {
  await page.setViewportSize({ width: 390, height: 844 });
  await open(page, 'changes');
  await page.addStyleTag({ content: ':root { --mud-palette-primary: #6868aa; --mud-palette-divider: #9381aa; }' });
  await page.getByRole('button', { name: 'Edit plan', exact: true }).click();
  const scope = page.getByRole('textbox', { name: 'Scope of Change', exact: true });
  await scope.fill('Unsaved synthetic plan');

  await page.getByLabel('Update change state: Draft', { exact: true }).click();
  await page.getByRole('menuitem', { name: 'Cancel', exact: true }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog).toContainText('UX-146');
  await expect(dialog).toContainText('Your unsaved edits will stay on this page.');
  await dialog.getByRole('textbox', { name: 'Explanation' }).fill('Synthetic draft retired');
  await dialog.screenshot({ path: info.outputPath('change-detail-cancellation-narrow.png') });
  await dialog.getByRole('button', { name: 'Confirm cancellation' }).click();
  await expect(dialog).toBeHidden();
  await expect(page.getByText('Synthetic draft retired', { exact: true })).toBeVisible();
  await expect(page.getByText('Unsaved synthetic plan', { exact: true }).or(scope)).toBeVisible();
  await expect(page.getByRole('button', { name: 'Save Changes', exact: true })).toBeDisabled();

  const state = await (await request.get(`${fixture}/state`)).json();
  expect(state.saves).toEqual([expect.objectContaining({
    module: 'changes', lifecycleState: 7, expectedLifecycleState: 0, comment: 'Synthetic draft retired'
  })]);
  await page.getByRole('button', { name: 'Revert', exact: true }).click();
  await page.reload();
  await expect(page.getByText('Synthetic draft retired', { exact: true })).toBeVisible();
  await expect(page.getByText(/has reached a terminal outcome/)).toBeVisible();
  await noOverflow(page);
});

test('change details cancel an incomplete draft without an explanation', async ({ page }) => {
  await open(page, 'changes');
  await page.getByLabel('Update change state: Draft', { exact: true }).click();
  await page.getByRole('menuitem', { name: 'Cancel', exact: true }).click();
  const dialog = page.getByRole('dialog');
  await expect(dialog.getByRole('textbox', { name: 'Explanation' })).toHaveValue('');
  await dialog.getByRole('button', { name: 'Confirm cancellation' }).click();
  await expect(dialog).toBeHidden();
  await page.reload();
  await expect(page.getByText(/has reached a terminal outcome/)).toBeVisible();
  await expect(page.getByRole('button', { name: 'Save Changes', exact: true })).toBeDisabled();
});


async function routeWithoutReload(page: Page, path: string) {
  await page.getByRole('link', { name: 'Home', exact: true }).evaluate((link, path) => {
    link.setAttribute('href', path); (link as HTMLAnchorElement).click();
  }, path);
}
for (const module of ['incidents', 'requests', 'changes']) {
  test(`${module} pending SLA dialog cannot apply to a newly opened ticket`, async ({ page, request }) => {
    await open(page, module);
    await page.getByRole('button', { name: 'Pause SLA', exact: true }).click();
    await page.getByRole('textbox', { name: /^Reason/ }).fill('Old modal must not target new ticket');
    await routeWithoutReload(page, `/${module}/${module}-2`);
    await expect(page).toHaveURL(new RegExp(`${module}-2$`));
    await expect(page.getByRole('dialog')).toHaveCount(0);
    await expect(selected(page)).toContainText('R&D');
    expect((await (await request.get(`${fixture}/state`)).json()).slaActions).toEqual([]);
  });

  test(`${module} late background refresh cannot replace another ticket`, async ({ page, request }) => {
    await open(page, module);
    await request.get(`${fixture}/fault?mode=hold-refresh`);
    await page.getByRole('button', { name: 'Pause SLA', exact: true }).click();
    await page.getByRole('textbox', { name: /^Reason/ }).fill('Synthetic pause reason');
    await page.getByRole('button', { name: 'Pause', exact: true }).click();
    await expect.poll(async () => (await (await request.get(`${fixture}/state`)).json()).held).toContain('refresh');
    await routeWithoutReload(page, `/${module}/${module}-2`);
    await expect(selected(page)).toContainText('R&D');
    await request.get(`${fixture}/release`);
    await page.getByRole('tab', { name: /Attachments/ }).click();
    await expect(page.getByRole('tab', { name: /Attachments/ })).toHaveAttribute('aria-selected', 'true');
    await expect(selected(page)).not.toContainText('Historical selection');
    await expect(page.getByRole('button', { name: 'Save Changes', exact: true })).toBeDisabled();
  });

  test(`${module} old save response cannot clear a new draft after A B A navigation`, async ({ page, request }) => {
    await open(page, module);
    await addLiteral(page);
    await request.get(`${fixture}/fault?mode=hold-save`);
    await page.getByRole('button', { name: 'Save Changes', exact: true }).click();
    await expect.poll(async () => (await (await request.get(`${fixture}/state`)).json()).held).toContain('save');
    await routeWithoutReload(page, `/${module}/${module}-2`);
    await page.getByRole('button', { name: 'Discard changes', exact: true }).click();
    await expect(page).toHaveURL(new RegExp(`${module}-2$`));
    await expect(selected(page)).toContainText('R&D');
    await routeWithoutReload(page, `/${module}/${module}-1`);
    await expect(selected(page)).toContainText('Historical selection');
    await selected(page).locator('.mud-chip').filter({ hasText: 'Historical selection' }).locator('.mud-chip-close-button').click();
    await expect(page.getByRole('button', { name: 'Save Changes', exact: true })).toBeEnabled();
    await request.get(`${fixture}/release`);
    await page.getByRole('tab', { name: /Attachments/ }).click();
    await expect(page.getByRole('tab', { name: /Attachments/ })).toHaveAttribute('aria-selected', 'true');
    await expect(selected(page)).not.toContainText('Historical selection');
    await expect(page.getByRole('button', { name: 'Save Changes', exact: true })).toBeEnabled();
  });
}


test('request workflow ignores a late response from the previous event group', async ({ page, request }) => {
  await open(page, 'requests');
  await page.getByRole('tab', { name: 'Workflow', exact: true }).click();
  await request.get(`${fixture}/fault?mode=hold-workflow`);
  await page.getByRole('combobox', { name: 'Event Group', exact: true }).click();
  await page.getByRole('option', { name: 'Tasks', exact: true }).click();
  await expect.poll(async () => (await (await request.get(`${fixture}/state`)).json()).held).toContain('workflow');
  await page.getByRole('combobox', { name: 'Event Group', exact: true }).click();
  await page.getByRole('option', { name: 'SLA', exact: true }).click();
  await expect(page.getByText('SLA workflow event', { exact: true })).toBeVisible();
  await request.get(`${fixture}/release`);
  await page.getByRole('textbox', { name: 'Search', exact: true }).fill('workflow');
  await page.getByRole('textbox', { name: 'Search', exact: true }).press('Tab');
  await expect(page.getByText('Tasks workflow event', { exact: true })).toHaveCount(0);
  await expect(page.getByText('SLA workflow event', { exact: true })).toBeVisible();
});


test('long assignee and 26 selected category labels remain usable at 320px', async ({ page, request }) => {
  await request.get(`${fixture}/fault?mode=dense`);
  await page.setViewportSize({ width: 320, height: 1000 });
  await open(page);
  await expect(selected(page).locator('.mud-chip')).toHaveCount(26);
  await expect(page.getByRole('button', { name: /Long Assigned Operator/ })).toBeVisible();
  await noOverflow(page);
  await selected(page).locator('.mud-chip').filter({ hasText: 'Long service category 23 ' }).locator('.mud-chip-close-button').click();
  await page.getByRole('button', { name: 'Revert', exact: true }).click();
  await expect(selected(page).locator('.mud-chip')).toHaveCount(26);
  await noOverflow(page);
});


test('late attachment callback cannot replace counts after A B A navigation', async ({ page, request }) => {
  await open(page, 'requests');
  await request.get(`${fixture}/fault?mode=hold-attachments`);
  await page.getByRole('tab', { name: /Attachments/ }).click();
  await expect.poll(async () => (await (await request.get(`${fixture}/state`)).json()).held).toContain('attachments');
  await routeWithoutReload(page, '/requests/requests-2');
  await expect(selected(page)).toContainText('R&D');
  await routeWithoutReload(page, '/requests/requests-1');
  await expect(selected(page)).toContainText('Historical selection');
  await page.getByRole('tab', { name: /Attachments/ }).click();
  await expect(page.getByRole('tab', { name: /Attachments/ }).locator('.activity-count')).toHaveAttribute('aria-label', '0 items');
  await request.get(`${fixture}/release`);
  await page.getByRole('tab', { name: 'Messages', exact: true }).click();
  await expect(page.getByRole('tab', { name: 'Messages', exact: true })).toHaveAttribute('aria-selected', 'true');
  await expect(page.getByRole('tab', { name: /Attachments/ }).locator('.activity-count')).toHaveAttribute('aria-label', '0 items');
});


test('authorized listener removal refreshes the exact inline count from one to zero', async ({ page, request }) => {
  await open(page);
  await page.getByRole('tab', { name: /Listeners/ }).click();
  const tab = page.getByRole('tab', { name: /Listeners/ });
  await expect(tab.locator('.activity-count')).toHaveAttribute('aria-label', '1 items');
  await page.getByRole('tabpanel', { name: /Listeners/ }).locator('.mud-chip-close-button').click();
  await expect(tab.locator('.activity-count')).toHaveAttribute('aria-label', '0 items');
  expect((await (await request.get(`${fixture}/state`)).json()).tickets.incidents.ccRecipients).toEqual([]);
});

// These fixtures own rendered geometry, not live/provider execution acceptance.
for (const theme of ['light', 'dark']) for (const [width, height] of [[1920, 1080], [1440, 900], [1366, 768], [768, 1024], [390, 844]]) {
  test(`request execution layout ${theme} ${width}x${height}`, async ({ page, request }, info) => {
    await request.post(`${fixture}/request-tasks`, { data: { count: 30 } });
    await page.setViewportSize({ width, height });
    await page.addInitScript(value => localStorage.setItem('helpdesk.theme.preference', value), theme);
    await open(page, 'requests');
    await page.getByRole('tab', { name: 'Tasks', exact: true }).click();
    await expect(page.locator('.request-task-state')).toHaveCount(30);
    await expect(page.locator('.request-task-state').first()).toHaveText('In progress');
    await expect(page.getByRole('button', { name: 'Running', exact: true })).toHaveCount(0);
    await expect(page.getByText('synthetic-provider-run-0', { exact: true })).toHaveCount(0);
    await noOverflow(page);
    for (const actions of await page.locator('.request-task-actions').all()) {
      const bounds = await actions.locator('button,a').evaluateAll(nodes => nodes.map(node => node.getBoundingClientRect().top));
      expect(Math.max(...bounds) - Math.min(...bounds)).toBeLessThanOrEqual(2);
    }
    const details = page.getByRole('button', { name: 'Task details: Long harmless automation task with a readable complete disclosure name', exact: true });
    await details.focus(); await page.keyboard.press('Enter');
    await expect(details).toHaveAttribute('aria-expanded', 'true');
    await expect(page.getByRole('region', { name: 'Details for Long harmless automation task with a readable complete disclosure name', exact: true })).toContainText('synthetic-provider-run-0');
    await noOverflow(page);
    const clipped = await page.getByTestId('request-tasks-table').evaluate(table => {
      const bounds = table.getBoundingClientRect();
      return [...table.querySelectorAll('.request-task-name,.request-task-description,.request-task-state,.request-task-details,.request-task-details dd')]
        .filter(node => { const rect = node.getBoundingClientRect(); return rect.width <= 0 || rect.left < bounds.left - 1 || rect.right > bounds.right + 1; })
        .map(node => ({ class: node.className, text: node.textContent?.slice(0, 80), bounds: node.getBoundingClientRect().toJSON() }));
    });
    expect(clipped).toEqual([]);
    await captureTables(page); await page.screenshot({ path: info.outputPath(`request-execution-${theme}-${width}.png`), fullPage: false });
    await page.getByRole('tab', { name: 'Workflow', exact: true }).click();
    await noOverflow(page);
    await page.getByRole('tab', { name: 'Tasks', exact: true }).click();
    await expect(details).toHaveAttribute('aria-expanded', 'true');
  });
}

test('request execution empty and uncertain presentation retain truthful actions', async ({ page, request }, info) => {
  await request.post(`${fixture}/request-tasks`, { data: { count: 0 } });
  await open(page, 'requests');
  await page.getByRole('tab', { name: 'Tasks', exact: true }).click();
  await expect(page.getByText('No tasks for this request.', { exact: true })).toBeVisible();
  await request.post(`${fixture}/request-tasks`, { data: { count: 3, state: 'unknown' } });
  await page.reload();
  await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
  await page.getByRole('tab', { name: 'Tasks', exact: true }).click();
  await expect(page.locator('.request-task-state')).toHaveCount(3);
  await expect(page.locator('.request-task-state').first()).toHaveText('Needs reconciliation');
  await expect(page.getByRole('button', { name: 'Retry task', exact: true })).toHaveCount(0);
  await expect(page.getByRole('link', { name: 'Open recovery', exact: true })).toHaveCount(3);
  await expect(page.getByText(/The execution deadline elapsed/)).toBeVisible();
  await captureTables(page); await page.screenshot({ path: info.outputPath('request-outcome-unknown.png') });
});

// Opt-in geometry and synthetic screenshots for the owner table inventory.
test.afterEach(async ({ page }) => { await captureTables(page); });

for (const [width, height] of [[1366, 768], [360, 640], [390, 844], [360, 480]]) {
  test(`administrative closure confirms a reason and shows provider history at ${width}x${height}`, async ({ page, request }, info) => {
    await request.post(`${fixture}/request-tasks`, { data: { count: 2, state: 'unknown' } });
    await page.setViewportSize({ width, height });
    await open(page, 'requests');
    const close = page.getByRole('button', { name: 'Close request', exact: true });
    await close.focus();
    await page.keyboard.press('Enter');
    const dialog = page.getByRole('dialog');
    await expect(dialog).toContainText('2 unfinished tasks');
    await expect(dialog.getByRole('button', { name: 'Confirm closure' })).toBeDisabled();
    await dialog.getByRole('textbox', { name: 'Reason' }).fill('Retired synthetic test');
    const confirm = dialog.getByRole('button', { name: 'Confirm closure' });
    await confirm.focus();
    await expect(confirm).toBeInViewport();
    await page.screenshot({ path: info.outputPath(`closure-confirm-${width}x${height}.png`) });
    await page.keyboard.press('Enter');
    await expect(dialog).toContainText('2 tasks settled, 0 unfinished');
    await dialog.getByRole('button', { name: 'Done' }).click();
    await expect(page.getByText('Closed · Retired synthetic test')).toBeVisible();
    await page.getByRole('tab', { name: 'Tasks', exact: true }).click();
    await expect(page.locator('.request-task-state').first()).toContainText('Closed · Needs reconciliation');
    await page.screenshot({ path: info.outputPath(`closure-history-${width}x${height}.png`) });
    expect((await (await request.get(`${fixture}/state`)).json()).saves).toHaveLength(1);
  });
}

for (const mode of [
  { theme: 'dark', width: 1366, height: 768, zoom: 2, custom: false },
  { theme: 'light', width: 390, height: 844, zoom: 1, custom: true }
]) {
  test(`administrative closure remains reachable with ${mode.custom ? 'custom palette' : 'dark native 200% zoom'}`, async ({ browser, request }, info) => {
    const origin = process.env.HELPDESK_DETAILS_WEB_URL ?? 'https://127.0.0.1:5190';
    await request.post(`${fixture}/request-tasks`, { data: { count: 2, state: 'unknown' } });
    await reviewPage(browser, origin, mode, async page => {
      await page.goto(`${origin}/requests/requests-1`);
      await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
      if (mode.custom)
        await page.addStyleTag({ content: ':root { --mud-palette-primary: #6868aa; --mud-palette-divider: #9381aa; }' });
      await page.getByRole('button', { name: 'Close request', exact: true }).click();
      await expect(page.locator('html')).toHaveAttribute('data-helpdesk-theme', mode.theme);
      const dialog = page.getByRole('dialog');
      await dialog.getByRole('textbox', { name: 'Reason' }).fill('Retired fixture');
      const confirm = dialog.getByRole('button', { name: 'Confirm closure' });
      await confirm.focus();
      await expect(confirm).toBeInViewport();
      await page.screenshot({ path: info.outputPath(`closure-${mode.custom ? 'custom' : 'dark-native-200'}.png`) });
      await dialog.getByRole('button', { name: 'Cancel', exact: true }).click();
      expect((await (await request.get(`${fixture}/state`)).json()).saves).toHaveLength(0);
    });
  });
}
