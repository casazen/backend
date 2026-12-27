using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddRevenueStrategy : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.CreateTable(
                name: "OrgRevenueStrategies",
                columns: table => new
                {
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    Priority = table.Column<string>(type: "character varying(16)", maxLength: 16, nullable: false),
                    TargetOccupancyPercent = table.Column<int>(type: "integer", nullable: true),
                    LastMinuteDays = table.Column<int>(type: "integer", nullable: true),
                    MaxDropPercent = table.Column<int>(type: "integer", nullable: true),
                    MaxRaisePercent = table.Column<int>(type: "integer", nullable: true),
                    MinNightsAtLeast = table.Column<int>(type: "integer", nullable: true),
                    MinNightsAtMost = table.Column<int>(type: "integer", nullable: true),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedByUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_OrgRevenueStrategies", x => x.OrgId);
                    table.CheckConstraint("CK_OrgRevenueStrategies_LastMinuteDays", "(\"LastMinuteDays\" IS NULL OR \"LastMinuteDays\" BETWEEN 1 AND 60)");
                    table.CheckConstraint("CK_OrgRevenueStrategies_MaxDropPercent", "(\"MaxDropPercent\" IS NULL OR \"MaxDropPercent\" BETWEEN 1 AND 90)");
                    table.CheckConstraint("CK_OrgRevenueStrategies_MaxRaisePercent", "(\"MaxRaisePercent\" IS NULL OR \"MaxRaisePercent\" BETWEEN 1 AND 200)");
                    table.CheckConstraint("CK_OrgRevenueStrategies_MinNights", "(\"MinNightsAtLeast\" IS NULL OR \"MinNightsAtLeast\" BETWEEN 1 AND 30) AND (\"MinNightsAtMost\" IS NULL OR \"MinNightsAtMost\" BETWEEN 1 AND 30) AND (\"MinNightsAtLeast\" IS NULL OR \"MinNightsAtMost\" IS NULL OR \"MinNightsAtMost\" >= \"MinNightsAtLeast\")");
                    table.CheckConstraint("CK_OrgRevenueStrategies_TargetOccupancyPercent", "(\"TargetOccupancyPercent\" IS NULL OR \"TargetOccupancyPercent\" BETWEEN 10 AND 100)");
                    table.ForeignKey(
                        name: "FK_OrgRevenueStrategies_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "PropertyRevenueLimits",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    PriceFloor = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true),
                    PriceCeiling = table.Column<decimal>(type: "numeric(18,2)", precision: 18, scale: 2, nullable: true)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_PropertyRevenueLimits", x => x.Id);
                    table.CheckConstraint("CK_PropertyRevenueLimits_Prices", "(\"PriceFloor\" IS NULL OR (\"PriceFloor\" >= 0.01 AND \"PriceFloor\" <= 100000)) AND (\"PriceCeiling\" IS NULL OR (\"PriceCeiling\" >= 0.01 AND \"PriceCeiling\" <= 100000)) AND (\"PriceFloor\" IS NULL OR \"PriceCeiling\" IS NULL OR \"PriceCeiling\" >= \"PriceFloor\")");
                    table.ForeignKey(
                        name: "FK_PropertyRevenueLimits_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_PropertyRevenueLimits_Properties_PropertyId",
                        column: x => x.PropertyId,
                        principalTable: "Properties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RevenuePeriods",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    Name = table.Column<string>(type: "character varying(80)", maxLength: 80, nullable: false),
                    FromDate = table.Column<DateOnly>(type: "date", nullable: false),
                    ToDate = table.Column<DateOnly>(type: "date", nullable: false),
                    Demand = table.Column<string>(type: "character varying(8)", maxLength: 8, nullable: false),
                    AllProperties = table.Column<bool>(type: "boolean", nullable: false),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RevenuePeriods", x => x.Id);
                    table.CheckConstraint("CK_RevenuePeriods_Dates", "\"ToDate\" >= \"FromDate\" AND \"ToDate\" - \"FromDate\" < 366");
                    table.ForeignKey(
                        name: "FK_RevenuePeriods_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateTable(
                name: "RevenuePeriodProperties",
                columns: table => new
                {
                    PeriodId = table.Column<Guid>(type: "uuid", nullable: false),
                    PropertyId = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_RevenuePeriodProperties", x => new { x.PeriodId, x.PropertyId });
                    table.ForeignKey(
                        name: "FK_RevenuePeriodProperties_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Restrict);
                    table.ForeignKey(
                        name: "FK_RevenuePeriodProperties_Properties_PropertyId",
                        column: x => x.PropertyId,
                        principalTable: "Properties",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                    table.ForeignKey(
                        name: "FK_RevenuePeriodProperties_RevenuePeriods_PeriodId",
                        column: x => x.PeriodId,
                        principalTable: "RevenuePeriods",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_PropertyRevenueLimits_OrgId",
                table: "PropertyRevenueLimits",
                column: "OrgId");

            migrationBuilder.CreateIndex(
                name: "UIX_PropertyRevenueLimits_PropertyId",
                table: "PropertyRevenueLimits",
                column: "PropertyId",
                unique: true);

            migrationBuilder.CreateIndex(
                name: "IX_RevenuePeriodProperties_OrgId",
                table: "RevenuePeriodProperties",
                column: "OrgId");

            migrationBuilder.CreateIndex(
                name: "IX_RevenuePeriodProperties_PropertyId",
                table: "RevenuePeriodProperties",
                column: "PropertyId");

            migrationBuilder.CreateIndex(
                name: "IX_RevenuePeriods_OrgId_FromDate",
                table: "RevenuePeriods",
                columns: new[] { "OrgId", "FromDate" });
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "OrgRevenueStrategies");

            migrationBuilder.DropTable(
                name: "PropertyRevenueLimits");

            migrationBuilder.DropTable(
                name: "RevenuePeriodProperties");

            migrationBuilder.DropTable(
                name: "RevenuePeriods");
        }
    }
}
