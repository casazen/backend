using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class PlatformFiscalAutomation : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<string>(
                name: "StripeInvoiceId",
                table: "PlatformInvoices",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true,
                oldClrType: typeof(string),
                oldType: "character varying(255)",
                oldMaxLength: 255);

            migrationBuilder.AddColumn<DateTime>(
                name: "AssignedAt",
                table: "PlatformInvoices",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AssignedTo",
                table: "PlatformInvoices",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AutomationKind",
                table: "PlatformInvoices",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "CommissionAmount",
                table: "PlatformInvoices",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CommissionKey",
                table: "PlatformInvoices",
                type: "character varying(160)",
                maxLength: 160,
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "FiscalDate",
                table: "PlatformInvoices",
                type: "date",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "FiscalNumber",
                table: "PlatformInvoices",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "FiscalSequence",
                table: "PlatformInvoices",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RecipientSnapshot",
                table: "PlatformInvoices",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SourceSnapshot",
                table: "PlatformInvoices",
                type: "text",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "PlatformInvoiceAttempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    InvoiceId = table.Column<Guid>(type: "uuid", nullable: false),
                    IssuerProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    Revision = table.Column<int>(type: "integer", nullable: false),
                    InputJson = table.Column<string>(type: "text", nullable: false),
                    Xml = table.Column<string>(type: "text", nullable: false),
                    TransmissionId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    ErrorCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SubmittedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    OutcomeAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CorrectedBy = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PlatformInvoiceAttempts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PlatformInvoiceAttempts_PlatformInvoices_InvoiceId",
                        column: x => x.InvoiceId,
                        principalTable: "PlatformInvoices",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PlatformInvoiceAttempts_InvoiceId_Revision",
                table: "PlatformInvoiceAttempts",
                columns: new[] { "InvoiceId", "Revision" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PlatformInvoiceAttempts_TransmissionId",
                table: "PlatformInvoiceAttempts",
                column: "TransmissionId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PlatformInvoices_CommissionKey",
                table: "PlatformInvoices",
                column: "CommissionKey",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PlatformInvoices_FiscalNumber",
                table: "PlatformInvoices",
                column: "FiscalNumber",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.Sql("""DO $$ BEGIN IF EXISTS (SELECT 1 FROM "PlatformInvoices" WHERE "AutomationKind" IS NOT NULL) THEN RAISE EXCEPTION 'Archive fiscal records before rolling back platform invoice automation'; END IF; END $$;""");

            migrationBuilder.DropTable(
                name: "PlatformInvoiceAttempts");

            migrationBuilder.DropIndex(
                name: "IX_PlatformInvoices_CommissionKey",
                table: "PlatformInvoices");

            migrationBuilder.DropIndex(
                name: "IX_PlatformInvoices_FiscalNumber",
                table: "PlatformInvoices");

            migrationBuilder.DropColumn(
                name: "AssignedAt",
                table: "PlatformInvoices");

            migrationBuilder.DropColumn(
                name: "AssignedTo",
                table: "PlatformInvoices");

            migrationBuilder.DropColumn(
                name: "AutomationKind",
                table: "PlatformInvoices");

            migrationBuilder.DropColumn(
                name: "CommissionAmount",
                table: "PlatformInvoices");

            migrationBuilder.DropColumn(
                name: "CommissionKey",
                table: "PlatformInvoices");

            migrationBuilder.DropColumn(
                name: "FiscalDate",
                table: "PlatformInvoices");

            migrationBuilder.DropColumn(
                name: "FiscalNumber",
                table: "PlatformInvoices");

            migrationBuilder.DropColumn(
                name: "FiscalSequence",
                table: "PlatformInvoices");

            migrationBuilder.DropColumn(
                name: "RecipientSnapshot",
                table: "PlatformInvoices");

            migrationBuilder.DropColumn(
                name: "SourceSnapshot",
                table: "PlatformInvoices");

            migrationBuilder.AlterColumn<string>(
                name: "StripeInvoiceId",
                table: "PlatformInvoices",
                type: "character varying(255)",
                maxLength: 255,
                nullable: false,
                defaultValue: "",
                oldClrType: typeof(string),
                oldType: "character varying(255)",
                oldMaxLength: 255,
                oldNullable: true);
        }
    }
}
