using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class ServiceDisputeEvidenceAndAi : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "AiAppliesAt",
                table: "ServicePaymentDisputes",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<DateTime>(
                name: "AiAssessedAt",
                table: "ServicePaymentDisputes",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AiConfidence",
                table: "ServicePaymentDisputes",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AiHold",
                table: "ServicePaymentDisputes",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AiOutcome",
                table: "ServicePaymentDisputes",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AiReadJson",
                table: "ServicePaymentDisputes",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "AiReasonsEncrypted",
                table: "ServicePaymentDisputes",
                type: "text",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "AiRefundCents",
                table: "ServicePaymentDisputes",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "CustomerAsk",
                table: "ServicePaymentDisputes",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "DecidedByAi",
                table: "ServicePaymentDisputes",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "EvidenceJson",
                table: "ServicePaymentDisputes",
                type: "text",
                nullable: false,
                defaultValue: "[]");

            migrationBuilder.AddColumn<DateTime>(
                name: "HumanReviewRequestedAt",
                table: "ServicePaymentDisputes",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "HumanReviewRequestedBy",
                table: "ServicePaymentDisputes",
                type: "integer",
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "SupplierOffer",
                table: "ServicePaymentDisputes",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.CreateTable(
                name: "ServiceDisputeAiSettings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    AutoDecide = table.Column<bool>(type: "boolean", nullable: false),
                    ConfidenceThresholdPercent = table.Column<int>(type: "integer", nullable: false),
                    MaxAutoRefundCents = table.Column<int>(type: "integer", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedBy = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ServiceDisputeAiSettings", x => x.Id);
                });

            migrationBuilder.CreateIndex(
                name: "IX_ServicePaymentDisputes_AiAppliesAt",
                table: "ServicePaymentDisputes",
                column: "AiAppliesAt",
                filter: "\"AiAppliesAt\" IS NOT NULL");

            migrationBuilder.AddCheckConstraint(
                name: "CK_ServicePaymentDisputes_AiConfidence",
                table: "ServicePaymentDisputes",
                sql: "\"AiConfidence\" IS NULL OR \"AiConfidence\" BETWEEN 0 AND 100");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "ServiceDisputeAiSettings");

            migrationBuilder.DropIndex(
                name: "IX_ServicePaymentDisputes_AiAppliesAt",
                table: "ServicePaymentDisputes");

            migrationBuilder.DropCheckConstraint(
                name: "CK_ServicePaymentDisputes_AiConfidence",
                table: "ServicePaymentDisputes");

            migrationBuilder.DropColumn(
                name: "AiAppliesAt",
                table: "ServicePaymentDisputes");

            migrationBuilder.DropColumn(
                name: "AiAssessedAt",
                table: "ServicePaymentDisputes");

            migrationBuilder.DropColumn(
                name: "AiConfidence",
                table: "ServicePaymentDisputes");

            migrationBuilder.DropColumn(
                name: "AiHold",
                table: "ServicePaymentDisputes");

            migrationBuilder.DropColumn(
                name: "AiOutcome",
                table: "ServicePaymentDisputes");

            migrationBuilder.DropColumn(
                name: "AiReadJson",
                table: "ServicePaymentDisputes");

            migrationBuilder.DropColumn(
                name: "AiReasonsEncrypted",
                table: "ServicePaymentDisputes");

            migrationBuilder.DropColumn(
                name: "AiRefundCents",
                table: "ServicePaymentDisputes");

            migrationBuilder.DropColumn(
                name: "CustomerAsk",
                table: "ServicePaymentDisputes");

            migrationBuilder.DropColumn(
                name: "DecidedByAi",
                table: "ServicePaymentDisputes");

            migrationBuilder.DropColumn(
                name: "EvidenceJson",
                table: "ServicePaymentDisputes");

            migrationBuilder.DropColumn(
                name: "HumanReviewRequestedAt",
                table: "ServicePaymentDisputes");

            migrationBuilder.DropColumn(
                name: "HumanReviewRequestedBy",
                table: "ServicePaymentDisputes");

            migrationBuilder.DropColumn(
                name: "SupplierOffer",
                table: "ServicePaymentDisputes");
        }
    }
}
