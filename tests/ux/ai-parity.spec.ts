import { selectOrganization } from './organization-lookup';
import { captureTables } from './table-evidence';
import { expect, test } from '@playwright/test';
import { assertNoHorizontalOverflow } from './auth';

// Synthetic API + actual NewWeb. Does not claim daemon or production acceptance.
const id = '11111111-1111-4111-8111-111111111111';
const fixture = 'http://127.0.0.1:18299';
const routes = [`/ai/chat?organizationId=org&conversationId=${id}`, `/ai/ops?id=${id}`];

test('chat header searches beyond the opening directory and supports keyboard selection', async ({ page, request }, info) => {
  await request.get(`${fixture}/fixture/reset?mode=empty`);
  await page.goto('/auth/development');
  await page.goto('/ai/chat?organizationId=org');
  await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
  const input = page.getByRole('combobox', { name: /^Organization\*?$/ });
  await input.fill('Zulu synthetic 104');
  await expect(page.getByRole('option', { name: 'Zulu synthetic 104', exact: true })).toBeVisible();
  await page.screenshot({path: info.outputPath('late-chat-organization.png')});
  await input.press('ArrowDown');
  await input.press('Enter');
  await expect(page).toHaveURL(/organizationId=late-104/);
  const counts = await (await request.get(`${fixture}/fixture/chat-counts`)).json();
  expect(counts.sends).toBe(0);
  expect(counts.starts).toBe(0);
});

