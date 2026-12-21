using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddGuestExtraRequestInbox : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ClosedAt",
                table: "GuestHostExtraOrders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ClosedReason",
                table: "GuestHostExtraOrders",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "DeclineMessage",
                table: "GuestHostExtraOrders",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "DeclineReason",
                table: "GuestHostExtraOrders",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "GuestNote",
                table: "GuestHostExtraOrders",
                type: "character varying(300)",
                maxLength: 300,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "HostRemindedAt",
                table: "GuestHostExtraOrders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "NeedsApproval",
                table: "GuestHostExtraOrders",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<DateTime>(
                name: "PaidAt",
                table: "GuestHostExtraOrders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ServiceStartsAt",
                table: "GuestHostExtraOrders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_GuestHostExtraOrders_Status_ServiceStartsAt",
                table: "GuestHostExtraOrders",
                columns: new[] { "Status", "ServiceStartsAt" },
                filter: "\"NeedsApproval\"");

            // Requested, Declined, AwaitingAuthorization and CapturePending exist only for extras that need the host's approval.
            migrationBuilder.Sql("""
                UPDATE "GuestHostExtraOrders"
                SET "NeedsApproval" = TRUE
                WHERE "Status" IN (0, 3, 6, 7) OR "ApprovedAt" IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_GuestHostExtraOrders_Status_ServiceStartsAt",
                table: "GuestHostExtraOrders");

            migrationBuilder.DropColumn(
                name: "ClosedAt",
                table: "GuestHostExtraOrders");

            migrationBuilder.DropColumn(
                name: "ClosedReason",
                table: "GuestHostExtraOrders");

            migrationBuilder.DropColumn(
                name: "DeclineMessage",
                table: "GuestHostExtraOrders");

            migrationBuilder.DropColumn(
                name: "DeclineReason",
                table: "GuestHostExtraOrders");

            migrationBuilder.DropColumn(
                name: "GuestNote",
                table: "GuestHostExtraOrders");

            migrationBuilder.DropColumn(
                name: "HostRemindedAt",
                table: "GuestHostExtraOrders");

            migrationBuilder.DropColumn(
                name: "NeedsApproval",
                table: "GuestHostExtraOrders");

            migrationBuilder.DropColumn(
                name: "PaidAt",
                table: "GuestHostExtraOrders");

            migrationBuilder.DropColumn(
                name: "ServiceStartsAt",
                table: "GuestHostExtraOrders");
        }
    }
}
