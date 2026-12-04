using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Casazen.Infrastructure.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261204003000_AddOctoratePreparationObservations")]
public sealed class AddOctoratePreparationObservations : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<DateTime>("AccommodationVerifiedAt", "OctoratePreparations", "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<string>("VerifiedLicenseTier", "OctoratePreparations", "character varying(40)", maxLength: 40, nullable: true);
        migrationBuilder.AddColumn<int>("VerifiedRoomsLimit", "OctoratePreparations", "integer", nullable: true);
        migrationBuilder.AddColumn<DateOnly>("VerifiedLicenseExpiry", "OctoratePreparations", "date", nullable: true);
        migrationBuilder.AddColumn<int>("InventoryRoomCount", "OctoratePreparations", "integer", nullable: true);
        migrationBuilder.AddColumn<string>("LicenseApiPermission", "OctoratePreparations", "character varying(12)", maxLength: 12, nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("AccommodationVerifiedAt", "OctoratePreparations");
        migrationBuilder.DropColumn("VerifiedLicenseTier", "OctoratePreparations");
        migrationBuilder.DropColumn("VerifiedRoomsLimit", "OctoratePreparations");
        migrationBuilder.DropColumn("VerifiedLicenseExpiry", "OctoratePreparations");
        migrationBuilder.DropColumn("InventoryRoomCount", "OctoratePreparations");
        migrationBuilder.DropColumn("LicenseApiPermission", "OctoratePreparations");
    }
}
