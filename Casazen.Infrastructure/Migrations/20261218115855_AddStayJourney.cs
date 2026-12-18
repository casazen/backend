using System;
using Microsoft.EntityFrameworkCore.Migrations;

#nullable disable

namespace Casazen.Infrastructure.Migrations
{
    /// <inheritdoc />
    public partial class AddStayJourney : Migration
    {
        /// <inheritdoc />
        protected override void Up(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.AddColumn<DateTime>(
                name: "CheckInManualReminderAt",
                table: "Bookings",
                type: "timestamp with time zone",
                nullable: true);

            migrationBuilder.CreateTable(
                name: "StayJourneySettings",
                columns: table => new
                {
                    Id = table.Column<Guid>(type: "uuid", nullable: false),
                    OrgId = table.Column<Guid>(type: "uuid", nullable: false),
                    BlockedThresholdHours = table.Column<int>(type: "integer", nullable: false),
                    DisabledSteps = table.Column<string>(type: "character varying(200)", maxLength: 200, nullable: false),
                    RemindSevenDaysBefore = table.Column<bool>(type: "boolean", nullable: false),
                    RemindTwoDaysBefore = table.Column<bool>(type: "boolean", nullable: false),
                    RemindArrivalDayAt10 = table.Column<bool>(type: "boolean", nullable: false),
                    UpdatedByUserId = table.Column<string>(type: "character varying(255)", maxLength: 255, nullable: true),
                    CreatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false),
                    UpdatedAt = table.Column<DateTime>(type: "timestamp with time zone", nullable: false)
                },
                constraints: table =>
                {
                    table.PrimaryKey("PK_StayJourneySettings", x => x.Id);
                    table.ForeignKey(
                        name: "FK_StayJourneySettings_Orgs_OrgId",
                        column: x => x.OrgId,
                        principalTable: "Orgs",
                        principalColumn: "Id",
                        onDelete: ReferentialAction.Cascade);
                });

            migrationBuilder.CreateIndex(
                name: "IX_StayJourneySettings_OrgId",
                table: "StayJourneySettings",
                column: "OrgId",
                unique: true);
        }

        /// <inheritdoc />
        protected override void Down(MigrationBuilder migrationBuilder)
        {
            migrationBuilder.DropTable(
                name: "StayJourneySettings");

            migrationBuilder.DropColumn(
                name: "CheckInManualReminderAt",
                table: "Bookings");
        }
    }
}
