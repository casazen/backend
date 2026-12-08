using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Casazen.Tests.Integration;

/// <summary>
/// The nightly reconcile on a real PostgreSQL database, with the advisory lock, the foreign keys and the order check of the proposals enforced:
/// a booking whose departure day passed becomes a stay, a no-show stops counting, an imported history with no booking is kept, and the guest and
/// the proposal left on a merged profile move to the profile that took its place. A second run finds nothing to write.
/// </summary>
public class CrmProfileReconcilePostgresTests : IAsyncLifetime
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private PostgresTestDatabase? _database;

    public async Task InitializeAsync()
    {
        _database = await PostgresTestDatabase.CreateMigratedAsync("crmreconcile");
    }

    public async Task DisposeAsync()
    {
        if (_database is not null)
            await _database.DisposeAsync();
    }

    [PostgresFact]
    public async Task ReconcileOrg_EndedStayNoShowImportAndStrandedRows_FollowTheCalendarAndTheMerges_Test()
    {
        var clock = CrmTestWorld.Clock();
        var suffix = Guid.NewGuid().ToString("N")[..8];
        Guid orgId, houseId, endedId, noShowId, importedId, goneId, carlaId, proposalId;
        await using (var seed = _database!.CreateContext())
        {
            var org = HostScopeScenario.NewOrg("Casa CRM", $"crm-reconcile-{suffix}");
            var owner = HostScopeScenario.NewUser($"auth0|crm-reconcile-{suffix}", org.Id, UserRole.PropertyOwner);
            seed.Orgs.Add(org);
            seed.Users.Add(owner);
            await seed.SaveChangesAsync(Ct);
            var house = HostScopeScenario.NewProperty(org.Id, owner.Id, "Trullo");
            seed.Properties.Add(house);
            await seed.SaveChangesAsync(Ct);
            orgId = org.Id;
            houseId = house.Id;

            var anna = CrmTestWorld.AddGuest(seed, orgId, "Anna", "Rossi", "anna.rossi@example.com");
            CrmTestWorld.AddBooking(seed, anna, houseId, BookingStatus.Confirmed, BookingSource.Direct, -5, 4, 400m);
            var bruno = CrmTestWorld.AddGuest(seed, orgId, "Bruno", "Verdi", "bruno.verdi@example.com");
            CrmTestWorld.AddBooking(seed, bruno, houseId, BookingStatus.Confirmed, BookingSource.Direct, -9, 2, 300m).NoShowAt = CrmTestWorld.Day(-8);
            var carla = CrmTestWorld.AddGuest(seed, orgId, "Carla", "Bianchi", "carla.bianchi@example.com");
            CrmTestWorld.AddBooking(seed, carla, houseId, BookingStatus.CheckedOut, BookingSource.Airbnb, -20, 2, 150m);
            await seed.SaveChangesAsync(Ct);
            carlaId = carla.Id;

            var ended = CrmProfileApiWorld.NewProfile(orgId, anna.Id, stays: 0, spend: 0m);
            var noShow = CrmProfileApiWorld.NewProfile(orgId, bruno.Id, stays: 1, spend: 300m);
            noShow.CreatedAt = CrmTestWorld.Day(-40);
            var imported = CrmProfileApiWorld.NewProfile(orgId, null, stays: 0, spend: 0m);
            imported.ImportedStays = 2;
            imported.ImportedFirstStayAt = CrmTestWorld.Day(-700);
            imported.ImportedLastStayAt = CrmTestWorld.Day(-300);
            imported.LinkedPropertyIdsJson = JsonSerializer.Serialize(new[] { houseId });
            seed.GuestCrmProfiles.AddRange(ended, noShow, imported);
            await seed.SaveChangesAsync(Ct);

            var gone = CrmProfileApiWorld.NewProfile(orgId, null, stays: 1, spend: 150m);
            gone.MergedIntoProfileId = ended.Id;
            seed.GuestCrmProfiles.Add(gone);
            await seed.SaveChangesAsync(Ct);

            anna.GuestCrmProfileId = ended.Id;
            bruno.GuestCrmProfileId = noShow.Id;
            carla.GuestCrmProfileId = gone.Id;
            var (a, b) = GuestMatchRules.OrderPair(gone.Id, noShow.Id);
            var proposal = new GuestMergeCandidate
            {
                OrgId = orgId,
                ProfileAId = a,
                ProfileBId = b,
                Score = 70,
                ReasonsJson = GuestMatchRules.ReasonsJson([GuestMatchRules.SamePhone]),
                Status = GuestMergeStatus.Proposed,
                CreatedAt = CrmTestWorld.Day(-3),
            };
            seed.GuestMergeCandidates.Add(proposal);
            await seed.SaveChangesAsync(Ct);

            endedId = ended.Id;
            noShowId = noShow.Id;
            importedId = imported.Id;
            goneId = gone.Id;
            proposalId = proposal.Id;
        }

        await using (var db = _database.CreateContext())
        {
            var outcome = await new CrmProfileReconciler(db, clock, NullLogger<CrmProfileReconciler>.Instance).ReconcileOrgAsync(orgId, () => false, Ct);
            Assert.True(outcome.Completed);
            Assert.Equal(1, outcome.GuestsMoved);
            Assert.Equal(1, outcome.ProposalsMoved);
            Assert.Equal(3, outcome.ProfilesRead);
        }

        await using (var check = _database.CreateContext())
        {
            var profiles = await check.GuestCrmProfiles.IgnoreQueryFilters().AsNoTracking().Where(p => p.OrgId == orgId).ToDictionaryAsync(p => p.Id, Ct);
            var house = $"[\"{houseId}\"]";

            Assert.Equal(2, profiles[endedId].TotalStays);
            Assert.Equal(550m, profiles[endedId].TotalSpend);
            Assert.Equal(CrmTestWorld.Day(-20), profiles[endedId].FirstStayAt);
            Assert.Equal(CrmTestWorld.Day(-5), profiles[endedId].LastStayAt);
            Assert.Equal(house, profiles[endedId].PropertyIdsJson);

            Assert.Equal(0, profiles[noShowId].TotalStays);
            Assert.Equal(0m, profiles[noShowId].TotalSpend);
            Assert.Null(CrmProfileRules.LastStay(profiles[noShowId]));

            Assert.Equal(2, profiles[importedId].TotalStays);
            Assert.Equal(CrmTestWorld.Day(-700), profiles[importedId].FirstStayAt);
            Assert.Equal(CrmTestWorld.Day(-300), profiles[importedId].LastStayAt);
            Assert.Equal(house, profiles[importedId].PropertyIdsJson);
            Assert.Equal(2, profiles[importedId].ImportedStays);

            Assert.Equal(endedId, (await check.Guests.IgnoreQueryFilters().AsNoTracking().SingleAsync(g => g.Id == carlaId, Ct)).GuestCrmProfileId);
            var proposal = await check.GuestMergeCandidates.IgnoreQueryFilters().AsNoTracking().SingleAsync(m => m.Id == proposalId, Ct);
            Assert.Equal(GuestMatchRules.OrderPair(endedId, noShowId), (proposal.ProfileAId, proposal.ProfileBId));
            Assert.DoesNotContain(goneId, new[] { proposal.ProfileAId, proposal.ProfileBId });
        }

        await using (var again = _database.CreateContext())
        {
            var outcome = await new CrmProfileReconciler(again, clock, NullLogger<CrmProfileReconciler>.Instance).ReconcileOrgAsync(orgId, () => false, Ct);
            Assert.Equal(0, outcome.GuestsMoved + outcome.ContactsMoved + outcome.ProposalsMoved + outcome.ProposalsDropped);
            Assert.Equal(0, outcome.ProfilesUpdated);
        }
    }
}
