using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddAgentBuilderExperience : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "AgentBuilderExperiences",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    FlowId = table.Column<Guid>(type: "uuid", nullable: false),
                    Version = table.Column<int>(type: "integer", nullable: false),
                    UserId = table.Column<string>(type: "character varying(128)", maxLength: 128, nullable: true),
                    AskedEncrypted = table.Column<string>(type: "text", nullable: false),
                    PlanEncrypted = table.Column<string>(type: "text", nullable: true),
                    Functions = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Corrections = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Refused = table.Column<string>(type: "character varying(1000)", maxLength: 1000, nullable: false),
                    Tokens = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentBuilderExperiences", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentBuilderExperiences_AgentFlows_FlowId",
                        column: x => x.FlowId,
                        principalTable: "AgentFlows",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AgentBuilderExperiences_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_AgentBuilderExperiences_CreatedAt",
                table: "AgentBuilderExperiences",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "IX_AgentBuilderExperiences_FlowId",
                table: "AgentBuilderExperiences",
                column: "FlowId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentBuilderExperiences_OrgId_FlowId",
                table: "AgentBuilderExperiences",
                columns: new[] { "OrgId", "FlowId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AgentBuilderExperiences");
        }
    }
}
