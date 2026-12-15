using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Helpdesk.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class PairingRecovery : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "MappingId",
                table: "PairingCleanups",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<DateTimeOffset>(
                name: "NextAttemptAtUtc",
                table: "PairingCleanups",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Outcome",
                table: "PairingCleanups",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OwnerId",
                table: "PairingCleanups",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "PairGeneration",
                table: "PairingCleanups",
                type: "bigint",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PairId",
                table: "PairingCleanups",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Reason",
                table: "PairingCleanups",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PairingConnectAttempts",
                columns: table => new
                {
                    OperationId = table.Column<string>(type: "character varying(36)", maxLength: 36, nullable: false),
                    OwnerId = table.Column<string>(type: "text", nullable: true),
                    ProtectedResponse = table.Column<string>(type: "text", nullable: true),
                    Rejected = table.Column<bool>(type: "boolean", nullable: false),
                    PairId = table.Column<string>(type: "text", nullable: false),
                    RequestHash = table.Column<string>(type: "text", nullable: false),
                    PairGeneration = table.Column<long>(type: "bigint", nullable: false),
                    ExpiresAtUtc = table.Column<DateTimeOffset>(type: "timestamp with time zone", nullable: false),
                    Completed = table.Column<bool>(type: "boolean", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PairingConnectAttempts", x => x.OperationId);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PairingConnectAttempts_OwnerId_ExpiresAtUtc",
                table: "PairingConnectAttempts",
                columns: new[] { "OwnerId", "ExpiresAtUtc" });

            migrationBuilder.CreateIndex(
                name: "IX_PairingConnectAttempts_PairId",
                table: "PairingConnectAttempts",
                column: "PairId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PairingConnectAttempts");

            migrationBuilder.DropColumn(
                name: "MappingId",
                table: "PairingCleanups");

            migrationBuilder.DropColumn(
                name: "NextAttemptAtUtc",
                table: "PairingCleanups");

            migrationBuilder.DropColumn(
                name: "Outcome",
                table: "PairingCleanups");

            migrationBuilder.DropColumn(
                name: "OwnerId",
                table: "PairingCleanups");

            migrationBuilder.DropColumn(
                name: "PairGeneration",
                table: "PairingCleanups");

            migrationBuilder.DropColumn(
                name: "PairId",
                table: "PairingCleanups");

            migrationBuilder.DropColumn(
                name: "Reason",
                table: "PairingCleanups");
        }
    }
}
