using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPortalConsentRecords : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "PortalConsentRecords",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    PortalKey = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    AccessKind = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    UserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Act = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    TextVersion = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    EndedByUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    At = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PortalConsentRecords", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PortalConsentRecords_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PortalConsentRecords_At",
                table: "PortalConsentRecords",
                column: "At");

            migrationBuilder.CreateIndex(
                name: "IX_PortalConsentRecords_ConnectionId_UserId_At",
                table: "PortalConsentRecords",
                columns: new[] { "ConnectionId", "UserId", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_PortalConsentRecords_OrgId",
                table: "PortalConsentRecords",
                column: "OrgId");

            // The consents in force were written only on the connection, which can be deleted.
            migrationBuilder.Sql("""
                INSERT INTO "PortalConsentRecords" ("Id", "OrgId", "ConnectionId", "PortalKey", "AccessKind", "UserId", "Act", "TextVersion", "EndedByUserId", "At")
                SELECT gen_random_uuid(), "OrgId", "Id", "PortalKey", "AccessKind", COALESCE("HolderUserId", "CreatedByUserId"), 'Given', "ConsentTextVersion", NULL, "ConsentAt"
                FROM "PortalConnections"
                WHERE "ConsentAt" IS NOT NULL AND "ConsentTextVersion" IS NOT NULL;
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "PortalConsentRecords");
        }
    }
}
