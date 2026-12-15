# NetRatel-authored alert reports

NetRatel can send a published, source-specific presentation with an incident to
Main Queue or an approved named queue. RatelDesk validates the two audiences,
commits the rendered snapshot and records the revision with the receipt.
[Schema](rateldesk-incident-create.v4.json) · [Synthetic request and fingerprint](rateldesk-incident-create.v4.fixtures.json)

## Negotiate before delivery

Use the paired service principal and the single lowercase, nonzero GUID in
`X-NetRatel-Source-Instance` on all calls below. The route prefix is
`/api/v1/integrations/netratel`. Require both `rateldesk.incidents.create` and
`rateldesk.incident-reports.create`. The mapping must explicitly grant
`createIncidents` and `useAuthoredReports`. Existing mappings default to
disabled. The separate RatelDesk internal template permission remains independent.

1. Call `GET /authored-capabilities`. Require `contractVersion` equal to
   `rateldesk.incident-create.v4`, `schemaVersion` equal to
   `netratel.incident-context.v2`, and the expected `receiverInstanceId`,
   `sourceInstanceId`, `sourceNamespaceId`, `organizationId` and `customerId`.
   Verify `createPath` and `previewPath` on the configured receiver origin,
   `keyHeader` equal to `Idempotency-Key` and `sourceHeader` equal to
   `X-NetRatel-Source-Instance`. Stop on missing, mismatched or denied capability.
   An explicitly selected native report cannot downgrade to a standard message.
2. Set `assignedSupportGroupId` to null for Main Queue. For an explicit queue,
   use the case-sensitive ID returned by the authenticated
   [queue lookup](rateldesk-incident-create.v3.md). Queue routing, assignee
   eligibility, categories and the mapped organization and customer must agree.
3. Send the full create object as JSON to `POST /authored-preview` for a
   read-only check. The result includes `subject`, `summary` and `primaryHtml`
   for the customer and `html`, `plainText` and `staffLinks` for staff, plus
   `presentation`. Keep previews private. Preview creates no ticket or receipt.
4. Freeze the request bytes and a single `Idempotency-Key` of 1–256 ASCII
   letters, digits or `._~-`. Send both to `POST /authored-incidents`.
   Invalid headers return 400. A rejected report returns 422. Lost permission,
   unapproved destinations and foreign source links return 403.

## Validate and freeze

The body is limited to 131072 bytes of UTF-8 JSON, depth 24. Use exact camel-case
member names, no duplicate or unknown members and no quoted numeric values.
The typed v2 alert context is limited to 65536 serialized bytes. Supply either
`sensor` or `monitoring`, the source definition ID, an occurrence ID in
`alertSource`, the Flow run and action IDs and the corresponding evidence.
IDs are lowercase nonzero GUIDs in dashed form. Job and request data, arbitrary
diagnostic supplements and execution output cannot be included. The producer
must project authorized fields only, omit secrets and endpoints, and keep
internal fields out of customer content.

The `netratel` presentation pins a template ID prefixed with `sensor:` or
`monitoring:` matching the source, a positive Int32 revision in canonical
decimal string form, a schema version, and lowercase SHA-256 content and layout
digests. NetRatel verifies the published revision, ownership and source before
dispatch. RatelDesk checks the pin format, source compatibility, current
mapping and evidence digest. It has no access to the producer's template
library and runs no template expressions.

| Field | Limit and treatment |
| --- | --- |
| `subject` | 256 single-line characters |
| `primaryHtml`, `primaryText` | Customer-visible original message and fallback |
| `staffHtml`, `staffText` | Separately authorized automation report |
| Each HTML fragment | 16384 UTF-8 bytes before and after sanitation, 512 elements, 12 levels |
| Each text fallback | 12000 characters, same decoded text as the HTML |
| `evidenceDigest` | Lowercase SHA-256 of the typed context JSON |

Character limits use UTF-16 code units. Supply well-formed XML-compatible
fragments. Top-level blocks are `h2`, `h3`, `p`, `table` and `hr`. Tables
accept `thead`, `tbody` and `tr`. Rows contain `th` and `td`. Headings,
paragraphs and cells support `strong`, `em` and `br`. Only `br` and `hr`
are self-closing. Only cells accept an attribute, `colspan` from 1 to 4.
RatelDesk decodes and re-encodes this vocabulary, disallows scripts, styling,
forms, URLs, link tags, namespaces, comments, remote resources and common
credential or endpoint patterns. It joins decoded text nodes in document order
with a space, folds whitespace and compares the result to the folded fallback.

At most three typed links may identify a Flow run, monitoring occurrence,
monitoring client or sensor. The peer's HTTPS origin, exact route, tenant
and source IDs must match the authenticated pairing and typed context.
RatelDesk adds the accepted links only to the staff report.

## Acceptance and recovery

Both hashes use compact UTF-8 System.Text.Json Web serialization in the DTO
declaration order shown by the fixture. Serialize the typed context for
`evidenceDigest`. Omit null optional context extensions, retain other nulls.
For the request fingerprint, normalize a blank assignee to null and sort
distinct category IDs ordinally. Hash the entire resulting request, including
the nullable queue, exact report, evidence digest and presentation. A change
to any of these under the same namespace and key returns 409.

A 201 response commits the ticket, queue, notifications, accepted report and
receipt in one transaction. The [v2 receipt shape](rateldesk-incident-create.v2.md)
carries the v4 version and the pinned presentation. Only a named queue adds
`assignedSupportGroupId`. A retry of the frozen request with the original key
returns the accepted JSON and Location with 200 and `Idempotency-Replayed: true`.

After response loss use `GET /incident-receipts/{key}` for Main Queue or
`GET /queue-receipt` with the original key header for a named destination.
Both require current `rateldesk.incident-receipts.read` and
`rateldesk.incident-reports.create` authority. The receiver rechecks the
approved destination. The receipt records assignment at acceptance, even
after reassignment or later template edits. Resolve uncertain outcomes
before changing the mapping, route or delivery mode.
