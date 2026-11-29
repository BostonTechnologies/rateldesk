# Support group assignment email acceptance

The beta.12 rule dialog bound the text `selectedOrganizationId` as the
customer ID. An authenticated test against the release commit
`1786c1d6d9685b335e5366d6eb7372bc9661d51e` sent that value to the real API. The
POST returned 201 with the literal ID in the stored rule. The GET for the
selected organization returned zero rules. The release also created no rule
when a group was created by itself. [Owner acceptance issue](https://github.com/BostonTechnologies/RatelDesk/issues/519)

The group and its rule changes now share a transaction. An owner rule edits the
group policy. An explicitly edited customer override is retained when the
provider policy changes. An active relationship and enabled coverage are
required for provider delivery. The rule table uses the saved rule ID and a
scoped read after save. If that read fails or returns stale data, the table
retains the committed result and offers a refresh. The browser sends
interactive Support Routing requests with its current same-origin session.

## Email receipts

The API created a Gardening group with the default setting, returned its
canonical rule, and added its members. The dispatcher processed a transfer
from Main Queue while the individual assignee was unset. The ticket timeline
count was two, consisting of a move and an aggregate outcome. The diagnostic
endpoint reported one completed assignment-processing attempt, three recipient
records, and three provider acceptances. An immediate repeat of the assignment
did not send again. Returning to Main Queue produced a skipped outcome.

| Database | Incident receipts | Request receipts | Change receipts |
| --- | ---: | ---: | ---: |
| SQLite | 3 | 3 | 3 |
| PostgreSQL | 3 | 3 | 3 |

Mailpit received those 18 messages over SMTP with STARTTLS. Each ticket had one
message for `gardening-lead@example.test`, `gardening-manager@example.test`, and
`gardening-member@example.test`. The test matched every captured MIME Message-ID
to the completed email effect linked to that transition. The fixture used
stored local, OIDC and hybrid accounts and exercised disabled membership,
inactive accounts, missing module access, opt-out, invalid email, and a
case-insensitive duplicate. [Delivery and diagnostic tests](../../tests/Helpdesk.Tests/Api/SupportAssignmentDeliveryTests.cs)

## Regression evidence

| Check | Verified result |
| --- | --- |
| SQLite and PostgreSQL upgrade | Preserved explicit disabled rules, preferences and a custom template, reconciled duplicate rules, projected stored beta.12 transitions, and fenced historical email. [Migration tests](../../tests/Helpdesk.Tests/Infrastructure/Persistence/SupportAssignmentMigrationTests.cs) |
| Scoped rule administration | Concurrent creates resolve to one canonical rule. Tenant administrators manage their authorized routes. Coverage activation, revocation, legacy rules, group policy updates and customer overrides preserve their effective states. [Administration tests](../../tests/Helpdesk.Tests/Api/SupportQueueAdministrationTests.cs) |
| Eligibility, processing and retry | Preview and dispatch share the same authorization and eligibility checks. The tests cover missing template and sender, configuration changes after a move, and membership loss before retry. [Delivery tests](../../tests/Helpdesk.Tests/Api/SupportAssignmentDeliveryTests.cs), [retry fixture](../../tests/Helpdesk.Tests/Api/IncidentReceiverTests.cs) |
| Direct creation in a provider queue | Six cases covered all three modules on both databases. Each recorded one accepted Graph submission, one Graph send-grant denial, and one mailbox-loop suppression. The Graph HTTP fixture saw only the two permitted submissions and the assignment showed partial acceptance. [Provider queue tests](../../tests/Helpdesk.Tests/Api/SupportAssignmentDeliveryTests.cs) |
| Timeline privacy | Scoped staff receive redacted queue audit entries. Customer sessions omit internal group history. [Timeline tests](../../tests/Helpdesk.Tests/Api/SupportAssignmentTimelineTests.cs) |
| Browser acceptance | Two Playwright journeys passed using local account sign-in, desktop light and 390px dark. They exercise keyboard input, rule CRUD, stale or failed reads, tenant changes, queue transfer, live and refreshed timelines, Diagnostics, and Operations Notifications. [Playwright tests](../../tests/ux/support-group-notifications.spec.ts) |
| Focused .NET regression | 60 passed, including the two provider migrations, group administration, delivery and redaction, OpenAPI and MCP catalogs, and Graph sender tests. |

### Rendered evidence

- [Committed rule on desktop](assets/519-notifications/notification-rule-saved-desktop.png)
- [Committed rule on mobile in dark mode](assets/519-notifications/notification-rule-saved-mobile.png)
- [Assignment diagnostics on desktop](assets/519-notifications/group-assignment-diagnostics-desktop.png)
- [Assignment diagnostics on mobile in dark mode](assets/519-notifications/group-assignment-diagnostics-mobile.png)
- [Ticket timeline after reload](assets/519-notifications/group-assignment-timeline-desktop.png)
- [Nine SQLite messages in Mailpit](assets/519-notifications/mailpit-sqlite.png)
- [Nine PostgreSQL messages in Mailpit](assets/519-notifications/mailpit-postgresql.png)

The browser fixture records a no-eligible-recipient result. The SMTP fixture
records provider acceptance and independently checks mailbox receipt. All
organizations, ticket references and addresses in this evidence are synthetic.
[Corrective PR](https://github.com/BostonTechnologies/RatelDesk/pull/520)
