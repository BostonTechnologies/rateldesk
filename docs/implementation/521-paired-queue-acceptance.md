# Paired incident queue acceptance

This evidence comes from disposable RatelDesk and NetRatel API and Web processes in Production mode on PostgreSQL. A native NetRatel client submitted real disk telemetry. The SMTP inbox was Mailpit with certificate validation and revocation checking enabled. The running candidates were built from working trees, with incremental fixes tracked separately in [RatelDesk PR #522](https://github.com/BostonTechnologies/RatelDesk/pull/522) and NetRatel PR #874.

## Approval and discovery

1. Four enabled support groups were created in RatelDesk. The two applications paired and saved an incident mapping through the browser. The receiver database had zero approvals for the source. Native monitoring created Main Queue incident `INC-X1K-QEM-6IJ`.
2. The paired credential negotiated `rateldesk.incident-create.v3` for that source. The receiver returned HTTP 200 with an empty list. The picker opened **Approved incident queues** on the RatelDesk Web origin for the saved mapping.
3. In RatelDesk, **Manage queue routing** filtered the group's directory by a mixed-case prefix. The operator selected and saved **GF-Automation** and **GF-Monitoring**. NetRatel refreshed the same mapping. Blank search and `gF` showed both approved groups, and an unrelated query showed the no-match state. Clearing the query restored both groups.
4. The operator chose **GF-Monitoring**, saved and reloaded the draft, validated it, and published it. Native monitoring created `INC-4ZM-6H2-RO2` and later `INC-MQ6-SRP-4VK` in that queue. The receiver assigned the exact requested group and NetRatel verified the v3 acceptance receipt and tracking number.
5. On the same connector, a grouped monitoring action sent `INC-OZS-QCB-CV8` to **GF-Automation**. A real native job exited with code 7 and its execution-triggered flow sent `INC-YV5-4A0-XEI` to **GF-Automation**. Both results included verified v3 receipts.
6. Mailpit accepted one assignment message for `INC-MQ6-SRP-4VK` to `rateldesk.admin@example.test`. Its Message-ID was `69ceb738746f44c6b00bbcd63088ad2e@example.test`. The mail linked to the corresponding incident, whose API returned HTTP 401 to an anonymous request. The ordinary requester notification also arrived.

The receiver filters by currently eligible destinations and the exact source's approval rows before it searches by name. This explains the representative empty result despite enabled groups. The owner's live approval rows remain unverified. The writer trace also captured a separate intermittent `connector-busy` response while an incident-presentation request occupied the connector slot. NetRatel PR #874 bounds the wait for a queue read and retains the existing concurrency limits.

## Existing connection upgrade

The second disposable environment was paired through the browser on the exact released commits listed below. The released picker returned an empty list and the RatelDesk mapping had no queue editor or approval rows. The same database, key rings, tenant, organization, customer and mapping survived the RatelDesk-first upgrade. The owner approved **GF-Existing support** through the new editor, selected it in NetRatel and published the draft without replacing the mapping.

## Screenshots and request evidence

- [Picker before approval](assets/521-paired-queues/01-picker-configuration-required.png)
- [RatelDesk mapping after browser approval](assets/521-paired-queues/02-browser-queue-approvals.png)
- [Mixed-case prefix results after a third group was approved](assets/521-paired-queues/03-approved-prefix-search.png)
- [NetRatel run result with intended and accepted queue](assets/521-paired-queues/04-verified-flow-result.png)
- [Assignment email in Mailpit](assets/521-paired-queues/05-assignment-mail.png)
- [RatelDesk approval on the upgraded mapping](assets/521-paired-queues/07-upgraded-mapping-approval.png)
- [Redacted request, response and receipt fields](assets/521-paired-queues/receiver-http.json)

The snapshots use synthetic identities. The request capture includes the request method and route, response status, selected fields and the prepared body SHA-256. The receipt records the v3 fingerprint and accepted destination.

## Runtime identities for the first paired run

| Product | Baseline commit | Candidate working-tree SHA-256 |
| --- | --- | --- |
| RatelDesk | `407fd4a9be940934fc46defdddab73a222090a48` | `0feaa7d1e3e75c4d162af1069cde858bc8f6bee53f329f7d0acab85b0e9a4ad1` |
| NetRatel | `42c6ed86ab37756b4b9a55d95f8ad27ebb870505` | `27ff2537ec76d73aa2b2cad4db43a14425daa92c76a94dd568ad7a7c07f2f880` |

## Candidate gates

| Product | PR head | Hosted PR checks | Hosted prerelease rehearsal |
| --- | --- | --- | --- |
| RatelDesk | `1453aa6083e463330e4a61cf644d4050a8768174` | [Validation](https://github.com/BostonTechnologies/RatelDesk/actions/runs/46365531481) | [Candidate archives and images](https://github.com/BostonTechnologies/RatelDesk/actions/runs/46366363217) |
| NetRatel | `09c17d763cda6da54039ce9d94071cecce47847e` | Run `46365531636` | Run `46366363517` |

Both candidate heads passed CodeQL, local layout checks and Slopwatch 0.5.0 with zero findings. The release rehearsals build from the branches without publishing corrective versions.

Production owner acceptance remains pending. [Operator setup](../integrations/netratel-pairing.md#route-monitoring-incidents-to-a-named-queue)
