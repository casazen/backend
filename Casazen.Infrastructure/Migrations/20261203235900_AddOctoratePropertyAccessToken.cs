using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Casazen.Infrastructure.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261203235900_AddOctoratePropertyAccessToken")]
public sealed class AddOctoratePropertyAccessToken : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<string>("EncryptedAccessToken", "OctoratePreparations", "text", nullable: true);
        migrationBuilder.AddColumn<DateTime>("TokenExpiresAt", "OctoratePreparations", "timestamp with time zone", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("EncryptedAccessToken", "OctoratePreparations");
        migrationBuilder.DropColumn("TokenExpiresAt", "OctoratePreparations");
    }
}
