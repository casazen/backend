using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Casazen.Infrastructure.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261213100000_AddAddonPurchaseJournal")]
public sealed class AddAddonPurchaseJournal : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE "AddonPurchaseJournal" (
            "Id" uuid PRIMARY KEY,
            "OrgId" uuid NOT NULL REFERENCES "Orgs" ("Id") ON DELETE RESTRICT,
            "Intent" text NOT NULL,
            "CreatedAt" timestamptz NOT NULL,
            "Restored" boolean NOT NULL DEFAULT false,
            "ResolvedAt" timestamptz NULL
        );
        CREATE UNIQUE INDEX "IX_AddonPurchaseJournal_PendingOrg"
            ON "AddonPurchaseJournal" ("OrgId") WHERE "ResolvedAt" IS NULL;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""DROP TABLE "AddonPurchaseJournal";""");
}
