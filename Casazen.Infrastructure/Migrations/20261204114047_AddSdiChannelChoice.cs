using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddSdiChannelChoice : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<int>(
                name: "SdiChannel",
                table: "Orgs",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<DateTime>(
                name: "SdiChannelChangedAt",
                table: "Orgs",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "SdiChannelChangedByUserId",
                table: "Orgs",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.CreateTable(
                name: "SdiSubmissionAttempts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    FiscalDocumentId = table.Column<Guid>(type: "uuid", nullable: false),
                    AttemptedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    Accepted = table.Column<bool>(type: "boolean", nullable: false),
                    ErrorCode = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Provider = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_SdiSubmissionAttempts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_SdiSubmissionAttempts_FiscalDocuments_FiscalDocumentId",
                        column: x => x.FiscalDocumentId,
                        principalTable: "FiscalDocuments",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_SdiSubmissionAttempts_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                });

            migrationBuilder.CreateIndex(
                name: "IX_SdiSubmissionAttempts_AttemptedAt",
                table: "SdiSubmissionAttempts",
                column: "AttemptedAt");

            migrationBuilder.CreateIndex(
                name: "IX_SdiSubmissionAttempts_FiscalDocumentId",
                table: "SdiSubmissionAttempts",
                column: "FiscalDocumentId");

            migrationBuilder.CreateIndex(
                name: "IX_SdiSubmissionAttempts_OrgId_AttemptedAt",
                table: "SdiSubmissionAttempts",
                columns: new[] { "OrgId", "AttemptedAt" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "SdiSubmissionAttempts");

            migrationBuilder.DropColumn(
                name: "SdiChannel",
                table: "Orgs");

            migrationBuilder.DropColumn(
                name: "SdiChannelChangedAt",
                table: "Orgs");

            migrationBuilder.DropColumn(
                name: "SdiChannelChangedByUserId",
                table: "Orgs");
        }
    }
}
