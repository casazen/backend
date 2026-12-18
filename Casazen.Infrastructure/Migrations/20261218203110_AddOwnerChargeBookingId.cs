using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddOwnerChargeBookingId : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "BookingId",
                table: "OwnerCharges",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_OwnerCharges_BookingId",
                table: "OwnerCharges",
                column: "BookingId");

            migrationBuilder.CreateIndex(
                name: "IX_OwnerCharges_OrgId_BookingId",
                table: "OwnerCharges",
                columns: new[] { "OrgId", "BookingId" },
                filter: "\"BookingId\" IS NOT NULL");

            migrationBuilder.AddForeignKey(
                name: "FK_OwnerCharges_Bookings_BookingId",
                table: "OwnerCharges",
                column: "BookingId",
                principalTable: "Bookings",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_OwnerCharges_Bookings_BookingId",
                table: "OwnerCharges");

            migrationBuilder.DropIndex(
                name: "IX_OwnerCharges_BookingId",
                table: "OwnerCharges");

            migrationBuilder.DropIndex(
                name: "IX_OwnerCharges_OrgId_BookingId",
                table: "OwnerCharges");

            migrationBuilder.DropColumn(
                name: "BookingId",
                table: "OwnerCharges");
        }
    }
}
