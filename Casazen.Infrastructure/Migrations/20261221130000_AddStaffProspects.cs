using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace Casazen.Infrastructure.Migrations;

// Platform-wide sales records, separate from tenants and guest marketing data.
[DbContext(typeof(AppDbContext))]
[Migration("20261221130000_AddStaffProspects")]
public sealed class AddStaffProspects : Migration
{
    protected override void Up(MigrationBuilder migrationBuilder) => migrationBuilder.Sql("""
        CREATE TABLE staff_prospects (
            id text PRIMARY KEY, profile jsonb NOT NULL,
            unsubscribe uuid NOT NULL UNIQUE
        );
        CREATE UNIQUE INDEX staff_unique_email ON staff_prospects (lower(profile->>'email'))
            WHERE profile->>'email' <> '';
        CREATE UNIQUE INDEX staff_unique_wa ON staff_prospects ((profile->>'whatsapp'))
            WHERE profile->>'whatsapp' <> '';
        CREATE TABLE staff_outreach (
            id uuid PRIMARY KEY, prospect text NOT NULL REFERENCES staff_prospects(id),
            batch uuid NOT NULL, channel text NOT NULL, payload jsonb NOT NULL,
            actor text NOT NULL, created timestamptz NOT NULL DEFAULT now(),
            state text NOT NULL DEFAULT 'queued', changed timestamptz NOT NULL DEFAULT now(),
            UNIQUE (batch, prospect)
        );
        CREATE INDEX staff_queue ON staff_outreach(state, created);
        CREATE INDEX staff_history ON staff_outreach(prospect, created);
        REVOKE ALL ON staff_prospects, staff_outreach FROM PUBLIC;
        ALTER TABLE staff_prospects ENABLE ROW LEVEL SECURITY;
        ALTER TABLE staff_outreach ENABLE ROW LEVEL SECURITY;
        """);

    protected override void Down(MigrationBuilder migrationBuilder) =>
        migrationBuilder.Sql("DROP TABLE staff_outreach, staff_prospects;");
}
