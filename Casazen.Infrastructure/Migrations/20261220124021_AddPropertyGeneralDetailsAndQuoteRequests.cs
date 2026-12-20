using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddPropertyGeneralDetailsAndQuoteRequests : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ServiceRequests_Kind",
                table: "ServiceRequests");

            migrationBuilder.AddColumn<DateTime>(
                name: "ArchivedAt",
                table: "Properties",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "LateArrivalExtraId",
                table: "Properties",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<TimeOnly>(
                name: "LateArrivalUntil",
                table: "Properties",
                type: "time without time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "MinimumOccupancy",
                table: "Properties",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "RegionalCode",
                table: "Properties",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "StandardOccupancy",
                table: "Properties",
                type: "integer",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_ServiceRequests_Kind",
                table: "ServiceRequests",
                sql: "\"Kind\" = 0 OR (\"Kind\" = 1 AND \"RentalContext\" = 2) OR (\"Kind\" = 2 AND \"RentalContext\" = 0 AND \"ServiceListingId\" IS NULL)");

            migrationBuilder.CreateIndex(
                name: "IX_Properties_LateArrivalExtraId",
                table: "Properties",
                column: "LateArrivalExtraId");

            migrationBuilder.AddForeignKey(
                name: "FK_Properties_GuestHostExtras_LateArrivalExtraId",
                table: "Properties",
                column: "LateArrivalExtraId",
                principalTable: "GuestHostExtras",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_Properties_GuestHostExtras_LateArrivalExtraId",
                table: "Properties");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ServiceRequests_Kind",
                table: "ServiceRequests");

            migrationBuilder.DropIndex(
                name: "IX_Properties_LateArrivalExtraId",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "ArchivedAt",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "LateArrivalExtraId",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "LateArrivalUntil",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "MinimumOccupancy",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "RegionalCode",
                table: "Properties");

            migrationBuilder.DropColumn(
                name: "StandardOccupancy",
                table: "Properties");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ServiceRequests_Kind",
                table: "ServiceRequests",
                sql: "\"Kind\" = 0 OR (\"Kind\" = 1 AND \"RentalContext\" = 2)");
        }
    }
}