for (const route of routes) {
  for (const [theme, width] of [['light', 1440], ['dark', 1440], ['light', 390], ['dark', 390]] as const) {
    test(`${route.split('?')[0]} ${theme} ${width}px retains one mounted interactive conversation`, async ({ page, request }, info) => {
      await request.get(`${fixture}/fixture/reset?mode=completed`);
      await page.goto('/auth/development');
      await page.addInitScript(value => localStorage.setItem('helpdesk.theme.preference', value), theme);
      await page.setViewportSize({ width, height: 950 });
      await page.goto(route);
      const input = page.getByRole('textbox', { name: 'Message Netclaw' });
      await expect(input).toBeEnabled();
      await expect(page.locator('html')).toHaveAttribute('data-helpdesk-theme', theme);
      const tool = page.getByTestId('chat-tool').first();
      await expect(tool).toContainText('terminal_execute_0: result received');
      await tool.getByRole('button').click();
      await expect(tool).toContainText('Details were not recorded');
      await input.fill('Preserve this unsent draft');
      await page.evaluate(() => window.scrollTo(0, 0));
      await captureTables(page); await page.screenshot({ path: info.outputPath('workspace.png'), fullPage: true });
      const before = await (await request.get(`${fixture}/fixture/chat-counts`)).json();
      await page.getByRole('button', { name: 'Maximise conversation' }).click();
      const surface = page.getByRole('dialog', { name: 'Conversation', exact: true });
      await expect(surface).toBeVisible();
      expect(await surface.evaluate(el => el.getBoundingClientRect().top)).toBe(0);
      expect(await page.evaluate(() => document.elementFromPoint(10, 10)?.closest('[aria-label="Conversation"]') !== null)).toBe(true);
      await expect(input).toHaveValue('Preserve this unsent draft');
      await expect(tool).toContainText('Details were not recorded');
      await page.getByRole('button', { name: 'Chat display settings' }).click();
      await page.getByRole('checkbox', { name: 'Call IDs on rows' }).check();
      await expect(tool).toContainText('call-0');
      await page.keyboard.press('Escape');
      await expect(page.getByRole('dialog', { name: 'Chat display settings', exact: true })).toHaveCount(0);
      await expect(surface).toBeVisible();
      await page.keyboard.press('Escape');
      await expect(page.getByRole('button', { name: 'Maximise conversation' })).toBeFocused();
      await expect(input).toHaveValue('Preserve this unsent draft');
      const after = await (await request.get(`${fixture}/fixture/chat-counts`)).json();
      expect(after.streamOpens).toBe(before.streamOpens);
      expect(after.sends).toBe(0);
      await assertNoHorizontalOverflow(page);
      await page.getByRole('button', { name: 'Maximise conversation' }).click();
      await surface.screenshot({ path: info.outputPath('fullscreen.png') });
      await page.reload();
      await expect(input).toBeEnabled();
      await page.getByRole('button', { name: 'Chat display settings' }).click();
      await expect(page.getByRole('checkbox', { name: 'Call IDs on rows' })).toBeChecked();
      await captureTables(page); await page.screenshot({ path: info.outputPath('settings.png') });
    });
  }

  test(`${route.split('?')[0]} fullscreen streaming approval recovery and archived access`, async ({ page, request }) => {
    await request.get(`${fixture}/fixture/reset?mode=processing`);
    await page.goto('/auth/development'); await page.goto(route);
    await expect(page.getByRole('button', { name: 'Stop waiting' })).toBeVisible();
    await page.getByRole('button', { name: 'Maximise conversation' }).click();
    await request.get(`${fixture}/fixture/draft`);
    await expect(page.getByText('Streaming response', { exact: true })).toBeVisible();
    await request.get(`${fixture}/fixture/complete`);
    await expect(page.getByRole('textbox', { name: 'Message Netclaw' })).toBeEnabled();
    await expect(page.getByText('Canonical response', { exact: true })).toBeVisible();

    await request.get(`${fixture}/fixture/reset?mode=approval`); await page.reload();
    await page.getByRole('button', { name: 'Maximise conversation' }).click();
    await page.getByRole('button', { name: 'Allow once', exact: true }).click();
    await expect(page.getByRole('button', { name: 'Allow once', exact: true })).toHaveCount(0);
    await expect(page.getByRole('textbox', { name: 'Message Netclaw' })).toBeDisabled();

    await request.get(`${fixture}/fixture/reset?mode=recovery`); await page.reload();
    await page.getByRole('button', { name: 'Maximise conversation' }).click();
    await page.getByRole('button', { name: 'Check saved session' }).click();
    await expect(page.getByText('Admission confirmed; outcome unknown.', { exact: false })).toBeVisible();
    await expect(page.getByRole('textbox', { name: 'Message Netclaw' })).toBeDisabled();
    const counts = await (await request.get(`${fixture}/fixture/chat-counts`)).json();
    expect(counts.sends).toBe(0); expect(counts.recoveries).toBe(1);

    await request.get(`${fixture}/fixture/reset?mode=archived`); await page.reload();
    await page.getByRole('button', { name: 'Maximise conversation' }).click();
    await expect(page.getByRole('button', { name: 'Restore conversation' })).toBeEnabled();
    await expect(page.getByRole('textbox', { name: 'Message Netclaw' })).toBeDisabled();
  });
}

