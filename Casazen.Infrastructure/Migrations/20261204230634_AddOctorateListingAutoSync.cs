using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOctorateListingAutoSync : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "ContentSyncedAt",
                table: "OctorateListingMappings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ContentSyncedHash",
                table: "OctorateListingMappings",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "OctorateContentHashesJson",
                table: "OctorateListingMappings",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "RatesSyncedAt",
                table: "OctorateListingMappings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RatesSyncedHash",
                table: "OctorateListingMappings",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ContentSyncedAt",
                table: "OctorateListingMappings");

            migrationBuilder.DropColumn(
                name: "ContentSyncedHash",
                table: "OctorateListingMappings");

            migrationBuilder.DropColumn(
                name: "OctorateContentHashesJson",
                table: "OctorateListingMappings");

            migrationBuilder.DropColumn(
                name: "RatesSyncedAt",
                table: "OctorateListingMappings");

            migrationBuilder.DropColumn(
                name: "RatesSyncedHash",
                table: "OctorateListingMappings");
        }
    }
}
