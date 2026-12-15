import { captureTables } from './table-evidence';
import { expect, test } from '@playwright/test';
import { assertNoHorizontalOverflow } from './auth';

// Requires the loopback fixture API and real feature NewWeb host. No live ticket mutations.
test.beforeEach(async ({ page, request }) => {
  await request.get('http://127.0.0.1:18299/fixture/reset?mode=completed');
  await page.goto('/auth/development', { waitUntil: 'domcontentloaded' });
});

async function openChat(page, theme: 'Light' | 'Dark' = 'Light') {
  await page.addInitScript((selectedTheme) => {
    localStorage.setItem('helpdesk.theme.preference', selectedTheme.toLowerCase());
  }, theme);
  await page.goto('/incidents/ux-chat', { waitUntil: 'domcontentloaded' });
  await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
  const aiTab = page.getByRole('tab', { name: 'AI Assistant', exact: true });
  await aiTab.click();
  const composer = page.getByTestId('ai-assistant-composer');
  await expect(aiTab).toHaveAttribute('aria-selected', 'true');
  await expect(composer).toBeVisible();
  await expect.poll(() => page.evaluate(() => document.documentElement.dataset.helpdeskTheme)).toBe(theme.toLowerCase());
}

for (const [label, text] of [
  ['ASCII control', 'a'.repeat(14000)],
  ['7000 emoji', '😀'.repeat(7000)],
  ['8000 emoji at the UTF16 limit', '😀'.repeat(8000)]
] as const) {
  test(`composer keeps the circuit connected and sends exact ${label}`, async ({ page, request }) => {
    await openChat(page);
    const input = page.getByRole('textbox', { name: 'Message Netclaw' });
    await expect(input).toHaveAttribute('maxlength', '16000');
    await input.fill(text);
    await expect(input).toHaveValue(text);
    await page.getByRole('button', { name: 'Send', exact: true }).click();
    await expect.poll(async () => {
      const response = await request.get('http://127.0.0.1:18299/api/v1/incidents/ux-chat/chat');
      const chat = await response.json();
      return chat.events.filter(event => event.Type === 'operator').at(-1)?.Text;
    }).toBe(text);
    await expect(page.locator('#blazor-error-ui')).not.toBeVisible();
  });
}

for (const theme of ['Light', 'Dark'] as const) {
  for (const mobile of [false, true]) {
    test(`${theme} ${mobile ? 'mobile' : 'desktop'} completed, expand and composer boundary`, async ({ page }, testInfo) => {
      await openChat(page, theme);
      await page.setViewportSize(mobile ? { width: 390, height: 844 } : { width: 1440, height: 1000 });
      const heading = page.getByTestId('ai-assistant-activity').getByRole('button').first();
      await expect(heading).toHaveAttribute('aria-expanded', 'false');
      await expect(page.getByTestId('ai-assistant-turn')).toHaveCount(1);
      await expect(page.getByTestId('ai-assistant-response')).toHaveCount(1);
      await expect(page.getByText('c0c48409', { exact: false })).toHaveCount(0);
      await heading.click();
      await expect(heading).toHaveAttribute('aria-expanded', 'true');
      const operation = page.getByRole('button', { name: /terminal_execute_13: started/ });
      await expect(operation).toBeVisible();
      await expect(operation).toContainText('terminal_execute_13: result received');
      await assertNoHorizontalOverflow(page);
      await captureTables(page); await page.screenshot({ path: testInfo.outputPath('expanded.png'), fullPage: true });
      await heading.click();
      const input = page.getByRole('textbox', { name: 'Message Netclaw' });
      await input.fill('Composer focus test');
      await input.focus();
      const styles = await input.evaluate(element => {
        const inputStyle = getComputedStyle(element);
        const boundary = getComputedStyle(element.closest('[data-testid="ai-assistant-composer"]')!);
        return { inputBorder: inputStyle.borderTopWidth, inputOutline: inputStyle.outlineStyle,
          composerBorder: boundary.borderTopWidth, composerShadow: boundary.boxShadow };
      });
      expect(styles.inputBorder).toBe('0px');
      expect(styles.inputOutline).toBe('none');
      expect(styles.composerBorder).toBe('1px');
      await testInfo.attach('computed-composer-styles', { body: JSON.stringify(styles), contentType: 'application/json' });
      await captureTables(page); await page.screenshot({ path: testInfo.outputPath('collapsed-composer.png'), fullPage: true });
    });
  }
}

