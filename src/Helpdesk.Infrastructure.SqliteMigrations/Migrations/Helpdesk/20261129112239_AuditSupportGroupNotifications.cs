using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Helpdesk.Infrastructure.SqliteMigrations.Migrations.Helpdesk
{
    /// <inheritdoc />
    public partial class AuditSupportGroupNotifications : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "GroupEmailOutcome",
                table: "TicketTimelineEvents",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "QueueTransitionId",
                table: "TicketTimelineEvents",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "NotificationResolutionCode",
                table: "TicketQueueTransitions",
                type: "TEXT",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsAssignmentOverride",
                table: "SupportNotificationSubscriptions",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "IsAssignmentRuleDeleted",
                table: "SupportNotificationSubscriptions",
                type: "INTEGER",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "NotifyMembersOnAssignment",
                table: "SupportGroups",
                type: "INTEGER",
                nullable: true);

            global::Helpdesk.Infrastructure.Migrations.SupportGroupNotificationUpgrade.PreserveRules(migrationBuilder, sqlite: true);

            migrationBuilder.CreateIndex(
                name: "IX_TicketTimelineEvents_QueueTransitionId_EventType",
                table: "TicketTimelineEvents",
                columns: new[] { "QueueTransitionId", "EventType" },
                unique: true,
                filter: "\"QueueTransitionId\" IS NOT NULL AND \"EventType\" IN (8, 9)");

            migrationBuilder.CreateIndex(
                name: "IX_TicketQueueTransitions_OrganizationId_OccurredUtc",
                table: "TicketQueueTransitions",
                columns: new[] { "OrganizationId", "OccurredUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_SupportNotificationSubscriptions_CustomerOrganizationId_RecipientId",
                table: "SupportNotificationSubscriptions",
                columns: new[] { "CustomerOrganizationId", "RecipientId" },
                unique: true,
                filter: "\"EventType\" = 2 AND \"RecipientType\" = 0 AND \"Channel\" = 0");

            migrationBuilder.CreateIndex(
                name: "IX_SupportNotificationDeliveries_QueueTransitionId",
                table: "SupportNotificationDeliveries",
                column: "QueueTransitionId");

            global::Helpdesk.Infrastructure.Migrations.SupportGroupNotificationUpgrade.RestoreHistory(migrationBuilder, sqlite: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("DELETE FROM \"TicketTimelineEvents\" WHERE \"EventType\" IN (8, 9, 10);");

            migrationBuilder.DropIndex(
                name: "IX_TicketTimelineEvents_QueueTransitionId_EventType",
                table: "TicketTimelineEvents");

            migrationBuilder.DropIndex(
                name: "IX_TicketQueueTransitions_OrganizationId_OccurredUtc",
                table: "TicketQueueTransitions");

            migrationBuilder.DropIndex(
                name: "IX_SupportNotificationSubscriptions_CustomerOrganizationId_RecipientId",
                table: "SupportNotificationSubscriptions");

            migrationBuilder.DropIndex(
                name: "IX_SupportNotificationDeliveries_QueueTransitionId",
                table: "SupportNotificationDeliveries");

            migrationBuilder.DropColumn(
                name: "GroupEmailOutcome",
                table: "TicketTimelineEvents");

            migrationBuilder.DropColumn(
                name: "QueueTransitionId",
                table: "TicketTimelineEvents");

            migrationBuilder.DropColumn(
                name: "NotificationResolutionCode",
                table: "TicketQueueTransitions");

            migrationBuilder.DropColumn(
                name: "IsAssignmentOverride",
                table: "SupportNotificationSubscriptions");

            migrationBuilder.DropColumn(
                name: "IsAssignmentRuleDeleted",
                table: "SupportNotificationSubscriptions");

            migrationBuilder.DropColumn(
                name: "NotifyMembersOnAssignment",
                table: "SupportGroups");
        }
    }
}
