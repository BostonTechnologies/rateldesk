# Administration workspace acceptance for 0.1.4-beta.15

The Chromium captures use the Playwright administration fixture and synthetic organizations, accounts, groups and datasets. The before build is `a4bbf1f202d93df9210c3a0750cb6a063c9980ba` (`v0.1.4-beta.14`). The after build uses this pull request and the same fixture data.

| Workflow | Before | After |
| --- | --- | --- |
| Support Routing with Atlas Tenant selected | [All owners and two organization selectors](assets/524-526-administration/support-routing-before.png) | [Only Atlas groups and one organization selector](assets/524-526-administration/support-routing-after.png) |
| Roles & Permissions | [Standalone administration entry](assets/524-526-administration/roles-before.png) | [Final People & Organizations tab](assets/524-526-administration/roles-after.png) |
| Data Management and Assets | [Resources group](assets/524-526-administration/data-management-before.png) | [Data Management under Automation and Assets under Administration](assets/524-526-administration/data-management-after.png) |

- [Roles & Permissions at 320 pixels](assets/524-526-administration/roles-mobile.png)
- [Support Groups at native 200% browser zoom in dark mode](assets/524-526-administration/support-routing-zoom.png)
- [Automation as a Data Management-only administrator](assets/524-526-administration/data-management-delegated.png)

Browser checks cover the two identical group names in different organizations, pagination, disabled groups, the create owner, edit and membership, stale link and response handling, and provider coverage and recipient preview. The navigation checks exercise the existing deep links, Back and Forward, refresh, keyboard access and the admin-only routes from a delegated session. The dataset and queue API suites check tenant isolation and assignment delivery against the repository test providers.
