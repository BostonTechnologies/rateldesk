import { expect, test } from '@playwright/test';
import { modeName, reviewCapture, reviewModes, reviewOpen, reviewPage } from './owner-review-matrix';
for (const mode of reviewModes) test(`internal templates and reciprocal automation report ${modeName(mode)}`, async ({ browser, request }, info) => {
 await request.get('http://127.0.0.1:18500/fixture/automation-trace');
 await request.get('http://127.0.0.1:18600/fixture/automation-trace');
 await reviewPage(browser, 'https://127.0.0.1:5180', mode, async page => {
  await reviewOpen(page, 'https://127.0.0.1:5180', '/admin/templates');
  await page.getByRole('tab', { name: 'NetRatel', exact: true }).click();
  await page.getByRole('button', { name: 'New from default', exact: true }).click();
  await expect(page.getByRole('textbox', { name: 'Customer-safe subject', exact: true })).toBeVisible();
  const preview = page.frameLocator('iframe[title="Internal report — synthetic preview"]');
  await expect(preview.getByText('5 of 5 targets failed', { exact: false }).first()).toBeVisible();
  await page.getByRole('button', { name: 'Save draft', exact: true }).focus();
  await expect(page.getByRole('button', { name: 'Save draft', exact: true })).toBeFocused();
  await reviewCapture(page, info, mode, 'internal-template-editor', []);
  await page.getByRole('button', { name: 'Publish immutable revision', exact: true }).click();
  await expect(page.getByText(/revision 1/)).toBeVisible();
 });
 await reviewPage(browser, 'https://127.0.0.1:5190', mode, async page => {
  for (const type of ['incidents', 'requests']) {
   await reviewOpen(page, 'https://127.0.0.1:5190', `/${type}/${type}-1`);
   await page.getByRole('tab', { name: 'Automation', exact: true }).click();
   const report = page.getByRole('region', { name: 'Automation reports', exact: true });
   await expect(report).toBeVisible();
   await expect(report.getByText('5 of 5 targets failed', { exact: false }).first()).toBeVisible();
   await expect(report.getByText('List requested directory', { exact: false })).toBeVisible();
   await expect(report.getByRole('link', { name: 'Job execution', exact: true })).toHaveAttribute('href', /jobs\/67\/runs\/639300000000000001/);
   await reviewCapture(page, info, mode, `automation-report-${type}`, []);
   await page.getByRole('tab', { name: /^Relations/ }).click();
   await expect(page.getByText(type === 'incidents' ? 'Automation failure of' : 'Has automation failure', { exact: true })).toBeVisible();
   await reviewCapture(page, info, mode, `reciprocal-relations-${type}`, ['shared-ticketrelations-1']);
  }
 });
});

for (const mode of reviewModes.filter(m => m.zoom === 1 && !m.custom && m.width !== 1366))
 test(`authored alert separates primary and staff messages ${modeName(mode)}`, async ({ browser, request }, info) => {
  const fixtures = 'http://127.0.0.1:18600/fixture/';
  const origin = 'https://127.0.0.1:5190';
  await request.get(fixtures + 'reset');
  const result = await request.get(fixtures + 'authored-report');
  expect(await result.json()).toEqual({ synthetic: true });
  await reviewPage(browser, origin, mode, async page => {
   await reviewOpen(page, origin, '/incidents/incidents-1');
   await page.getByRole('tab', { name: 'Messages', exact: true }).click();
   const primary = page.locator('.ticket-message-container');
   const frame = primary.frameLocator('iframe[title="Original email content"]');
   await expect(frame.getByText('HTTP 503', { exact: true })).toBeVisible();
   await expect(frame.locator('body')).not.toContainText(/UnexpectedStatus|peer\.example\.test/);
   const staff = page.getByRole('region', { name: 'Staff automation details' });
   await expect(staff.getByText('UnexpectedStatus')).not.toBeVisible();
   await reviewCapture(page, info, mode, 'authored-message', []);
   await primary.getByRole('button', { name: 'Plain text' }).click();
   await expect(primary).toContainText('Checkout Received HTTP 503 instead of HTTP 200–299.');
   await expect(primary).not.toContainText(/UnexpectedStatus|peer\.example\.test/);
   await staff.getByText('Staff automation report and source links').click();
   await expect(staff.getByText('UnexpectedStatus')).toBeVisible();
   await expect(staff.getByRole('cell', { name: 'Server', exact: true })).toBeVisible();
   await reviewCapture(page, info, mode, 'authored-staff', []);
  });
 });
