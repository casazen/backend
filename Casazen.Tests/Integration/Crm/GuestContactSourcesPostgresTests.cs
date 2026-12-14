using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Data.Configurations;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Npgsql;
using Xunit;

namespace Casazen.Tests.Integration;

/// <summary>
/// Where each CRM contact was given, on a real PostgreSQL database. The migration that adds the table writes the sources it can prove from the
/// rows already there: the guest of every contact given by a guest, and the house of an imported line whose profile has no guest and names
/// exactly one house of the same org. Once a guest is linked to the profile its houses are those of the bookings, not of the list. Every other
/// contact stays without a source, so a caller limited to some houses does not see it (fail closed). The table
/// refuses a source with no guest and no house, or with both, and the same guest or house twice for a contact.
/// </summary>
public class GuestContactSourcesPostgresTests
{
    private static readonly DateTime Moment = new(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);

    [PostgresFact]
    public async Task AddGuestContactSources_Backfill_WritesOnlyTheSourcesItCanProve_Test()
    {
        await using var database = await PostgresTestDatabase.CreateAsync("contactsrc");
        var org = NewOrg();
        var otherOrg = NewOrg();
        var trullo = NewProperty(org.Id, "Trullo");
        var bianca = NewProperty(org.Id, "Casa Bianca");
        var foreign = NewProperty(otherOrg.Id, "Altrove");
        var guest = new Guest
        {
            Id = Guid.NewGuid(),
            OrgId = org.Id,
            FirstName = "Anna",
            LastName = "Rossi",
            Email = "anna.rossi@example.com",
            CreatedAt = Moment,
            UpdatedAt = Moment,
        };
        var bookedLater = new Guest
        {
            Id = Guid.NewGuid(),
            OrgId = org.Id,
            FirstName = "Bruno",
            LastName = "Verdi",
            Email = "bruno.verdi@example.com",
            CreatedAt = Moment,
            UpdatedAt = Moment,
        };
        var contacts = new Dictionary<string, Guid>(StringComparer.Ordinal);
        await using (var db = database.CreateContext())
        {
            await database.MigrateEmptyToAsync(PreviousMigration(db));
            foreach (var row in new[] { org, otherOrg })
                await LegacyOrgRows.InsertAsync(db, row);
            foreach (var row in new[] { trullo, bianca, foreign })
                await LegacyPropertyRows.InsertAsync(db, row);
            await LegacyGuestRows.InsertAsync(db, guest);
            await LegacyGuestRows.InsertAsync(db, bookedLater);

            async Task ContactAsync(
                string key,
                string propertyIdsJson,
                GuestContactOrigin origin,
                GuestConsentSource? consentSource,
                Guid? guestId,
                Guid? guestOfProfile = null)
            {
                var profileId = Guid.NewGuid();
                var contactId = Guid.NewGuid();
                var composite = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                var hash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                var value = $"{key}@example.com";
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO "GuestCrmProfiles" ("Id", "OrgId", "CompositeKeyHash", "ConfirmedMarketingEmail", "Country", "Language", "CreatedAt",
                        "UpdatedAt", "FirstStayAt", "LastStayAt", "MarketingConsentEmail", "MarketingConsentWhatsApp", "PropertyIdsJson", "TagsJson",
                        "TotalSpend", "TotalStays")
                    VALUES ({profileId}, {org.Id}, {composite}, '', 'IT', 'it', {Moment}, {Moment}, {Moment}, {Moment}, false, false, {propertyIdsJson},
                        '[]', 0, 1);
                    """);
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO "GuestContacts" ("Id", "OrgId", "GuestCrmProfileId", "GuestId", "Channel", "Value", "ValueHash", "Origin", "LegalBasis",
                        "Confirmation", "ConfirmationSentCount", "ConsentSource", "BasisVersion", "Language", "IsSuppressed", "CreatedAt", "UpdatedAt")
                    VALUES ({contactId}, {org.Id}, {profileId}, {guestId}, {(int)GuestContactChannel.Email}, {value}, {hash}, {(int)origin},
                        {(int)GuestContactLegalBasis.SoftOptIn}, 0, 0, {(int?)consentSource}, 'v1', 'it', false, {Moment}, {Moment});
                    """);
                if (guestOfProfile is { } linked)
                    await db.Database.ExecuteSqlAsync($"""UPDATE "Guests" SET "GuestCrmProfileId" = {profileId} WHERE "Id" = {linked};""");
                contacts[key] = contactId;
            }

            await ContactAsync("ospite", "[]", GuestContactOrigin.CheckIn, null, guest.Id);
            await ContactAsync("lista", $"[\"{trullo.Id}\"]", GuestContactOrigin.Imported, GuestConsentSource.HistoricalImport, null);
            await ContactAsync("lista-maiuscole", $" [ \"{bianca.Id.ToString().ToUpperInvariant()}\" ] ", GuestContactOrigin.OtaForward, GuestConsentSource.HistoricalImport, null);
            await ContactAsync("lista-due-case", $"[\"{trullo.Id}\",\"{bianca.Id}\"]", GuestContactOrigin.Imported, GuestConsentSource.HistoricalImport, null);
            await ContactAsync("lista-altra-org", $"[\"{foreign.Id}\"]", GuestContactOrigin.Imported, GuestConsentSource.HistoricalImport, null);
            await ContactAsync("benvenuto", $"[\"{trullo.Id}\"]", GuestContactOrigin.WelcomePage, GuestConsentSource.WelcomePage, null);
            await ContactAsync("a-mano", $"[\"{trullo.Id}\"]", GuestContactOrigin.Manual, null, null);
            await ContactAsync(
                "lista-poi-prenotata", $"[\"{bianca.Id}\"]", GuestContactOrigin.Imported, GuestConsentSource.HistoricalImport, null, bookedLater.Id);

            await db.Database.MigrateAsync();
        }

