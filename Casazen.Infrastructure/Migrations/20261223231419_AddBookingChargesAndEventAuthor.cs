using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddBookingChargesAndEventAuthor : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "ActorUserId",
                table: "OutboxEvents",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AddedByUserId",
                table: "GuestHostExtraOrders",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "CollectedWith",
                table: "GuestHostExtraOrders",
                type: "character varying(20)",
                maxLength: 20,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "ProviderAvailableOn",
                table: "GuestHostExtraOrders",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ProviderFeeFetchAttempts",
                table: "GuestHostExtraOrders",
                type: "integer",
                nullable: false,
                defaultValue: 0);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "ActorUserId",
                table: "OutboxEvents");

            migrationBuilder.DropColumn(
                name: "AddedByUserId",
                table: "GuestHostExtraOrders");

            migrationBuilder.DropColumn(
                name: "CollectedWith",
                table: "GuestHostExtraOrders");

            migrationBuilder.DropColumn(
                name: "ProviderAvailableOn",
                table: "GuestHostExtraOrders");

            migrationBuilder.DropColumn(
                name: "ProviderFeeFetchAttempts",
                table: "GuestHostExtraOrders");
        }
    }
}