for (const [theme, width] of [['light', 1440], ['dark', 1440], ['light', 390], ['dark', 390]] as const) {
test(`general chat ${theme} ${width}px starts immediately and names itself on first send`, async ({ page, request }, info) => {
  await request.get(`${fixture}/fixture/reset?mode=empty`);
  await page.addInitScript(value => localStorage.setItem('helpdesk.theme.preference', value), theme);
  await page.setViewportSize({ width, height: 950 });
  await page.goto('/auth/development'); await page.goto('/ai/chat');
  await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
  const input = page.getByRole('textbox', { name: 'Message Netclaw' });
  await expect(input).toBeEnabled();
  await expect(page.getByRole('heading', { name: 'What would you like to work on?' })).toBeVisible();
  await expect(page.getByRole('textbox', { name: 'Conversation title', exact: true })).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Save chat', exact: true })).toHaveCount(0);
  if (width < 760) await page.getByRole('button', { name: 'Conversations', exact: true }).click();
  await expect(page.getByRole('link', { name: 'AI Providers', exact: true })).toHaveAttribute('href', '/admin/integration?tab=ai-providers');
  if (width < 760) await page.getByRole('button', { name: 'Back to chat', exact: true }).click();
  await page.getByRole('button', { name: 'Explore a question', exact: false }).click();
  await expect(input).toHaveValue('Help me work through an operational question. Ask me what I want to understand or achieve.');
  const before = await (await request.get(`${fixture}/fixture/chat-counts`)).json();
  expect(before.starts).toBe(0); expect(before.sends).toBe(0); expect(before.streamOpens).toBe(0);
  await page.evaluate(() => window.scrollTo(0, 0));
  await captureTables(page); await page.screenshot({ path: info.outputPath('welcome.png'), fullPage: true });
  await input.fill('Help review the request queue');
  await input.press('Alt+Enter');
  await expect(input).toHaveValue('Help review the request queue\n');
  expect((await (await request.get(`${fixture}/fixture/chat-counts`)).json()).sends).toBe(0);
  await input.fill('Help review the request queue');
  await input.press('Enter');
  await expect(page.getByRole('heading', { name: 'Help review the request queue', exact: true })).toBeVisible();
  await expect(page).toHaveURL(/conversationId=/);
  await expect(input).toBeEnabled();
  await expect(page.getByText('Synthetic first reply.')).toBeVisible();
  await input.fill('Private draft for the first organization');
  const startingOrganization = new URL(page.url()).searchParams.get('organizationId');
  expect(['org', 'org-b']).toContain(startingOrganization);
  const [nextOrganizationId, nextOrganizationName] = startingOrganization === 'org'
    ? ['org-b', 'Other synthetic organization']
    : ['org', 'Synthetic organization'];
  await selectOrganization(page, page.getByRole('combobox', { name: /^Organization\*?$/ }), nextOrganizationName);
  await expect(page).toHaveURL(url =>
    url.searchParams.get('organizationId') === nextOrganizationId && !url.searchParams.has('conversationId')
  );
  await expect(input).toBeEnabled(); await expect(input).toHaveValue('');
  await expect(page.getByText('Private draft for the first organization')).toHaveCount(0);
  const counts = await (await request.get(`${fixture}/fixture/chat-counts`)).json();
  expect(counts.sends).toBe(1); expect(counts.starts).toBe(1);
  await assertNoHorizontalOverflow(page);
  await expect(page.locator('#blazor-error-ui')).not.toBeVisible();
});
}

