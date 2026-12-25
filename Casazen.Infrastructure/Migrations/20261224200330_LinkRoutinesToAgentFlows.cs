using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class LinkRoutinesToAgentFlows : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "AgentFlowId",
                table: "Routines",
                type: "uuid",
                nullable: true);

            migrationBuilder.AddColumn<Guid>(
                name: "AgentRunId",
                table: "RoutineExecutions",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateIndex(
                name: "IX_Routines_AgentFlowId",
                table: "Routines",
                column: "AgentFlowId");

            migrationBuilder.CreateIndex(
                name: "IX_RoutineExecutions_AgentRunId",
                table: "RoutineExecutions",
                column: "AgentRunId");

            migrationBuilder.AddForeignKey(
                name: "FK_RoutineExecutions_AgentRuns_AgentRunId",
                table: "RoutineExecutions",
                column: "AgentRunId",
                principalTable: "AgentRuns",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);

            migrationBuilder.AddForeignKey(
                name: "FK_Routines_AgentFlows_AgentFlowId",
                table: "Routines",
                column: "AgentFlowId",
                principalTable: "AgentFlows",
                principalColumn: "Id",
                onDelete: ReferentialAction.SetNull);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropForeignKey(
                name: "FK_RoutineExecutions_AgentRuns_AgentRunId",
                table: "RoutineExecutions");

            migrationBuilder.DropForeignKey(
                name: "FK_Routines_AgentFlows_AgentFlowId",
                table: "Routines");

            migrationBuilder.DropIndex(
                name: "IX_Routines_AgentFlowId",
                table: "Routines");

            migrationBuilder.DropIndex(
                name: "IX_RoutineExecutions_AgentRunId",
                table: "RoutineExecutions");

            migrationBuilder.DropColumn(
                name: "AgentFlowId",
                table: "Routines");

            migrationBuilder.DropColumn(
                name: "AgentRunId",
                table: "RoutineExecutions");
        }
    }
}
