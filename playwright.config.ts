import { defineConfig } from '@playwright/test';

// All AI conversation suites use the dedicated synthetic API and Web fixture.
const aiFixtureSpecs = ['**/ai-assistant-chat.spec.ts', '**/netclaw-presentation.spec.ts',
  '**/ai-parity.spec.ts', '**/ai-ux-corrections.spec.ts', '**/ai-chat-keyboard.spec.ts', '**/ai-providers.spec.ts'];
const testIgnore = process.env.HELPDESK_E2E_RUN_SETUP_WIZARD === 'true'
  ? aiFixtureSpecs
  : [...aiFixtureSpecs, '**/setup.spec.ts',
    ...(process.env.HELPDESK_E2E_MAILBOX_LIFECYCLE === 'true' ? [] : [
      '**/mailbox-lifecycle.spec.ts', '**/mailbox-activation-lifecycle.spec.ts',
      '**/mailbox-pop-lifecycle.spec.ts', '**/mailbox-forwarding-lifecycle.spec.ts',
      '**/mailbox-replica-lifecycle.spec.ts',
      '**/mailbox-outgoing-failure-lifecycle.spec.ts',
      '**/mailbox-policy-lifecycle.spec.ts'])];

export default defineConfig({
  testDir: './tests/ux',
  // These suites own synthetic API hosts and role-specific Web instances. Their
  // dedicated configurations run in the workspace-ux acceptance job.
  testIgnore: [...testIgnore, ...(process.env.HELPDESK_E2E_DAYBREAK === 'true' ? [] : ['**/daybreak-local.spec.ts']), '**/login-presentation.spec.ts', '**/assignee-picker.spec.ts',
    '**/email-display.spec.ts', '**/ticket-filters.spec.ts', '**/ticket-customer-layout.spec.ts', '**/ticket-details.spec.ts', '**/ticket-details-roles.spec.ts',
    '**/operations-workspace.spec.ts', '**/request-editor.spec.ts', '**/pending-mail.spec.ts', '**/native-zoom.spec.ts', '**/self-service-workspace.spec.ts', '**/self-service-submission.spec.ts',
    '**/admin-directories.spec.ts', '**/premium-cards.spec.ts', '**/team-directory.spec.ts', '**/team-oidc-mode.spec.ts',
    '**/automation-traceability.spec.ts', '**/integrations-fixture-api.test.mjs',
    '**/owner-review-*.spec.ts'],
  fullyParallel: false,
  forbidOnly: Boolean(process.env.CI),
  retries: process.env.CI ? 2 : 0,
  reporter: [['list'], ['html', { open: 'never' }]],
  use: {
    baseURL: process.env.HELPDESK_E2E_BASE_URL ?? 'http://127.0.0.1:5157',
    viewport: { width: 1440, height: 900 },
    ignoreHTTPSErrors: process.env.HELPDESK_E2E_IGNORE_HTTPS_ERRORS === 'true',
    launchOptions: process.env.HELPDESK_E2E_CHROMIUM_PATH
      ? { executablePath: process.env.HELPDESK_E2E_CHROMIUM_PATH }
      : undefined,
    trace: 'on-first-retry',
    screenshot: 'only-on-failure'
  }
});
