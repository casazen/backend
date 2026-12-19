using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Xunit;

namespace Casazen.Tests.Integration.Octorate;

public class ChannelManagerAuthCodeMigrationPostgresTests : IAsyncLifetime
{
    private const string Before = "20261218203110_AddOwnerChargeBookingId";
    private const string Rename = "20261218221500_RenameChannelManagerAuthCode";

    private PostgresTestDatabase? _database;

    public async Task InitializeAsync() => _database = await PostgresTestDatabase.CreateAsync();

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    [PostgresFact]
    public async Task RenameChannelManagerAuthCode_RewritesOnlyExactCodesInFailureColumns_AndDownRestoresThem()
    {
        await _database!.MigrateEmptyToAsync(Before);
        await using var db = _database.CreateContext();
        var migrator = db.GetService<IMigrator>();

        await db.Database.ExecuteSqlRawAsync("""
            CREATE TABLE "TestRefusals" (
                "Id" integer PRIMARY KEY,
                "ErrorCode" text,
                "SkipReason" character varying(64),
                "LastSyncError" character varying(10),
                "Notes" text);
            INSERT INTO "TestRefusals" VALUES
                (1, 'octorate_auth_failed', 'octorate_auth_failed', NULL, 'octorate_auth_failed'),
                (2, 'octorate_auth_failed: refused by the TEST channel', 'octorate_unavailable', NULL, NULL);
            CREATE VIEW "TestRefusalsView" AS SELECT "Id", "ErrorCode" FROM "TestRefusals";
            """);

        await migrator.MigrateAsync(Rename);

        Assert.Equal(
            ["1|cm_auth_failed|cm_auth_failed|octorate_auth_failed", "2|octorate_auth_failed: refused by the TEST channel|octorate_unavailable|"],
            await RowsAsync(db));

        await migrator.MigrateAsync(Before);

        Assert.Equal(
            ["1|octorate_auth_failed|octorate_auth_failed|octorate_auth_failed", "2|octorate_auth_failed: refused by the TEST channel|octorate_unavailable|"],
            await RowsAsync(db));
    }

    private static async Task<List<string>> RowsAsync(DbContext db) =>
        await db.Database
            .SqlQueryRaw<string>("""
                SELECT concat_ws('|', "Id", "ErrorCode", "SkipReason", coalesce("Notes", '')) AS "Value"
                FROM "TestRefusals" ORDER BY "Id"
                """)
            .ToListAsync();
}
