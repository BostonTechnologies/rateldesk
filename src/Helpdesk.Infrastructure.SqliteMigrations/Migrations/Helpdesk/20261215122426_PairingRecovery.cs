using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Helpdesk.Infrastructure.SqliteMigrations.Migrations.Helpdesk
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
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "NextAttemptAtUtc",
                table: "PairingCleanups",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Outcome",
                table: "PairingCleanups",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OwnerId",
                table: "PairingCleanups",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "PairGeneration",
                table: "PairingCleanups",
                type: "INTEGER",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PairId",
                table: "PairingCleanups",
                type: "TEXT",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Reason",
                table: "PairingCleanups",
                type: "TEXT",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PairingConnectAttempts",
                columns: table => new
                {
                    OperationId = table.Column<string>(type: "TEXT", maxLength: 36, nullable: false),
                    OwnerId = table.Column<string>(type: "TEXT", nullable: true),
                    ProtectedResponse = table.Column<string>(type: "TEXT", nullable: true),
                    Rejected = table.Column<bool>(type: "INTEGER", nullable: false),
                    PairId = table.Column<string>(type: "TEXT", nullable: false),
                    RequestHash = table.Column<string>(type: "TEXT", nullable: false),
                    PairGeneration = table.Column<long>(type: "INTEGER", nullable: false),
                    ExpiresAtUtc = table.Column<long>(type: "INTEGER", nullable: false),
                    Completed = table.Column<bool>(type: "INTEGER", nullable: false)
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
