using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Casazen.Infrastructure.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261216170000_GuestExtraAgreedTimes")]
public sealed class GuestExtraAgreedTimes : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.AddColumn<int>("AgreedCalendar", "GuestHostExtraOrders", type: "integer", nullable: true);
        migrationBuilder.AddColumn<TimeOnly>("AgreedTime", "GuestHostExtraOrders", type: "time without time zone", nullable: true);
        migrationBuilder.Sql("""
            UPDATE "GuestHostExtraOrders" AS o SET "AgreedCalendar" = e."Calendar"
            FROM "GuestHostExtras" AS e
            WHERE o."OrgId" = e."OrgId" AND o."ExtraId" = e."Id" AND e."Calendar" <> 0
              AND o."Status" IN (0, 1, 2, 6, 7, 8)
            """);
    }

    protected override void Down(MigrationBuilder migrationBuilder)
    {
        migrationBuilder.DropColumn("AgreedTime", "GuestHostExtraOrders");
        migrationBuilder.DropColumn("AgreedCalendar", "GuestHostExtraOrders");
    }
}