for (const mode of ['empty', 'processing', 'approval', 'failed', 'archived']) {
  test(`${mode} presentation`, async ({ page, request }, testInfo) => {
    await request.get(`http://127.0.0.1:18299/fixture/reset?mode=${mode}`);
    await openChat(page);
    if (['processing', 'approval', 'failed'].includes(mode))
      await expect(page.getByTestId('ai-assistant-activity').getByRole('button').first()).toHaveAttribute('aria-expanded', 'true');
    if (mode === 'processing') {
      await expect(page.getByRole('button', { name: 'Stop waiting' })).toBeVisible();
      await expect(page.getByText('will not resend this request automatically', { exact: false })).toHaveCount(0);
    }
    if (mode === 'approval') {
      const activity = page.getByTestId('ai-assistant-activity');
      const approval = page.getByTestId('ai-assistant-approval');
      const allow = approval.getByRole('button', { name: 'Allow once' });
      const deny = approval.getByRole('button', { name: 'Deny', exact: true });
      await expect(activity.getByRole('button').first()).toContainText('Approval required');
      await expect(approval.getByRole('status')).toHaveText('Approval required');
      await expect(allow).toBeEnabled();
      await expect(deny).toBeEnabled();
      await expect(allow).toHaveClass(/mud-button-filled/);
      await expect(deny).toHaveClass(/mud-button-outlined/);
      await expect(allow).toHaveAttribute('data-approval-key', 'approve_once');
      await expect(deny).toHaveAttribute('data-approval-key', 'deny');
      const approvalStyles = await approval.evaluate(element => {
        const callout = getComputedStyle(element);
        const allow = element.querySelector('[data-approval-key="approve_once"]')!;
        const deny = element.querySelector('[data-approval-key="deny"]')!;
        const allowStyle = getComputedStyle(allow);
        const denyStyle = getComputedStyle(deny);
        return {
          background: callout.backgroundColor,
          borderLeftWidth: callout.borderLeftWidth,
          allowBackground: allowStyle.backgroundColor,
          denyBorderWidth: denyStyle.borderTopWidth,
          denyColor: denyStyle.color
        };
      });
      expect(approvalStyles.borderLeftWidth).toBe('4px');
      expect(approvalStyles.background).not.toBe('rgba(0, 0, 0, 0)');
      expect(approvalStyles.allowBackground).not.toBe('rgba(0, 0, 0, 0)');
      expect(approvalStyles.denyBorderWidth).not.toBe('0px');
      expect(approvalStyles.denyColor).not.toBe(approvalStyles.allowBackground);
      await testInfo.attach('approval-presentation-styles', { body: JSON.stringify(approvalStyles), contentType: 'application/json' });
    }
    if (mode === 'archived') {
      await expect(page.getByText('Archived transcript', { exact: false })).toBeVisible();
      await expect(page.getByRole('textbox', { name: 'Message Netclaw' })).toBeDisabled();
    }
    await assertNoHorizontalOverflow(page);
    await captureTables(page); await page.screenshot({ path: testInfo.outputPath(`${mode}.png`), fullPage: true });
  });
}

test('dark desktop approval callout remains visually distinct', async ({ page, request }, testInfo) => {
  await request.get('http://127.0.0.1:18299/fixture/reset?mode=approval');
  await openChat(page, 'Dark');
  await page.setViewportSize({ width: 1440, height: 1000 });
  const approval = page.getByTestId('ai-assistant-approval');
  await expect(approval.getByRole('status')).toHaveText('Approval required');
  const styles = await approval.evaluate(element => {
    const style = getComputedStyle(element);
    return { background: style.backgroundColor, borderLeftWidth: style.borderLeftWidth };
  });
  expect(styles.borderLeftWidth).toBe('4px');
  expect(styles.background).not.toBe('rgba(0, 0, 0, 0)');
  await assertNoHorizontalOverflow(page);
  await captureTables(page); await page.screenshot({ path: testInfo.outputPath('dark-desktop-approval.png'), fullPage: true });
});

