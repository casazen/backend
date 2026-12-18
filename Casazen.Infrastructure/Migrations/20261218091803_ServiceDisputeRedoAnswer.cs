using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ServiceDisputeRedoAnswer : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "RedoAnswer",
                table: "ServicePaymentDisputes",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "RedoAnsweredAt",
                table: "ServicePaymentDisputes",
                type: "timestamp with time zone",
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "RedoAnswer",
                table: "ServicePaymentDisputes");

            migrationBuilder.DropColumn(
                name: "RedoAnsweredAt",
                table: "ServicePaymentDisputes");
        }
    }
}
