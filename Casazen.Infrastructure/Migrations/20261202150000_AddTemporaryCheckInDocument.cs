using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Casazen.Infrastructure.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261202150000_AddTemporaryCheckInDocument")]
public sealed class AddTemporaryCheckInDocument : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<bool>("CheckInDocumentIsSingle", "GuestCheckInSessions", "boolean", nullable: false, defaultValue: false);
        migrationBuilder.AddColumn<byte[]>("EncryptedCheckInDocumentBack", "GuestCheckInSessions", "bytea", nullable: true);
        migrationBuilder.AddColumn<byte[]>("EncryptedCheckInDocumentFront", "GuestCheckInSessions", "bytea", nullable: true);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("CheckInDocumentIsSingle", "GuestCheckInSessions");
        migrationBuilder.DropColumn("EncryptedCheckInDocumentBack", "GuestCheckInSessions");
        migrationBuilder.DropColumn("EncryptedCheckInDocumentFront", "GuestCheckInSessions");
    }
}
