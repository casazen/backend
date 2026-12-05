using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddGuestContactSources : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "GuestContactSources",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    GuestContactId = table.Column<Guid>(type: "uuid", nullable: false),
                    GuestId = table.Column<Guid>(type: "uuid", nullable: true),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_GuestContactSources", x => x.Id);
                    table.CheckConstraint("CK_GuestContactSources_GuestOrProperty", "num_nonnulls(\"GuestId\", \"PropertyId\") = 1");
                    table.ForeignKey(
                        name: "FK_GuestContactSources_GuestContacts_GuestContactId",
                        column: x => x.GuestContactId,
                        principalTable: "GuestContacts",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_GuestContactSources_Guests_GuestId",
                        column: x => x.GuestId,
                        principalTable: "Guests",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_GuestContactSources_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_GuestContactSources_Properties_PropertyId",
                        column: x => x.PropertyId,
                        principalTable: "Properties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_GuestContactSources_GuestId",
                table: "GuestContactSources",
                column: "GuestId");

            migrationBuilder.CreateIndex(
                name: "IX_GuestContactSources_OrgId",
                table: "GuestContactSources",
                column: "OrgId");

            migrationBuilder.CreateIndex(
                name: "IX_GuestContactSources_PropertyId",
                table: "GuestContactSources",
                column: "PropertyId");

            migrationBuilder.CreateIndex(
                name: "UIX_GuestContactSources_GuestContactId_GuestId",
                table: "GuestContactSources",
                columns: new[] { "GuestContactId", "GuestId" },
                unique: true,
                filter: "\"GuestId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "UIX_GuestContactSources_GuestContactId_PropertyId",
                table: "GuestContactSources",
                columns: new[] { "GuestContactId", "PropertyId" },
                unique: true,
                filter: "\"PropertyId\" IS NOT NULL");

            // Where the existing contacts were given. The guest that gave a contact first is the only provenance stored so far. A list imported
            // for one property is known only while its profile has no guest: the import writes that property alone, but the stays of a guest
            // linked later (by a match or a merge) replace it with the properties of the bookings. Anything else (a welcome lead, a manual
            // entry, a list on a profile of many properties or with a guest) gets no source and stays visible to the callers who reach the
            // whole org only: fail closed.
            migrationBuilder.Sql("""
                INSERT INTO "GuestContactSources" ("Id", "OrgId", "GuestContactId", "GuestId", "PropertyId", "CreatedAt")
                SELECT gen_random_uuid(), c."OrgId", c."Id", c."GuestId", NULL, now()
                FROM "GuestContacts" c
                WHERE c."GuestId" IS NOT NULL;
                """);
            migrationBuilder.Sql("""
                INSERT INTO "GuestContactSources" ("Id", "OrgId", "GuestContactId", "GuestId", "PropertyId", "CreatedAt")
                SELECT gen_random_uuid(), c."OrgId", c."Id", NULL, property."Id", now()
                FROM "GuestContacts" c
                JOIN "GuestCrmProfiles" profile ON profile."Id" = c."GuestCrmProfileId" AND profile."OrgId" = c."OrgId"
                JOIN "Properties" property
                    ON property."OrgId" = c."OrgId"
                    AND lower(property."Id"::text) = lower(substring(profile."PropertyIdsJson" from '"([0-9A-Fa-f-]{36})"'))
                WHERE c."GuestId" IS NULL
                    AND (c."Origin" = 8 OR c."ConsentSource" = 7)
                    AND profile."PrimaryGuestId" IS NULL
                    AND NOT EXISTS (SELECT 1 FROM "Guests" g WHERE g."OrgId" = c."OrgId" AND g."GuestCrmProfileId" = profile."Id")
                    AND profile."PropertyIdsJson" ~ '^\s*\[\s*"[0-9A-Fa-f-]{36}"\s*\]\s*$';
                """);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "GuestContactSources");
        }
    }
}
