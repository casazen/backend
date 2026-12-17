using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Casazen.Infrastructure.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261217100000_SupplierCleaningCurrencies")]
public sealed class SupplierCleaningCurrencies : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("""
            ALTER TABLE "SupplierProfiles" ADD COLUMN IF NOT EXISTS "AcceptsEurAndChfCleaning" boolean NOT NULL DEFAULT false;
            """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.DropColumn("AcceptsEurAndChfCleaning", "SupplierProfiles");
}
