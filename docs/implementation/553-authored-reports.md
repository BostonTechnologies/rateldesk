# Incident report presentation checks for #553

On 15 December 2026, four Chromium checks exercised the RatelDesk Blazor
incident page in light and dark themes at 1440 × 900 and 390 × 844.
These screenshots use the [synthetic v4 report](../contracts/rateldesk-incident-create.v4.fixtures.json)
and a loopback fixture API. The fixture supplies the primary and staff bodies
to the existing Messages components. Its ticket metadata and Main Queue label
are synthetic. The checks establish how each audience renders. They do not
prove production delivery, scheduled polling or real queue assignment.

| View | Screenshot |
| --- | --- |
| HTML in Messages, staff panel collapsed | [Light desktop](assets/553-authored-reports/message-light.png) |
| Plain text in Messages, staff evidence expanded | [Dark desktop](assets/553-authored-reports/staff-dark.png) |
| Same staff detail at phone width | [Light narrow](assets/553-authored-reports/staff-narrow.png) |

Reproduce with the pinned SDK, a Debug build, a development HTTPS certificate,
`npm ci` and Chromium. Set `PLAYWRIGHT_CHROMIUM_EXECUTABLE_PATH` to use a local
Chromium install. Run `npx playwright test --config playwright.automation-traceability.config.ts --grep authored`.

See the [receiver contract](../contracts/rateldesk-incident-create.v4.md)
and [paired upgrade sequence](../integrations/netratel-pairing.md#choose-a-monitoring-or-sensor-report).
