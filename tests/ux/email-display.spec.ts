import { captureTables } from './table-evidence';
import { expect, test, Page } from '@playwright/test';
const fixture = 'http://127.0.0.1:18304/fixture';
const preview = (page: Page) => page.getByRole('button', { name: 'Preview email: Synthetic service notice' });
const frame = (page: Page) => page.frameLocator('iframe[title="Original email content"]').first();
const style = (element: HTMLElement) => ({ foreground: getComputedStyle(element).color, background: getComputedStyle(element).backgroundColor });
async function ready(page: Page, route: string) {
  await page.goto(route); await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
}

test('synthetic pre-fix computed styles reproduce pale foreground on original light canvas', async ({ page }, info) => {
  await page.setContent(`<style>:root{--mud-palette-text-primary:#edf1f5}.ticket-message-body :is(p,div,span,table,tbody,thead,tr,td,th,font,strong,b,em,i,u,li,ol,ul,blockquote,pre){color:var(--mud-palette-text-primary)!important}</style><div class="ticket-message-body"><div style="background-color:#ffffff;color:#202020"><p>Synthetic service notice before fix</p></div></div>`);
  const before = await page.locator('.ticket-message-body > div').evaluate(style);
  expect(before).toEqual({ foreground: 'rgb(237, 241, 245)', background: 'rgb(255, 255, 255)' });
  await info.attach('before-computed-style', { body: JSON.stringify(before), contentType: 'application/json' });
  await captureTables(page); await page.screenshot({ path: info.outputPath('before-dark-washed-out.png') });
});

