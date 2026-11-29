using Microsoft.EntityFrameworkCore.Migrations;

namespace Helpdesk.Infrastructure.Migrations;

/// <summary>Preserves beta.12 rules and projects only the queue history the database can establish.</summary>
public static class SupportGroupNotificationUpgrade
{
    private const string SqliteGuid = "(hex(randomblob(4)) || '-' || hex(randomblob(2)) || '-' || hex(randomblob(2)) || '-' || hex(randomblob(2)) || '-' || hex(randomblob(6)))";
    private const string GroupRules = "\"EventType\" = 2 AND \"RecipientType\" = 0 AND \"Channel\" = 0";
    private const string RankedRules = """
        SELECT "Id", ROW_NUMBER() OVER (PARTITION BY "CustomerOrganizationId", "RecipientId" ORDER BY "IsEnabled", "Id") AS rank
        FROM "SupportNotificationSubscriptions"
        WHERE
        """ + " " + GroupRules;

    public static void PreserveRules(MigrationBuilder migration, bool sqlite)
    {
        var auditId = sqlite ? SqliteGuid : "gen_random_uuid()::text";
        var auditTime = sqlite ? "CURRENT_TIMESTAMP" : "CURRENT_TIMESTAMP AT TIME ZONE 'UTC'";
        migration.Sql($"""
            UPDATE "SupportNotificationSubscriptions" AS rule
            SET "IsAssignmentOverride" = TRUE
            WHERE {GroupRules} AND EXISTS (
                SELECT 1 FROM "SupportGroups" AS destination
                WHERE destination."Id" = rule."RecipientId" AND destination."OwningOrganizationId" <> rule."CustomerOrganizationId"
            );

            INSERT INTO "ActivityLogs" ("Id", "RelatedEntityId", "Timestamp", "UserId", "Message")
            SELECT {auditId}, duplicate."Id", {auditTime}, 'system',
                'Consolidated a duplicate group assignment email rule. Disabled configuration takes precedence.'
            FROM ({RankedRules}) AS duplicate WHERE duplicate.rank > 1;

            DELETE FROM "SupportNotificationSubscriptions" WHERE "Id" IN (
                SELECT duplicate."Id" FROM ({RankedRules}) AS duplicate WHERE duplicate.rank > 1
            );
            """);
    }

