using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Options;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Email;
using Casazen.Tests.Unit.Services;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;
using PlanTierEnum = Casazen.Core.Entities.Enums.PlanTier;

namespace Casazen.Tests.Integration;

/// <summary>
/// The daily limit of the confirmation asked for imported lists, on a real PostgreSQL database. Two requests for different lists queue two jobs
/// with different addresses, and Hangfire may run them on two workers at once: each would count the sends of the day before the other sent
/// anything. The jobs of one org send one after the other, so together they never pass the limit.
/// </summary>
public class ImportedContactConfirmationConcurrencyPostgresTests : IAsyncLifetime
{
    private const int DailyLimit = 3;

    private PostgresTestDatabase? _database;

    public async Task InitializeAsync() => _database = await PostgresTestDatabase.CreateMigratedAsync();

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    [PostgresFact]
    public async Task ImportedConfirmation_TwoJobsOfDifferentListsTogether_StayWithinTheDailyLimit_Test()
    {
        var (orgId, first, second) = await SeedAsync(perList: DailyLimit);
        var queue = new RecordingEmailQueue();
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        var jobs = new[] { first, second }
            .Select(async ids =>
            {
                await using var db = _database!.CreateContext();
                var service = NewService(db, queue);
                await start.Task;
                return await service.SendAsync(orgId, ids, CancellationToken.None);
            })
            .ToList();
        start.SetResult();
        var queued = await Task.WhenAll(jobs);

        Assert.Equal(DailyLimit, queued.Sum());
        Assert.Equal(DailyLimit, queue.Snapshot().Count);
        await using var check = _database!.CreateContext();
        Assert.Equal(DailyLimit, await check.GuestContacts.CountAsync(c => c.OrgId == orgId && c.ConfirmationSentCount == 1));
    }

    private static ImportedContactConfirmationService NewService(AppDbContext db, RecordingEmailQueue queue)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["SIGNED_LINK_SECRET"] = "a-long-random-secret-of-the-signed-links" })
            .Build();
        var crm = Options.Create(new CrmOptions { ImportConfirmationDailyLimit = DailyLimit });
        var confirmation = new MarketingConfirmationService(
            db,
            new MarketingConfirmationLinks(configuration, crm, TimeProvider.System),
            EmailTestHelpers.Links(),
            queue,
            CrmTestWorld.Contacts(db, TimeProvider.System),
            crm,
            TimeProvider.System,
            NullLogger<MarketingConfirmationService>.Instance);
        return new ImportedContactConfirmationService(
            db,
            CrmProfileApiWorld.ReadService(db, TimeProvider.System),
            confirmation,
            Mock.Of<IBackgroundJobClient>(),
            crm,
            TimeProvider.System,
            NullLogger<ImportedContactConfirmationService>.Instance);
    }

    private async Task<(Guid OrgId, Guid[] First, Guid[] Second)> SeedAsync(int perList)
    {
        await using var db = _database!.CreateContext();
        var org = new OrgEntity
        {
            Name = "Lists Org",
            Slug = $"lst-{Guid.NewGuid():N}",
            DisplayName = "Lists Org",
            ContactEmail = "lst@example.com",
            PlanTier = PlanTierEnum.Starter,
            IsActive = true,
        };
        db.Orgs.Add(org);
        var trullo = CrmProfileApiWorld.AddHouse(db, org.Id, "Trullo");
        var bianca = CrmProfileApiWorld.AddHouse(db, org.Id, "Casa Bianca");

        Guid[] List(Property house) => Enumerable.Range(0, perList)
            .Select(index =>
            {
                var profile = CrmProfileApiWorld.NewProfile(org.Id, null, stays: 1, spend: 0m);
                db.GuestCrmProfiles.Add(profile);
                var contact = CrmProfileApiWorld.AddContact(
                    db,
                    org.Id,
                    profile.Id,
                    GuestContactChannel.Email,
                    $"lista.{index}.{Guid.NewGuid():N}@example.com",
                    GuestContactOrigin.Imported,
                    GuestContactLegalBasis.Consent,
                    propertyId: house.Id);
                contact.ConsentSource = GuestConsentSource.HistoricalImport;
                contact.Language = "it";
                return contact.Id;
            })
            .ToArray();

        var first = List(trullo);
        var second = List(bianca);
        await db.SaveChangesAsync();
        return (org.Id, first, second);
    }
}