test.describe('actual Blazor email boundary', () => {
  test.beforeEach(async ({ page, request }) => { await request.get(`${fixture}/reset`); await page.goto('/auth/development'); });
  for (const theme of ['light', 'dark']) {
    for (const width of [320, 768, 1920]) {
      test(`${theme} ${width}px original email preserves colours and blocks active content`, async ({ page }, info) => {
        await page.addInitScript(value => localStorage.setItem('helpdesk.theme.preference', value), theme);
        await page.setViewportSize({ width, height: 900 });
        const tracking: string[] = []; page.on('request', request => { if (request.url().includes('tracker.example.test')) tracking.push(request.url()); });
        await ready(page, '/incidents');
        await preview(page).press('Enter');
        await expect(page.getByRole('dialog', { name: 'Email preview' })).toBeVisible();
        const original = frame(page);
        await expect(original.getByText('Readable original foreground')).toBeVisible();
        const computed = await original.locator('body > div').evaluate(style);
        expect(computed).toEqual({ foreground: 'rgb(32, 32, 32)', background: 'rgb(255, 255, 255)' });
        await expect(original.locator('table')).toHaveCSS('background-color', 'rgb(255, 248, 220)');
        await expect(original.locator('iframe,form,object,[onerror],[href]')).toHaveCount(0);
        expect(await page.evaluate(() => (window as any).emailExploit)).toBeUndefined();
        expect(await original.locator("body").evaluate(() => (window as any).emailExploit)).toBeUndefined();
        expect(tracking).toEqual([]);
        await expect(original.locator('img[alt="Inline diagram"]')).toBeVisible();
        await expect.poll(() => original.locator('img[alt="Inline diagram"]').evaluate((image: HTMLImageElement) => image.complete && image.naturalWidth > 0)).toBe(true);
        const bounds = await page.getByRole('dialog', { name: 'Email preview' }).boundingBox();
        expect(bounds!.width).toBeLessThanOrEqual(width); expect(bounds!.x).toBeGreaterThanOrEqual(0); expect(bounds!.x + bounds!.width).toBeLessThanOrEqual(width);
        await info.attach('after-computed-style', { body: JSON.stringify({ theme, width, computed }), contentType: 'application/json' });
        await captureTables(page); await page.screenshot({ path: info.outputPath(`after-${theme}-${width}.png`), fullPage: true });
        await page.getByRole('button', { name: 'Plain text', exact: true }).click();
        await expect(page.locator('.email-plain-text')).toContainText('Synthetic complete plain text');
        expect((await page.locator('.email-plain-text').innerText()).length).toBeGreaterThan(400);
        await page.getByRole('button', { name: 'Plain text', exact: true }).press('Escape');
        await expect(page.getByRole('dialog', { name: 'Email preview' })).toHaveCount(0);
        await expect(preview(page)).toBeFocused();
      });
    }
  }
  test('hover remains interactive; keyboard Escape from focused iframe dismisses without navigation', async ({ page }) => {
    await ready(page, '/incidents'); await preview(page).hover();
    await expect(frame(page).getByText('Readable original foreground')).toBeVisible();
    await page.getByRole('dialog', { name: 'Email preview' }).hover(); await page.waitForTimeout(250);
    await expect(page.getByRole('dialog', { name: 'Email preview' })).toBeVisible();
    const isolated = await page.locator('iframe[title="Original email content"]').evaluate((iframe: HTMLIFrameElement) => {
      try { void iframe.contentWindow!.document; return false; } catch { return true; }
    });
    expect(isolated).toBe(true);
    await page.evaluate(() => { window.postMessage({ type: 'rateldesk-email-escape' }, '*'); window.postMessage({ type: 'rateldesk-email-size', height: 99999 }, '*'); });
    await expect(page.getByRole('dialog', { name: 'Email preview' })).toBeVisible();
    await frame(page).getByText('Readable original foreground').click();
    await page.keyboard.press('Escape');
    await expect(page.getByRole('dialog', { name: 'Email preview' })).toHaveCount(0);
    await expect(page).toHaveURL(/\/incidents$/);
  });
  test('dark email keeps its own colours; theme changes keep the open detail readable', async ({ page, request }) => {
    await request.get(`${fixture}/mode?value=dark`); await ready(page, '/incidents/incidents-1');
    await expect(frame(page).getByText('Readable dark foreground')).toBeVisible();
    for (const theme of ['dark', 'light']) {
      await page.getByTestId('theme-preference-menu').click(); await page.getByTestId(`theme-option-${theme}`).click();
      await expect(frame(page).locator('body > div')).toHaveCSS('background-color', 'rgb(22, 22, 22)');
      await expect(frame(page).locator('body > div')).toHaveCSS('color', 'rgb(238, 238, 238)');
    }
  });
  test('missing authored colour pairs get readable defaults', async ({ page, request }) => {
    await request.get(`${fixture}/mode?value=defaults`); await ready(page, '/incidents/incidents-1');
    await expect(frame(page).getByText('Background-only default')).toHaveCSS('color', 'rgb(255, 255, 255)');
    await expect(frame(page).locator('body > div').nth(0)).toHaveCSS('background-color', 'rgb(22, 22, 22)');
    await expect(frame(page).locator('body > div').nth(1)).toHaveCSS('background-color', 'rgb(17, 17, 17)');
    await expect(frame(page).getByText('Foreground-only default')).toHaveCSS('color', 'rgb(238, 238, 238)');
    await expect(frame(page).getByText('Unstyled readable default')).toHaveCSS('color', 'rgb(17, 17, 17)');
  });
  test('200 percent equivalent layout viewport keeps preview reachable and scrollable', async ({ browser, request }) => {
    await request.get(`${fixture}/reset`);
    const context = await browser.newContext({ viewport: { width: 640, height: 450 }, deviceScaleFactor: 2, ignoreHTTPSErrors: true });
    const page = await context.newPage();
    await page.goto('https://127.0.0.1:5166/auth/development'); await ready(page, 'https://127.0.0.1:5166/incidents');
    await preview(page).focus(); await preview(page).press('Enter');
    await expect(page.getByRole('button', { name: 'Close preview' })).toBeFocused();
    await expect(frame(page).getByText('Readable original foreground')).toBeVisible();
    const bounds = await page.getByRole('dialog', { name: 'Email preview' }).boundingBox();
    expect(bounds!.height).toBeLessThanOrEqual(450); expect(bounds!.x + bounds!.width).toBeLessThanOrEqual(640);
    await page.getByRole('button', { name: 'Close preview' }).press('Escape');
    await expect(preview(page)).toBeFocused(); await context.close();
  });
  test('CSS 200 percent zoom keeps enlarged preview controls and scrolling inside the viewport', async ({ page }) => {
    await page.setViewportSize({ width: 1280, height: 900 });
    await ready(page, '/incidents');
    await page.evaluate(() => document.documentElement.style.zoom = '2');
    await preview(page).focus(); await preview(page).press('Enter');
    await expect(frame(page).getByText('Readable original foreground')).toBeVisible();
    await expect(page.locator('.incident-preview-popover')).toHaveAttribute('data-email-css-zoom', 'true');
    const bounds = await page.getByRole('dialog', { name: 'Email preview' }).boundingBox();
    expect(bounds!.x).toBeGreaterThanOrEqual(0); expect(bounds!.x + bounds!.width).toBeLessThanOrEqual(1280);
    expect(bounds!.y).toBeGreaterThanOrEqual(0); expect(bounds!.y + bounds!.height).toBeLessThanOrEqual(900);
    await page.getByRole('button', { name: 'Close preview' }).press('Escape'); await expect(preview(page)).toBeFocused();
  });
  test('loading, retry and empty are distinct; request detail uses its own plain text API', async ({ page, request }) => {
    await request.get(`${fixture}/mode?value=slow`); await ready(page, '/incidents'); await preview(page).press('Enter');
    await expect(page.getByRole('status').filter({ hasText: 'Loading content' })).toBeVisible();
    await expect(page.getByRole('button', { name: 'Close preview' })).toBeFocused();
    await page.keyboard.press('Escape');
    await expect(page.getByRole('dialog')).toHaveCount(0);
    await request.get(`${fixture}/mode?value=failure`); await preview(page).click();
    await expect(page.getByRole('alert').filter({ hasText: 'Unable to load this content' })).toBeVisible();
    await request.get(`${fixture}/mode?value=empty`); await page.getByRole('button', { name: 'Retry', exact: true }).click();
    await expect(page.getByText('No content available.', { exact: true })).toBeVisible();
    await ready(page, '/requests/requests-1');
    // The integration supplies TicketType through the activity tabs; no incident endpoint is valid here.
    await expect(page.locator('.email-plain-text')).toHaveText('<b>Literal description</b>');
    const calls = (await (await request.get(`${fixture}/state`)).json()).calls;
    expect(calls).not.toContain('/api/v1/incidents/requests-1/peek');
  });
});