for (const route of [...routes, '/incidents/ux-chat']) {
  for (const [theme, width] of [['light', 1440], ['dark', 1440], ['light', 390], ['dark', 390]] as const) {
    test(`${route.split('?')[0]} ${theme} ${width}px saved tables stay readable and copy independently`, async ({ page, context, request }, info) => {
      await request.get(`${fixture}/fixture/reset?mode=tables`);
      const payloads = await (await request.get(`${fixture}/fixture/table-payloads`)).json();
      await context.grantPermissions(['clipboard-read', 'clipboard-write']);
      await page.addInitScript(value => localStorage.setItem('helpdesk.theme.preference', value), theme);
      await page.setViewportSize({ width, height: 950 });
      await page.goto('/auth/development'); await page.goto(route);
      await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
      if (route.startsWith('/incidents')) await page.getByRole('tab', { name: 'AI Assistant', exact: true }).click();
      const response = page.getByTestId('ai-assistant-response');
      await expect(response.getByRole('table')).toHaveCount(2);
      await expect(page.locator('html')).toHaveAttribute('data-helpdesk-theme', theme);
      await expect(response.getByRole('table').first().getByRole('columnheader')).toHaveText(['Host', 'Total', 'Free', 'Sample time (UTC)']);
      await expect(response.locator('td strong')).toHaveText('17.8 GiB');
      await expect(response.locator('td code').last()).toHaveText('a|b');
      const color = await response.locator('.chat-markdown').evaluate(el => getComputedStyle(el).color);
      await expect(response.locator('th').first()).toHaveCSS('color', color);
      await expect(response.locator('td').first()).toHaveCSS('color', color);
      await expect(response.locator('img, script')).toHaveCount(0);
      await assertNoHorizontalOverflow(page);

      for (const fullscreen of [false, true]) {
        if (fullscreen) await page.getByRole('button', { name: 'Maximise conversation' }).click();
        const first = response.locator('.chat-table-block').first();
        const scroll = first.getByRole('region', { name: 'Markdown table', exact: true });
        await scroll.scrollIntoViewIfNeeded();
        await scroll.focus();
        await expect(scroll).toBeFocused();
        if (width < 760) {
          expect(await scroll.evaluate(el => el.scrollWidth > el.clientWidth)).toBe(true);
          await scroll.evaluate(el => {
            el.setAttribute('data-keyboard-scroll', 'pending');
            el.addEventListener('scrollend', () => el.setAttribute('data-keyboard-scroll', 'settled'), { once: true });
          });
          await page.keyboard.press('ArrowRight');
          await expect.poll(() => scroll.evaluate(el => el.scrollLeft)).toBeGreaterThan(0);
          // Chromium applies keyboard scrolling asynchronously. Let that native
          // operation finish before resetting the screenshot position.
          await expect(scroll).toHaveAttribute('data-keyboard-scroll', 'settled');
          await scroll.evaluate(el => el.scrollTo({ left: 0, behavior: 'instant' }));
          await expect.poll(() => scroll.evaluate(el => el.scrollLeft)).toBe(0);
        }
        const copy = first.getByRole('button', { name: 'Copy table', exact: true });
        await copy.focus(); await copy.press('Enter');
        await expect(first.getByRole('status')).toHaveText('Table copied as Markdown.');
        await expect.poll(() => page.evaluate(() => navigator.clipboard.readText())).toBe(payloads.diskTable);
        await first.screenshot({ path: info.outputPath(fullscreen ? 'table-fullscreen.png' : 'table-normal.png') });
        await captureTables(page); await page.screenshot({ path: info.outputPath(fullscreen ? 'table-fullscreen-workspace.png' : 'table-normal-workspace.png') });
        await response.getByRole('button', { name: 'Copy table', exact: true }).nth(1).click();
        await expect.poll(() => page.evaluate(() => navigator.clipboard.readText())).toBe(payloads.emptyTable);
        await assertNoHorizontalOverflow(page);
      }
      await response.getByRole('button', { name: 'Copy Code', exact: true }).click();
      await expect.poll(() => page.evaluate(() => navigator.clipboard.readText())).toBe('| Example |\n| --- |\n| fenced table |\n');
      await expect(page.locator('#blazor-error-ui')).not.toBeVisible();
      await page.reload();
      await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
      if (route.startsWith('/incidents')) await page.getByRole('tab', { name: 'AI Assistant', exact: true }).click();
      await expect(response.getByRole('table')).toHaveCount(2);
      expect((await (await request.get(`${fixture}/fixture/chat-counts`)).json()).sends).toBe(0);
    });
  }
}

