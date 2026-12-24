using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSupplierRating : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "HostRatedAt",
                table: "ServiceRequests",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "HostRating",
                table: "ServiceRequests",
                type: "integer",
                nullable: true);

            migrationBuilder.AddCheckConstraint(
                name: "CK_ServiceRequests_HostRating",
                table: "ServiceRequests",
                sql: "(\"HostRating\" IS NULL AND \"HostRatedAt\" IS NULL) OR (\"HostRating\" IS NOT NULL AND \"HostRating\" BETWEEN 1 AND 5 AND \"HostRatedAt\" IS NOT NULL)");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropCheckConstraint(
                name: "CK_ServiceRequests_HostRating",
                table: "ServiceRequests");

            migrationBuilder.DropColumn(
                name: "HostRatedAt",
                table: "ServiceRequests");

            migrationBuilder.DropColumn(
                name: "HostRating",
                table: "ServiceRequests");
        }
    }
}
