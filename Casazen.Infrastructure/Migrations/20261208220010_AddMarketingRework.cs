using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddMarketingRework : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<Guid>(
                name: "PropertyId",
                table: "MarketingSocialPosts",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<string>(
                name: "Link",
                table: "MarketingSocialPosts",
                type: "character varying(2000)",
                maxLength: 2000,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ProgressJson",
                table: "MarketingSocialPosts",
                type: "jsonb",
                nullable: false,
                defaultValueSql: "'{}'::jsonb");

            migrationBuilder.AddColumn<string>(
                name: "Provider",
                table: "MarketingSocialPosts",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ConnectedBy",
                table: "MarketingSocialConnections",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ExternalUserId",
                table: "MarketingSocialConnections",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "InstagramAccountId",
                table: "MarketingSocialConnections",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastError",
                table: "MarketingSocialConnections",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReconnectRequiredAt",
                table: "MarketingSocialConnections",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Scopes",
                table: "MarketingSocialConnections",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "TokenExpiresAt",
                table: "MarketingSocialConnections",
                type: "timestamp with time zone",
                nullable: true);

            // The provider of a connection is now read: the rows made before it was written are Ayrshare's, the only provider there was.
            migrationBuilder.Sql("""UPDATE "MarketingSocialConnections" SET "Provider" = 'ayrshare' WHERE "Provider" = '';""");

            migrationBuilder.AlterColumn<Guid>(
                name: "PropertyId",
                table: "MarketingAssets",
                type: "uuid",
                nullable: true,
                oldClrType: typeof(Guid),
                oldType: "uuid");

            migrationBuilder.AddColumn<string>(
                name: "TemplateKey",
                table: "MarketingAssets",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SystemKey",
                table: "GuestSegments",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ApprovedAt",
                table: "Campaigns",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ApprovedBy",
                table: "Campaigns",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AudienceSnapshotJson",
                table: "Campaigns",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "LastError",
                table: "Campaigns",
                type: "character varying(100)",
                maxLength: 100,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ScheduleVersion",
                table: "Campaigns",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "SubmittedAt",
                table: "Campaigns",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "MarketingMediaItems",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: true),
                    Kind = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Url = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: false),
                    StorageKey = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    ContentType = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Width = table.Column<int>(type: "integer", nullable: false),
                    Height = table.Column<int>(type: "integer", nullable: false),
                    Bytes = table.Column<int>(type: "integer", nullable: false),
                    Title = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    Credit = table.Column<string>(type: "character varying(300)", maxLength: 300, nullable: true),
                    License = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    SourceUrl = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    CreatedBy = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DeletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MarketingMediaItems", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "MarketingSocialLinkSessions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Provider = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    StateHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    RedirectUri = table.Column<string>(type: "character varying(500)", maxLength: 500, nullable: false),
                    UserToken = table.Column<string>(type: "character varying(2000)", maxLength: 2000, nullable: true),
                    ExternalUserId = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CandidatesJson = table.Column<string>(type: "jsonb", nullable: false, defaultValueSql: "'[]'::jsonb"),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MarketingSocialLinkSessions", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "MarketingTemplates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    Language = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    Name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Theme = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    ContentJson = table.Column<string>(type: "jsonb", nullable: false),
                    Source = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Prompt = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: true),
                    BasedOn = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    CreatedBy = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MarketingTemplates", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "MetaDataDeletionRequests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    ConfirmationCode = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    RequestedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ConnectionsRemoved = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_MetaDataDeletionRequests", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_MarketingSocialConnections_ExternalUserId",
                table: "MarketingSocialConnections",
                column: "ExternalUserId");

            migrationBuilder.CreateIndex(
                name: "IX_GuestSegments_OrgId_SystemKey",
                table: "GuestSegments",
                columns: new[] { "OrgId", "SystemKey" },
                unique: true,
                filter: "\"SystemKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_MarketingMediaItems_OrgId_CreatedAt",
                table: "MarketingMediaItems",
                columns: new[] { "OrgId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_MarketingSocialLinkSessions_OrgId_UserId",
                table: "MarketingSocialLinkSessions",
                columns: new[] { "OrgId", "UserId" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MarketingSocialLinkSessions_StateHash",
                table: "MarketingSocialLinkSessions",
                column: "StateHash",
                unique: true,
                filter: "\"StateHash\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_MarketingTemplates_OrgId_Language_Name",
                table: "MarketingTemplates",
                columns: new[] { "OrgId", "Language", "Name" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_MetaDataDeletionRequests_ConfirmationCode",
                table: "MetaDataDeletionRequests",
                column: "ConfirmationCode",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            // A content for all the homes has no property to go back to: it goes, with its versions and its posts, before the column is required again.
            migrationBuilder.Sql("""
                DELETE FROM "MarketingSocialPosts"
                WHERE "PropertyId" IS NULL
                   OR "AssetId" IN (SELECT "Id" FROM "MarketingAssets" WHERE "PropertyId" IS NULL);
                DELETE FROM "MarketingAssetRevisions"
                WHERE "AssetId" IN (SELECT "Id" FROM "MarketingAssets" WHERE "PropertyId" IS NULL);
                DELETE FROM "MarketingAssets" WHERE "PropertyId" IS NULL;
                """);

            migrationBuilder.DropTable(
                name: "MarketingMediaItems");

            migrationBuilder.DropTable(
                name: "MarketingSocialLinkSessions");

            migrationBuilder.DropTable(
                name: "MarketingTemplates");

            migrationBuilder.DropTable(
                name: "MetaDataDeletionRequests");

            migrationBuilder.DropIndex(
                name: "IX_MarketingSocialConnections_ExternalUserId",
                table: "MarketingSocialConnections");

            migrationBuilder.DropIndex(
                name: "IX_GuestSegments_OrgId_SystemKey",
                table: "GuestSegments");

            migrationBuilder.DropColumn(
                name: "Link",
                table: "MarketingSocialPosts");

            migrationBuilder.DropColumn(
                name: "ProgressJson",
                table: "MarketingSocialPosts");

            migrationBuilder.DropColumn(
                name: "Provider",
                table: "MarketingSocialPosts");

            migrationBuilder.DropColumn(
                name: "ConnectedBy",
                table: "MarketingSocialConnections");

            migrationBuilder.DropColumn(
                name: "ExternalUserId",
                table: "MarketingSocialConnections");

            migrationBuilder.DropColumn(
                name: "InstagramAccountId",
                table: "MarketingSocialConnections");

            migrationBuilder.DropColumn(
                name: "LastError",
                table: "MarketingSocialConnections");

            migrationBuilder.DropColumn(
                name: "ReconnectRequiredAt",
                table: "MarketingSocialConnections");

            migrationBuilder.DropColumn(
                name: "Scopes",
                table: "MarketingSocialConnections");

            migrationBuilder.DropColumn(
                name: "TokenExpiresAt",
                table: "MarketingSocialConnections");

            migrationBuilder.DropColumn(
                name: "TemplateKey",
                table: "MarketingAssets");

            migrationBuilder.DropColumn(
                name: "SystemKey",
                table: "GuestSegments");

            migrationBuilder.DropColumn(
                name: "ApprovedAt",
                table: "Campaigns");

            migrationBuilder.DropColumn(
                name: "ApprovedBy",
                table: "Campaigns");

            migrationBuilder.DropColumn(
                name: "AudienceSnapshotJson",
                table: "Campaigns");

            migrationBuilder.DropColumn(
                name: "LastError",
                table: "Campaigns");

            migrationBuilder.DropColumn(
                name: "ScheduleVersion",
                table: "Campaigns");

            migrationBuilder.DropColumn(
                name: "SubmittedAt",
                table: "Campaigns");

            migrationBuilder.AlterColumn<Guid>(
                name: "PropertyId",
                table: "MarketingSocialPosts",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);

            migrationBuilder.AlterColumn<Guid>(
                name: "PropertyId",
                table: "MarketingAssets",
                type: "uuid",
                nullable: false,
                defaultValue: new Guid("00000000-0000-0000-0000-000000000000"),
                oldClrType: typeof(Guid),
                oldType: "uuid",
                oldNullable: true);
        }
    }
}
