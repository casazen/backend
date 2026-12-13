using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Casazen.Infrastructure.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261213095000_FiscalDocumentPreservation")]
public sealed class FiscalDocumentPreservation : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>("SdiPreservationAttemptedAt", "FiscalDocuments", type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<DateTime>("SdiPreservationAttemptedAt", "PlatformInvoices", type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<string>("SdiPreservationReceipt", "FiscalDocuments", type: "character varying(200)", maxLength: 200, nullable: true);
        migrationBuilder.AddColumn<string>("SdiPreservationReceipt", "PlatformInvoices", type: "character varying(200)", maxLength: 200, nullable: true);
        migrationBuilder.AddColumn<DateTime>("SdiPreservedAt", "FiscalDocuments", type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<DateTime>("SdiPreservedAt", "PlatformInvoices", type: "timestamp with time zone", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("SdiPreservationAttemptedAt", "FiscalDocuments");
        migrationBuilder.DropColumn("SdiPreservationAttemptedAt", "PlatformInvoices");
        migrationBuilder.DropColumn("SdiPreservationReceipt", "FiscalDocuments");
        migrationBuilder.DropColumn("SdiPreservationReceipt", "PlatformInvoices");
        migrationBuilder.DropColumn("SdiPreservedAt", "FiscalDocuments");
        migrationBuilder.DropColumn("SdiPreservedAt", "PlatformInvoices");
    }
}