for (const route of routes) {
  test(`${route.split('?')[0]} partial streamed tables become one saved answer without losing content`, async ({ page, context, request }) => {
    await request.get(`${fixture}/fixture/reset?mode=processing`);
    const payloads = await (await request.get(`${fixture}/fixture/table-payloads`)).json();
    await context.grantPermissions(['clipboard-read', 'clipboard-write']);
    await page.goto('/auth/development'); await page.goto(route);
    await expect.poll(async () => (await (await request.get(`${fixture}/fixture/chat-counts`)).json()).streamOpens).toBeGreaterThan(0);
    await request.get(`${fixture}/fixture/draft?table=partial`);
    const draft = page.getByTestId('ai-assistant-draft');
    await expect(draft).toContainText('| Host | Total | Free | Sample time (UTC) |');
    await expect(draft.getByRole('table')).toHaveCount(0);
    await request.get(`${fixture}/fixture/draft?table=complete`);
    await expect(draft.getByRole('table')).toHaveCount(2);
    await page.getByRole('button', { name: 'Maximise conversation' }).click();
    await expect(draft.getByRole('table')).toHaveCount(2);
    await request.get(`${fixture}/fixture/complete?table=true`);
    await expect(draft).toHaveCount(0);
    const response = page.getByTestId('ai-assistant-response');
    await expect(response).toHaveCount(1);
    await expect(response.getByRole('table')).toHaveCount(2);
    await expect(response.locator('.chat-table-block').first()).toContainText('node-02-with-a-long-synthetic-host-name.example.test');
    await expect(page.getByRole('textbox', { name: 'Message Netclaw' })).toBeEnabled();
    await page.reload();
    await expect(response.getByRole('table')).toHaveCount(2);
    await expect(response.getByRole('heading', { name: 'Capacity report', exact: true })).toHaveCount(1);
    await response.getByRole('button', { name: 'Copy table', exact: true }).first().click();
    await expect.poll(() => page.evaluate(() => navigator.clipboard.readText())).toBe(payloads.diskTable);
    await expect(page.locator('#blazor-error-ui')).not.toBeVisible();
  });

  test(`${route.split('?')[0]} clipboard denial offers exact manual table Markdown`, async ({ page, request }) => {
    await request.get(`${fixture}/fixture/reset?mode=tables`);
    const payloads = await (await request.get(`${fixture}/fixture/table-payloads`)).json();
    await page.goto('/auth/development'); await page.goto(route);
    await page.evaluate(() => Object.defineProperty(navigator, 'clipboard', {
      configurable: true, value: { writeText: () => Promise.reject(new DOMException('Synthetic clipboard denied', 'NotAllowedError')) }
    }));
    const first = page.getByTestId('ai-assistant-response').locator('.chat-table-block').first();
    await first.getByRole('button', { name: 'Copy table', exact: true }).click();
    await expect(first.getByRole('status')).toHaveText('Copy failed. Select the Markdown below and copy it manually.');
    await expect(first.getByRole('textbox', { name: 'Table Markdown for manual copying' })).toHaveValue(payloads.diskTable);
    await expect(first.getByRole('table')).toBeVisible();
    await expect(page.locator('#blazor-error-ui')).not.toBeVisible();
  });
}

test('multiline organization draft survives navigation, Back, reload and an organization switch', async ({ page, request }) => {
  await request.get(`${fixture}/fixture/reset?mode=empty`);
  await page.goto('/auth/development');
  await page.goto('/ai/chat?organizationId=org');
  const input = page.getByRole('textbox', { name: 'Message Netclaw' });
  await input.fill('First draft line');
  await input.press('Alt+Enter');
  await input.pressSequentially('Second draft line');
  const draft = 'First draft line\nSecond draft line';
  await expect(input).toHaveValue(draft);

  await page.getByRole('link', { name: 'Operations console', exact: true }).click();
  await expect(page).toHaveURL(/\/ops$/);
  await page.goBack();
  await expect(input).toHaveValue(draft);
  await page.reload();
  await expect(input).toHaveValue(draft);
  const organization = page.getByRole('combobox', { name: /^Organization\*?$/ });
  await selectOrganization(page, organization, 'Other synthetic organization');
  await expect(input).toBeEnabled();
  await expect(input).toHaveValue('');
  await selectOrganization(page, organization, 'Synthetic organization');
  await expect(input).toHaveValue(draft);
  await page.getByRole('button', { name: 'Discard draft', exact: true }).click();
  await expect(input).toHaveValue('');
  await page.reload();
  await expect(input).toBeEnabled();
  await expect(input).toHaveValue('');
  const counts = await (await request.get(`${fixture}/fixture/chat-counts`)).json();
  expect(counts.startAttempts).toBe(0);
  expect(counts.sends).toBe(0);
});

