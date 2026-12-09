using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    public partial class AddCommercialAddons2026 : Migration
    {
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "CommercialCatalog",
                table: "Orgs",
                type: "integer",
                nullable: false,
                defaultValue: 2);

            // A signup already stored keeps the offer it was written under, paid or not (DEC-GEN-89…92). An open Checkout
            // carries that selection's fingerprint and the prices of that offer; the current offer is the column default
            // for an org that has not chosen yet.
            migrationBuilder.Sql("""
                UPDATE "Orgs" SET "CommercialCatalog" = 1 WHERE "CommercialSignupJson" IS NOT NULL;

                CREATE TABLE "OrgAiCredits" (
                    "OrgId" uuid NOT NULL REFERENCES "Orgs" ("Id") ON DELETE CASCADE,
                    "Period" date NOT NULL,
                    "IncludedTokens" bigint NOT NULL CHECK ("IncludedTokens" >= 0),
                    "TopUpTokens" bigint NOT NULL DEFAULT 0 CHECK ("TopUpTokens" >= 0),
                    "UsedTokens" bigint NOT NULL DEFAULT 0 CHECK ("UsedTokens" >= 0),
                    "UpdatedAt" timestamptz NOT NULL,
                    PRIMARY KEY ("OrgId", "Period")
                );
                CREATE TABLE "OrgAiCreditTopUps" (
                    "CheckoutSessionId" text PRIMARY KEY,
                    "OrgId" uuid NOT NULL REFERENCES "Orgs" ("Id") ON DELETE CASCADE,
                    "Period" date NOT NULL,
                    "Tokens" bigint NOT NULL CHECK ("Tokens" > 0),
                    "CreatedAt" timestamptz NOT NULL
                );
                CREATE INDEX "IX_OrgAiCreditTopUps_Org" ON "OrgAiCreditTopUps" ("OrgId", "Period");
                CREATE TABLE "SdiSends" (
                    "DocumentId" uuid PRIMARY KEY,
                    "OrgId" uuid NOT NULL REFERENCES "Orgs" ("Id") ON DELETE CASCADE,
                    "Period" date NOT NULL,
                    "SentAt" timestamptz NOT NULL
                );
                CREATE INDEX "IX_SdiSends_OrgPeriod" ON "SdiSends" ("OrgId", "Period");
                CREATE INDEX "IX_SdiSends_Period" ON "SdiSends" ("Period");
                CREATE TABLE "SdiExcessReports" (
                    "OrgId" uuid NOT NULL REFERENCES "Orgs" ("Id") ON DELETE CASCADE,
                    "Period" date NOT NULL,
                    "ReportedExcess" integer NOT NULL,
                    "ReportedAt" timestamptz NOT NULL,
                    PRIMARY KEY ("OrgId", "Period")
                );
                """);
        }

        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""
                DROP TABLE "SdiExcessReports";
                DROP TABLE "SdiSends";
                DROP TABLE "OrgAiCreditTopUps";
                DROP TABLE "OrgAiCredits";
                """);
            migrationBuilder.DropColumn(
                name: "CommercialCatalog",
                table: "Orgs");
        }
    }
}