test('stop waiting shows authoritative uncertain-delivery recovery controls', async ({ page, request }) => {
  await request.get('http://127.0.0.1:18299/fixture/reset?mode=processing');
  await openChat(page);
  await expect(page.getByText('The remote assistant may still be processing.', { exact: false })).toHaveCount(0);
  await page.getByRole('button', { name: 'Stop waiting', exact: true }).click();
  const confirmation = page.getByRole('dialog').filter({ hasText: 'Stop waiting?' });
  await expect(confirmation).toContainText('will not resend this request automatically');
  await confirmation.getByRole('button', { name: 'Keep waiting' }).click();
  await expect(confirmation).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Check saved session' })).toHaveCount(0);
  await page.getByRole('button', { name: 'Stop waiting', exact: true }).click();
  const stopWaiting = page.getByRole('dialog').getByRole('button', { name: 'Stop waiting', exact: true });
  await expect(stopWaiting).toBeEnabled();
  await stopWaiting.click();
  await expect(page.getByText('Delivery or completion could not be confirmed.', { exact: false })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Check saved session' })).toBeVisible();
  await expect(page.getByRole('button', { name: 'Abandon unresolved turn and archive' })).toBeVisible();
  await expect(page.getByText('Working…', { exact: true })).toHaveCount(0);
  await expect(page.getByRole('button', { name: 'Stop waiting' })).toHaveCount(0);
});

for (const [mode, notice] of [
  ['children-failed', 'Assistant turn failed.'],
  ['children-quiet', 'Assistant deliberately ended this turn without a reply.']
] as const) {
  test(`${mode} native completion keeps its visible outcome and pending children through reload`, async ({ page, request }) => {
    await request.get(`http://127.0.0.1:18299/fixture/reset?mode=${mode}`);
    await openChat(page);
    await expect(page.getByTestId('ai-assistant-turn-outcome')).toHaveText(notice);
    await expect(page.getByTestId('ai-assistant-response')).toHaveCount(0);
    await expect(page.getByTestId('chat-observation-status')).toContainText('Waiting for delegated follow-ups');
    await page.reload();
    await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
    await page.getByRole('tab', { name: 'AI Assistant', exact: true }).click();
    await expect(page.getByTestId('ai-assistant-turn-outcome')).toHaveText(notice);
    await expect(page.getByRole('textbox', { name: 'Message Netclaw' })).toBeDisabled();
  });
}

for (const route of ['/incidents/ux-chat', '/ai/chat?organizationId=org&conversationId=11111111-1111-4111-8111-111111111111', '/ai/ops?id=11111111-1111-4111-8111-111111111111']) {
  test(`${route.split('?')[0]} delegated follow-ups remain in one transcript through navigation and duplicate SSE`, async ({ page, request }, testInfo) => {
    // Real NewWeb and SSE with synthetic durable events. Native transport is
    // covered separately by the explicit AiAssistantChatSmoke continuation mode.
    await request.get('http://127.0.0.1:18299/fixture/reset?mode=children');
    async function open() {
      await page.goto(route);
      await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
      if (route.startsWith('/incidents/')) await page.getByRole('tab', { name: 'AI Assistant', exact: true }).click();
      await expect(page.getByTestId('chat-observation-status')).toContainText('Waiting for delegated follow-ups');
      if (route.startsWith('/ai/chat')) {
        const history = page.getByRole('navigation', { name: 'Saved conversations' }).getByRole('link').first();
        await expect(history).toContainText('Waiting for delegated follow-ups');
        await expect(history.locator('.chat-state-dot')).toHaveClass(/active/);
      }
      if (route.startsWith('/ai/ops')) {
        await expect(page.locator('.ai-metrics > div').first().locator('strong')).toHaveText('1');
        await page.getByRole('combobox', { name: /^Status/ }).selectOption('active');
        await expect(page.locator('.ai-investigation')).toHaveCount(1);
        await expect(page.locator('.ai-investigation .ai-state')).toHaveText('Waiting for delegated follow-ups');
        await expect(page.locator('.ai-investigation .ai-state')).toHaveClass(/is-active/);
      }
    }
    await open();
    await expect(page.getByTestId('ai-assistant-turn')).toHaveCount(1);
    await expect(page.getByTestId('ai-assistant-response')).toHaveCount(1);
    await expect(page.getByRole('textbox', { name: 'Message Netclaw' })).toBeDisabled();
    await page.getByRole('button', { name: 'Maximise conversation' }).click();
    await request.get('http://127.0.0.1:18299/fixture/child-followup');
    await expect(page.getByTestId('ai-assistant-response')).toHaveCount(2);
    await expect(page.getByTestId('ai-assistant-response').last()).toContainText('Repeated valid delegated report.');
    await request.get('http://127.0.0.1:18299/fixture/replay');
    await expect(page.getByTestId('ai-assistant-response')).toHaveCount(2);
    await page.getByRole('button', { name: 'Restore conversation' }).click();
    await page.goto('/ai/chat');
    await open();
    await page.reload();
    await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
    if (route.startsWith('/incidents/')) await page.getByRole('tab', { name: 'AI Assistant', exact: true }).click();
    await expect(page.getByTestId('ai-assistant-response')).toHaveCount(2);
    await request.get('http://127.0.0.1:18299/fixture/child-followup?final=true');
    await expect(page.getByTestId('ai-assistant-response')).toHaveCount(3);
    await expect(page.getByTestId('ai-assistant-turn')).toHaveCount(1);
    await expect(page.getByTestId('chat-observation-status')).toHaveCount(0);
    await expect(page.getByRole('textbox', { name: 'Message Netclaw' })).toBeEnabled();
    if (route.startsWith('/ai/chat'))
      await expect(page.getByRole('navigation', { name: 'Saved conversations' }).getByRole('link').first()).toContainText('Ready');
    if (route.startsWith('/ai/ops'))
      await expect(page.locator('.ai-metrics > div').first().locator('strong')).toHaveText('0');
    await request.get('http://127.0.0.1:18299/fixture/replay');
    await expect(page.getByTestId('ai-assistant-response')).toHaveCount(3);
    await expect(page.getByTestId('ai-assistant-response').filter({ hasText: 'Repeated valid delegated report.' })).toHaveCount(2);
    await captureTables(page); await page.screenshot({ path: testInfo.outputPath('delegated-followups.png'), fullPage: true });
    await expect(page.locator('#blazor-error-ui')).not.toBeVisible();
    const counts = await (await request.get('http://127.0.0.1:18299/fixture/chat-counts')).json();
    expect(counts.sends).toBe(0);
    expect(counts.recoveries).toBe(0);
  });
}

for (const route of ['/incidents/ux-chat', '/ai/chat?organizationId=org&conversationId=11111111-1111-4111-8111-111111111111', '/ai/ops?id=11111111-1111-4111-8111-111111111111']) {
  test(`${route.split('?')[0]} quiet status survives fullscreen, navigation and refresh before one final reply`, async ({ page, request }) => {
    // Synthetic saved state exercises real rendering/replay; it is not native long-running acceptance.
    await request.get('http://127.0.0.1:18299/fixture/reset?mode=quiet');
    async function open() {
      await page.goto(route);
      await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
      if (route.startsWith('/incidents/')) await page.getByRole('tab', { name: 'AI Assistant', exact: true }).click();
      await expect(page.getByTestId('chat-observation-status')).toContainText('keeps observing the original request');
    }
    await open();
    const status = page.getByTestId('chat-observation-status');
    await expect(status).toContainText('Elapsed:');
    await expect(status).toContainText('Last saved remote activity:');
    await expect(page.getByRole('textbox', { name: 'Message Netclaw' })).toBeDisabled();
    await page.getByRole('button', { name: 'Maximise conversation' }).click();
    await expect(status).toContainText('does not prove completion');
    await page.getByRole('button', { name: 'Restore conversation' }).click();
    await page.goto('/ai/chat');
    await open();
    await page.reload();
    await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
    if (route.startsWith('/incidents/')) await page.getByRole('tab', { name: 'AI Assistant', exact: true }).click();
    await expect(status).toContainText('keeps observing the original request');
    await request.get('http://127.0.0.1:18299/fixture/complete');
    await expect(page.getByTestId('ai-assistant-response')).toContainText('Canonical response');
    await request.get('http://127.0.0.1:18299/fixture/replay');
    await expect(page.getByTestId('ai-assistant-response')).toHaveCount(1);
    await expect(status).toHaveCount(0);
    await expect(page.getByRole('textbox', { name: 'Message Netclaw' })).toBeEnabled();
    const counts = await (await request.get('http://127.0.0.1:18299/fixture/chat-counts')).json();
    expect(counts.sends).toBe(0);
    expect(counts.recoveries).toBe(0);
  });
}

test('desktop Enter admission lock, Shift+Enter and IME', async ({ page, request }) => {
  await request.get('http://127.0.0.1:18299/fixture/reset?mode=empty');
  await openChat(page);
  const input = page.getByRole('textbox', { name: 'Message Netclaw' });
  await input.fill('First line');
  await input.press('Shift+Enter');
  await input.press('a');
  await expect(input).toHaveValue('First line\na');
  await expect(page.getByTestId('ai-assistant-turn')).toHaveCount(0);
  await input.dispatchEvent('compositionstart');
  await input.press('Enter');
  await expect(page.getByTestId('ai-assistant-turn')).toHaveCount(0);
  await input.dispatchEvent('compositionend');
  await input.press('Enter');
  await expect(page.getByTestId('ai-assistant-turn')).toHaveCount(1);
  await expect(input).toBeDisabled();
  await expect(page.getByRole('button', { name: 'Send', exact: true })).toBeDisabled();
});

test('live draft replacement, automatic completion collapse and duplicate replay', async ({ page, request }) => {
  await request.get('http://127.0.0.1:18299/fixture/reset?mode=processing');
  await openChat(page);
  const heading = page.getByTestId('ai-assistant-activity').getByRole('button').first();
  await expect(heading).toHaveAttribute('aria-expanded', 'true');
  await request.get('http://127.0.0.1:18299/fixture/draft');
  await expect(page.getByText('Streaming response', { exact: true })).toBeVisible();
  await request.get('http://127.0.0.1:18299/fixture/complete');
  await expect(heading).toHaveAttribute('aria-expanded', 'false');
  await expect(page.getByText('Streaming response', { exact: true })).toHaveCount(0);
  await expect(page.getByTestId('ai-assistant-response')).toHaveCount(1);
  await request.get('http://127.0.0.1:18299/fixture/replay');
  await heading.click();
  await expect(page.getByTestId('chat-tool')).toHaveCount(14);
  await expect(page.getByTestId('ai-assistant-response')).toHaveCount(1);
  await openChat(page);
  await expect(page.getByTestId('ai-assistant-response')).toHaveCount(1);
  await expect(page.getByTestId('ai-assistant-activity').getByRole('button').first()).toHaveAttribute('aria-expanded', 'false');
});

test('mobile dark approval controls and bounded growing composer', async ({ page, request }, testInfo) => {
  await request.get('http://127.0.0.1:18299/fixture/reset?mode=approval');
  await openChat(page, 'Dark');
  await page.setViewportSize({ width: 390, height: 844 });
  const approval = page.getByTestId('ai-assistant-approval');
  await expect(approval.getByRole('status')).toHaveText('Approval required');
  await expect(approval.getByRole('button', { name: 'Allow once' })).toBeVisible();
  await expect(approval.getByRole('button', { name: 'Deny', exact: true })).toBeVisible();
  await assertNoHorizontalOverflow(page);
  await captureTables(page); await page.screenshot({ path: testInfo.outputPath('mobile-dark-approval.png'), fullPage: true });
  await request.get('http://127.0.0.1:18299/fixture/reset?mode=empty');
  await openChat(page, 'Dark');
  const input = page.getByRole('textbox', { name: 'Message Netclaw' });
  await input.fill(Array.from({ length: 30 }, (_, i) => `Line ${i}`).join('\n'));
  await expect.poll(() => input.evaluate(e => e.scrollHeight > e.clientHeight)).toBe(true);
  expect((await input.boundingBox())!.height).toBeLessThanOrEqual(240);
  await assertNoHorizontalOverflow(page);
});

// Opt-in geometry and synthetic screenshots for the owner table inventory.
test.afterEach(async ({ page }) => { await captureTables(page); });
