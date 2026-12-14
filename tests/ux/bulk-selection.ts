import { expect, Page } from '@playwright/test';

export async function verifyBulkSelection(page: Page, module: string, width: number) {
  await page.setViewportSize({ width, height: 900 });
  await page.goto('/' + module);
  await expect(page.getByTestId('app-main-content')).toHaveAttribute('data-interactive', 'true');
  await checkBulkGeometry(page);
}

export async function checkBulkGeometry(page: Page) {
  const table = page.locator('.compact-table').first();
  const rows = table.locator('tbody input[type=checkbox]');
  const all = table.locator('thead input[type=checkbox]').first();
  const trigger = page.getByRole('button', { name: /^Bulk actions/ });
  await expect(rows).toHaveCount(25);
  await expect(trigger).toBeDisabled();
  const geometry = () => table.evaluate(root => {
    const viewport = root.querySelector('.mud-table-container')!;
    const top = viewport.getBoundingClientRect().top;
    const header = root.querySelector('thead th')!.getBoundingClientRect();
    const row = Array.from(root.querySelectorAll('tbody tr')).find(r =>
      r.getBoundingClientRect().bottom > Math.max(top, header.bottom))!.getBoundingClientRect();
    const pager = root.querySelector('.mud-table-pagination')!.getBoundingClientRect();
    return [header.x, header.y, row.x, row.y, row.width, row.height, pager.y, viewport.scrollTop, window.scrollY];
  });
  const url = page.url();
  const stable = async (before: number[], selected: number) => {
    await expect(trigger).toHaveAccessibleName(`Bulk actions, ${selected} selected`);
    await expect(table.locator('tbody input:checked')).toHaveCount(selected);
    const after = await geometry();
    expect(Math.max(...after.map((value, i) => Math.abs(value - before[i]))), JSON.stringify({before, after})).toBeLessThanOrEqual(1);
    expect(page.url()).toBe(url);
  };
  await page.evaluate(() => document.fonts.ready);
  await rows.first().scrollIntoViewIfNeeded();
  const before = await geometry();
  await rows.first().check();
  await stable(before, 1);
  // The second card and select-all may be offscreen at narrow widths. Activate
  // without Playwright scrolling them into view during the measurement.
  await rows.nth(1).evaluate(box => (box as HTMLInputElement).click());
  await stable(before, 2);
  for (const count of [25, 0]) {
    await all.evaluate(box => (box as HTMLInputElement).click());
    await stable(before, count);
  }
  await rows.evaluateAll(boxes => {
    for (const index of [0, 1, 0, 2, 1]) (boxes[index] as HTMLInputElement).click();
  });
  await stable(before, 1);
  await expect(rows.nth(2)).toBeChecked();
  await rows.nth(2).evaluate(box => (box as HTMLInputElement).click());
  await stable(before, 0);
  await rows.nth(12).scrollIntoViewIfNeeded();
  const scrolled = await geometry();
  expect(scrolled[7]).toBeGreaterThan(0);
  await rows.nth(12).check();
  await stable(scrolled, 1);
  await expect(page.getByRole('dialog')).toHaveCount(0);
  await trigger.press('Enter');
  await expect(page.locator('.bulk-options')).toBeVisible();
  await page.getByRole('dialog').getByRole('button', {name:'Close', exact:true}).press('Escape');
  await expect(page.locator('.bulk-options')).toHaveCount(0);
  await expect(trigger).toBeFocused();
  await expect(page.locator('#blazor-error-ui')).not.toBeVisible();
}
