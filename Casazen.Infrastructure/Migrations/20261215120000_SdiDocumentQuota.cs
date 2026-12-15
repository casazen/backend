using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Casazen.Infrastructure.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261215120000_SdiDocumentQuota")]
public sealed class AddSdiDocumentQuota : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>("CommercialVatAllowance", "Orgs", type: "integer", nullable: false, defaultValue: 0);
        migrationBuilder.Sql("""
            CREATE TABLE "SdiQuotaEntries" (
                "Sequence" bigint GENERATED ALWAYS AS IDENTITY PRIMARY KEY,
                "OrgId" uuid NOT NULL REFERENCES "Orgs" ("Id") ON DELETE CASCADE,
                "Period" date NOT NULL,
                "VatKey" varchar(64) NOT NULL,
                "Kind" varchar(10) NOT NULL CHECK ("Kind" IN ('send', 'receive', 'topup')),
                "Reference" varchar(255) NOT NULL,
                "Documents" integer NOT NULL CHECK ("Documents" > 0),
                UNIQUE ("Kind", "Reference")
            );
            CREATE INDEX "IX_SdiQuotaEntries_Org_Period_Vat"
                ON "SdiQuotaEntries" ("OrgId", "Period", "VatKey");
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropTable("SdiQuotaEntries");
        migrationBuilder.DropColumn("CommercialVatAllowance", "Orgs");
    }
}