    public static void RestoreHistory(MigrationBuilder migration, bool sqlite)
    {
        var eventId = sqlite ? SqliteGuid : "gen_random_uuid()";
        var timestamp = sqlite ? "transition.\"OccurredUtc\" || '+00:00'" : "transition.\"OccurredUtc\"";
        // Outbox payloads use the exact default System.Text.Json property names. Match the
        // durable delivery id and ticket so even unreadable legacy payloads can be retained.
        var deliveryBinding = sqlite ?
            "instr(effect.\"Payload\", '\"SupportDeliveryId\":\"' || delivery.\"Id\" || '\"') > 0" :
            "strpos(effect.\"Payload\", '\"SupportDeliveryId\":\"' || delivery.\"Id\" || '\"') > 0";
        migration.Sql($"""
            UPDATE "TicketQueueTransitions"
            SET "NotificationResolutionCode" = CASE WHEN "AssignedSupportGroupId" IS NULL THEN 'MainQueue' ELSE 'Historical' END;

            UPDATE "TicketTimelineEvents" AS item
            SET "QueueTransitionId" = (
                SELECT delivery."QueueTransitionId"
                FROM "MailboxOutboxEffect" AS effect
                JOIN "SupportNotificationDeliveries" AS delivery ON delivery."TicketId" = item."TicketId" AND {deliveryBinding}
                WHERE effect."DeliveryEventId" = item."Id" AND effect."Kind" = 0 AND delivery."QueueTransitionId" IS NOT NULL
                LIMIT 1
            ) WHERE item."EventType" = 1;

            UPDATE "MailboxOutboxEffect"
            SET "State" = CASE WHEN "State" = 5 THEN 4 ELSE 6 END,
                "LastErrorCode" = CASE WHEN "State" = 5 THEN 'DispatchOutcomeUnknown' ELSE 'HistoricalGroupAssignment' END,
                "Owner" = NULL, "LeaseExpiresUnixMilliseconds" = 0, "Fence" = "Fence" + 1
            WHERE ("Kind" = 4 AND "State" IN (0, 1)) OR
                ("Kind" = 0 AND "State" IN (0, 1, 5) AND "DeliveryEventId" IN (
                    SELECT "Id" FROM "TicketTimelineEvents" WHERE "EventType" = 1 AND "QueueTransitionId" IS NOT NULL
                ));

            UPDATE "SupportNotificationDeliveries" AS delivery
            SET "Status" = CASE WHEN EXISTS (
                    SELECT 1 FROM "MailboxOutboxEffect" AS effect
                    JOIN "TicketTimelineEvents" AS item ON item."Id" = effect."DeliveryEventId"
                    WHERE item."QueueTransitionId" = delivery."QueueTransitionId" AND {deliveryBinding}
                      AND effect."LastErrorCode" = 'DispatchOutcomeUnknown'
                ) THEN 2 ELSE 3 END,
                "FailureReason" = CASE WHEN EXISTS (
                    SELECT 1 FROM "MailboxOutboxEffect" AS effect
                    JOIN "TicketTimelineEvents" AS item ON item."Id" = effect."DeliveryEventId"
                    WHERE item."QueueTransitionId" = delivery."QueueTransitionId" AND {deliveryBinding}
                      AND effect."LastErrorCode" = 'DispatchOutcomeUnknown'
                ) THEN 'DispatchOutcomeUnknown' ELSE 'HistoricalGroupAssignment' END
            WHERE delivery."QueueTransitionId" IS NOT NULL AND delivery."Status" = 0;

            UPDATE "TicketTimelineEvents" AS item
            SET "EmailStatus" = CASE WHEN effect."State" = 4 THEN 3 ELSE 4 END,
                "RetryError" = effect."LastErrorCode",
                "MessageText" = CASE WHEN effect."State" = 4 THEN 'Historical email submission outcome requires review.'
                    ELSE 'Automatic delivery skipped for a historical group assignment.' END
            FROM "MailboxOutboxEffect" AS effect
            WHERE item."Id" = effect."DeliveryEventId" AND item."QueueTransitionId" IS NOT NULL
                AND item."EventType" = 1 AND effect."LastErrorCode" IN ('DispatchOutcomeUnknown', 'HistoricalGroupAssignment');

            INSERT INTO "TicketTimelineEvents" ("Id", "TicketId", "CreatedUtc", "CreatedByUserId", "CreatedByUserName",
                "EventType", "MessageText", "RetryCount", "QueueTransitionId")
            SELECT {eventId}, transition."TicketId", {timestamp}, transition."ActorId",
                COALESCE(actor."Name", transition."ActorId"), 8,
                'Support group changed from ' ||
                CASE WHEN transition."PreviousSupportGroupId" IS NULL THEN 'Main Queue'
                      ELSE COALESCE(previous."Name", 'Unavailable support group') END || ' to ' ||
                CASE WHEN transition."AssignedSupportGroupId" IS NULL THEN 'Main Queue'
                      ELSE COALESCE(destination."Name", 'Unavailable support group') END || '.' ||
                CASE WHEN COALESCE(transition."PreviousAssigneeId", '') = COALESCE(transition."AssignedToId", '') THEN ''
                      ELSE ' Assigned technician changed from ' || COALESCE(previousUser."Name", transition."PreviousAssigneeId", 'Unassigned') ||
                        ' to ' || COALESCE(assignedUser."Name", transition."AssignedToId", 'Unassigned') || '.' END ||
                CASE WHEN COALESCE(transition."Reason", '') = '' THEN '' ELSE ' Reason: ' || transition."Reason" END,
                0, transition."Id"
            FROM "TicketQueueTransitions" AS transition
            LEFT JOIN "SupportGroups" AS previous ON previous."Id" = transition."PreviousSupportGroupId"
            LEFT JOIN "SupportGroups" AS destination ON destination."Id" = transition."AssignedSupportGroupId"
            LEFT JOIN "Users" AS actor ON actor."Id" = transition."ActorId"
            LEFT JOIN "Users" AS previousUser ON previousUser."Id" = transition."PreviousAssigneeId"
            LEFT JOIN "Users" AS assignedUser ON assignedUser."Id" = transition."AssignedToId";

            WITH outcomes AS (
                SELECT "QueueTransitionId", COUNT(*) AS total,
                    SUM(CASE WHEN "Status" = 1 THEN 1 ELSE 0 END) AS accepted,
                    SUM(CASE WHEN "Status" = 3 THEN 1 ELSE 0 END) AS suppressed,
                    SUM(CASE WHEN "FailureReason" IN ('DispatchOutcomeUnknown', 'SubmissionOutcomeUnknown', 'SmtpPartialRecipientAcceptance') THEN 1 ELSE 0 END) AS uncertain
                FROM "SupportNotificationDeliveries"
                WHERE "QueueTransitionId" IS NOT NULL
                GROUP BY "QueueTransitionId"
            )
            INSERT INTO "TicketTimelineEvents" ("Id", "TicketId", "CreatedUtc", "CreatedByUserId", "CreatedByUserName",
                "EventType", "MessageText", "RetryCount", "QueueTransitionId", "GroupEmailOutcome")
            SELECT {eventId}, transition."TicketId", {timestamp}, 'system', 'System', 9,
                CASE WHEN transition."AssignedSupportGroupId" IS NULL THEN 'No group email for Main Queue.'
                     WHEN outcomes.total IS NULL THEN 'No delivery outcome was recorded for this historical assignment.'
                     WHEN outcomes.uncertain > 0 THEN 'Historical submission outcome needs review.'
                     WHEN outcomes.accepted > 0 THEN 'Accepted by mail provider for ' || outcomes.accepted || ' of ' || outcomes.total || ' recorded recipients.'
                     WHEN outcomes.suppressed = outcomes.total THEN 'Historical group email was suppressed.'
                     ELSE 'No recipients were recorded as accepted by the mail provider.' END,
                0, transition."Id",
                CASE WHEN transition."AssignedSupportGroupId" IS NULL THEN 4
                     WHEN outcomes.total IS NULL THEN 8
                     WHEN outcomes.uncertain > 0 THEN 7
                     WHEN outcomes.accepted = outcomes.total THEN 1
                     WHEN outcomes.accepted > 0 THEN 2
                     WHEN outcomes.suppressed = outcomes.total THEN 4
                     ELSE 3 END
            FROM "TicketQueueTransitions" AS transition
            LEFT JOIN outcomes ON outcomes."QueueTransitionId" = transition."Id";
            """);
    }
}
