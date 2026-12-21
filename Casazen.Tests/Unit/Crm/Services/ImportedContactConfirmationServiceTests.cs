using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Jobs;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Email;
using Hangfire;
using Hangfire.Common;
using Hangfire.States;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

/// <summary>
/// The confirmation asked for a whole imported list. It writes to people who never asked, so it takes only the imported addresses with a
/// declared consent or soft opt-in, never asked, not withdrawn, not confirmed, at the houses the caller reaches; it asks each one once, even
/// when the job runs again; and it stops at the daily limit of the org, counted when the job starts sending.
/// </summary>
public class ImportedContactConfirmationServiceTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task ImportedConfirmation_WholeOrg_AsksEveryImportedAddressToConfirmOnce_Test()
    {
        using var world = await World.CreateAsync();

        var request = await world.Service.RequestAsync(new HostScope(world.OrgId), null, Ct);

        Assert.Equal(new ImportedConfirmationRequest(3, 0), request);
        var ids = Assert.Single(world.Jobs);
        Assert.True(ids.ToHashSet().SetEquals([world.Ids["trullo-optin"], world.Ids["trullo-consent"], world.Ids["bianca-consent"]]));

        Assert.Equal(3, await world.Service.SendAsync(world.OrgId, ids, Ct));
        Assert.Equal(0, await world.Service.SendAsync(world.OrgId, ids, Ct));
        var sent = world.Queue.Snapshot();
        Assert.Equal(3, sent.Count);
        Assert.All(sent, mail => Assert.StartsWith("Vuoi ricevere le offerte di", mail.Content.Subject, StringComparison.Ordinal));

        world.Jobs.Clear();
        Assert.Equal(new ImportedConfirmationRequest(0, 0), await world.Service.RequestAsync(new HostScope(world.OrgId), null, Ct));
        Assert.Empty(world.Jobs);
    }

    [Fact]
    public async Task ImportedConfirmation_LimitedCaller_AsksOnlyAtTheHousesItReaches_Test()
    {
        using var world = await World.CreateAsync();
        var collaborator = new HostScope(world.OrgId, GrantedToUserId: CrmProfileApiWorld.Collaborator);

        var forbidden = await Assert.ThrowsAsync<DomainForbiddenException>(() => world.Service.RequestAsync(collaborator, world.BiancaId, Ct));
        Assert.Equal("property_unavailable", forbidden.Code);
        Assert.Empty(world.Jobs);

        Assert.Equal(new ImportedConfirmationRequest(2, 0), await world.Service.RequestAsync(collaborator, world.TrulloId, Ct));
        Assert.True(world.Jobs[0].ToHashSet().SetEquals([world.Ids["trullo-optin"], world.Ids["trullo-consent"]]));
        Assert.Equal(new ImportedConfirmationRequest(2, 0), await world.Service.RequestAsync(collaborator, null, Ct));
        Assert.True(world.Jobs[1].ToHashSet().SetEquals(world.Jobs[0]));
    }

    [Fact]
    public async Task ImportedConfirmation_DailyLimit_HoldsAcrossRequestsAndJobs_Test()
    {
        using var world = await World.CreateAsync(dailyLimit: 2);
        var orgWide = new HostScope(world.OrgId);

        Assert.Equal(new ImportedConfirmationRequest(2, 1), await world.Service.RequestAsync(orgWide, null, Ct));
        Assert.Equal(2, await world.Service.SendAsync(world.OrgId, world.Ids.Values.ToArray(), Ct));
        Assert.Equal(2, world.Queue.Snapshot().Count);
        Assert.Equal(new ImportedConfirmationRequest(0, 1), await world.Service.RequestAsync(orgWide, null, Ct));

        world.Clock.Advance(TimeSpan.FromDays(1));
        Assert.Equal(new ImportedConfirmationRequest(1, 0), await world.Service.RequestAsync(orgWide, null, Ct));
        Assert.Equal(1, await world.Service.SendAsync(world.OrgId, world.Jobs[^1], Ct));
        Assert.Equal(3, world.Queue.Snapshot().Count);
    }

    private sealed class World : IDisposable
    {
        private World(AppDbContext db, FakeTimeProvider clock, int dailyLimit)
        {
            Db = db;
            Clock = clock;
            var options = Options.Create(new CrmOptions { ImportConfirmationDailyLimit = dailyLimit });
            var client = new Mock<IBackgroundJobClient>();
            client.Setup(c => c.Create(It.IsAny<Job>(), It.IsAny<IState>()))
                .Callback<Job, IState>((job, _) =>
                {
                    Assert.Equal(typeof(ImportedContactConfirmationJob), job.Type);
                    Jobs.Add((Guid[])job.Args[1]);
                })
                .Returns("job-1");
            var confirmation = new MarketingConfirmationService(
                db,
                new MarketingConfirmationLinks(
                    new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?> { ["SIGNED_LINK_SECRET"] = "a-long-random-secret-of-the-signed-links" }).Build(),
                    options,
                    clock),
                EmailTestHelpers.Links(),
                Queue,
                CrmTestWorld.Contacts(db, clock),
                options,
                clock,
                NullLogger<MarketingConfirmationService>.Instance);
            Service = new ImportedContactConfirmationService(
                db,
                CrmProfileApiWorld.ReadService(db, clock),
                confirmation,
                client.Object,
                options,
                clock,
                NullLogger<ImportedContactConfirmationService>.Instance, configuration: CommercialTestWorkspace.Configuration);
        }

        public Guid OrgId { get; } = Guid.NewGuid();

        public Guid TrulloId { get; private set; }

        public Guid BiancaId { get; private set; }

        public Dictionary<string, Guid> Ids { get; } = new(StringComparer.Ordinal);

        public List<Guid[]> Jobs { get; } = [];

        public RecordingEmailQueue Queue { get; } = new();

        public AppDbContext Db { get; }

        public FakeTimeProvider Clock { get; }

        public ImportedContactConfirmationService Service { get; }

        public static async Task<World> CreateAsync(int dailyLimit = 200)
        {
            var world = new World(CrmTestWorld.Open(CrmTestWorld.NewStore()), CrmTestWorld.Clock(), dailyLimit);
            await world.SeedAsync();
            return world;
        }

        public void Dispose() => Db.Dispose();

        private async Task SeedAsync()
        {
            Db.Orgs.Add(CommercialTestWorkspace.Create(OrgId, "crm"));
            var trullo = CrmProfileApiWorld.AddHouse(Db, OrgId, "Trullo");
            var bianca = CrmProfileApiWorld.AddHouse(Db, OrgId, "Casa Bianca");
            TrulloId = trullo.Id;
            BiancaId = bianca.Id;
            Db.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = OrgId, UserId = CrmProfileApiWorld.Collaborator, PropertyId = trullo.Id });

            Imported("trullo-optin", trullo, GuestContactLegalBasis.SoftOptIn);
            Imported("trullo-consent", trullo, GuestContactLegalBasis.Consent);
            Imported("trullo-service", trullo, GuestContactLegalBasis.ServiceOnly);
            Imported("trullo-asked", trullo, GuestContactLegalBasis.Consent).ConfirmationSentCount = 1;
            Imported("trullo-withdrawn", trullo, GuestContactLegalBasis.SoftOptIn).IsSuppressed = true;
            Imported("trullo-confirmed", trullo, GuestContactLegalBasis.Consent).Confirmation = GuestContactConfirmation.Confirmed;
            Imported("bianca-consent", bianca, GuestContactLegalBasis.Consent);

            var guestOfTrullo = CrmProfileApiWorld.AddPerson(Db, OrgId, "Diretto", "Trullo", trullo);
            CrmProfileApiWorld.AddContact(
                Db, OrgId, guestOfTrullo.Profile.Id, GuestContactChannel.Email, "diretto@example.com", GuestContactOrigin.DirectBooking, GuestContactLegalBasis.SoftOptIn, guestId: guestOfTrullo.Guest.Id);

            await Db.SaveChangesAsync(Ct);
            foreach (var key in new[] { "trullo-service", "trullo-asked", "trullo-withdrawn", "trullo-confirmed" })
                Ids.Remove(key);
        }

        private GuestContact Imported(string key, Property house, GuestContactLegalBasis basis)
        {
            var profile = CrmProfileApiWorld.NewProfile(OrgId, null, stays: 1, spend: 0m);
            profile.PropertyIdsJson = $"[\"{house.Id}\"]";
            profile.LinkedPropertyIdsJson = profile.PropertyIdsJson;
            Db.GuestCrmProfiles.Add(profile);
            var contact = CrmProfileApiWorld.AddContact(
                Db, OrgId, profile.Id, GuestContactChannel.Email, $"{key}@example.com", GuestContactOrigin.Imported, basis, propertyId: house.Id);
            contact.ConsentSource = GuestConsentSource.HistoricalImport;
            contact.Language = "it";
            Ids[key] = contact.Id;
            return contact;
        }
    }
}
