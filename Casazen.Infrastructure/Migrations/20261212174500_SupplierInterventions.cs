using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Casazen.Infrastructure.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261212174500_SupplierInterventions")]
public sealed class SupplierInterventions : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>("PrepaidAtAcceptance", "ServiceRequestPayments", type: "boolean", nullable: false, defaultValue: false);
        migrationBuilder.AddColumn<int>("Capacity", "SupplierWorkingHours", type: "integer", nullable: true);
        migrationBuilder.AddCheckConstraint("CK_SupplierWorkingHours_Capacity", "SupplierWorkingHours",
            "\"Capacity\" BETWEEN 1 AND 10");
        migrationBuilder.AddColumn<string>("IcalExportTokenHash", "SupplierProfiles",
            type: "character varying(64)", maxLength: 64, nullable: true);
        migrationBuilder.CreateIndex("IX_SupplierProfiles_IcalExportTokenHash", "SupplierProfiles", "IcalExportTokenHash", unique: true);
        migrationBuilder.AddColumn<string>("BillingJson", "ServiceRequestPayments", type: "jsonb", nullable: true);
        migrationBuilder.AddColumn<DateTime>("BillingNextAttemptAt", "ServiceRequestPayments",
            type: "timestamp with time zone", nullable: true);
        migrationBuilder.CreateIndex("IX_ServiceRequestPayments_BillingNextAttemptAt", "ServiceRequestPayments",
            "BillingNextAttemptAt", filter: "\"BillingNextAttemptAt\" IS NOT NULL");
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("PrepaidAtAcceptance", "ServiceRequestPayments");
        migrationBuilder.DropIndex("IX_ServiceRequestPayments_BillingNextAttemptAt", "ServiceRequestPayments");
        migrationBuilder.DropColumn("BillingNextAttemptAt", "ServiceRequestPayments");
        migrationBuilder.DropColumn("BillingJson", "ServiceRequestPayments");
        migrationBuilder.DropIndex("IX_SupplierProfiles_IcalExportTokenHash", "SupplierProfiles");
        migrationBuilder.DropColumn("IcalExportTokenHash", "SupplierProfiles");
        migrationBuilder.DropCheckConstraint("CK_SupplierWorkingHours_Capacity", "SupplierWorkingHours");
        migrationBuilder.DropColumn("Capacity", "SupplierWorkingHours");
    }
}