        await using (var after = database.CreateContext())
        {
            Assert.Empty(await after.Database.GetPendingMigrationsAsync());
            var sources = await after.GuestContactSources.IgnoreQueryFilters().AsNoTracking().ToListAsync();
            Assert.Equal(3, sources.Count);
            Assert.All(sources, source => Assert.Equal(org.Id, source.OrgId));
            Assert.Equal(guest.Id, Assert.Single(sources, s => s.GuestContactId == contacts["ospite"]).GuestId);
            Assert.Equal(trullo.Id, Assert.Single(sources, s => s.GuestContactId == contacts["lista"]).PropertyId);
            Assert.Equal(bianca.Id, Assert.Single(sources, s => s.GuestContactId == contacts["lista-maiuscole"]).PropertyId);
        }

        await AssertRefusedAsync(database, new GuestContactSource { OrgId = org.Id, GuestContactId = contacts["a-mano"] }, PostgresErrorCodes.CheckViolation);
        await AssertRefusedAsync(
            database,
            new GuestContactSource { OrgId = org.Id, GuestContactId = contacts["a-mano"], GuestId = guest.Id, PropertyId = trullo.Id },
            PostgresErrorCodes.CheckViolation);
        await AssertRefusedAsync(
            database,
            new GuestContactSource { OrgId = org.Id, GuestContactId = contacts["ospite"], GuestId = guest.Id },
            PostgresErrorCodes.UniqueViolation,
            GuestContactSourceConfiguration.GuestIndexName);
        await AssertRefusedAsync(
            database,
            new GuestContactSource { OrgId = org.Id, GuestContactId = contacts["lista"], PropertyId = trullo.Id },
            PostgresErrorCodes.UniqueViolation,
            GuestContactSourceConfiguration.PropertyIndexName);
    }

    private static OrgEntity NewOrg() => new()
    {
        Id = Guid.NewGuid(),
        Name = "Org Test",
        Slug = $"org-{Guid.NewGuid():N}",
        DisplayName = "Org Test",
        ContactEmail = "org@example.com",
        PlanTier = PlanTier.Starter,
        IsActive = true,
    };

    private static Property NewProperty(Guid orgId, string name) => new()
    {
        Id = Guid.NewGuid(),
        OrgId = orgId,
        OwnerId = "auth0|titolare",
        Name = name,
        Address = $"Via {name} 1",
        City = "Bari",
        PostalCode = "70100",
        Timezone = "Europe/Rome",
        IsActive = true,
        CreatedAt = Moment,
        UpdatedAt = Moment,
    };

    private static async Task AssertRefusedAsync(PostgresTestDatabase database, GuestContactSource row, string sqlState, string? constraint = null)
    {
        row.CreatedAt = Moment;
        await using var db = database.CreateContext();
        db.GuestContactSources.Add(row);
        var failure = await Assert.ThrowsAsync<DbUpdateException>(() => db.SaveChangesAsync());
        var postgres = Assert.IsType<PostgresException>(failure.InnerException);
        Assert.Equal(sqlState, postgres.SqlState);
        if (constraint is not null)
            Assert.Equal(constraint, postgres.ConstraintName);
    }

    private static string PreviousMigration(AppDbContext db)
    {
        var all = db.Database.GetMigrations().ToList();
        var index = all.FindIndex(m => m.EndsWith("_AddGuestContactSources", StringComparison.Ordinal));
        Assert.True(index > 0, "AddGuestContactSources migration not found.");
        return all[index - 1];
    }
}
