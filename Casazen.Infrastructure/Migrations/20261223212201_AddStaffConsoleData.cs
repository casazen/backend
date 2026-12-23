using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddStaffConsoleData : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "TokenSetAt",
                table: "WorkspaceSdiConfigurations",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "CardDisputeDueBy",
                table: "ServiceRequestPayments",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "ReadConfirmed",
                table: "SeoContentReviewEvents",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "TokenSetAt",
                table: "WorkspaceSdiConfigurations");

            migrationBuilder.DropColumn(
                name: "CardDisputeDueBy",
                table: "ServiceRequestPayments");

            migrationBuilder.DropColumn(
                name: "ReadConfirmed",
                table: "SeoContentReviewEvents");
        }
    }
}
