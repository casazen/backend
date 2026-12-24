using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddDashboardAutomationsAndReports : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<string>(
                name: "TodayOrder",
                table: "Users",
                type: "character varying(64)",
                maxLength: 64,
                nullable: true);

            migrationBuilder.AddColumn<decimal>(
                name: "ReturnedAmount",
                table: "StayTouristTaxes",
                type: "numeric(18,2)",
                precision: 18,
                scale: 2,
                nullable: false,
                defaultValue: 0m);

            migrationBuilder.AddColumn<DateTime>(
                name: "ReturnedAt",
                table: "StayTouristTaxes",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.AddColumn<string>(
                name: "ReturnedByUserId",
                table: "StayTouristTaxes",
                type: "character varying(255)",
                maxLength: 255,
                nullable: true);

            migrationBuilder.AddColumn<int>(
                name: "ReturnedMethod",
                table: "StayTouristTaxes",
                type: "integer",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "HostAutomationRuns",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: true),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    SubjectId = table.Column<Guid>(type: "uuid", nullable: false),
                    BookingId = table.Column<Guid>(type: "uuid", nullable: true),
                    Key = table.Column<string>(type: "character varying(120)", maxLength: 120, nullable: false),
                    Outcome = table.Column<int>(type: "integer", nullable: false),
                    Code = table.Column<string>(type: "character varying(64)", maxLength: 64, nullable: false),
                    Recommended = table.Column<bool>(type: "boolean", nullable: false),
                    Reasons = table.Column<string>(type: "character varying(400)", maxLength: 400, nullable: false),
                    Text = table.Column<string>(type: "character varying(1200)", maxLength: 1200, nullable: true),
                    RequestedByUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    Attempts = table.Column<int>(type: "integer", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    StartedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    CompletedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HostAutomationRuns", x => x.Id);
                    table.ForeignKey(
                        name: "FK_HostAutomationRuns_Bookings_BookingId",
                        column: x => x.BookingId,
                        principalTable: "Bookings",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_HostAutomationRuns_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_HostAutomationRuns_Properties_PropertyId",
                        column: x => x.PropertyId,
                        principalTable: "Properties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "HostAutomations",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    Kind = table.Column<int>(type: "integer", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    Mode = table.Column<int>(type: "integer", nullable: false),
                    DaysBefore = table.Column<int>(type: "integer", nullable: false),
                    Condition = table.Column<int>(type: "integer", nullable: false),
                    PropertyIds = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    OwnerIds = table.Column<Guid[]>(type: "uuid[]", nullable: false),
                    UpdatedByUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_HostAutomations", x => x.Id);
                    table.ForeignKey(
                        name: "FK_HostAutomations_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ReportEmailSubscriptions",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    UserId = table.Column<string>(type: "character varying(255)", nullable: false),
                    RecipientUserId = table.Column<string>(type: "character varying(255)", nullable: false),
                    Frequency = table.Column<int>(type: "integer", nullable: false),
                    Parts = table.Column<int>(type: "integer", nullable: false),
                    Enabled = table.Column<bool>(type: "boolean", nullable: false),
                    EnabledAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReportEmailSubscriptions", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReportEmailSubscriptions_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ReportEmailSubscriptions_Users_RecipientUserId",
                        column: x => x.RecipientUserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ReportEmailSubscriptions_Users_UserId",
                        column: x => x.UserId,
                        principalTable: "Users",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "ReportEmailDeliveries",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    SubscriptionId = table.Column<Guid>(type: "uuid", nullable: false),
                    PeriodStart = table.Column<DateOnly>(type: "date", nullable: false),
                    PeriodEnd = table.Column<DateOnly>(type: "date", nullable: false),
                    Status = table.Column<int>(type: "integer", nullable: false),
                    Reason = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    ClosedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_ReportEmailDeliveries", x => x.Id);
                    table.ForeignKey(
                        name: "FK_ReportEmailDeliveries_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_ReportEmailDeliveries_ReportEmailSubscriptions_Subscription~",
                        column: x => x.SubscriptionId,
                        principalTable: "ReportEmailSubscriptions",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.AddCheckConstraint(
                name: "CK_StayTouristTaxes_ReturnedNotNegative",
                table: "StayTouristTaxes",
                sql: "\"ReturnedAmount\" >= 0");

            migrationBuilder.CreateIndex(
                name: "IX_HostAutomationRuns_BookingId",
                table: "HostAutomationRuns",
                column: "BookingId");

            migrationBuilder.CreateIndex(
                name: "IX_HostAutomationRuns_OrgId_CompletedAt",
                table: "HostAutomationRuns",
                columns: new[] { "OrgId", "CompletedAt" });

            migrationBuilder.CreateIndex(
                name: "IX_HostAutomationRuns_PropertyId",
                table: "HostAutomationRuns",
                column: "PropertyId");

            migrationBuilder.CreateIndex(
                name: "UIX_HostAutomationRuns_OrgId_Kind_Key",
                table: "HostAutomationRuns",
                columns: new[] { "OrgId", "Kind", "Key" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_HostAutomations_Enabled",
                table: "HostAutomations",
                column: "OrgId",
                filter: "\"Enabled\"");

            migrationBuilder.CreateIndex(
                name: "UIX_HostAutomations_OrgId_Kind",
                table: "HostAutomations",
                columns: new[] { "OrgId", "Kind" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReportEmailDeliveries_OrgId",
                table: "ReportEmailDeliveries",
                column: "OrgId");

            migrationBuilder.CreateIndex(
                name: "UIX_ReportEmailDeliveries_SubscriptionId_PeriodStart_PeriodEnd",
                table: "ReportEmailDeliveries",
                columns: new[] { "SubscriptionId", "PeriodStart", "PeriodEnd" },
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_ReportEmailSubscriptions_RecipientUserId",
                table: "ReportEmailSubscriptions",
                column: "RecipientUserId");

            migrationBuilder.CreateIndex(
                name: "IX_ReportEmailSubscriptions_UserId",
                table: "ReportEmailSubscriptions",
                column: "UserId");

            migrationBuilder.CreateIndex(
                name: "UIX_ReportEmailSubscriptions_OrgId_UserId",
                table: "ReportEmailSubscriptions",
                columns: new[] { "OrgId", "UserId" },
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "HostAutomationRuns");

            migrationBuilder.DropTable(
                name: "HostAutomations");

            migrationBuilder.DropTable(
                name: "ReportEmailDeliveries");

            migrationBuilder.DropTable(
                name: "ReportEmailSubscriptions");

            migrationBuilder.DropCheckConstraint(
                name: "CK_StayTouristTaxes_ReturnedNotNegative",
                table: "StayTouristTaxes");

            migrationBuilder.DropColumn(
                name: "TodayOrder",
                table: "Users");

            migrationBuilder.DropColumn(
                name: "ReturnedAmount",
                table: "StayTouristTaxes");

            migrationBuilder.DropColumn(
                name: "ReturnedAt",
                table: "StayTouristTaxes");

            migrationBuilder.DropColumn(
                name: "ReturnedByUserId",
                table: "StayTouristTaxes");

            migrationBuilder.DropColumn(
                name: "ReturnedMethod",
                table: "StayTouristTaxes");
        }
    }
}
