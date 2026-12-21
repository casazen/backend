using System;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    [DbContext(typeof(AppDbContext))]
    [Migration("20261215151433_PlatformOpenapiStorage")]
    public partial class PlatformOpenapiStorage : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "SdiFileName",
                table: "PlatformInvoiceAttempts",
                type: "character varying(128)",
                maxLength: 128,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SdiId",
                table: "PlatformInvoiceAttempts",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StorageError",
                table: "PlatformInvoiceAttempts",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StorageId",
                table: "PlatformInvoiceAttempts",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StorageReference",
                table: "PlatformInvoiceAttempts",
                type: "character varying(200)",
                maxLength: 200,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "StorageStartedAt",
                table: "PlatformInvoiceAttempts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StorageState",
                table: "PlatformInvoiceAttempts",
                type: "character varying(24)",
                maxLength: 24,
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "StoredAt",
                table: "PlatformInvoiceAttempts",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "StorageCheck",
                table: "PlatformBillingConfigurations",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<DateOnly>(
                name: "StoragePaidUntil",
                table: "PlatformBillingConfigurations",
                type: "date",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_PlatformInvoiceAttempts_StorageId",
                table: "PlatformInvoiceAttempts",
                column: "StorageId",
                unique: true,
                filter: "\"StorageId\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropIndex(
                name: "IX_PlatformInvoiceAttempts_StorageId",
                table: "PlatformInvoiceAttempts");

            migrationBuilder.DropColumn(
                name: "SdiFileName",
                table: "PlatformInvoiceAttempts");

            migrationBuilder.DropColumn(
                name: "SdiId",
                table: "PlatformInvoiceAttempts");

            migrationBuilder.DropColumn(
                name: "StorageError",
                table: "PlatformInvoiceAttempts");

            migrationBuilder.DropColumn(
                name: "StorageId",
                table: "PlatformInvoiceAttempts");

            migrationBuilder.DropColumn(
                name: "StorageReference",
                table: "PlatformInvoiceAttempts");

            migrationBuilder.DropColumn(
                name: "StorageStartedAt",
                table: "PlatformInvoiceAttempts");

            migrationBuilder.DropColumn(
                name: "StorageState",
                table: "PlatformInvoiceAttempts");

            migrationBuilder.DropColumn(
                name: "StoredAt",
                table: "PlatformInvoiceAttempts");

            migrationBuilder.DropColumn(
                name: "StorageCheck",
                table: "PlatformBillingConfigurations");

            migrationBuilder.DropColumn(
                name: "StoragePaidUntil",
                table: "PlatformBillingConfigurations");
        }
    }
}
