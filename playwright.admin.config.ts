import { defineConfig } from '@playwright/test';
const cwd = process.env.HELPDESK_ADMIN_WEB_CWD ?? 'src/HelpDesk.NewWeb';
const configuration = process.env.HELPDESK_ADMIN_CONFIGURATION ?? 'Debug';
const hybridHosts = [[5180, 'admin'], [5181, 'delegate'], [5182, 'reader'], [5184, 'data'], [5185, 'roles'], [5186, 'settings']] as const;
export default defineConfig({
 testDir: './tests/ux', testMatch: ['**/admin-workspaces.fixture.ts', '**/admin-directories.spec.ts', '**/team-directory.spec.ts', '**/team-oidc-mode.spec.ts'], fullyParallel: false, workers: 1, retries: 0, timeout: 60_000,
 reporter: [['list'], ['json', { outputFile: 'test-results/admin-results.json' }]],
 use: { baseURL: 'https://127.0.0.1:5180', ignoreHTTPSErrors: true, viewport: { width: 1440, height: 900 }, trace: 'off', screenshot: 'only-on-failure' },
 webServer: [
  { command: 'node tests/ux/admin-fixture-api.mjs', url: 'http://127.0.0.1:18500/fixture/health', reuseExistingServer: !process.env.CI },
  ...hybridHosts.map(([port, mode]) => ({
   command: `dotnet bin/${configuration}/net10.0/HelpDesk.NewWeb.dll`, cwd, url: `https://127.0.0.1:${port}/health`, ignoreHTTPSErrors: true, timeout: 120_000, reuseExistingServer: !process.env.CI,
   env: { ASPNETCORE_ENVIRONMENT: 'Development', ASPNETCORE_URLS: `https://127.0.0.1:${port}`, ApiBaseUrl: 'http://127.0.0.1:18500/', DevelopmentOperator__Enabled: 'true', Authentication__Mode: 'Hybrid', SYSTEM_TOKEN_SECRET: `admin-fixture-${mode}`, Authentication__Authentik__ClientId: 'ux-local', AUTHENTIK_CLIENT_SECRET: 'ux-local', Authentication__Authentik__ApiScope: 'helpdesk' }
  })),
  {
   command: `dotnet bin/${configuration}/net10.0/HelpDesk.NewWeb.dll`, cwd, url: 'https://127.0.0.1:5183/health', ignoreHTTPSErrors: true, timeout: 120_000, reuseExistingServer: !process.env.CI,
   env: { ASPNETCORE_ENVIRONMENT: 'Development', ASPNETCORE_URLS: 'https://127.0.0.1:5183', ApiBaseUrl: 'http://127.0.0.1:18500/', DevelopmentOperator__Enabled: 'true', Authentication__Mode: 'Oidc', SYSTEM_TOKEN_SECRET: 'admin-fixture-admin', Authentication__Authentik__ClientId: 'ux-local', AUTHENTIK_CLIENT_SECRET: 'ux-local', Authentication__Authentik__ApiScope: 'helpdesk' }
  }
 ]
});
