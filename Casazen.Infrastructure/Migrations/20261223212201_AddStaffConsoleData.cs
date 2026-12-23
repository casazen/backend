using System;
using Microsoft.EntityFrameworkCore.Migrations;
using Npgsql.EntityFrameworkCore.PostgreSQL.Metadata;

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

            migrationBuilder.AddColumn<long>(
                name: "Number",
                table: "ServiceRequests",
                type: "bigint",
                nullable: false,
                defaultValue: 0L)
                .Annotation("Npgsql:ValueGenerationStrategy", NpgsqlValueGenerationStrategy.IdentityByDefaultColumn);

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

            migrationBuilder.CreateIndex(
                name: "IX_ServiceRequests_Number",
                table: "ServiceRequests",
                column: "Number",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_ServiceRequests_Number",
                table: "ServiceRequests");

            migrationBuilder.DropColumn(
                name: "TokenSetAt",
                table: "WorkspaceSdiConfigurations");

            migrationBuilder.DropColumn(
                name: "Number",
                table: "ServiceRequests");

            migrationBuilder.DropColumn(
                name: "CardDisputeDueBy",
                table: "ServiceRequestPayments");

            migrationBuilder.DropColumn(
                name: "ReadConfirmed",
                table: "SeoContentReviewEvents");
        }
    }
}
