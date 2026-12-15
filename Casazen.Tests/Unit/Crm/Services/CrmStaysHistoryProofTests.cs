using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Unit.Marketing;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Casazen.Tests.Unit.Services;

/// <summary>
/// The stays of a CRM profile as the calendar and the history make them: a booking becomes a stay when its departure day passes, with no event
/// to tell; a no-show is not a stay; a stay imported from a list and the property of a welcome page have no booking behind them and survive every
/// recompute, the merge included. The nightly reconcile puts the stored totals back in line and moves what was left on a merged profile.
/// </summary>
public class CrmStaysHistoryProofTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    private static CrmProfileReconciler Reconciler(AppDbContext db, TimeProvider clock) =>
        new(db, clock, NullLogger<CrmProfileReconciler>.Instance);

    [Fact]
    public async Task CrmReconcile_StayEndedWithoutCheckOutAndNoShow_TotalsFollowTheCalendar_SecondRunWritesNothing_Test()
    {
        var store = CrmTestWorld.NewStore();
        var clock = CrmTestWorld.Clock();
        var orgId = Guid.NewGuid();
        Guid endedId, noShowId;
        await using (var seed = CrmTestWorld.Open(store))
        {
            var house = CrmProfileApiWorld.AddHouse(seed, orgId, "Trullo");
            var anna = CrmTestWorld.AddGuest(seed, orgId, "Anna", "Rossi", "anna.rossi@example.com");
            CrmTestWorld.AddBooking(seed, anna, house.Id, BookingStatus.Confirmed, BookingSource.Direct, -5, 4, 400m);
            var ended = CrmProfileApiWorld.NewProfile(orgId, anna.Id, stays: 0, spend: 0m);
            ended.PropertyIdsJson = JsonSerializer.Serialize(new[] { house.Id });
            anna.GuestCrmProfileId = ended.Id;

            var bruno = CrmTestWorld.AddGuest(seed, orgId, "Bruno", "Verdi", "bruno.verdi@example.com");
            CrmTestWorld.AddBooking(seed, bruno, house.Id, BookingStatus.Confirmed, BookingSource.Direct, -9, 2, 300m).NoShowAt = CrmTestWorld.Day(-8);
            var noShow = CrmProfileApiWorld.NewProfile(orgId, bruno.Id, stays: 1, spend: 300m);
            noShow.CreatedAt = CrmTestWorld.Day(-40);
            bruno.GuestCrmProfileId = noShow.Id;
            seed.GuestCrmProfiles.AddRange(ended, noShow);
            await seed.SaveChangesAsync(Ct);
            endedId = ended.Id;
            noShowId = noShow.Id;
        }

        await using (var db = CrmTestWorld.Open(store))
        {
            var outcome = await Reconciler(db, clock).ReconcileOrgAsync(orgId, () => false, Ct);
            Assert.True(outcome.Completed);
            Assert.Equal(2, outcome.ProfilesRead);
            Assert.Equal(2, outcome.ProfilesUpdated);
        }

        await using (var check = CrmTestWorld.Open(store))
        {
            var ended = await check.GuestCrmProfiles.AsNoTracking().SingleAsync(p => p.Id == endedId, Ct);
            Assert.Equal(1, ended.TotalStays);
            Assert.Equal(400m, ended.TotalSpend);
            Assert.Equal(CrmTestWorld.Day(-5), ended.LastStayAt);
            var noShow = await check.GuestCrmProfiles.AsNoTracking().SingleAsync(p => p.Id == noShowId, Ct);
            Assert.Equal(0, noShow.TotalStays);
            Assert.Equal(0m, noShow.TotalSpend);
            Assert.Null(CrmProfileRules.LastStay(noShow));
        }

        await using (var again = CrmTestWorld.Open(store))
        {
            var outcome = await Reconciler(again, clock).ReconcileOrgAsync(orgId, () => false, Ct);
            Assert.Equal(0, outcome.ProfilesUpdated);
        }
    }

    [Theory]
    [InlineData(true, true)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task CrmReconcileJob_RunsEachOrgUnderItsOwnOrg_OnlyWithTheModuleOpen_Test(bool moduleOn, bool keyConfigured)
    {
        var store = CrmTestWorld.NewStore();
        var clock = CrmTestWorld.Clock();
        var orgs = new[] { Guid.NewGuid(), Guid.NewGuid() };
        await using (var seed = CrmTestWorld.Open(store))
        {
            foreach (var orgId in orgs)
            {
                var guest = CrmTestWorld.AddGuest(seed, orgId, "Anna", "Rossi", "anna.rossi@example.com");
                CrmTestWorld.AddBooking(seed, guest, Guid.NewGuid(), BookingStatus.Confirmed, BookingSource.Direct, -6, 3, 100m);
                var profile = CrmProfileApiWorld.NewProfile(orgId, guest.Id, stays: 0, spend: 0m);
                guest.GuestCrmProfileId = profile.Id;
                seed.GuestCrmProfiles.Add(profile);
            }

            await seed.SaveChangesAsync(Ct);
        }

        var entered = new List<Guid>();
        await using var services = new ServiceCollection()
            .AddScoped(_ => CrmTestWorld.Open(store))
            .AddScoped<TimeProvider>(_ => clock)
            .AddScoped(sp => new CrmProfileReconciler(sp.GetRequiredService<AppDbContext>(), clock, NullLogger<CrmProfileReconciler>.Instance))
            .AddScoped<Casazen.Core.Multitenancy.IBackgroundTenantScope>(_ => new RecordingScope(entered))
            .BuildServiceProvider();
        await using var db = CrmTestWorld.Open(store);
        var index = keyConfigured ? CrmTestIndex.Create() : new Moq.Mock<ICrmContactIndex>().Object;
        var job = new Casazen.Infrastructure.Jobs.CrmProfileReconcileJob(
            db,
            services.GetRequiredService<IServiceScopeFactory>(),
            index,
            moduleOn ? CrmTestWorld.ModuleOn() : new TestFeatureFlags(),
            clock,
            NullLogger<Casazen.Infrastructure.Jobs.CrmProfileReconcileJob>.Instance);

        await job.ExecuteAsync(Ct);

        var open = moduleOn && keyConfigured;
        Assert.Equal(open ? orgs.Order() : [], entered.Order());
        await using var check = CrmTestWorld.Open(store);
        Assert.All(await check.GuestCrmProfiles.AsNoTracking().ToListAsync(Ct), p => Assert.Equal(open ? 1 : 0, p.TotalStays));
    }

    private sealed class RecordingScope(List<Guid> entered) : Casazen.Core.Multitenancy.IBackgroundTenantScope
    {
        public void EnterOrg(Guid orgId) => entered.Add(orgId);
    }

    [Fact]
    public async Task CrmReconcile_ImportedProfileWithoutGuests_KeepsImportedHistory_AndDropsThePlaceholderDate_Test()
    {
        var store = CrmTestWorld.NewStore();
        var clock = CrmTestWorld.Clock();
        var orgId = Guid.NewGuid();
        Guid importedId, houseId;
        await using (var seed = CrmTestWorld.Open(store))
        {
            var house = CrmProfileApiWorld.AddHouse(seed, orgId, "Trullo");
            var imported = CrmProfileApiWorld.NewProfile(orgId, null, stays: 0, spend: 0m);
            imported.FirstStayAt = DateTime.MinValue;
            imported.LastStayAt = DateTime.MinValue;
            imported.ImportedStays = 1;
            imported.ImportedFirstStayAt = CrmTestWorld.Day(-400);
            imported.ImportedLastStayAt = CrmTestWorld.Day(-400);
            imported.LinkedPropertyIdsJson = JsonSerializer.Serialize(new[] { house.Id });
            seed.GuestCrmProfiles.Add(imported);
            await seed.SaveChangesAsync(Ct);
            importedId = imported.Id;
            houseId = house.Id;
        }

        await using (var db = CrmTestWorld.Open(store))
            await Reconciler(db, clock).ReconcileOrgAsync(orgId, () => false, Ct);

        await using var check = CrmTestWorld.Open(store);
        var profile = await check.GuestCrmProfiles.AsNoTracking().SingleAsync(p => p.Id == importedId, Ct);
        Assert.Equal(1, profile.TotalStays);
        Assert.Equal(CrmTestWorld.Day(-400), profile.FirstStayAt);
        Assert.Equal(CrmTestWorld.Day(-400), profile.LastStayAt);
        Assert.Equal([houseId], CrmProfileAggregates.ParseIds(profile.PropertyIdsJson));
    }

    [Fact]
    public async Task CrmReconcile_GuestContactAndProposalsOnATombstone_MoveToTheSurvivor_Test()
    {
        var store = CrmTestWorld.NewStore();
        var clock = CrmTestWorld.Clock();
        var orgId = Guid.NewGuid();
        Guid survivorId, tombId, otherId, guestId, contactId, keptProposalId, droppedProposalId;
        await using (var seed = CrmTestWorld.Open(store))
        {
            var house = CrmProfileApiWorld.AddHouse(seed, orgId, "Trullo");
            var survivor = CrmProfileApiWorld.AddPerson(seed, orgId, "Anna", "Rossi", house);
            var other = CrmProfileApiWorld.AddPerson(seed, orgId, "Carla", "Neri", house);
            var tomb = CrmProfileApiWorld.NewProfile(orgId, null, stays: 0, spend: 0m);
            tomb.MergedIntoProfileId = survivor.Profile.Id;
            seed.GuestCrmProfiles.Add(tomb);
            var late = CrmTestWorld.AddGuest(seed, orgId, "Anna", "Rossi", "anna.r@example.com");
            CrmTestWorld.AddBooking(seed, late, house.Id, BookingStatus.CheckedOut, BookingSource.Direct, -100, 3, 350m);
            late.GuestCrmProfileId = tomb.Id;
            var contact = CrmProfileApiWorld.AddContact(
                seed, orgId, tomb.Id, GuestContactChannel.Email, "anna.r@example.com", GuestContactOrigin.CheckIn, GuestContactLegalBasis.SoftOptIn, guestId: late.Id);
            var (a, b) = GuestMatchRules.OrderPair(tomb.Id, other.Profile.Id);
            var kept = new GuestMergeCandidate { OrgId = orgId, ProfileAId = a, ProfileBId = b, Score = 80, Status = GuestMergeStatus.Proposed, CreatedAt = CrmTestWorld.Day(-1) };
            (a, b) = GuestMatchRules.OrderPair(tomb.Id, survivor.Profile.Id);
            var dropped = new GuestMergeCandidate { OrgId = orgId, ProfileAId = a, ProfileBId = b, Score = 70, Status = GuestMergeStatus.Proposed, CreatedAt = CrmTestWorld.Day(-1) };
            seed.GuestMergeCandidates.AddRange(kept, dropped);
            await seed.SaveChangesAsync(Ct);
            (survivorId, tombId, otherId, guestId, contactId) = (survivor.Profile.Id, tomb.Id, other.Profile.Id, late.Id, contact.Id);
            (keptProposalId, droppedProposalId) = (kept.Id, dropped.Id);
        }

        await using (var db = CrmTestWorld.Open(store))
        {
            var outcome = await Reconciler(db, clock).ReconcileOrgAsync(orgId, () => false, Ct);
            Assert.Equal(1, outcome.GuestsMoved);
            Assert.Equal(1, outcome.ContactsMoved);
            Assert.Equal(1, outcome.ProposalsMoved);
            Assert.Equal(1, outcome.ProposalsDropped);
        }

        await using (var check = CrmTestWorld.Open(store))
        {
            Assert.Equal(survivorId, (await check.Guests.AsNoTracking().SingleAsync(g => g.Id == guestId, Ct)).GuestCrmProfileId);
            Assert.Equal(survivorId, (await check.GuestContacts.AsNoTracking().SingleAsync(c => c.Id == contactId, Ct)).GuestCrmProfileId);
            var kept = await check.GuestMergeCandidates.AsNoTracking().SingleAsync(m => m.Id == keptProposalId, Ct);
            Assert.Equal(GuestMatchRules.OrderPair(survivorId, otherId), (kept.ProfileAId, kept.ProfileBId));
            Assert.False(await check.GuestMergeCandidates.AnyAsync(m => m.Id == droppedProposalId, Ct));
            var survivor = await check.GuestCrmProfiles.AsNoTracking().SingleAsync(p => p.Id == survivorId, Ct);
            Assert.Equal(2, survivor.TotalStays);
            Assert.Equal(550m, survivor.TotalSpend);
            Assert.Equal(0, (await check.GuestCrmProfiles.AsNoTracking().SingleAsync(p => p.Id == tombId, Ct)).TotalStays);
        }

        await using var again = CrmTestWorld.Open(store);
        var second = await Reconciler(again, clock).ReconcileOrgAsync(orgId, () => false, Ct);
        Assert.Equal(0, second.GuestsMoved + second.ContactsMoved + second.ProposalsMoved + second.ProposalsDropped + second.ProfilesUpdated);
    }

    [Fact]
    public async Task CrmMerge_ImportedProfileIntoBookedProfile_KeepsImportedHistoryPropertyAndInterests_Test()
    {
        var store = CrmTestWorld.NewStore();
        var clock = CrmTestWorld.Clock();
        var orgId = Guid.NewGuid();
        Guid proposalId, survivorId, trulloId, biancaId;
        await using (var seed = CrmTestWorld.Open(store))
        {
            var trullo = CrmProfileApiWorld.AddHouse(seed, orgId, "Trullo");
            var bianca = CrmProfileApiWorld.AddHouse(seed, orgId, "Casa Bianca");
            var booked = CrmProfileApiWorld.AddPerson(seed, orgId, "Anna", "Rossi", trullo);
            booked.Profile.PropertyIdsJson = JsonSerializer.Serialize(new[] { trullo.Id });
            booked.Profile.MarketingCategoryOverridesJson = JsonSerializer.Serialize(new MarketingCategoryChoices
            {
                Interests = ["music"],
                DismissedInterests = ["nature"],
                TripType = ["couple"],
            });
            var imported = CrmProfileApiWorld.NewProfile(orgId, null, stays: 1, spend: 0m);
            imported.ImportedStays = 1;
            imported.ImportedFirstStayAt = CrmTestWorld.Day(-500);
            imported.ImportedLastStayAt = CrmTestWorld.Day(-500);
            imported.LinkedPropertyIdsJson = JsonSerializer.Serialize(new[] { bianca.Id });
            imported.PropertyIdsJson = imported.LinkedPropertyIdsJson;
            imported.MarketingCategoryOverridesJson = JsonSerializer.Serialize(new MarketingCategoryChoices
            {
                Interests = ["Nature", "food-and-wine"],
                DismissedInterests = ["music"],
                TripType = ["family"],
                SuggestedInterests = ["cinema", "MUSIC"],
            });
            seed.GuestCrmProfiles.Add(imported);
            var (a, b) = GuestMatchRules.OrderPair(booked.Profile.Id, imported.Id);
            var proposal = new GuestMergeCandidate { OrgId = orgId, ProfileAId = a, ProfileBId = b, Score = 90, Status = GuestMergeStatus.Proposed, CreatedAt = CrmTestWorld.Day(-1) };
            seed.GuestMergeCandidates.Add(proposal);
            await seed.SaveChangesAsync(Ct);
            (proposalId, survivorId, trulloId, biancaId) = (proposal.Id, booked.Profile.Id, trullo.Id, bianca.Id);
        }

        await using (var db = CrmTestWorld.Open(store))
        {
            var item = await CrmProfileApiWorld.MergeService(db, clock).MergeAsync(new HostScope(orgId), proposalId, survivorId, CrmProfileApiWorld.Owner, Ct);
            Assert.Equal(survivorId, item.Id);
            Assert.Equal(2, item.TotalStays);
        }

        await using var check = CrmTestWorld.Open(store);
        var survivor = await check.GuestCrmProfiles.AsNoTracking().SingleAsync(p => p.Id == survivorId, Ct);
        Assert.Equal(2, survivor.TotalStays);
        Assert.Equal(1, survivor.ImportedStays);
        Assert.Equal(CrmTestWorld.Day(-500), survivor.FirstStayAt);
        Assert.Equal(CrmTestWorld.Day(-30), survivor.LastStayAt);
        Assert.Equal(new[] { trulloId, biancaId }.Order(), CrmProfileAggregates.ParseIds(survivor.PropertyIdsJson));
        var categories = MarketingGuestCategories.Choices(survivor);
        Assert.Equal(["music", "Nature", "food-and-wine"], categories.Interests);
        Assert.Empty(categories.DismissedInterests);
        Assert.Equal(["cinema"], categories.SuggestedInterests);
        Assert.Equal(["couple"], categories.TripType!);
    }

    [Fact]
    public async Task CrmAggregates_BookerLinkedToAnImportedProfileOfAnotherHouse_KeepsTheImportAndBothHouses_Test()
    {
        var store = CrmTestWorld.NewStore();
        var clock = CrmTestWorld.Clock();
        var orgId = Guid.NewGuid();
        Guid profileId, trulloId, biancaId;
        await using (var seed = CrmTestWorld.Open(store))
        {
            var trullo = CrmProfileApiWorld.AddHouse(seed, orgId, "Trullo");
            var bianca = CrmProfileApiWorld.AddHouse(seed, orgId, "Casa Bianca");
            var imported = CrmProfileApiWorld.NewProfile(orgId, null, stays: 1, spend: 0m);
            imported.ImportedStays = 1;
            imported.ImportedFirstStayAt = CrmTestWorld.Day(-600);
            imported.ImportedLastStayAt = CrmTestWorld.Day(-600);
            imported.LinkedPropertyIdsJson = JsonSerializer.Serialize(new[] { trullo.Id });
            imported.PropertyIdsJson = imported.LinkedPropertyIdsJson;
            seed.GuestCrmProfiles.Add(imported);
            var anna = CrmTestWorld.AddGuest(seed, orgId, "Anna", "Rossi", "anna.rossi@example.com");
            CrmTestWorld.AddBooking(seed, anna, bianca.Id, BookingStatus.Confirmed, BookingSource.Direct, 15, 3, 450m);
            anna.GuestCrmProfileId = imported.Id;
            await seed.SaveChangesAsync(Ct);
            (profileId, trulloId, biancaId) = (imported.Id, trullo.Id, bianca.Id);
        }

        await using (var db = CrmTestWorld.Open(store))
            await CrmTestWorld.Matching(db, clock).UpdateProfileAggregatesAsync(profileId, Ct);

        await using var check = CrmTestWorld.Open(store);
        var profile = await check.GuestCrmProfiles.AsNoTracking().SingleAsync(p => p.Id == profileId, Ct);
        Assert.Equal(1, profile.TotalStays);
        Assert.Equal(0m, profile.TotalSpend);
        Assert.Equal(CrmTestWorld.Day(-600), profile.FirstStayAt);
        Assert.Equal(CrmTestWorld.Day(-600), profile.LastStayAt);
        Assert.Equal(new[] { trulloId, biancaId }.Order(), CrmProfileAggregates.ParseIds(profile.PropertyIdsJson));
    }

    [Fact]
    public void MarketingCategoryMerge_InterestChosenInOneDismissedInOther_StaysChosen_AndCapsAt50_Test()
    {
        var many = Enumerable.Range(0, 60).Select(i => $"tag{i}").ToArray();
        var merged = MarketingGuestCategories.Merge(
            new MarketingCategoryChoices { Interests = many[..40], DismissedInterests = ["sea"] },
            new MarketingCategoryChoices { Interests = [.. many[30..], "SEA"], TripType = ["group"] });

        Assert.Equal(CrmProfileRules.MaxTags, merged.Interests.Length);
        Assert.Equal(merged.Interests.Length, merged.Interests.Distinct(StringComparer.OrdinalIgnoreCase).Count());
        Assert.Empty(merged.DismissedInterests.Intersect(merged.Interests, StringComparer.OrdinalIgnoreCase));
        Assert.Equal(["group"], merged.TripType!);
    }

    [Fact]
    public async Task CrmMerge_TwoImportsOfOneHouse_ByAHostLimitedToIt_ReturnsTheSurvivor_Test()
    {
        var store = CrmTestWorld.NewStore();
        var clock = CrmTestWorld.Clock();
        var orgId = Guid.NewGuid();
        Guid proposalId, survivorId;
        await using (var seed = CrmTestWorld.Open(store))
        {
            var trullo = CrmProfileApiWorld.AddHouse(seed, orgId, "Trullo");
            seed.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = orgId, UserId = CrmProfileApiWorld.Collaborator, PropertyId = trullo.Id });
            GuestCrmProfile Import(string email)
            {
                var profile = CrmProfileApiWorld.NewProfile(orgId, null, stays: 1, spend: 0m);
                profile.ImportedStays = 1;
                profile.ImportedFirstStayAt = CrmTestWorld.Day(-300);
                profile.ImportedLastStayAt = CrmTestWorld.Day(-300);
                profile.LinkedPropertyIdsJson = JsonSerializer.Serialize(new[] { trullo.Id });
                profile.PropertyIdsJson = profile.LinkedPropertyIdsJson;
                seed.GuestCrmProfiles.Add(profile);
                CrmProfileApiWorld.AddContact(
                    seed, orgId, profile.Id, GuestContactChannel.Email, email, GuestContactOrigin.Imported, GuestContactLegalBasis.SoftOptIn, propertyId: trullo.Id);
                return profile;
            }

            var first = Import("lista.uno@example.com");
            var second = Import("lista.due@example.com");
            var (a, b) = GuestMatchRules.OrderPair(first.Id, second.Id);
            var proposal = new GuestMergeCandidate { OrgId = orgId, ProfileAId = a, ProfileBId = b, Score = 85, Status = GuestMergeStatus.Proposed, CreatedAt = CrmTestWorld.Day(-1) };
            seed.GuestMergeCandidates.Add(proposal);
            await seed.SaveChangesAsync(Ct);
            (proposalId, survivorId) = (proposal.Id, first.Id);
        }

        await using var db = CrmTestWorld.Open(store);
        var restricted = new HostScope(orgId, GrantedToUserId: CrmProfileApiWorld.Collaborator);
        var item = await CrmProfileApiWorld.MergeService(db, clock).MergeAsync(restricted, proposalId, survivorId, CrmProfileApiWorld.Collaborator, Ct);

        Assert.Equal(survivorId, item.Id);
        Assert.Equal(2, item.TotalStays);
        Assert.Single((await CrmProfileApiWorld.ReadService(db, clock).ListAsync(restricted, new CrmProfileFilter(), 1, 50, Ct)).Items);
    }

    [Fact]
    public async Task CrmProfiles_WelcomeLeadOfTheGrantedHouse_IsReached_OneOfAnotherHouseIsNot_Test()
    {
        var store = CrmTestWorld.NewStore();
        var clock = CrmTestWorld.Clock();
        var orgId = Guid.NewGuid();
        Guid reachedId, hiddenId, importId;
        await using (var seed = CrmTestWorld.Open(store))
        {
            var trullo = CrmProfileApiWorld.AddHouse(seed, orgId, "Trullo");
            var bianca = CrmProfileApiWorld.AddHouse(seed, orgId, "Casa Bianca");
            seed.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = orgId, UserId = CrmProfileApiWorld.Collaborator, PropertyId = trullo.Id });
            GuestCrmProfile Lead(Property house, string email, GuestContactOrigin origin, GuestConsentSource source)
            {
                var profile = CrmProfileApiWorld.NewProfile(orgId, null, stays: 0, spend: 0m);
                profile.LinkedPropertyIdsJson = JsonSerializer.Serialize(new[] { house.Id });
                profile.PropertyIdsJson = profile.LinkedPropertyIdsJson;
                seed.GuestCrmProfiles.Add(profile);
                var contact = CrmProfileApiWorld.AddContact(
                    seed, orgId, profile.Id, GuestContactChannel.Email, email, origin, GuestContactLegalBasis.Consent, propertyId: house.Id);
                contact.ConsentSource = source;
                contact.DisplayName = "Lea Gialli";
                return profile;
            }

            reachedId = Lead(trullo, "lea.trullo@example.com", GuestContactOrigin.WelcomePage, GuestConsentSource.WelcomePage).Id;
            hiddenId = Lead(bianca, "lea.bianca@example.com", GuestContactOrigin.WelcomePage, GuestConsentSource.WelcomePage).Id;
            importId = Lead(trullo, "lista@example.com", GuestContactOrigin.Imported, GuestConsentSource.WelcomePage).Id;
            await seed.SaveChangesAsync(Ct);
        }

        await using var db = CrmTestWorld.Open(store);
        var restricted = new HostScope(orgId, GrantedToUserId: CrmProfileApiWorld.Collaborator);
        var service = CrmProfileApiWorld.ReadService(db, clock);
        var listed = (await service.ListAsync(restricted, new CrmProfileFilter(), 1, 50, Ct)).Items.Select(i => i.Id).ToHashSet();

        Assert.True(listed.SetEquals([reachedId, importId]));
        Assert.Equal("Lea Gialli", (await service.GetAsync(restricted, reachedId, Ct)).DisplayName);
        await Assert.ThrowsAsync<NotFoundException>(() => service.GetAsync(restricted, hiddenId, Ct));
    }

    /// <summary>
    /// A guest imported for the house of a collaborator who later booked another house stays in that collaborator's list, as the campaigns of the
    /// house still reach the person: the name and the address of the list and the imported stay only, nothing of the booking elsewhere, and no
    /// merge on a profile the collaborator does not reach in full.
    /// </summary>
    [Fact]
    public async Task CrmProfiles_ImportedGuestWhoBookedAnotherHouse_StaysVisibleToTheCollaboratorOfTheImport_WithoutTheOtherBooking_Test()
    {
        var store = CrmTestWorld.NewStore();
        var clock = CrmTestWorld.Clock();
        var orgId = Guid.NewGuid();
        Guid profileId;
        await using (var seed = CrmTestWorld.Open(store))
        {
            var trullo = CrmProfileApiWorld.AddHouse(seed, orgId, "Trullo");
            var bianca = CrmProfileApiWorld.AddHouse(seed, orgId, "Casa Bianca");
            seed.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = orgId, UserId = CrmProfileApiWorld.Collaborator, PropertyId = trullo.Id });
            var imported = CrmProfileApiWorld.NewProfile(orgId, null, stays: 2, spend: 450m);
            imported.ImportedStays = 1;
            imported.ImportedFirstStayAt = CrmTestWorld.Day(-600);
            imported.ImportedLastStayAt = CrmTestWorld.Day(-600);
            imported.LinkedPropertyIdsJson = JsonSerializer.Serialize(new[] { trullo.Id });
            imported.PropertyIdsJson = JsonSerializer.Serialize(new[] { trullo.Id, bianca.Id }.Order());
            seed.GuestCrmProfiles.Add(imported);
            var contact = CrmProfileApiWorld.AddContact(
                seed, orgId, imported.Id, GuestContactChannel.Email, "mario.lista@example.com", GuestContactOrigin.Imported, GuestContactLegalBasis.SoftOptIn,
                propertyId: trullo.Id);
            contact.DisplayName = "Mario Lista";
            var mario = CrmTestWorld.AddGuest(seed, orgId, "Mario", "Prenotato", "mario.prenotato@example.com");
            CrmTestWorld.AddBooking(seed, mario, bianca.Id, BookingStatus.CheckedOut, BookingSource.Direct, -20, 3, 450m);
            mario.GuestCrmProfileId = imported.Id;
            await seed.SaveChangesAsync(Ct);
            profileId = imported.Id;
        }

        await using var db = CrmTestWorld.Open(store);
        var restricted = new HostScope(orgId, GrantedToUserId: CrmProfileApiWorld.Collaborator);
        var service = CrmProfileApiWorld.ReadService(db, clock);

        var item = Assert.Single((await service.ListAsync(restricted, new CrmProfileFilter(), 1, 50, Ct)).Items);
        Assert.Equal(profileId, item.Id);
        Assert.Equal(1, item.TotalStays);
        Assert.Equal(0m, item.TotalSpend);
        var detail = await service.GetAsync(restricted, profileId, Ct);
        Assert.Equal("Mario Lista", detail.DisplayName);
        Assert.Equal(1, detail.Totals.Stays);
        Assert.Equal(0m, detail.Totals.Spend);
        Assert.Empty(detail.Stays);
        Assert.Equal("mario.lista@example.com", Assert.Single(detail.Contacts).Value);
        Assert.False(await service.ProfilesWhollyInScope(restricted).AnyAsync(p => p.Id == profileId, Ct));
    }

    [Fact]
    public async Task MarketingCategories_LeadIsNoStay_FutureBookerIsUpcoming_HiddenHouseIs404_Test()
    {
        var store = CrmTestWorld.NewStore();
        var clock = CrmTestWorld.Clock();
        var orgId = Guid.NewGuid();
        Guid leadId, futureId, hiddenId;
        await using (var seed = CrmTestWorld.Open(store))
        {
            var trullo = CrmProfileApiWorld.AddHouse(seed, orgId, "Trullo");
            var bianca = CrmProfileApiWorld.AddHouse(seed, orgId, "Casa Bianca");
            seed.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = orgId, UserId = CrmProfileApiWorld.Collaborator, PropertyId = trullo.Id });
            var lead = CrmProfileApiWorld.NewProfile(orgId, null, stays: 0, spend: 0m);
            lead.LinkedPropertyIdsJson = JsonSerializer.Serialize(new[] { trullo.Id });
            seed.GuestCrmProfiles.Add(lead);
            CrmProfileApiWorld.AddContact(
                seed, orgId, lead.Id, GuestContactChannel.Email, "lea@example.com", GuestContactOrigin.WelcomePage, GuestContactLegalBasis.Consent, propertyId: trullo.Id);

            var anna = CrmTestWorld.AddGuest(seed, orgId, "Anna", "Rossi", "anna.rossi@example.com");
            CrmTestWorld.AddBooking(seed, anna, trullo.Id, BookingStatus.Confirmed, BookingSource.Direct, 10, 3, 300m);
            var future = CrmProfileApiWorld.NewProfile(orgId, anna.Id, stays: 0, spend: 0m);
            anna.GuestCrmProfileId = future.Id;

            var hidden = CrmProfileApiWorld.AddPerson(seed, orgId, "Bruno", "Verdi", bianca);
            seed.GuestCrmProfiles.Add(future);
            await seed.SaveChangesAsync(Ct);
            (leadId, futureId, hiddenId) = (lead.Id, future.Id, hidden.Profile.Id);
        }

        await using var db = CrmTestWorld.Open(store);
        var service = new MarketingGuestCategoryService(
            db,
            CrmProfileApiWorld.ReadService(db, clock),
            MarketingContentStudioTests.Ai("[]").Object,
            new MarketingContentStudioTests.Flags(FeatureFlags.MarketingGuestInterestAi),
            new MarketingAiQuota(db, new ConfigurationBuilder().Build(), clock),
            clock);
        var restricted = new HostScope(orgId, GrantedToUserId: CrmProfileApiWorld.Collaborator);

        Assert.Equal(MarketingGuestCategories.NoStay, (await service.ReadAsync(restricted, leadId, Ct)).Loyalty);
        Assert.Equal("upcoming", (await service.ReadAsync(restricted, futureId, Ct)).Loyalty);
        var missing = await Assert.ThrowsAsync<NotFoundException>(() => service.ReadAsync(restricted, hiddenId, Ct));
        Assert.Equal("crm_profile_not_found", missing.Code);
        Assert.Equal("first", (await service.ReadAsync(new HostScope(orgId), hiddenId, Ct)).Loyalty);
    }

    [Fact]
    public async Task CrmContacts_WriterHoldingAMergedProfile_LinksTheContactToTheSurvivor_Test()
    {
        var store = CrmTestWorld.NewStore();
        var clock = CrmTestWorld.Clock();
        var orgId = Guid.NewGuid();
        Guid survivorId, tombId;
        await using (var seed = CrmTestWorld.Open(store))
        {
            var survivor = CrmProfileApiWorld.AddPerson(seed, orgId, "Anna", "Rossi");
            var tomb = CrmProfileApiWorld.NewProfile(orgId, null, stays: 0, spend: 0m);
            tomb.MergedIntoProfileId = survivor.Profile.Id;
            seed.GuestCrmProfiles.Add(tomb);
            await seed.SaveChangesAsync(Ct);
            (survivorId, tombId) = (survivor.Profile.Id, tomb.Id);
        }

        await using var db = CrmTestWorld.Open(store);
        var contact = await CrmTestWorld.Contacts(db, clock).UpsertContactAsync(
            new CrmContactInput(orgId, GuestContactChannel.Email, "anna.nuova@example.com", GuestContactOrigin.Manual, GuestCrmProfileId: tombId), Ct);

        Assert.NotNull(contact);
        Assert.Equal(survivorId, contact.GuestCrmProfileId);
    }

    [Theory]
    [InlineData(0, false, "noStay")]
    [InlineData(0, true, "upcoming")]
    [InlineData(1, true, "first")]
    [InlineData(2, false, "returning")]
    [InlineData(3, false, "loyal")]
    public void MarketingGuestCategories_Loyalty_NoStays_IsUpcomingOnlyWithAStayToCome_Test(int stays, bool hasUpcoming, string expected)
    {
        Assert.Equal(expected, MarketingGuestCategories.Loyalty(stays, CrmTestWorld.Day(-10), hasUpcoming, CrmTestWorld.Day(0), 3, 24));
    }

    [Theory]
    [InlineData("lastStayAt", "inLast", "[\"60\"]")]
    [InlineData("lastStayAt", "after", "[\"2026-01-01\"]")]
    [InlineData("firstStayAt", "before", "[\"2030-01-01\"]")]
    [InlineData("firstStayAt", "between", "[\"2000-01-01\",\"2030-01-01\"]")]
    public void MarketingSegmentRules_DateRule_ProfileWithoutStays_NeverMatches_Test(string field, string op, string args)
    {
        var rule = new Casazen.Core.Models.ConditionRule { FieldId = field, Operator = op, Value = JsonSerializer.Deserialize<string[]>(args) };
        var lead = new GuestCrmProfile { TotalStays = 0, FirstStayAt = CrmTestWorld.Day(-1), LastStayAt = CrmTestWorld.Day(-1) };
        var guest = new GuestCrmProfile { TotalStays = 1, FirstStayAt = CrmTestWorld.Day(-1), LastStayAt = CrmTestWorld.Day(-1) };

        Assert.False(Casazen.Core.Models.MarketingSegmentRules.Matches(rule, lead, CrmTestWorld.Day(0), MarketingGuestCategories.NoStay));
        Assert.True(Casazen.Core.Models.MarketingSegmentRules.Matches(rule, guest, CrmTestWorld.Day(0), "first"));
    }
}
