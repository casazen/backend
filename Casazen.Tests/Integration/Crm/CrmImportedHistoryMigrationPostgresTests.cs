using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Integration;

/// <summary>
/// The migration that keeps the history with no booking behind it, on a real PostgreSQL database with the rows as the previous release left them.
/// A list imported into a profile with no guest becomes its imported stays and linked property (no date when the import wrote 0001-01-01); a
/// welcome lead keeps the properties of a welcome page; the stays of an imported profile merged into another go to the living profile at the end
/// of the merges; a booker profile, an erased shared tombstone, a lead tombstone and a tombstone made from a booking (more than one stay, or its stay
/// is a booking that moved to the survivor) give nothing.
/// </summary>
public class CrmImportedHistoryMigrationPostgresTests
{
    private static readonly DateTime Moment = new(2026, 11, 1, 9, 0, 0, DateTimeKind.Utc);

    [PostgresFact]
    public async Task AddCrmProfileImportedHistory_Backfill_KeepsImportsWelcomePagesAndMergedImports_Test()
    {
        await using var database = await PostgresTestDatabase.CreateAsync("crmimport");
        var org = NewOrg();
        var trullo = NewProperty(org.Id, "Trullo");
        var bianca = NewProperty(org.Id, "Casa Bianca");
        var anna = NewGuest(org.Id, "Anna");
        var bruno = NewGuest(org.Id, "Bruno");
        var carla = NewGuest(org.Id, "Carla");
        var dario = NewGuest(org.Id, "Dario");
        var ids = new Dictionary<string, Guid>(StringComparer.Ordinal);

        await using (var db = database.CreateContext())
        {
            await database.MigrateEmptyToAsync(PreviousMigration(db));
            await LegacyOrgRows.InsertAsync(db, org);
            await LegacyPropertyRows.InsertAsync(db, trullo);
            await LegacyPropertyRows.InsertAsync(db, bianca);
            foreach (var guest in new[] { anna, bruno, carla, dario })
                await LegacyGuestRows.InsertAsync(db, guest);
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO "PropertyWelcomeLinks" ("Id", "OrgId", "PropertyId", "Token", "CreatedAt")
                VALUES ({Guid.NewGuid()}, {org.Id}, {trullo.Id}, {Guid.NewGuid().ToString("N")}, {Moment});
                """);

            async Task ProfileAsync(
                string key,
                int stays,
                DateTime first,
                DateTime last,
                string propertyIdsJson,
                string compositeKeyHash = "set",
                Guid? primaryGuestId = null,
                string? mergedInto = null)
            {
                var id = Guid.NewGuid();
                var composite = compositeKeyHash == "set" ? Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N") : compositeKeyHash;
                Guid? merged = mergedInto is null ? null : ids[mergedInto];
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO "GuestCrmProfiles" ("Id", "OrgId", "CompositeKeyHash", "ConfirmedMarketingEmail", "Country", "Language", "CreatedAt",
                        "UpdatedAt", "FirstStayAt", "LastStayAt", "MarketingConsentEmail", "MarketingConsentWhatsApp", "PropertyIdsJson", "TagsJson",
                        "TotalSpend", "TotalStays", "PrimaryGuestId", "MergedIntoProfileId")
                    VALUES ({id}, {org.Id}, {composite}, '', 'IT', 'it', {Moment}, {Moment}, {first}, {last}, false, false, {propertyIdsJson},
                        '[]', 0, {stays}, {primaryGuestId}, {merged});
                    """);
                ids[key] = id;
            }