test('uncertain first-send response retries the same conversation and message', async ({ page, request }) => {
  await request.get(`${fixture}/fixture/reset?mode=empty&loseStartResponse=true`);
  await page.goto('/auth/development'); await page.goto('/ai/chat?organizationId=org');
  await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
  await page.getByRole('textbox', { name: 'Message Netclaw' }).fill('Preserve this first message');
  await page.getByRole('button', { name: 'Send', exact: true }).click();
  await expect(page.getByRole('button', { name: 'Retry message', exact: true })).toBeVisible();
  await page.reload();
  await expect(page.getByRole('textbox', { name: 'Message Netclaw' })).toHaveValue('Preserve this first message');
  expect((await (await request.get(`${fixture}/fixture/chat-counts`)).json()).startAttempts).toBe(1);
  await expect(page.getByRole('button', { name: 'Retry message', exact: true })).toBeEnabled();
  await page.getByRole('button', { name: 'Retry message', exact: true }).click();
  await expect(page.getByText('Synthetic first reply.')).toBeVisible();
  const counts = await (await request.get(`${fixture}/fixture/chat-counts`)).json();
  expect(counts.starts).toBe(1); expect(counts.sends).toBe(1); expect(counts.startAttempts).toBe(2);
});

test('changing organization fences an in-flight first-send response and clears its draft', async ({ page, request }) => {
  await request.get(`${fixture}/fixture/reset?mode=empty&holdStartResponse=true`);
  await page.goto('/auth/development'); await page.goto('/ai/chat?organizationId=org');
  await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
  const input = page.getByRole('textbox', { name: 'Message Netclaw' });
  await input.fill('First request for the previous organization');
  await page.getByRole('button', { name: 'Send', exact: true }).click();
  await expect.poll(async () => (await (await request.get(`${fixture}/fixture/chat-counts`)).json()).starts).toBe(1);
  await selectOrganization(page, page.getByRole('combobox', { name: /^Organization\*?$/ }), 'Other synthetic organization');
  await expect(input).toBeEnabled(); await expect(input).toHaveValue('');
  await request.get(`${fixture}/fixture/release-start`);
  await expect(page).toHaveURL(/organizationId=org-b/);
  await expect(page.getByRole('heading', { name: 'First request for the previous organization' })).toHaveCount(0);
  await expect(page.getByText('Synthetic first reply.')).toHaveCount(0);
  expect((await (await request.get(`${fixture}/fixture/chat-counts`)).json()).sends).toBe(1);
});

for (const width of [1440, 390]) {
test(`connection popover ${width}px distinguishes saved verification, live native state and stale observations`, async ({ page, request }, info) => {
  await page.setViewportSize({ width, height: 950 });
  await request.get(`${fixture}/fixture/reset?mode=completed`);
  await page.goto('/auth/development'); await page.goto(routes[0]);
  const badge = page.getByTestId('netclaw-connection-status');
  await expect(badge).toContainText('Netclaw verified');
  await expect.poll(async () => (await (await request.get(`${fixture}/fixture/chat-counts`)).json()).streamOpens).toBeGreaterThan(0);
  await request.get(`${fixture}/fixture/connection?mode=connected`); await page.reload();
  await expect(badge).toContainText('Netclaw connected'); await badge.click();
  const details = page.getByRole('dialog', { name: 'Netclaw connection details' });
  await expect(details).toContainText('https://netclaw.example.test'); await expect(details).toContainText('SignalR: Connected');
  await assertNoHorizontalOverflow(page);
  await details.screenshot({ path: info.outputPath('connection-details.png') });
  await page.keyboard.press('Escape'); await expect(details).toHaveCount(0);
  await request.get(`${fixture}/fixture/connection?mode=stale`); await page.reload();
  await expect(badge).toContainText('Netclaw status unknown'); await badge.click();
  await expect(details).toContainText('This observation is stale');
});
}

