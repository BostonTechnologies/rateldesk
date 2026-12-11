import { expect, type Page } from '@playwright/test';

function mailboxOrganizationOption(page: Page, organizationName: string) {
  return page.getByRole('option').filter({ has: page.getByText(organizationName, { exact: true }) });
}

export async function selectMailboxOrganization(page: Page, organizationName: string): Promise<void> {
  // These fixtures choose an available organization rather than test search filtering.
  // Typing can leave a pending debounce that reopens the menu after selecting an already visible option.
  await page.getByRole('combobox', { name: /^RatelDesk organization/ }).click();
  await mailboxOrganizationOption(page, organizationName).click();
  await waitForMailboxOrganizationSelection(page, organizationName);
}

export async function waitForMailboxOrganizationSelection(page: Page, organizationName: string): Promise<void> {
  // Blazor Server selection and MudAutocomplete's focus/close sequence finish asynchronously.
  // Wait for the bound draft state and natural popup closure before interacting with the next field.
  const status = page.getByRole('complementary', { name: 'Selected mailbox status' });
  await expect(status).toContainText(`Dedicated · ${organizationName} ·`);
  await expect(mailboxOrganizationOption(page, organizationName)).toBeHidden();
}