            async Task ContactAsync(string profile, GuestContactOrigin origin, GuestConsentSource? source)
            {
                var hash = Guid.NewGuid().ToString("N") + Guid.NewGuid().ToString("N");
                await db.Database.ExecuteSqlAsync($"""
                    INSERT INTO "GuestContacts" ("Id", "OrgId", "GuestCrmProfileId", "Channel", "Value", "ValueHash", "Origin", "LegalBasis",
                        "Confirmation", "ConfirmationSentCount", "ConsentSource", "BasisVersion", "Language", "IsSuppressed", "CreatedAt", "UpdatedAt")
                    VALUES ({Guid.NewGuid()}, {org.Id}, {ids[profile]}, {(int)GuestContactChannel.Email}, {profile + "@example.com"}, {hash},
                        {(int)origin}, {(int)GuestContactLegalBasis.SoftOptIn}, 0, 0, {(int?)source}, 'v1', 'it', false, {Moment}, {Moment});
                    """);
            }

            var july = new DateTime(2025, 7, 1, 0, 0, 0, DateTimeKind.Utc);
            var may = new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc);
            var march = new DateTime(2023, 3, 1, 0, 0, 0, DateTimeKind.Utc);
            var never = DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc);

            await ProfileAsync("import", 1, july, july, $"[\"{trullo.Id}\"]");
            await ContactAsync("import", GuestContactOrigin.Imported, GuestConsentSource.HistoricalImport);
            await ProfileAsync("import-no-date", 0, never, never, $"[\"{trullo.Id.ToString().ToUpperInvariant()}\"]");
            await ContactAsync("import-no-date", GuestContactOrigin.OtaForward, GuestConsentSource.HistoricalImport);
            await ProfileAsync("lead", 0, Moment, Moment, $"[\"{trullo.Id}\",\"{bianca.Id}\"]");
            await ContactAsync("lead", GuestContactOrigin.WelcomePage, GuestConsentSource.WelcomePage);
            await ProfileAsync("booker", 2, may, july, $"[\"{bianca.Id}\"]", primaryGuestId: anna.Id);
            await ContactAsync("booker", GuestContactOrigin.Imported, GuestConsentSource.HistoricalImport);
            await db.Database.ExecuteSqlAsync($"""UPDATE "Guests" SET "GuestCrmProfileId" = {ids["booker"]} WHERE "Id" = {anna.Id};""");

            await ProfileAsync("survivor", 1, july, july, $"[\"{trullo.Id}\"]", primaryGuestId: bruno.Id);
            await db.Database.ExecuteSqlAsync($"""UPDATE "Guests" SET "GuestCrmProfileId" = {ids["survivor"]} WHERE "Id" = {bruno.Id};""");
            await ProfileAsync("merged-import", 1, may, may, $"[\"{bianca.Id}\"]", mergedInto: "survivor");
            await ProfileAsync("merged-erased", 3, march, march, $"[\"{bianca.Id}\"]", compositeKeyHash: "", mergedInto: "survivor");
            await ProfileAsync("merged-lead", 0, Moment, Moment, $"[\"{bianca.Id}\"]", mergedInto: "survivor");

            await ProfileAsync("end", 1, july, july, "[]", primaryGuestId: carla.Id);
            await ProfileAsync("middle", 1, july, july, "[]", primaryGuestId: carla.Id, mergedInto: "end");
            await ProfileAsync("deep-import", 1, march, march, $"[\"{trullo.Id}\"]", mergedInto: "middle");

            await ProfileAsync("host", 1, may, may, $"[\"{bianca.Id}\"]", primaryGuestId: dario.Id);
            await db.Database.ExecuteSqlAsync($"""UPDATE "Guests" SET "GuestCrmProfileId" = {ids["host"]} WHERE "Id" = {dario.Id};""");
            await LegacyBookingRows.InsertAsync(db, new Booking
            {
                Id = Guid.NewGuid(),
                PropertyId = bianca.Id,
                OrgId = org.Id,
                GuestId = dario.Id,
                CheckInDate = may,
                CheckOutDate = may.AddDays(3),
                NumberOfGuests = 2,
                Status = BookingStatus.CheckedOut,
                Source = BookingSource.Direct,
            });
            await ProfileAsync("merged-booked", 1, may, may, $"[\"{bianca.Id}\"]", mergedInto: "host");
            await ProfileAsync("merged-two-stays", 2, march, july, $"[\"{trullo.Id}\"]", mergedInto: "host");

            await db.Database.MigrateAsync();
        }

        await using var after = database.CreateContext();
        Assert.Empty(await after.Database.GetPendingMigrationsAsync());
        var profiles = await after.GuestCrmProfiles.IgnoreQueryFilters().AsNoTracking().ToDictionaryAsync(p => p.Id);
        GuestCrmProfile Of(string key) => profiles[ids[key]];
        string Linked(params Guid[] properties) => "[" + string.Join(",", properties.Select(id => $"\"{id}\"").Order(StringComparer.Ordinal)) + "]";

        Assert.Equal(1, Of("import").ImportedStays);
        Assert.Equal(new DateTime(2025, 7, 1, 0, 0, 0, DateTimeKind.Utc), Of("import").ImportedFirstStayAt);
        Assert.Equal(new DateTime(2025, 7, 1, 0, 0, 0, DateTimeKind.Utc), Of("import").ImportedLastStayAt);
        Assert.Equal(Linked(trullo.Id), Of("import").LinkedPropertyIdsJson);

        Assert.Equal(0, Of("import-no-date").ImportedStays);
        Assert.Null(Of("import-no-date").ImportedFirstStayAt);
        Assert.Null(Of("import-no-date").ImportedLastStayAt);
        Assert.Equal(Linked(trullo.Id), Of("import-no-date").LinkedPropertyIdsJson);

        Assert.Equal(0, Of("lead").ImportedStays);
        Assert.Equal(Linked(trullo.Id), Of("lead").LinkedPropertyIdsJson);

        Assert.Equal(0, Of("booker").ImportedStays);
        Assert.Equal("[]", Of("booker").LinkedPropertyIdsJson);

        Assert.Equal(1, Of("survivor").ImportedStays);
        Assert.Equal(new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc), Of("survivor").ImportedFirstStayAt);
        Assert.Equal(new DateTime(2024, 5, 1, 0, 0, 0, DateTimeKind.Utc), Of("survivor").ImportedLastStayAt);
        Assert.Equal(Linked(bianca.Id), Of("survivor").LinkedPropertyIdsJson);
        Assert.Equal(1, Of("survivor").TotalStays);

        Assert.Equal(1, Of("end").ImportedStays);
        Assert.Equal(new DateTime(2023, 3, 1, 0, 0, 0, DateTimeKind.Utc), Of("end").ImportedFirstStayAt);
        Assert.Equal(new DateTime(2023, 3, 1, 0, 0, 0, DateTimeKind.Utc), Of("end").ImportedLastStayAt);
        Assert.Equal(Linked(trullo.Id), Of("end").LinkedPropertyIdsJson);
        Assert.Equal(0, Of("middle").ImportedStays);
        Assert.Equal(0, Of("host").ImportedStays);
        Assert.Null(Of("host").ImportedFirstStayAt);
        Assert.Equal("[]", Of("host").LinkedPropertyIdsJson);
        Assert.All(
            new[] { "merged-import", "merged-erased", "merged-lead", "deep-import", "merged-booked", "merged-two-stays" },
            key => Assert.Equal(0, Of(key).ImportedStays));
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

    private static Guest NewGuest(Guid orgId, string name) => new()
    {
        Id = Guid.NewGuid(),
        OrgId = orgId,
        FirstName = name,
        LastName = "Rossi",
        Email = $"{name.ToLowerInvariant()}.rossi@example.com",
        CreatedAt = Moment,
        UpdatedAt = Moment,
    };

    private static string PreviousMigration(AppDbContext db)
    {
        var all = db.Database.GetMigrations().ToList();
        var index = all.FindIndex(m => m.EndsWith("_AddCrmProfileImportedHistory", StringComparison.Ordinal));
        Assert.True(index > 0, "AddCrmProfileImportedHistory migration not found.");
        return all[index - 1];
    }
}
