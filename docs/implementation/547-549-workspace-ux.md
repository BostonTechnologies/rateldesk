# Workspace actions, email preview and queues

[Implementation and check results](https://github.com/BostonTechnologies/rateldesk/pull/550) · 14 December 2026

## Applicability

| Workspace | Bulk actions | Email preview | Queue assignment |
| --- | --- | --- | --- |
| Incidents | State, individual assignment, move, delete, marketing/spam | Eye beside the subject | Header, Details beside Assignee, row and bulk |
| Requests | State, individual assignment, move and authorized closure | No list preview endpoint | Header, Details beside Assignee, row and bulk |
| Changes | Cancellation with lifecycle validation, implementor assignment and move | No list preview endpoint | Header, Details beside Implementor, row and bulk |
| Tasks | Close, Start, Complete and Retry | No list preview endpoint | The request determines scope. Follow its link to inspect or move it. A task has no independent queue. |

## Synthetic comparisons

The earlier build uses [the starting main revision](https://github.com/BostonTechnologies/rateldesk/commit/208c74478066993a05f3a2db6a5025bed7951883).
Both builds use the same loopback data. The version badge predates release preparation.
Each pair shows one selected incident, a pause over the subject, or the same saved ticket.
The panel images show a separate deliberate activation.

| Issue | Theme | CSS width | Original | Revised |
| --- | --- | ---: | --- | --- |
| #547 | Light | 1440 | [Before](assets/547-549-workspace-ux/before-547-light-1440.png) | [After](assets/547-549-workspace-ux/after-547-light-1440.png) · [Open panel](assets/547-549-workspace-ux/after-panel-light-1440.png) |
| #547 | Light | 390 | [Before](assets/547-549-workspace-ux/before-547-light-390.png) | [After](assets/547-549-workspace-ux/after-547-light-390.png) · [Open panel](assets/547-549-workspace-ux/after-panel-light-390.png) |
| #547 | Dark | 1440 | [Before](assets/547-549-workspace-ux/before-547-dark-1440.png) | [After](assets/547-549-workspace-ux/after-547-dark-1440.png) · [Open panel](assets/547-549-workspace-ux/after-panel-dark-1440.png) |
| #547 | Dark | 390 | [Before](assets/547-549-workspace-ux/before-547-dark-390.png) | [After](assets/547-549-workspace-ux/after-547-dark-390.png) · [Open panel](assets/547-549-workspace-ux/after-panel-dark-390.png) |
| #548 | Light | 1440 | [Before](assets/547-549-workspace-ux/before-548-light-1440.png) | [After](assets/547-549-workspace-ux/after-548-light-1440.png) |
| #548 | Light | 390 | [Before](assets/547-549-workspace-ux/before-548-light-390.png) | [After](assets/547-549-workspace-ux/after-548-light-390.png) |
| #548 | Dark | 1440 | [Before](assets/547-549-workspace-ux/before-548-dark-1440.png) | [After](assets/547-549-workspace-ux/after-548-dark-1440.png) |
| #548 | Dark | 390 | [Before](assets/547-549-workspace-ux/before-548-dark-390.png) | [After](assets/547-549-workspace-ux/after-548-dark-390.png) |
| #549 | Light | 1440 | [Before](assets/547-549-workspace-ux/before-549-light-1440.png) | [After](assets/547-549-workspace-ux/after-549-light-1440.png) |
| #549 | Light | 390 | [Before](assets/547-549-workspace-ux/before-549-light-390.png) | [After](assets/547-549-workspace-ux/after-549-light-390.png) |
| #549 | Dark | 1440 | [Before](assets/547-549-workspace-ux/before-549-dark-1440.png) | [After](assets/547-549-workspace-ux/after-549-dark-1440.png) |
| #549 | Dark | 390 | [Before](assets/547-549-workspace-ux/before-549-dark-390.png) | [After](assets/547-549-workspace-ux/after-549-dark-390.png) |

## Acceptance ledger

### [#547](https://github.com/BostonTechnologies/rateldesk/issues/547) · Stationary selection

The previous table toolbar, request closure button and task toolbar inserted content above the results.
The header now reserves one button. It opens a dialog only on activation. Selection changes invalidate the open dialog.

- [Geometry checks](../../tests/ux/bulk-selection.ts) compare the header, first visible row, pager and scroll offsets within one CSS pixel for one, multiple, all 25, none, rapid changes and a scrolled selection. Widths are 1440, 1024 and 390. [Native zoom](../../tests/ux/native-zoom.spec.ts) uses Chromium's zoom API.
- [Ticket checks](../../tests/ux/ticket-filters.spec.ts) cover confirmation, cancellation, denied state changes, partial cancellation, paging, queue moves and request closure. [Tasks](../../tests/ux/operations-workspace.spec.ts) check the submitted IDs and action. [Assignment checks](../../tests/ux/assignee-picker.spec.ts) require explicit submission and check read-only access.

### [#548](https://github.com/BostonTechnologies/rateldesk/issues/548) · Deliberate email preview

The entire subject previously started an email lookup. Its link now follows the ticket and preserves the return URL.
A 300 ms mouse dwell on the eye or explicit activation opens the existing isolated renderer.
[Browser checks](../../tests/ux/email-display.spec.ts) inspect lookup traffic, pointer sweeps, hover, keyboard, touch, dismissal, denial, original and plain text, sanitization and iframe Escape.
The ticket tests also change rows and filter the open preview out of the results.

### [#549](https://github.com/BostonTechnologies/rateldesk/issues/549) · Shared queue assignment

The standalone queue row is gone. Both entry points use the persisted ticket and version. Save or revert edits before moving or claiming.
The filter can show all authorized queues. Main Queue is an explicit destination. Choosing a candidate leaves the ticket untouched until confirmation.

- The ticket tests move Main Queue → Application Vendor → Infrastructure → Main Queue in all three modules and reload after each transfer. They also exercise cancellation, retry, stale searches, conflicts, long names, custom palette tokens and touch.
- [Directory and delivery tests](../../tests/Helpdesk.Tests/Api/SupportAssignmentDeliveryTests.cs) exercise SQLite and PostgreSQL with 1,100 synthetic queues across customer and provider organizations. They check a 20-item first page, the 100-item limit, duplicate labels, ID hydration, disabled groups, coverage removal, email recipients and timeline outcomes.
- [Scoped access tests](../../tests/Helpdesk.Tests/Api/McpGatewayRealAccessPipelineTests.cs) check hidden IDs and counts, membership revocation, mixed selections, competing writes, keep/clear/replace, claim and parent request scope. Browser fixtures exercise user interaction. Provider tests enforce actual access boundaries.

## Owner retest

Use disposable tickets. Select and clear rows before and after scrolling, then open the panel and press Escape.
Sweep across an incident subject, pause on the eye, switch email views and follow the subject link.
Start an edit, try to move the ticket, then explicitly save or revert. Confirm a move from each surface, reload and compare the saved queue with the list, timeline and notification history.
