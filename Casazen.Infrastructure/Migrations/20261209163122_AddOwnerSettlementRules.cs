using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOwnerSettlementRules : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "UIX_OrgFiscalIssuerProfiles_OrgId",
                table: "OrgFiscalIssuerProfiles");

            migrationBuilder.AddColumn<Guid>(
                name: "InvoiceIssuerProfileId",
                table: "PropertyOwners",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SlipIssuerProfileId",
                table: "PropertyOwners",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "SlipIssuerProfileId",
                table: "OwnerPayouts",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SlipNumber",
                table: "OwnerPayouts",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "WithholdingBaseOriginalAmount",
                table: "OwnerLedgerEntries",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "VatPercent",
                table: "OwnerCharges",
                type: "numeric(5,2)",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Bic",
                table: "OrgFiscalIssuerProfiles",
                type: "character varying(11)",
                maxLength: 11,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsAdditionalEntity",
                table: "OrgFiscalIssuerProfiles",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "LogoUrl",
                table: "OrgFiscalIssuerProfiles",
                type: "character varying(500)",
                maxLength: 500,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "OwnerInvoiceNumberDigits",
                table: "OrgFiscalIssuerProfiles",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "OwnerInvoiceSeriesPlacement",
                table: "OrgFiscalIssuerProfiles",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "OwnerPercentCharges",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    Description = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    Percent = table.Column<decimal>(type: "numeric(7,3)", nullable: false),
                    OnStay = table.Column<bool>(type: "boolean", nullable: false),
                    OnCommissions = table.Column<bool>(type: "boolean", nullable: false),
                    OnCleaning = table.Column<bool>(type: "boolean", nullable: false),
                    VatPercent = table.Column<decimal>(type: "numeric(5,2)", nullable: false),
                    PercentIncludesVat = table.Column<bool>(type: "boolean", nullable: false),
                    AmountPerBooking = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    Account = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: true),
                    Channels = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    DateReference = table.Column<int>(type: "integer", nullable: false),
                    ValidFrom = table.Column<DateOnly>(type: "date", nullable: false),
                    ValidTo = table.Column<DateOnly>(type: "date", nullable: true),
                    SortOrder = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OwnerPercentCharges", x => x.Id);
                    table.CheckConstraint("CK_OwnerPercentCharges_Percent", "\"Percent\" >= 0 AND \"Percent\" <= 100");
                    table.CheckConstraint("CK_OwnerPercentCharges_Validity", "\"ValidTo\" IS NULL OR \"ValidTo\" >= \"ValidFrom\"");
                    table.ForeignKey(
                        name: "FK_OwnerPercentCharges_Properties_PropertyId",
                        column: x => x.PropertyId,
                        principalTable: "Properties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PropertyBookingRevenueItems",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(100)", maxLength: 100, nullable: false),
                    Amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    VatPercent = table.Column<decimal>(type: "numeric(5,2)", nullable: false),
                    Frequency = table.Column<int>(type: "integer", nullable: false),
                    GuestBasis = table.Column<int>(type: "integer", nullable: false),
                    IncludeIn = table.Column<int>(type: "integer", nullable: false),
                    WithholdingTreatment = table.Column<int>(type: "integer", nullable: false),
                    IncludeInManagerPercent = table.Column<bool>(type: "boolean", nullable: false),
                    Channels = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    DateReference = table.Column<int>(type: "integer", nullable: false),
                    ValidFrom = table.Column<DateOnly>(type: "date", nullable: false),
                    ValidTo = table.Column<DateOnly>(type: "date", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PropertyBookingRevenueItems", x => x.Id);
                    table.CheckConstraint("CK_PropertyBookingRevenueItems_Amount", "\"Amount\" >= 0");
                    table.CheckConstraint("CK_PropertyBookingRevenueItems_Validity", "\"ValidTo\" IS NULL OR \"ValidTo\" >= \"ValidFrom\"");
                    table.ForeignKey(
                        name: "FK_PropertyBookingRevenueItems_Properties_PropertyId",
                        column: x => x.PropertyId,
                        principalTable: "Properties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PropertyChannelCommissions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    Channel = table.Column<int>(type: "integer", nullable: false),
                    Percent = table.Column<decimal>(type: "numeric(5,2)", nullable: false),
                    ValidFrom = table.Column<DateOnly>(type: "date", nullable: false),
                    ValidTo = table.Column<DateOnly>(type: "date", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PropertyChannelCommissions", x => x.Id);
                    table.CheckConstraint("CK_PropertyChannelCommissions_Percent", "\"Percent\" >= 0 AND \"Percent\" <= 100");
                    table.CheckConstraint("CK_PropertyChannelCommissions_Validity", "\"ValidTo\" IS NULL OR \"ValidTo\" >= \"ValidFrom\"");
                    table.ForeignKey(
                        name: "FK_PropertyChannelCommissions_Properties_PropertyId",
                        column: x => x.PropertyId,
                        principalTable: "Properties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PropertySettlementRules",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    Channels = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    ValidFrom = table.Column<DateOnly>(type: "date", nullable: false),
                    ValidTo = table.Column<DateOnly>(type: "date", nullable: true),
                    DateReference = table.Column<int>(type: "integer", nullable: false),
                    ManagerPercent = table.Column<decimal>(type: "numeric(7,3)", nullable: false),
                    PercentBase = table.Column<int>(type: "integer", nullable: false),
                    DeductChannelCommission = table.Column<bool>(type: "boolean", nullable: false),
                    DeductVat = table.Column<bool>(type: "boolean", nullable: false),
                    StayVatPercent = table.Column<decimal>(type: "numeric(5,2)", nullable: true),
                    CommissionsBorneBy = table.Column<int>(type: "integer", nullable: false),
                    WithholdingOnCommissions = table.Column<int>(type: "integer", nullable: false),
                    CedolareSecca = table.Column<bool>(type: "boolean", nullable: false),
                    SplitFeesInReceipt = table.Column<bool>(type: "boolean", nullable: false),
                    CleaningIn = table.Column<int>(type: "integer", nullable: false),
                    ExtrasIn = table.Column<int>(type: "integer", nullable: false),
                    TouristTaxIn = table.Column<int>(type: "integer", nullable: false),
                    CommissionsIn = table.Column<int>(type: "integer", nullable: false),
                    ChannelCommissionVatPercent = table.Column<decimal>(type: "numeric(5,2)", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedByUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PropertySettlementRules", x => x.Id);
                    table.CheckConstraint("CK_PropertySettlementRules_Percent", "\"ManagerPercent\" >= 0 AND \"ManagerPercent\" <= 100");
                    table.CheckConstraint("CK_PropertySettlementRules_Validity", "\"ValidTo\" IS NULL OR \"ValidTo\" >= \"ValidFrom\"");
                    table.ForeignKey(
                        name: "FK_PropertySettlementRules_Properties_PropertyId",
                        column: x => x.PropertyId,
                        principalTable: "Properties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "UIX_OrgFiscalIssuerProfiles_OrgId",
                table: "OrgFiscalIssuerProfiles",
                column: "OrgId",
                unique: true,
                filter: "\"PropertyOwnerId\" IS NULL AND NOT \"IsAdditionalEntity\"");

            migrationBuilder.CreateIndex(
                name: "IX_OwnerPercentCharges_OrgId_PropertyId",
                table: "OwnerPercentCharges",
                columns: new[] { "OrgId", "PropertyId" });

            migrationBuilder.CreateIndex(
                name: "IX_OwnerPercentCharges_PropertyId",
                table: "OwnerPercentCharges",
                column: "PropertyId");

            migrationBuilder.CreateIndex(
                name: "IX_PropertyBookingRevenueItems_OrgId_PropertyId",
                table: "PropertyBookingRevenueItems",
                columns: new[] { "OrgId", "PropertyId" });

            migrationBuilder.CreateIndex(
                name: "IX_PropertyBookingRevenueItems_PropertyId",
                table: "PropertyBookingRevenueItems",
                column: "PropertyId");

            migrationBuilder.CreateIndex(
                name: "IX_PropertyChannelCommissions_OrgId_PropertyId_Channel_ValidFr~",
                table: "PropertyChannelCommissions",
                columns: new[] { "OrgId", "PropertyId", "Channel", "ValidFrom" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_PropertyChannelCommissions_PropertyId",
                table: "PropertyChannelCommissions",
                column: "PropertyId");

            migrationBuilder.CreateIndex(
                name: "IX_PropertySettlementRules_OrgId_PropertyId",
                table: "PropertySettlementRules",
                columns: new[] { "OrgId", "PropertyId" });

            migrationBuilder.CreateIndex(
                name: "IX_PropertySettlementRules_PropertyId",
                table: "PropertySettlementRules",
                column: "PropertyId");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OwnerPercentCharges");

            migrationBuilder.DropTable(
                name: "PropertyBookingRevenueItems");

            migrationBuilder.DropTable(
                name: "PropertyChannelCommissions");

            migrationBuilder.DropTable(
                name: "PropertySettlementRules");

            migrationBuilder.DropIndex(
                name: "UIX_OrgFiscalIssuerProfiles_OrgId",
                table: "OrgFiscalIssuerProfiles");

            migrationBuilder.DropColumn(
                name: "InvoiceIssuerProfileId",
                table: "PropertyOwners");

            migrationBuilder.DropColumn(
                name: "SlipIssuerProfileId",
                table: "PropertyOwners");

            migrationBuilder.DropColumn(
                name: "SlipIssuerProfileId",
                table: "OwnerPayouts");

            migrationBuilder.DropColumn(
                name: "SlipNumber",
                table: "OwnerPayouts");

            migrationBuilder.DropColumn(
                name: "WithholdingBaseOriginalAmount",
                table: "OwnerLedgerEntries");

            migrationBuilder.DropColumn(
                name: "VatPercent",
                table: "OwnerCharges");

            migrationBuilder.DropColumn(
                name: "Bic",
                table: "OrgFiscalIssuerProfiles");

            migrationBuilder.DropColumn(
                name: "IsAdditionalEntity",
                table: "OrgFiscalIssuerProfiles");

            migrationBuilder.DropColumn(
                name: "LogoUrl",
                table: "OrgFiscalIssuerProfiles");

            migrationBuilder.DropColumn(
                name: "OwnerInvoiceNumberDigits",
                table: "OrgFiscalIssuerProfiles");

            migrationBuilder.DropColumn(
                name: "OwnerInvoiceSeriesPlacement",
                table: "OrgFiscalIssuerProfiles");

            migrationBuilder.CreateIndex(
                name: "UIX_OrgFiscalIssuerProfiles_OrgId",
                table: "OrgFiscalIssuerProfiles",
                column: "OrgId",
                unique: true,
                filter: "\"PropertyOwnerId\" IS NULL");
        }
    }
}
