using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddTouristTaxHostRefund : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<decimal>(
                name: "ReturnedAmount",
                table: "StayTouristTaxes",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReturnedAt",
                table: "StayTouristTaxes",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReturnedByUserId",
                table: "StayTouristTaxes",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReturnedMethod",
                table: "StayTouristTaxes",
                type: "integer",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_StayTouristTaxes_ReturnedNotNegative",
                table: "StayTouristTaxes",
                sql: "\"ReturnedAmount\" >= 0");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_StayTouristTaxes_ReturnedNotNegative",
                table: "StayTouristTaxes");

            migrationBuilder.DropColumn(
                name: "ReturnedAmount",
                table: "StayTouristTaxes");

            migrationBuilder.DropColumn(
                name: "ReturnedAt",
                table: "StayTouristTaxes");

            migrationBuilder.DropColumn(
                name: "ReturnedByUserId",
                table: "StayTouristTaxes");

            migrationBuilder.DropColumn(
                name: "ReturnedMethod",
                table: "StayTouristTaxes");
        }
    }
}
