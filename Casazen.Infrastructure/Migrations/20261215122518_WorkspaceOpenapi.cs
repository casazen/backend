using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    [DbContext(typeof(AppDbContext))]
    [Migration("20261215122518_WorkspaceOpenapi")]
    public partial class WorkspaceOpenapi : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "SupplierFreeInvoices",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    CreditForId = table.Column<Guid>(type: "uuid", nullable: true),
                    Number = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    Sequence = table.Column<int>(type: "integer", nullable: false),
                    IssueDate = table.Column<DateOnly>(type: "date", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CreatedBy = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Version = table.Column<Guid>(type: "uuid", nullable: false),
                    Status = table.Column<string>(type: "character varying(24)", maxLength: 24, nullable: false),
                    NextAttemptAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ProtectedData = table.Column<string>(type: "text", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SupplierFreeInvoices", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SupplierFreeInvoices_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateTable(
                name: "WorkspaceSdiConfigurations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<Guid>(type: "uuid", nullable: false),
                    Sandbox = table.Column<bool>(type: "boolean", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    PreservationExternal = table.Column<bool>(type: "boolean", nullable: false),
                    Token = table.Column<string>(type: "text", nullable: true),
                    CredentialVersion = table.Column<Guid>(type: "uuid", nullable: false),
                    VerifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    MonthlyDocuments = table.Column<int>(type: "integer", nullable: false),
                    TopUpDocuments = table.Column<int>(type: "integer", nullable: false),
                    MonthlyPrice = table.Column<decimal>(type: "numeric", nullable: false),
                    TopUpPrice = table.Column<decimal>(type: "numeric", nullable: false),
                    MonthlyPriceId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    TopUpPriceId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    SupplierBusinessDocuments = table.Column<int>(type: "integer", nullable: false),
                    SupplierProDocuments = table.Column<int>(type: "integer", nullable: false),
                    SupplierBusinessPrice = table.Column<decimal>(type: "numeric", nullable: false),
                    SupplierProPrice = table.Column<decimal>(type: "numeric", nullable: false),
                    SupplierBusinessPriceId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    SupplierProPriceId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    OperationCost = table.Column<decimal>(type: "numeric", nullable: false),
                    AnnualCost = table.Column<decimal>(type: "numeric", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkspaceSdiConfigurations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "WorkspaceSdiIssuers",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    IssuerProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sandbox = table.Column<bool>(type: "boolean", nullable: false),
                    VatHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CredentialVersion = table.Column<Guid>(type: "uuid", nullable: false),
                    GrantedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ActivatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ActivatedBy = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    RevokedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    RevokedBy = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkspaceSdiIssuers", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "WorkspaceSdiOperations",
                columns: table => new
                {
                    DocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    IssuerProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sandbox = table.Column<bool>(type: "boolean", nullable: false),
                    VatHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    XmlHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Status = table.Column<string>(type: "character varying(20)", maxLength: 20, nullable: false),
                    ProviderId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkspaceSdiOperations", x => x.DocumentId);
                });

            migrationBuilder.CreateTable(
                name: "WorkspaceSdiPurchases",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    IssuerProfileId = table.Column<Guid>(type: "uuid", nullable: false),
                    Sandbox = table.Column<bool>(type: "boolean", nullable: false),
                    VatHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Kind = table.Column<string>(type: "character varying(15)", maxLength: 15, nullable: false),
                    Plan = table.Column<string>(type: "character varying(15)", maxLength: 15, nullable: true),
                    PriceId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    CustomerId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    SessionId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    SubscriptionId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    PaymentIntentId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    Status = table.Column<string>(type: "character varying(32)", maxLength: 32, nullable: false),
                    UnitAmount = table.Column<long>(type: "bigint", nullable: false),
                    Documents = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    PaidAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CurrentPeriodEnd = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_WorkspaceSdiPurchases", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SupplierFreeInvoices_NextAttemptAt",
                table: "SupplierFreeInvoices",
                column: "NextAttemptAt");

            migrationBuilder.CreateIndex(
                name: "IX_SupplierFreeInvoices_OrgId_CreditForId",
                table: "SupplierFreeInvoices",
                columns: new[] { "OrgId", "CreditForId" });

            migrationBuilder.CreateIndex(
                name: "IX_SupplierFreeInvoices_OrgId_Number",
                table: "SupplierFreeInvoices",
                columns: new[] { "OrgId", "Number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceSdiConfigurations_Sandbox",
                table: "WorkspaceSdiConfigurations",
                column: "Sandbox",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceSdiIssuers_OrgId_IssuerProfileId_Sandbox",
                table: "WorkspaceSdiIssuers",
                columns: new[] { "OrgId", "IssuerProfileId", "Sandbox" },
                unique: true,
                filter: "\"RevokedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceSdiIssuers_Sandbox_VatHash",
                table: "WorkspaceSdiIssuers",
                columns: new[] { "Sandbox", "VatHash" },
                unique: true,
                filter: "\"RevokedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceSdiOperations_OrgId_Sandbox_VatHash_CreatedAt",
                table: "WorkspaceSdiOperations",
                columns: new[] { "OrgId", "Sandbox", "VatHash", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceSdiOperations_Sandbox_ProviderId",
                table: "WorkspaceSdiOperations",
                columns: new[] { "Sandbox", "ProviderId" },
                unique: true,
                filter: "\"ProviderId\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceSdiPurchases_OrgId_IssuerProfileId_Sandbox_Kind_St~",
                table: "WorkspaceSdiPurchases",
                columns: new[] { "OrgId", "IssuerProfileId", "Sandbox", "Kind", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceSdiPurchases_PaymentIntentId",
                table: "WorkspaceSdiPurchases",
                column: "PaymentIntentId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceSdiPurchases_SessionId",
                table: "WorkspaceSdiPurchases",
                column: "SessionId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_WorkspaceSdiPurchases_SubscriptionId",
                table: "WorkspaceSdiPurchases",
                column: "SubscriptionId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SupplierFreeInvoices");

            migrationBuilder.DropTable(
                name: "WorkspaceSdiConfigurations");

            migrationBuilder.DropTable(
                name: "WorkspaceSdiIssuers");

            migrationBuilder.DropTable(
                name: "WorkspaceSdiOperations");

            migrationBuilder.DropTable(
                name: "WorkspaceSdiPurchases");
        }
    }
}
