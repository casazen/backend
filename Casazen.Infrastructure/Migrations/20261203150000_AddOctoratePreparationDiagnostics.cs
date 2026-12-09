using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Casazen.Infrastructure.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261203150000_AddOctoratePreparationDiagnostics")]
public sealed class AddOctoratePreparationDiagnostics : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>("CandidateAccommodationIdsJson", "OctoratePreparations", "text", nullable: true);
        migrationBuilder.AddColumn<DateTime>("LastCheckedAt", "OctoratePreparations", "timestamp with time zone", nullable: true);
        migrationBuilder.AddColumn<int>("LastFailedOperation", "OctoratePreparations", "integer", nullable: true);
        migrationBuilder.AddColumn<int>("LastUpstreamStatusCode", "OctoratePreparations", "integer", nullable: true);
        migrationBuilder.AddColumn<string>("ProductSelectionId", "OctoratePreparations", "character varying(64)", maxLength: 64, nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("CandidateAccommodationIdsJson", "OctoratePreparations");
        migrationBuilder.DropColumn("LastCheckedAt", "OctoratePreparations");
        migrationBuilder.DropColumn("LastFailedOperation", "OctoratePreparations");
        migrationBuilder.DropColumn("LastUpstreamStatusCode", "OctoratePreparations");
        migrationBuilder.DropColumn("ProductSelectionId", "OctoratePreparations");
    }
}
