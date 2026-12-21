using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Npgsql;
using Xunit;

namespace Casazen.Tests.Integration;

public class SuppressionServicePostgresTests
{
    private const string Address = "ospite.doppio@example.com";

    [PostgresFact]
    public async Task AddByHashAsync_AnotherCallInsertsTheSameAddressFirst_OneEntry_ContactFlagged_NoException()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        var hash = CrmTestIndex.Create().Hash(ShowcaseBookingRules.NormalizeEmail(Address));
        var (orgId, contactId) = await SeedAsync(database, hash);

        // The other call has inserted the entry but not committed: this call finds no entry, inserts it and waits on the unique index.
        await using var rival = database.CreateContext();
        await using var transaction = await rival.Database.BeginTransactionAsync();
        rival.SuppressionListEntries.Add(new SuppressionListEntry { OrgId = orgId, EmailHash = hash, Source = "unsubscribe" });
        await rival.SaveChangesAsync();

        var adding = Task.Run(async () =>
        {
            await using var db = database.CreateContext();
            await new SuppressionService(db, CrmTestIndex.Create(), NullLogger<SuppressionService>.Instance)
                .AddByHashAsync(orgId, hash, CrmContactRules.SuppressionSourceComplaint);
        });
        await WaitForALockWaitAsync(database, adding);
        await transaction.CommitAsync();
        await adding;

        await using var verify = database.CreateContext();
        var entry = await verify.SuppressionListEntries.AsNoTracking().SingleAsync(e => e.OrgId == orgId);
        Assert.Equal("unsubscribe", entry.Source);
        var contact = await verify.GuestContacts.AsNoTracking().SingleAsync(c => c.Id == contactId);
        Assert.Equal((true, CrmContactRules.SuppressionSourceComplaint), (contact.IsSuppressed, contact.SuppressedSource));
    }

    [PostgresFact]
    public async Task AddToSuppressionListAsync_TwoConcurrentCalls_OneEntry_NoException()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        var hash = CrmTestIndex.Create().Hash(ShowcaseBookingRules.NormalizeEmail(Address));
        var (orgId, contactId) = await SeedAsync(database, hash);

        async Task AddAsync(string source)
        {
            await using var db = database.CreateContext();
            await new SuppressionService(db, CrmTestIndex.Create(), NullLogger<SuppressionService>.Instance)
                .AddToSuppressionListAsync(orgId, Address, source);
        }

        await Task.WhenAll(AddAsync("unsubscribe"), AddAsync(CrmContactRules.SuppressionSourceComplaint), AddAsync("manual"));

        await using var verify = database.CreateContext();
        Assert.Single(await verify.SuppressionListEntries.AsNoTracking().Where(e => e.OrgId == orgId).ToListAsync());
        Assert.True((await verify.GuestContacts.AsNoTracking().SingleAsync(c => c.Id == contactId)).IsSuppressed);
    }

    private static async Task WaitForALockWaitAsync(PostgresTestDatabase database, Task adding)
    {
        await using var connection = new NpgsqlConnection(database.ConnectionString);
        await connection.OpenAsync();
        var deadline = DateTime.UtcNow.AddSeconds(30);
        while (DateTime.UtcNow < deadline && !adding.IsCompleted)
        {
            await using var command = connection.CreateCommand();
            command.CommandText = "SELECT count(*) FROM pg_stat_activity WHERE datname = current_database() AND wait_event_type = 'Lock'";
            if ((long)(await command.ExecuteScalarAsync())! > 0)
                return;
            await Task.Delay(50);
        }

        if (adding.IsCompleted)
            await adding;
        throw new TimeoutException("The second insert never waited on the unique index.");
    }

    private static async Task<(Guid OrgId, Guid ContactId)> SeedAsync(PostgresTestDatabase database, string hash)
    {
        var org = new OrgEntity
        {
            Name = "Suppression",
            DisplayName = "Suppression",
            Slug = $"suppression-{Guid.NewGuid():N}",
            ContactEmail = "host@example.test",
            IsActive = true,
        };
        var contact = new GuestContact
        {
            OrgId = org.Id,
            Channel = GuestContactChannel.Email,
            Value = Address,
            ValueHash = hash,
            Origin = GuestContactOrigin.CheckIn,
        };
        await using var db = database.CreateContext();
        db.Orgs.Add(org);
        db.GuestContacts.Add(contact);
        await db.SaveChangesAsync();
        return (org.Id, contact.Id);
    }
}
