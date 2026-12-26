using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddAgentTraining : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string[]>(
                name: "Flags",
                table: "AgentEvaluations",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);

            migrationBuilder.AddColumn<string>(
                name: "Selection",
                table: "AgentEvaluations",
                type: "character varying(400)",
                maxLength: 400,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Answer",
                table: "AgentEvaluationResults",
                type: "jsonb",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Area",
                table: "AgentEvaluationResults",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<long>(
                name: "BuildTokens",
                table: "AgentEvaluationResults",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<int>(
                name: "Calls",
                table: "AgentEvaluationResults",
                type: "integer",
                nullable: false,
                defaultValue: 0);

            migrationBuilder.AddColumn<string[]>(
                name: "Cards",
                table: "AgentEvaluationResults",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);

            migrationBuilder.AddColumn<string>(
                name: "Cause",
                table: "AgentEvaluationResults",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Family",
                table: "AgentEvaluationResults",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "IsUnseen",
                table: "AgentEvaluationResults",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            migrationBuilder.AddColumn<string>(
                name: "Kind",
                table: "AgentEvaluationResults",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Ready",
                table: "AgentEvaluationResults",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReadyUse",
                table: "AgentEvaluationResults",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<string[]>(
                name: "Refusals",
                table: "AgentEvaluationResults",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);

            migrationBuilder.AddColumn<int>(
                name: "Repetition",
                table: "AgentEvaluationResults",
                type: "integer",
                nullable: false,
                defaultValue: 1);

            migrationBuilder.AddColumn<long>(
                name: "RunTokens",
                table: "AgentEvaluationResults",
                type: "bigint",
                nullable: false,
                defaultValue: 0L);

            migrationBuilder.AddColumn<string[]>(
                name: "Skills",
                table: "AgentEvaluationResults",
                type: "text[]",
                nullable: false,
                defaultValue: new string[0]);

            migrationBuilder.AddColumn<string>(
                name: "Why",
                table: "AgentEvaluationResults",
                type: "character varying(600)",
                maxLength: 600,
                nullable: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropColumn(
                name: "Flags",
                table: "AgentEvaluations");

            migrationBuilder.DropColumn(
                name: "Selection",
                table: "AgentEvaluations");

            migrationBuilder.DropColumn(
                name: "Answer",
                table: "AgentEvaluationResults");

            migrationBuilder.DropColumn(
                name: "Area",
                table: "AgentEvaluationResults");

            migrationBuilder.DropColumn(
                name: "BuildTokens",
                table: "AgentEvaluationResults");

            migrationBuilder.DropColumn(
                name: "Calls",
                table: "AgentEvaluationResults");

            migrationBuilder.DropColumn(
                name: "Cards",
                table: "AgentEvaluationResults");

            migrationBuilder.DropColumn(
                name: "Cause",
                table: "AgentEvaluationResults");

            migrationBuilder.DropColumn(
                name: "Family",
                table: "AgentEvaluationResults");

            migrationBuilder.DropColumn(
                name: "IsUnseen",
                table: "AgentEvaluationResults");

            migrationBuilder.DropColumn(
                name: "Kind",
                table: "AgentEvaluationResults");

            migrationBuilder.DropColumn(
                name: "Ready",
                table: "AgentEvaluationResults");

            migrationBuilder.DropColumn(
                name: "ReadyUse",
                table: "AgentEvaluationResults");

            migrationBuilder.DropColumn(
                name: "Refusals",
                table: "AgentEvaluationResults");

            migrationBuilder.DropColumn(
                name: "Repetition",
                table: "AgentEvaluationResults");

            migrationBuilder.DropColumn(
                name: "RunTokens",
                table: "AgentEvaluationResults");

            migrationBuilder.DropColumn(
                name: "Skills",
                table: "AgentEvaluationResults");

            migrationBuilder.DropColumn(
                name: "Why",
                table: "AgentEvaluationResults");
        }
    }
}