// Opt-in geometry and synthetic screenshots for the owner table inventory.
test.afterEach(async ({ page }) => { await captureTables(page); });

for (const [width, height] of [[360, 480], [360, 640], [390, 844], [1366, 768]]) {
  for (const area of ['chat', 'investigation']) {
    test(`${area} list and conversation navigation at ${width}x${height}`, async ({ page, request }, info) => {
      const chat = area === 'chat';
      const fixture = 'http://127.0.0.1:18299/fixture';
      await request.get(`${fixture}/reset?mode=completed`);
      await page.setViewportSize({ width, height });
      await page.goto('/auth/development');
      await page.goto(chat ? `/ai/chat?organizationId=org&conversationId=${id}` : `/ai/ops?id=${id}`);
      const composer = page.getByRole('textbox', { name: 'Message Netclaw' });
      const history = page.getByRole('complementary', { name: chat ? 'Chat history' : 'Recent investigations' });
      await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true', { timeout: 20_000 });
      await expect(composer).toBeEnabled({ timeout: 15_000 });
      const draft = 'First unsent line\nSecond unsent line';
      await composer.fill(draft);
      const before = await (await request.get(`${fixture}/chat-counts`)).json();
      if (width < 760) {
        await expect(history).toBeHidden();
        const toggle = page.getByRole('button', { name: chat ? 'Conversations' : 'Back to results', exact: true });
        await toggle.focus();
        await page.keyboard.press('Enter');
        await expect(history).toBeVisible();
        await expect(composer).toBeHidden();
        const search = history.getByRole('textbox');
        await search.fill('Synthetic');
        await search.press('Enter');
        await expect(history.getByRole('link', { name: /Synthetic/ }).first()).toBeVisible();
        await page.screenshot({ path: info.outputPath('list.png') });
        await page.getByRole('button', { name: chat ? 'Back to chat' : 'Back to investigation' }).click();
        await expect(composer).toHaveValue(draft);
        const returned = await (await request.get(`${fixture}/chat-counts`)).json();
        expect(returned.streamOpens).toBe(before.streamOpens);
        expect(returned.sends).toBe(before.sends);
        await toggle.click();
        await expect(search).toHaveValue('Synthetic');
        await history.getByRole('link', { name: /Synthetic/ }).first().click();
      } else {
        await expect(history).toBeVisible();
      }
      await expect(composer).toHaveValue(draft);
      const send = page.getByRole('button', { name: 'Send', exact: true });
      const bounds = await page.locator('.helpdesk-main-content, .chat-workspace, .ai-workspace, .conversation-header, .ai-chat-content, .ai-chat-scroll, .ai-chat-composer, .composer-send').evaluateAll(elements => elements.map(el => ({
        class: el.className, top: el.getBoundingClientRect().top, height: el.clientHeight, scrollHeight: el.scrollHeight
      })));
      await info.attach('viewport-geometry', { body: JSON.stringify(bounds), contentType: 'application/json' });
      await expect(send, JSON.stringify(bounds)).toBeInViewport({ ratio: 1 });
      await assertNoHorizontalOverflow(page);
      await page.screenshot({ path: info.outputPath('conversation.png') });
      await page.reload();
      await expect(composer).toHaveValue(draft);
      const after = await (await request.get(`${fixture}/chat-counts`)).json();
      expect(after.sends).toBe(before.sends);
      expect(after.starts).toBe(before.starts);
      await expect(page.locator('#blazor-error-ui')).not.toBeVisible();
    });
  }
}

