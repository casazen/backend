using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

#pragma warning disable CA1814 // Prefer jagged arrays over multidimensional

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddAgentEngine : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<Guid>(
                name: "AgentRunId",
                table: "OutboxEvents",
                type: "uuid",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "AgentFlows",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    NormalizedName = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    AttentionCode = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    ActiveVersion = table.Column<int>(type: "integer", nullable: false),
                    LastVersion = table.Column<int>(type: "integer", nullable: false),
                    Autonomy = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    MaxAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    PropertyIds = table.Column<Guid[]>(type: "uuid[]", nullable: true),
                    CreatedByUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    OwnerUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    RoutineId = table.Column<Guid>(type: "uuid", nullable: true),
                    BuiltinKey = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    DeletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentFlows", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentFlows_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AgentFlows_Routines_RoutineId",
                        column: x => x.RoutineId,
                        principalTable: "Routines",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                });

            migrationBuilder.CreateTable(
                name: "AgentMemories",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    Scope = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    SubjectType = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    SubjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: true),
                    Key = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    ValueEncrypted = table.Column<string>(type: "text", nullable: false),
                    Source = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    SourceReference = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    Trust = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    Status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    Occurrences = table.Column<int>(type: "integer", nullable: false),
                    CreatedByUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    DecidedByUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    DecidedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastUsedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentMemories", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentMemories_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentOrgSettings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    DefaultAutonomy = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    DefaultMaxAmount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: false),
                    MemoryEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    ImprovementsEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    SuggestionsEnabled = table.Column<bool>(type: "boolean", nullable: false),
                    UpdatedByUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentOrgSettings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentOrgSettings_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentTokenUsages",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    Period = table.Column<DateOnly>(type: "date", nullable: false),
                    Purpose = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Tokens = table.Column<long>(type: "bigint", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentTokenUsages", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentTokenUsages_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentWebhookTargets",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    Key = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    Host = table.Column<string>(type: "character varying(253)", maxLength: 253, nullable: false),
                    UrlEncrypted = table.Column<string>(type: "text", nullable: false),
                    SecretEncrypted = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    CreatedByUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    ConfirmedByUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    ConfirmedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    IncludesGuests = table.Column<bool>(type: "boolean", nullable: false),
                    GuestsConfirmedByUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    GuestsConfirmedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    RevokedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentWebhookTargets", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentWebhookTargets_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "OperatorActions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    ActionCode = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    SubjectType = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: true),
                    Moment = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: true),
                    Conditions = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: true),
                    OccurredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OperatorActions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_OperatorActions_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PortalConnections",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    PortalKey = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    Label = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    PropertyIds = table.Column<Guid[]>(type: "uuid[]", nullable: true),
                    AccessKind = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    Status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    SecretCipher = table.Column<string>(type: "text", nullable: true),
                    SessionCipher = table.Column<string>(type: "text", nullable: true),
                    SessionExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    HolderUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    ConsentTextVersion = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    ConsentAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    AllowedOperations = table.Column<string[]>(type: "text[]", nullable: false),
                    LastCheckAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastErrorCode = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    NextNeededAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedByUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PortalConnections", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PortalConnections_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentCandidates",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    FlowId = table.Column<Guid>(type: "uuid", nullable: false),
                    BaseVersion = table.Column<int>(type: "integer", nullable: false),
                    Signature = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    DefinitionEncrypted = table.Column<string>(type: "text", nullable: false),
                    SummaryEncrypted = table.Column<string>(type: "text", nullable: false),
                    ResultsEncrypted = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    AppliedVersion = table.Column<int>(type: "integer", nullable: true),
                    ObserveUntil = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    DecidedByUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    DecidedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentCandidates", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentCandidates_AgentFlows_FlowId",
                        column: x => x.FlowId,
                        principalTable: "AgentFlows",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AgentCandidates_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentFlowNotices",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    FlowId = table.Column<Guid>(type: "uuid", nullable: false),
                    FromVersion = table.Column<int>(type: "integer", nullable: false),
                    ToVersion = table.Column<int>(type: "integer", nullable: false),
                    ItemsEncrypted = table.Column<string>(type: "text", nullable: false),
                    UserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    SeenAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentFlowNotices", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentFlowNotices_AgentFlows_FlowId",
                        column: x => x.FlowId,
                        principalTable: "AgentFlows",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AgentFlowNotices_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentFlowVersions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    FlowId = table.Column<Guid>(type: "uuid", nullable: false),
                    Number = table.Column<int>(type: "integer", nullable: false),
                    Schema = table.Column<int>(type: "integer", nullable: false),
                    GoalEncrypted = table.Column<string>(type: "text", nullable: false),
                    DefinitionEncrypted = table.Column<string>(type: "text", nullable: false),
                    Author = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    AuthorUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    ReasonEncrypted = table.Column<string>(type: "text", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentFlowVersions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentFlowVersions_AgentFlows_FlowId",
                        column: x => x.FlowId,
                        principalTable: "AgentFlows",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AgentFlowVersions_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentRequests",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    TextEncrypted = table.Column<string>(type: "text", nullable: false),
                    StateEncrypted = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    FlowId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ExpiresAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentRequests", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentRequests_AgentFlows_FlowId",
                        column: x => x.FlowId,
                        principalTable: "AgentFlows",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_AgentRequests_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentTestCases",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    FlowId = table.Column<Guid>(type: "uuid", nullable: true),
                    Label = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    FactsEncrypted = table.Column<string>(type: "text", nullable: false),
                    ExpectedOutcome = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    Origin = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    SourceSubjectType = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    SourceSubjectId = table.Column<Guid>(type: "uuid", nullable: true),
                    SourceBookingId = table.Column<Guid>(type: "uuid", nullable: true),
                    HeldOut = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentTestCases", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentTestCases_AgentFlows_FlowId",
                        column: x => x.FlowId,
                        principalTable: "AgentFlows",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AgentTestCases_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentTriggers",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    FlowId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    EventType = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: true),
                    OffsetHours = table.Column<int>(type: "integer", nullable: true),
                    Days = table.Column<int[]>(type: "integer[]", nullable: false),
                    Time = table.Column<TimeOnly>(type: "time without time zone", nullable: true),
                    PublicKey = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    SecretEncrypted = table.Column<string>(type: "text", nullable: true),
                    RevokedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NextFireAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    LastFiredAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentTriggers", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentTriggers_AgentFlows_FlowId",
                        column: x => x.FlowId,
                        principalTable: "AgentFlows",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AgentTriggers_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AutomationSuggestions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Signature = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    ActionCode = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: true),
                    Count = table.Column<int>(type: "integer", nullable: false),
                    WindowDays = table.Column<int>(type: "integer", nullable: false),
                    Consistency = table.Column<decimal>(type: "numeric(5,4)", precision: 5, scale: 4, nullable: false),
                    DetailEncrypted = table.Column<string>(type: "text", nullable: false),
                    Status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    SnoozedUntil = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    NotifiedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    FlowId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AutomationSuggestions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AutomationSuggestions_AgentFlows_FlowId",
                        column: x => x.FlowId,
                        principalTable: "AgentFlows",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_AutomationSuggestions_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentFlowDependencies",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    FlowId = table.Column<Guid>(type: "uuid", nullable: false),
                    FlowVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                    FunctionName = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    FunctionVersion = table.Column<int>(type: "integer", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentFlowDependencies", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentFlowDependencies_AgentFlowVersions_FlowVersionId",
                        column: x => x.FlowVersionId,
                        principalTable: "AgentFlowVersions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AgentFlowDependencies_AgentFlows_FlowId",
                        column: x => x.FlowId,
                        principalTable: "AgentFlows",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AgentFlowDependencies_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    FlowId = table.Column<Guid>(type: "uuid", nullable: false),
                    FlowVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                    FlowVersionNumber = table.Column<int>(type: "integer", nullable: false),
                    SubjectType = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: false),
                    SubjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: true),
                    BookingId = table.Column<Guid>(type: "uuid", nullable: true),
                    Status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    StatusCode = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    TriggerKind = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    TriggerKey = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    OwnerUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    TakenOverByUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    EndedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Deadline = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    NextStepAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    StepsUsed = table.Column<int>(type: "integer", nullable: false),
                    TokensUsed = table.Column<int>(type: "integer", nullable: false),
                    AiDecisions = table.Column<int>(type: "integer", nullable: false),
                    IdleSteps = table.Column<int>(type: "integer", nullable: false),
                    DryRun = table.Column<bool>(type: "boolean", nullable: false),
                    StateEncrypted = table.Column<string>(type: "text", nullable: false),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentRuns", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentRuns_AgentFlowVersions_FlowVersionId",
                        column: x => x.FlowVersionId,
                        principalTable: "AgentFlowVersions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AgentRuns_AgentFlows_FlowId",
                        column: x => x.FlowId,
                        principalTable: "AgentFlows",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AgentRuns_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentScripts",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    FlowVersionId = table.Column<Guid>(type: "uuid", nullable: false),
                    StepKey = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    CodeEncrypted = table.Column<string>(type: "text", nullable: false),
                    ExplanationEncrypted = table.Column<string>(type: "text", nullable: false),
                    AllowedFunctions = table.Column<string[]>(type: "text[]", nullable: false),
                    Hash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentScripts", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentScripts_AgentFlowVersions_FlowVersionId",
                        column: x => x.FlowVersionId,
                        principalTable: "AgentFlowVersions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AgentScripts_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentLessons",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    FlowId = table.Column<Guid>(type: "uuid", nullable: true),
                    RunId = table.Column<Guid>(type: "uuid", nullable: true),
                    Kind = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    Tool = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    Condition = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    CauseEncrypted = table.Column<string>(type: "text", nullable: false),
                    FixEncrypted = table.Column<string>(type: "text", nullable: false),
                    Signature = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Status = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentLessons", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentLessons_AgentFlows_FlowId",
                        column: x => x.FlowId,
                        principalTable: "AgentFlows",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AgentLessons_AgentRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "AgentRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_AgentLessons_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentSteps",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    Number = table.Column<int>(type: "integer", nullable: false),
                    StepKey = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    Kind = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    AgentName = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    Tool = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    ToolVersion = table.Column<int>(type: "integer", nullable: true),
                    IdempotencyKey = table.Column<string>(type: "character varying(160)", maxLength: 160, nullable: false),
                    InputHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    InputEncrypted = table.Column<string>(type: "text", nullable: true),
                    Outcome = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    ReasonCode = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    OutputEncrypted = table.Column<string>(type: "text", nullable: true),
                    DetailEncrypted = table.Column<string>(type: "text", nullable: true),
                    EvidenceEncrypted = table.Column<string>(type: "text", nullable: true),
                    Tokens = table.Column<int>(type: "integer", nullable: false),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentSteps", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentSteps_AgentRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "AgentRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AgentSteps_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentToolExecutions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    Key = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: true),
                    UserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: false),
                    Tool = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    ToolVersion = table.Column<int>(type: "integer", nullable: false),
                    InputHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Outcome = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: true),
                    ReasonCode = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    ResultEncrypted = table.Column<string>(type: "text", nullable: true),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentToolExecutions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentToolExecutions_AgentRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "AgentRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AgentToolExecutions_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "AgentWaits",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: false),
                    StepKey = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: false),
                    Kind = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    Code = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    EventType = table.Column<string>(type: "character varying(60)", maxLength: 60, nullable: true),
                    EventEntityId = table.Column<Guid>(type: "uuid", nullable: true),
                    WakeAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    Deadline = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    QuestionEncrypted = table.Column<string>(type: "text", nullable: true),
                    Tool = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: true),
                    InputHash = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: true),
                    Amount = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    Currency = table.Column<string>(type: "character varying(3)", maxLength: 3, nullable: true),
                    ApprovalItemId = table.Column<Guid>(type: "uuid", nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ResolvedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    ResolutionCode = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    ResolvedByUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    Option = table.Column<string>(type: "character varying(40)", maxLength: 40, nullable: true),
                    ValueEncrypted = table.Column<string>(type: "text", nullable: true),
                    xmin = table.Column<uint>(type: "xid", rowVersion: true, nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_AgentWaits", x => x.Id);
                    table.ForeignKey(
                        name: "FK_AgentWaits_AgentRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "AgentRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_AgentWaits_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PortalAccessLogs",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    ConnectionId = table.Column<Guid>(type: "uuid", nullable: false),
                    RunId = table.Column<Guid>(type: "uuid", nullable: true),
                    UserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    Kind = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    Outcome = table.Column<string>(type: "character varying(30)", maxLength: 30, nullable: false),
                    ReasonCode = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: true),
                    At = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PortalAccessLogs", x => x.Id);
                    table.ForeignKey(
                        name: "FK_PortalAccessLogs_AgentRuns_RunId",
                        column: x => x.RunId,
                        principalTable: "AgentRuns",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.SetNull);
                    table.ForeignKey(
                        name: "FK_PortalAccessLogs_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_PortalAccessLogs_PortalConnections_ConnectionId",
                        column: x => x.ConnectionId,
                        principalTable: "PortalConnections",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.InsertData(
                table: "RolePermissions",
                columns: new[] { "PermissionKey", "RoleId" },
                columnTypes: new[] { "character varying(128)", "integer" },
                values: new object[,]
                {
                    { "agents.read", 1 },
                    { "agents.write", 1 },
                    { "agents.read", 2 },
                    { "agents.write", 2 },
                    { "agents.read", 7 },
                    { "agents.write", 7 },
                    { "agents.read", 8 },
                    { "agents.write", 8 },
                    { "agents.read", 9 },
                    { "agents.write", 9 },
                    { "agents.read", 10 },
                    { "agents.write", 10 },
                    { "agents.read", 11 },
                    { "agents.write", 11 },
                    { "agents.read", 12 },
                    { "agents.write", 12 }
                });

            migrationBuilder.CreateIndex(
                name: "IX_AgentCandidates_FlowId",
                table: "AgentCandidates",
                column: "FlowId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentCandidates_OrgId_FlowId_Status",
                table: "AgentCandidates",
                columns: new[] { "OrgId", "FlowId", "Status" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentFlowDependencies_FlowId",
                table: "AgentFlowDependencies",
                column: "FlowId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentFlowDependencies_FlowVersionId_FunctionName",
                table: "AgentFlowDependencies",
                columns: new[] { "FlowVersionId", "FunctionName" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentFlowDependencies_FunctionName_FunctionVersion",
                table: "AgentFlowDependencies",
                columns: new[] { "FunctionName", "FunctionVersion" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentFlowDependencies_OrgId",
                table: "AgentFlowDependencies",
                column: "OrgId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentFlowNotices_FlowId",
                table: "AgentFlowNotices",
                column: "FlowId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentFlowNotices_OrgId_UserId_SeenAt",
                table: "AgentFlowNotices",
                columns: new[] { "OrgId", "UserId", "SeenAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentFlows_OrgId_OwnerUserId",
                table: "AgentFlows",
                columns: new[] { "OrgId", "OwnerUserId" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentFlows_RoutineId",
                table: "AgentFlows",
                column: "RoutineId");

            migrationBuilder.CreateIndex(
                name: "UIX_AgentFlows_OrgId_Name",
                table: "AgentFlows",
                columns: new[] { "OrgId", "NormalizedName" },
                unique: true,
                filter: "\"DeletedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "UIX_AgentFlows_OrgId_RoutineId",
                table: "AgentFlows",
                columns: new[] { "OrgId", "RoutineId" },
                unique: true,
                filter: "\"RoutineId\" IS NOT NULL AND \"DeletedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AgentFlowVersions_OrgId",
                table: "AgentFlowVersions",
                column: "OrgId");

            migrationBuilder.CreateIndex(
                name: "UIX_AgentFlowVersions_FlowId_Number",
                table: "AgentFlowVersions",
                columns: new[] { "FlowId", "Number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentLessons_FlowId",
                table: "AgentLessons",
                column: "FlowId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentLessons_OrgId_FlowId_Signature",
                table: "AgentLessons",
                columns: new[] { "OrgId", "FlowId", "Signature" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentLessons_RunId",
                table: "AgentLessons",
                column: "RunId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentMemories_OrgId_Status_Scope",
                table: "AgentMemories",
                columns: new[] { "OrgId", "Status", "Scope" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentMemories_SubjectType_SubjectId",
                table: "AgentMemories",
                columns: new[] { "SubjectType", "SubjectId" });

            migrationBuilder.CreateIndex(
                name: "UIX_AgentMemories_OrgId_Scope_Subject_Key_Active",
                table: "AgentMemories",
                columns: new[] { "OrgId", "Scope", "SubjectId", "Key" },
                unique: true,
                filter: "\"Status\" = 'Active'")
                .Annotation("Npgsql:NullsDistinct", false);

            migrationBuilder.CreateIndex(
                name: "UIX_AgentOrgSettings_OrgId",
                table: "AgentOrgSettings",
                column: "OrgId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentRequests_ExpiresAt",
                table: "AgentRequests",
                column: "ExpiresAt");

            migrationBuilder.CreateIndex(
                name: "IX_AgentRequests_FlowId",
                table: "AgentRequests",
                column: "FlowId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentRequests_OrgId_UserId_CreatedAt",
                table: "AgentRequests",
                columns: new[] { "OrgId", "UserId", "CreatedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentRuns_BookingId",
                table: "AgentRuns",
                column: "BookingId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentRuns_FlowVersionId",
                table: "AgentRuns",
                column: "FlowVersionId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentRuns_NextStepAt_Running",
                table: "AgentRuns",
                column: "NextStepAt",
                filter: "\"Status\" = 'Running'");

            migrationBuilder.CreateIndex(
                name: "IX_AgentRuns_OrgId_Status_StartedAt",
                table: "AgentRuns",
                columns: new[] { "OrgId", "Status", "StartedAt" });

            migrationBuilder.CreateIndex(
                name: "UIX_AgentRuns_FlowId_Subject_Active",
                table: "AgentRuns",
                columns: new[] { "FlowId", "SubjectType", "SubjectId" },
                unique: true,
                filter: "\"Status\" IN ('Running', 'Waiting', 'WaitingPerson')");

            migrationBuilder.CreateIndex(
                name: "UIX_AgentRuns_FlowId_TriggerKey",
                table: "AgentRuns",
                columns: new[] { "FlowId", "TriggerKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentScripts_OrgId",
                table: "AgentScripts",
                column: "OrgId");

            migrationBuilder.CreateIndex(
                name: "UIX_AgentScripts_FlowVersionId_StepKey",
                table: "AgentScripts",
                columns: new[] { "FlowVersionId", "StepKey" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentSteps_OrgId_IdempotencyKey",
                table: "AgentSteps",
                columns: new[] { "OrgId", "IdempotencyKey" });

            migrationBuilder.CreateIndex(
                name: "UIX_AgentSteps_RunId_Number",
                table: "AgentSteps",
                columns: new[] { "RunId", "Number" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentTestCases_FlowId",
                table: "AgentTestCases",
                column: "FlowId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTestCases_OrgId_FlowId",
                table: "AgentTestCases",
                columns: new[] { "OrgId", "FlowId" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentTestCases_SourceBookingId",
                table: "AgentTestCases",
                column: "SourceBookingId");

            migrationBuilder.CreateIndex(
                name: "UIX_AgentTokenUsages_OrgId_Period_Purpose",
                table: "AgentTokenUsages",
                columns: new[] { "OrgId", "Period", "Purpose" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentToolExecutions_RunId",
                table: "AgentToolExecutions",
                column: "RunId");

            migrationBuilder.CreateIndex(
                name: "UIX_AgentToolExecutions_OrgId_Key",
                table: "AgentToolExecutions",
                columns: new[] { "OrgId", "Key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_AgentTriggers_FlowId",
                table: "AgentTriggers",
                column: "FlowId");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTriggers_NextFireAt",
                table: "AgentTriggers",
                column: "NextFireAt",
                filter: "\"NextFireAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AgentTriggers_OrgId_EventType",
                table: "AgentTriggers",
                columns: new[] { "OrgId", "EventType" });

            migrationBuilder.CreateIndex(
                name: "UIX_AgentTriggers_PublicKey",
                table: "AgentTriggers",
                column: "PublicKey",
                unique: true,
                filter: "\"PublicKey\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AgentWaits_Deadline_Open",
                table: "AgentWaits",
                column: "Deadline",
                filter: "\"ResolvedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AgentWaits_OrgId_EventType_Open",
                table: "AgentWaits",
                columns: new[] { "OrgId", "EventType" },
                filter: "\"ResolvedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AgentWaits_RunId_Tool_InputHash",
                table: "AgentWaits",
                columns: new[] { "RunId", "Tool", "InputHash" });

            migrationBuilder.CreateIndex(
                name: "IX_AgentWaits_WakeAt_Open",
                table: "AgentWaits",
                column: "WakeAt",
                filter: "\"ResolvedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "UIX_AgentWaits_RunId_Open",
                table: "AgentWaits",
                column: "RunId",
                unique: true,
                filter: "\"ResolvedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "UIX_AgentWebhookTargets_OrgId_Key",
                table: "AgentWebhookTargets",
                columns: new[] { "OrgId", "Key" },
                unique: true,
                filter: "\"RevokedAt\" IS NULL");

            migrationBuilder.CreateIndex(
                name: "IX_AutomationSuggestions_FlowId",
                table: "AutomationSuggestions",
                column: "FlowId");

            migrationBuilder.CreateIndex(
                name: "UIX_AutomationSuggestions_OrgId_UserId_Signature",
                table: "AutomationSuggestions",
                columns: new[] { "OrgId", "UserId", "Signature" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_OperatorActions_OccurredAt",
                table: "OperatorActions",
                column: "OccurredAt");

            migrationBuilder.CreateIndex(
                name: "IX_OperatorActions_OrgId_UserId_OccurredAt",
                table: "OperatorActions",
                columns: new[] { "OrgId", "UserId", "OccurredAt" });

            migrationBuilder.CreateIndex(
                name: "IX_PortalAccessLogs_ConnectionId_At",
                table: "PortalAccessLogs",
                columns: new[] { "ConnectionId", "At" });

            migrationBuilder.CreateIndex(
                name: "IX_PortalAccessLogs_OrgId",
                table: "PortalAccessLogs",
                column: "OrgId");

            migrationBuilder.CreateIndex(
                name: "IX_PortalAccessLogs_RunId",
                table: "PortalAccessLogs",
                column: "RunId");

            migrationBuilder.CreateIndex(
                name: "IX_PortalConnections_NextNeededAt",
                table: "PortalConnections",
                column: "NextNeededAt",
                filter: "\"NextNeededAt\" IS NOT NULL");

            migrationBuilder.CreateIndex(
                name: "IX_PortalConnections_OrgId_PortalKey",
                table: "PortalConnections",
                columns: new[] { "OrgId", "PortalKey" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "AgentCandidates");

            migrationBuilder.DropTable(
                name: "AgentFlowDependencies");

            migrationBuilder.DropTable(
                name: "AgentFlowNotices");

            migrationBuilder.DropTable(
                name: "AgentLessons");

            migrationBuilder.DropTable(
                name: "AgentMemories");

            migrationBuilder.DropTable(
                name: "AgentOrgSettings");

            migrationBuilder.DropTable(
                name: "AgentRequests");

            migrationBuilder.DropTable(
                name: "AgentScripts");

            migrationBuilder.DropTable(
                name: "AgentSteps");

            migrationBuilder.DropTable(
                name: "AgentTestCases");

            migrationBuilder.DropTable(
                name: "AgentTokenUsages");

            migrationBuilder.DropTable(
                name: "AgentToolExecutions");

            migrationBuilder.DropTable(
                name: "AgentTriggers");

            migrationBuilder.DropTable(
                name: "AgentWaits");

            migrationBuilder.DropTable(
                name: "AgentWebhookTargets");

            migrationBuilder.DropTable(
                name: "AutomationSuggestions");

            migrationBuilder.DropTable(
                name: "OperatorActions");

            migrationBuilder.DropTable(
                name: "PortalAccessLogs");

            migrationBuilder.DropTable(
                name: "AgentRuns");

            migrationBuilder.DropTable(
                name: "PortalConnections");

            migrationBuilder.DropTable(
                name: "AgentFlowVersions");

            migrationBuilder.DropTable(
                name: "AgentFlows");

            // The migration before this one was written by hand and has no model to read the types of these columns from: without them the way back stops here.
            migrationBuilder.DeleteData(
                table: "RolePermissions",
                keyColumns: new[] { "PermissionKey", "RoleId" },
                keyColumnTypes: new[] { "character varying(128)", "integer" },
                keyValues: new object[] { "agents.read", 1 });

            migrationBuilder.DeleteData(
                table: "RolePermissions",
                keyColumns: new[] { "PermissionKey", "RoleId" },
                keyColumnTypes: new[] { "character varying(128)", "integer" },
                keyValues: new object[] { "agents.write", 1 });

            migrationBuilder.DeleteData(
                table: "RolePermissions",
                keyColumns: new[] { "PermissionKey", "RoleId" },
                keyColumnTypes: new[] { "character varying(128)", "integer" },
                keyValues: new object[] { "agents.read", 2 });

            migrationBuilder.DeleteData(
                table: "RolePermissions",
                keyColumns: new[] { "PermissionKey", "RoleId" },
                keyColumnTypes: new[] { "character varying(128)", "integer" },
                keyValues: new object[] { "agents.write", 2 });

            migrationBuilder.DeleteData(
                table: "RolePermissions",
                keyColumns: new[] { "PermissionKey", "RoleId" },
                keyColumnTypes: new[] { "character varying(128)", "integer" },
                keyValues: new object[] { "agents.read", 7 });

            migrationBuilder.DeleteData(
                table: "RolePermissions",
                keyColumns: new[] { "PermissionKey", "RoleId" },
                keyColumnTypes: new[] { "character varying(128)", "integer" },
                keyValues: new object[] { "agents.write", 7 });

            migrationBuilder.DeleteData(
                table: "RolePermissions",
                keyColumns: new[] { "PermissionKey", "RoleId" },
                keyColumnTypes: new[] { "character varying(128)", "integer" },
                keyValues: new object[] { "agents.read", 8 });

            migrationBuilder.DeleteData(
                table: "RolePermissions",
                keyColumns: new[] { "PermissionKey", "RoleId" },
                keyColumnTypes: new[] { "character varying(128)", "integer" },
                keyValues: new object[] { "agents.write", 8 });

            migrationBuilder.DeleteData(
                table: "RolePermissions",
                keyColumns: new[] { "PermissionKey", "RoleId" },
                keyColumnTypes: new[] { "character varying(128)", "integer" },
                keyValues: new object[] { "agents.read", 9 });

            migrationBuilder.DeleteData(
                table: "RolePermissions",
                keyColumns: new[] { "PermissionKey", "RoleId" },
                keyColumnTypes: new[] { "character varying(128)", "integer" },
                keyValues: new object[] { "agents.write", 9 });

            migrationBuilder.DeleteData(
                table: "RolePermissions",
                keyColumns: new[] { "PermissionKey", "RoleId" },
                keyColumnTypes: new[] { "character varying(128)", "integer" },
                keyValues: new object[] { "agents.read", 10 });

            migrationBuilder.DeleteData(
                table: "RolePermissions",
                keyColumns: new[] { "PermissionKey", "RoleId" },
                keyColumnTypes: new[] { "character varying(128)", "integer" },
                keyValues: new object[] { "agents.write", 10 });

            migrationBuilder.DeleteData(
                table: "RolePermissions",
                keyColumns: new[] { "PermissionKey", "RoleId" },
                keyColumnTypes: new[] { "character varying(128)", "integer" },
                keyValues: new object[] { "agents.read", 11 });

            migrationBuilder.DeleteData(
                table: "RolePermissions",
                keyColumns: new[] { "PermissionKey", "RoleId" },
                keyColumnTypes: new[] { "character varying(128)", "integer" },
                keyValues: new object[] { "agents.write", 11 });

            migrationBuilder.DeleteData(
                table: "RolePermissions",
                keyColumns: new[] { "PermissionKey", "RoleId" },
                keyColumnTypes: new[] { "character varying(128)", "integer" },
                keyValues: new object[] { "agents.read", 12 });

            migrationBuilder.DeleteData(
                table: "RolePermissions",
                keyColumns: new[] { "PermissionKey", "RoleId" },
                keyColumnTypes: new[] { "character varying(128)", "integer" },
                keyValues: new object[] { "agents.write", 12 });

            migrationBuilder.DropColumn(
                name: "AgentRunId",
                table: "OutboxEvents");
        }
    }
}
