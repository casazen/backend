using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Casazen.Infrastructure.Migrations;

[DbContext(typeof(AppDbContext))]
[Migration("20261224130000_AddRoss1000DayCapacities")]
public sealed class AddRoss1000DayCapacities : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE "Ross1000DayCapacities" (
            "OrgId" uuid NOT NULL,
            "PropertyId" uuid NOT NULL REFERENCES "Properties" ("Id") ON DELETE CASCADE,
            "Day" date NOT NULL,
            "Open" boolean NOT NULL,
            "OccupiedRooms" integer NOT NULL,
            "AvailableRooms" integer NOT NULL,
            "AvailableBeds" integer NOT NULL,
            "UpdatedAt" timestamptz NOT NULL DEFAULT now(),
            PRIMARY KEY ("OrgId", "PropertyId", "Day")
        );
        """);

    protected override void Down(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        DROP TABLE "Ross1000DayCapacities";
        """);
}
