using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class LaneMetaPendingPublish : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "CompletedAt",
                table: "MarketingSocialLinkSessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "PendingAssetId",
                table: "MarketingSocialLinkSessions",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "PendingPlatforms",
                table: "MarketingSocialLinkSessions",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PendingRunAt",
                table: "MarketingSocialLinkSessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "PendingScheduledAt",
                table: "MarketingSocialLinkSessions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ResultJson",
                table: "MarketingSocialLinkSessions",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReturnPath",
                table: "MarketingSocialLinkSessions",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "CompletedAt",
                table: "MarketingSocialLinkSessions");

            migrationBuilder.DropColumn(
                name: "PendingAssetId",
                table: "MarketingSocialLinkSessions");

            migrationBuilder.DropColumn(
                name: "PendingPlatforms",
                table: "MarketingSocialLinkSessions");

            migrationBuilder.DropColumn(
                name: "PendingRunAt",
                table: "MarketingSocialLinkSessions");

            migrationBuilder.DropColumn(
                name: "PendingScheduledAt",
                table: "MarketingSocialLinkSessions");

            migrationBuilder.DropColumn(
                name: "ResultJson",
                table: "MarketingSocialLinkSessions");

            migrationBuilder.DropColumn(
                name: "ReturnPath",
                table: "MarketingSocialLinkSessions");
        }
    }
}
