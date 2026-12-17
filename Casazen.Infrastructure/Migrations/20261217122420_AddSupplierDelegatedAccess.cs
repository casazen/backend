using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSupplierDelegatedAccess : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "DelegatedAccessChangedAt",
                table: "TrustedSuppliers",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "DelegatedAccessEnabled",
                table: "TrustedSuppliers",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<bool>(
                name: "DelegatedAccessRequested",
                table: "SupplierInviteRecords",
                type: "boolean",
                nullable: false,
                defaultValue: false);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "DelegatedAccessChangedAt",
                table: "TrustedSuppliers");

            migrationBuilder.DropColumn(
                name: "DelegatedAccessEnabled",
                table: "TrustedSuppliers");

            migrationBuilder.DropColumn(
                name: "DelegatedAccessRequested",
                table: "SupplierInviteRecords");
        }
    }
}