for (const [module, palette] of [['incidents', 'light'], ['requests', 'dark'], ['changes', 'custom']]) {
  test(`${module} assistant retains its multiline draft through reduced-height fullscreen`, async ({ page, request }, info) => {
    await request.get(`${fixture}/fixture/reset?mode=tables`);
    await page.setViewportSize({ width: 360, height: 640 });
    await page.addInitScript(theme => localStorage.setItem('helpdesk.theme.preference', theme), palette === 'dark' ? 'dark' : 'light');
    await page.goto('/auth/development');
    await page.goto(`/${module}/ux-chat`);
    await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
    if (palette === 'custom') {
      await page.addStyleTag({ content: ':root { --mud-palette-primary: #6868aa; --mud-palette-secondary: #547f80; --mud-palette-divider: #9381aa; }' });
    }
    await page.getByRole('tab', { name: 'AI Assistant', exact: true }).click();
    const composer = page.getByRole('textbox', { name: 'Message Netclaw' });
    await expect(composer).toBeEnabled();
    await composer.fill('Unsent first line');
    await composer.press('Alt+Enter');
    await expect(composer).toHaveValue('Unsent first line\n');
    await composer.press('End');
    await composer.pressSequentially('second line');
    const draft = 'Unsent first line\nsecond line';
    await expect(composer).toHaveValue(draft);
    const before = await (await request.get(`${fixture}/fixture/chat-counts`)).json();
    await page.getByRole('button', { name: 'Maximise conversation' }).click();
    await page.setViewportSize({ width: 360, height: 480 });
    const dialog = page.getByRole('dialog', { name: 'Conversation', exact: true });
    await expect(dialog.getByRole('button', { name: 'Restore conversation' })).toBeInViewport();
    await expect(dialog.getByRole('button', { name: 'Send', exact: true })).toBeInViewport({ ratio: 1 });
    await expect(dialog.getByRole('table').first()).toBeAttached();
    await page.screenshot({ path: info.outputPath(`${palette}-reduced-height.png`) });
    await assertNoHorizontalOverflow(page);
    await page.setViewportSize({ width: 640, height: 360 });
    await expect(composer).toHaveValue(draft);
    await page.keyboard.press('Escape');
    await expect(dialog).toHaveCount(0);
    await expect(composer).toHaveValue(draft);
    const after = await (await request.get(`${fixture}/fixture/chat-counts`)).json();
    expect(after.sends).toBe(0);
    expect(after.streamOpens).toBe(before.streamOpens);
    await expect(page.locator('#blazor-error-ui')).not.toBeVisible();
  });
}

test('short portrait keeps pending approval and Stop actions reachable without resolving either', async ({ page, request }, info) => {
  await page.setViewportSize({ width: 360, height: 480 });
  await page.goto('/auth/development');
  for (const [mode, label] of [['approval', 'Allow once'], ['processing', 'Stop waiting']]) {
    await request.get(`${fixture}/fixture/reset?mode=${mode}`);
    await page.goto(routes[0]);
    await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true', { timeout: 20_000 });
    const action = page.getByRole('button', { name: label, exact: true });
    await expect(action).toBeEnabled();
    await action.focus();
    await expect(action).toBeFocused();
    await expect(action).toBeInViewport();
    await page.screenshot({ path: info.outputPath(`${mode}-action.png`) });
    const maximize = page.getByRole('button', { name: 'Maximise conversation' });
    await maximize.focus();
    await expect(maximize).toBeFocused();
    await maximize.click();
    const dialog = page.getByRole('dialog', { name: 'Conversation', exact: true });
    await expect(page.locator('body')).toHaveClass(/chat-conversation-maximised/);
    const modalAction = dialog.getByRole('button', { name: label, exact: true });
    await modalAction.focus();
    await expect(modalAction).toBeFocused();
    await expect(modalAction).toBeInViewport();
    await page.keyboard.press('Escape');
    await expect(dialog).toBeHidden();
    await expect(maximize).toBeFocused();
    expect((await (await request.get(`${fixture}/fixture/chat-counts`)).json()).sends).toBe(0);
  }
});
