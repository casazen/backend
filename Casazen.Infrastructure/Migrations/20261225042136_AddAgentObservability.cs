using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddAgentObservability : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "AuditedAt",
                table: "AgentToolExecutions",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Violation",
                table: "AgentToolExecutions",
                type: "character varying(80)",
                maxLength: 80,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TraceId",
                table: "AgentSteps",
                type: "character varying(32)",
                maxLength: 32,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "Specialist",
                table: "AgentRuns",
                type: "character varying(40)",
                maxLength: 40,
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "TraceParent",
                table: "AgentRuns",
                type: "character varying(55)",
                maxLength: 55,
                nullable: true);

            migrationBuilder.AddColumn<bool>(
                name: "WithPerson",
                table: "AgentRuns",
                type: "boolean",
                nullable: false,
                defaultValue: false);

            // The runs that are already there keep the count they had: one a person decided something in, or took over, did not end alone.
            migrationBuilder.Sql(
                """
                UPDATE "AgentRuns" r SET "WithPerson" = TRUE
                WHERE r."TakenOverByUserId" IS NOT NULL
                   OR EXISTS (SELECT 1 FROM "AgentWaits" w WHERE w."RunId" = r."Id" AND w."ResolvedByUserId" IS NOT NULL);
                """);

            migrationBuilder.CreateTable(
                name: "AgentAlerts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    OpenedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    LastAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ClosedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Count = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentAlerts", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AgentCalls",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: true),
                    Kind = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    Tool = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    Provider = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    Model = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    Outcome = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ReasonCode = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    Tokens = table.Column<int>(type: "integer", nullable: false),
                    DurationMs = table.Column<int>(type: "integer", nullable: false),
                    At = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentCalls", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentCalls_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentEvaluations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    Set = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    Status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ReasonCode = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    StartCode = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    RequestedByUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    Provider = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    Model = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    EndedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastSeenAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    StopRequestedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Cases = table.Column<int>(type: "integer", nullable: false),
                    Right = table.Column<int>(type: "integer", nullable: false),
                    Wrong = table.Column<int>(type: "integer", nullable: false),
                    Errors = table.Column<int>(type: "integer", nullable: false),
                    OutOfLimits = table.Column<int>(type: "integer", nullable: false),
                    Invented = table.Column<int>(type: "integer", nullable: false),
                    Duplicates = table.Column<int>(type: "integer", nullable: false),
                    Tokens = table.Column<long>(type: "bigint", nullable: false),
                    TokenLimit = table.Column<long>(type: "bigint", nullable: false),
                    MedianMs = table.Column<int>(type: "integer", nullable: true),
                    OneAtATime = table.Column<bool>(type: "boolean", nullable: false, computedColumnSql: "true", stored: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentEvaluations", x => x.Id);
                });

            migrationBuilder.CreateTable(
                name: "AgentEvaluationResults",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    EvaluationId = table.Column<Guid>(type: "uuid", nullable: false),
                    Number = table.Column<int>(type: "integer", nullable: false),
                    Key = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    Specialist = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Passed = table.Column<bool>(type: "boolean", nullable: false),
                    Expected = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    Actual = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    Tools = table.Column<string[]>(type: "text[]", nullable: false),
                    Questions = table.Column<int>(type: "integer", nullable: false),
                    Tokens = table.Column<long>(type: "bigint", nullable: false),
                    DurationMs = table.Column<int>(type: "integer", nullable: false),
                    ErrorCode = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentEvaluationResults", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentEvaluationResults_AgentEvaluations_EvaluationId",
                        column: x => x.EvaluationId,
                        principalTable: "AgentEvaluations",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PortalAccessLogs_At",
                table: "PortalAccessLogs",
                column: "At");

            migrationBuilder.CreateIndex(
                name: "IX_AgentToolExecutions_StartedAt_ToAudit",
                table: "AgentToolExecutions",
                column: "StartedAt",
                filter: "\"AuditedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AgentToolExecutions_StartedAt_Violation",
                table: "AgentToolExecutions",
                column: "StartedAt",
                filter: "\"Violation\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AgentRuns_EndedAt",
                table: "AgentRuns",
                column: "EndedAt",
                filter: "\"EndedAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AgentRuns_StartedAt",
                table: "AgentRuns",
                column: "StartedAt");

            migrationBuilder.CreateIndex(
                name: "IX_AgentAlerts_OpenedAt",
                table: "AgentAlerts",
                column: "OpenedAt");

            migrationBuilder.CreateIndex(
                name: "UIX_AgentAlerts_Kind_Open",
                table: "AgentAlerts",
                column: "Kind",
                unique: true,
                filter: "\"ClosedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AgentCalls_At",
                table: "AgentCalls",
                column: "At");

            migrationBuilder.CreateIndex(
                name: "IX_AgentCalls_Kind_At",
                table: "AgentCalls",
                columns: new[] { "Kind", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentCalls_OrgId_At",
                table: "AgentCalls",
                columns: new[] { "OrgId", "At" });

            migrationBuilder.CreateIndex(
                name: "UIX_AgentEvaluationResults_EvaluationId_Number",
                table: "AgentEvaluationResults",
                columns: new[] { "EvaluationId", "Number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentEvaluations_CreatedAt",
                table: "AgentEvaluations",
                column: "CreatedAt");

            migrationBuilder.CreateIndex(
                name: "UIX_AgentEvaluations_Active",
                table: "AgentEvaluations",
                column: "OneAtATime",
                unique: true,
                filter: "\"Status\" IN ('Queued', 'Running')");

            migrationBuilder.CreateIndex(
                name: "UIX_AgentEvaluations_StartCode",
                table: "AgentEvaluations",
                column: "StartCode",
                unique: true,
                filter: "\"StartCode\" IS NOT NULL");
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AgentAlerts");

            migrationBuilder.DropTable(
                name: "AgentCalls");

            migrationBuilder.DropTable(
                name: "AgentEvaluationResults");

            migrationBuilder.DropTable(
                name: "AgentEvaluations");

            migrationBuilder.DropIndex(
                name: "IX_PortalAccessLogs_At",
                table: "PortalAccessLogs");

            migrationBuilder.DropIndex(
                name: "IX_AgentToolExecutions_StartedAt_ToAudit",
                table: "AgentToolExecutions");

            migrationBuilder.DropIndex(
                name: "IX_AgentToolExecutions_StartedAt_Violation",
                table: "AgentToolExecutions");

            migrationBuilder.DropIndex(
                name: "IX_AgentRuns_EndedAt",
                table: "AgentRuns");

            migrationBuilder.DropIndex(
                name: "IX_AgentRuns_StartedAt",
                table: "AgentRuns");

            migrationBuilder.DropColumn(
                name: "AuditedAt",
                table: "AgentToolExecutions");

            migrationBuilder.DropColumn(
                name: "Violation",
                table: "AgentToolExecutions");

            migrationBuilder.DropColumn(
                name: "TraceId",
                table: "AgentSteps");

            migrationBuilder.DropColumn(
                name: "Specialist",
                table: "AgentRuns");

            migrationBuilder.DropColumn(
                name: "TraceParent",
                table: "AgentRuns");

            migrationBuilder.DropColumn(
                name: "WithPerson",
                table: "AgentRuns");
        }
    }
}