// Opt-in geometry and synthetic screenshots for the owner table inventory.
test.afterEach(async ({ page }) => { await captureTables(page); });

test('triage sweeps, link focus and brief passes never fetch mail', async ({page, request}) => {
  await request.get(fixture + '/reset');
  await page.goto('/auth/development');
  await ready(page, '/incidents');
  const eye = preview(page);
  const subject = page.getByRole('link', { name: 'Synthetic service notice' });
  const row = page.getByRole('row').filter({ has: eye });
  const dialog = page.getByRole('dialog', { name: 'Email preview' });
  const center = async (cell: string) => {
    const box = (await row.locator(`td[data-label="${cell}"]`).boundingBox())!;
    return { x: box.x + box.width / 2, y: box.y + box.height / 2 };
  };
  for (const column of ['State', 'Queue', 'Assignee']) {
    const from = await center('Tracking ID'), to = await center(column);
    await page.mouse.move(from.x, from.y);
    await page.mouse.move(to.x, to.y, { steps: 12 });
  }
  const icon = (await eye.boundingBox())!;
  const link = (await subject.boundingBox())!;
  await page.mouse.move(icon.x + icon.width / 2, icon.y + icon.height / 2);
  await page.mouse.move(link.x + 4, link.y + link.height / 2);
  await subject.focus();
  await page.waitForTimeout(450);
  await expect(dialog).toHaveCount(0);
  const state = await (await request.get(fixture + '/state')).json();
  expect(state.calls.filter((path: string) => path.endsWith('/peek'))).toEqual([]);
  await eye.click();
  await expect(dialog).toBeVisible();
  await expect(page).toHaveURL(/\/incidents$/);
  await page.getByRole('heading', {name:'Incidents', exact:true}).click();
  await expect(dialog).toHaveCount(0);
  await eye.hover();
  await expect(dialog).toBeVisible();
  await page.locator('.mud-table-container').first().dispatchEvent('scroll');
  await expect(dialog).toHaveCount(0);
  await subject.click();
  await expect(page).toHaveURL(/\/incidents\/incidents-1\?returnUrl=%2Fincidents/i);
});

test.describe('touch preview', () => {
  test.use({ hasTouch: true, viewport: {width:390,height:844} });
  test('tap opens one preview and denied responses reveal no email', async ({page,request})=>{
    await request.get(fixture+'/reset');
    await request.get(fixture+'/mode?value=denied');
    await page.goto('/auth/development');
    await ready(page,'/incidents');
    await page.addStyleTag({content:':root { --mud-palette-primary:#6868aa; --mud-palette-text-secondary:#547f80; }'});
    await preview(page).tap();
    await expect(page.getByRole('alert').filter({hasText:'Unable to load this content'})).toBeVisible();
    await expect(page.getByText('Internal fixture detail')).toHaveCount(0);
    await expect(page.locator('iframe[title="Original email content"]')).toHaveCount(0);
    await page.getByRole('button',{name:'Close preview'}).tap();
    await expect(preview(page)).toBeFocused();
    await request.get(fixture+'/mode?value=light');
    await preview(page).tap();
    await expect(frame(page).getByText('Readable original foreground')).toBeVisible();
    await expect(page.getByRole('dialog')).toHaveCount(1);
    await expect(page).toHaveURL(/\/incidents$/);
  });
});
