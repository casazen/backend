using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Casazen.Infrastructure.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261215111900_StaffInvoiceIssuance")]
public sealed class StaffInvoiceIssuance : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>("ApprovedAt", "PlatformInvoices", type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<string>("ApprovedBy", "PlatformInvoices", type: "character varying(255)", maxLength: 255, nullable: true);
        migrationBuilder.AddColumn<bool>("ApprovedSandbox", "PlatformInvoices", type: "boolean", nullable: true);
        migrationBuilder.AddColumn<Guid>("CreditForId", "PlatformInvoices", type: "uuid", nullable: true);
        migrationBuilder.AddColumn<string>("DispatchState", "PlatformInvoices", type: "character varying(32)", maxLength: 32, nullable: true);
        migrationBuilder.AddColumn<string>("DraftJson", "PlatformInvoices", type: "text", nullable: true);
        migrationBuilder.AddColumn<DateTime>("DraftUpdatedAt", "PlatformInvoices", type: "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<string>("DraftUpdatedBy", "PlatformInvoices", type: "character varying(255)", maxLength: 255, nullable: true);
        migrationBuilder.AddColumn<Guid>("DraftVersion", "PlatformInvoices", type: "uuid", nullable: false, defaultValue: Guid.Empty);
        migrationBuilder.AddColumn<string>("EventHistory", "PlatformInvoices", type: "text", nullable: true);
        migrationBuilder.AddColumn<string>("PreservationRecordedBy", "PlatformInvoices", type: "character varying(255)", maxLength: 255, nullable: true);
        migrationBuilder.AddColumn<byte[]>("Receipt", "PlatformInvoices", type: "bytea", nullable: true);
        migrationBuilder.AddColumn<string>("ReceiptMimeType", "PlatformInvoices", type: "character varying(64)", maxLength: 64, nullable: true);
        migrationBuilder.AddColumn<byte[]>("OutcomeReport", "PlatformInvoiceAttempts", type: "bytea", nullable: true);
        migrationBuilder.AddColumn<string>("TransmittedXml", "PlatformInvoiceAttempts", type: "text", nullable: true);
        migrationBuilder.AddColumn<string>("XmlHash", "PlatformInvoiceAttempts", type: "character varying(64)", maxLength: 64, nullable: true);
        migrationBuilder.CreateTable(
            name: "PlatformBillingConfigurations",
            columns: table => new
            {
                Id = table.Column<Guid>(type: "uuid", nullable: false),
                CheckedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                Data = table.Column<string>(type: "text", nullable: false),
                LastCheck = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                OpenapiToken = table.Column<string>(type: "text", nullable: true),
                Sandbox = table.Column<bool>(type: "boolean", nullable: false),
                UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                UpdatedBy = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                Version = table.Column<Guid>(type: "uuid", nullable: false),
            },
            constraints: table => table.PrimaryKey("PK_PlatformBillingConfigurations", x => x.Id));

        migrationBuilder.CreateIndex("IX_PlatformInvoices_CreditForId", "PlatformInvoices", "CreditForId");
        migrationBuilder.AddForeignKey("FK_PlatformInvoices_PlatformInvoices_CreditForId",
            "PlatformInvoices", "CreditForId", "PlatformInvoices", principalColumn: "Id", onDelete: ReferentialAction.Restrict);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropForeignKey("FK_PlatformInvoices_PlatformInvoices_CreditForId", "PlatformInvoices");
        migrationBuilder.DropIndex("IX_PlatformInvoices_CreditForId", "PlatformInvoices");
        migrationBuilder.DropTable("PlatformBillingConfigurations");
        migrationBuilder.DropColumn("ApprovedAt", "PlatformInvoices");
        migrationBuilder.DropColumn("ApprovedBy", "PlatformInvoices");
        migrationBuilder.DropColumn("ApprovedSandbox", "PlatformInvoices");
        migrationBuilder.DropColumn("CreditForId", "PlatformInvoices");
        migrationBuilder.DropColumn("DispatchState", "PlatformInvoices");
        migrationBuilder.DropColumn("DraftJson", "PlatformInvoices");
        migrationBuilder.DropColumn("DraftUpdatedAt", "PlatformInvoices");
        migrationBuilder.DropColumn("DraftUpdatedBy", "PlatformInvoices");
        migrationBuilder.DropColumn("DraftVersion", "PlatformInvoices");
        migrationBuilder.DropColumn("EventHistory", "PlatformInvoices");
        migrationBuilder.DropColumn("PreservationRecordedBy", "PlatformInvoices");
        migrationBuilder.DropColumn("Receipt", "PlatformInvoices");
        migrationBuilder.DropColumn("ReceiptMimeType", "PlatformInvoices");
        migrationBuilder.DropColumn("OutcomeReport", "PlatformInvoiceAttempts");
        migrationBuilder.DropColumn("TransmittedXml", "PlatformInvoiceAttempts");
        migrationBuilder.DropColumn("XmlHash", "PlatformInvoiceAttempts");
    }
}
