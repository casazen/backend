using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ExtendOwnerSettlementPolicies : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AlterColumn<decimal>(
                name: "StayVatPercent",
                table: "PropertySettlementRules",
                type: "numeric(8,4)",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric(5,2)",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "ManagerPercent",
                table: "PropertySettlementRules",
                type: "numeric(8,4)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(7,3)");

            migrationBuilder.AlterColumn<decimal>(
                name: "ChannelCommissionVatPercent",
                table: "PropertySettlementRules",
                type: "numeric(8,4)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(5,2)");

            migrationBuilder.AddColumn<bool>(
                name: "ApplyDocumentRouting",
                table: "PropertySettlementRules",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<int>(
                name: "MaxNights",
                table: "PropertySettlementRules",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "MaximumFee",
                table: "PropertySettlementRules",
                type: "numeric(18,2)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MinNights",
                table: "PropertySettlementRules",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "MinimumFee",
                table: "PropertySettlementRules",
                type: "numeric(18,2)",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "Priority",
                table: "PropertySettlementRules",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "SortOrder",
                table: "PropertySettlementRules",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AlterColumn<decimal>(
                name: "Percent",
                table: "PropertyChannelCommissions",
                type: "numeric(8,4)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(5,2)");

            migrationBuilder.AlterColumn<decimal>(
                name: "VatPercent",
                table: "PropertyBookingRevenueItems",
                type: "numeric(8,4)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(5,2)");

            migrationBuilder.AlterColumn<decimal>(
                name: "VatPercent",
                table: "OwnerPercentCharges",
                type: "numeric(8,4)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(5,2)");

            migrationBuilder.AlterColumn<decimal>(
                name: "Percent",
                table: "OwnerPercentCharges",
                type: "numeric(8,4)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(7,3)");

            migrationBuilder.AddColumn<int>(
                name: "Basis",
                table: "OwnerPercentCharges",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<int>(
                name: "RoutedServices",
                table: "FiscalDocuments",
                type: "integer",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ApplyDocumentRouting",
                table: "PropertySettlementRules");

            migrationBuilder.DropColumn(
                name: "MaxNights",
                table: "PropertySettlementRules");

            migrationBuilder.DropColumn(
                name: "MaximumFee",
                table: "PropertySettlementRules");

            migrationBuilder.DropColumn(
                name: "MinNights",
                table: "PropertySettlementRules");

            migrationBuilder.DropColumn(
                name: "MinimumFee",
                table: "PropertySettlementRules");

            migrationBuilder.DropColumn(
                name: "Priority",
                table: "PropertySettlementRules");

            migrationBuilder.DropColumn(
                name: "SortOrder",
                table: "PropertySettlementRules");

            migrationBuilder.DropColumn(
                name: "Basis",
                table: "OwnerPercentCharges");

            migrationBuilder.DropColumn(
                name: "RoutedServices",
                table: "FiscalDocuments");

            migrationBuilder.AlterColumn<decimal>(
                name: "StayVatPercent",
                table: "PropertySettlementRules",
                type: "numeric(5,2)",
                nullable: true,
                oldClrType: typeof(decimal),
                oldType: "numeric(8,4)",
                oldNullable: true);

            migrationBuilder.AlterColumn<decimal>(
                name: "ManagerPercent",
                table: "PropertySettlementRules",
                type: "numeric(7,3)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(8,4)");

            migrationBuilder.AlterColumn<decimal>(
                name: "ChannelCommissionVatPercent",
                table: "PropertySettlementRules",
                type: "numeric(5,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(8,4)");

            migrationBuilder.AlterColumn<decimal>(
                name: "Percent",
                table: "PropertyChannelCommissions",
                type: "numeric(5,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(8,4)");

            migrationBuilder.AlterColumn<decimal>(
                name: "VatPercent",
                table: "PropertyBookingRevenueItems",
                type: "numeric(5,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(8,4)");

            migrationBuilder.AlterColumn<decimal>(
                name: "VatPercent",
                table: "OwnerPercentCharges",
                type: "numeric(5,2)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(8,4)");

            migrationBuilder.AlterColumn<decimal>(
                name: "Percent",
                table: "OwnerPercentCharges",
                type: "numeric(7,3)",
                nullable: false,
                oldClrType: typeof(decimal),
                oldType: "numeric(8,4)");
        }
    }
}
