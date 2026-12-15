using System.Security.Claims;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Web.Authorization;
using Casazen.Web.Controllers;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class OwnerMandateServiceTests
{
    private static readonly Guid OrgId = Guid.NewGuid();
    private static readonly HostScope OrgWide = new(OrgId);

    [PostgresFact]
    public async Task ConcurrentOwnershipVersions_SerializeAndKeepGeneralMandateOpen()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        var start = new DateOnly(2026, 1, 1);
        Guid owner;
        Guid ownershipId;
        await using (var seed = database.CreateContext())
        {
            seed.Orgs.Add(new Casazen.Core.Entities.Org { Id = OrgId, Name = "TEST", Slug = "mandate-concurrency" });
            await seed.SaveChangesAsync();
            var world = World.Using(seed);
            owner = await world.OwnerAsync(start);
            await world.Service.CreateVersionAsync(OrgWide, owner, Command(start, 20m), null);
            ownershipId = Assert.Single(await world.Service.ListOwnershipsAsync(OrgWide, owner)).Id;
        }

        async Task<bool> TrySave(decimal percent)
        {
            await using var db = database.CreateContext();
            var world = World.Using(db);
            world.Flags.Setup(f => f.IsEnabled(FeatureFlags.OwnerMandateRepresentation)).Returns(true);
            var terms = Command(start, percent) with { OwnershipId = ownershipId, DocumentReference = "https://example.com/signed.pdf" };
            try
            {
                await world.Service.CreateVersionAsync(OrgWide, owner, terms, null);
                return true;
            }
            catch (DomainConflictException error) when (error.Code == OwnerMandateErrors.MandateOverlap)
            {
                return false;
            }
        }

        var results = await Task.WhenAll(TrySave(15m), TrySave(16m));
        Assert.Single(results, saved => saved);
        await using var read = database.CreateContext();
        var rows = await read.OwnerMandates.Where(m => m.PropertyOwnerId == owner).ToListAsync();
        Assert.Equal(2, rows.Count);
        Assert.All(rows, m => Assert.Null(m.ValidTo));
        Assert.Equal(20m, Assert.Single(rows, m => m.PropertyOwnershipId is null).CommissionPercent);
        Assert.Single(rows, m => m.PropertyOwnershipId == ownershipId);
    }

    [Theory]
    [InlineData(3, 29)]
    [InlineData(10, 25)]
    public async Task ImportedOwnership_IncludesBothRomeDaysAndHonoursAnEarlierExpiry(int month, int day)
    {
        var world = World.Create();
        var start = new DateOnly(2026, month, day);
        var end = start.AddDays(3);
        var owner = await world.OwnerAsync(start);
        var share = await world.Db.PropertyOwnerships.SingleAsync();
        share.OwnershipStart = OwnerOnboardingService.StartInstant(start);
        share.OwnershipEnd = OwnerOnboardingService.EndInstant(end);
        await world.Db.SaveChangesAsync();
        var target = Assert.Single(await world.Service.ListOwnershipsAsync(OrgWide, owner));
        Assert.Equal(start, target.Start);
        Assert.Equal(end.AddDays(1), target.EndExclusive);
        Assert.False(OwnershipCalendar.Covers(share.OwnershipStart, share.OwnershipEnd, start.AddDays(-1)));
        Assert.True(OwnershipCalendar.Covers(share.OwnershipStart, share.OwnershipEnd, start));
        Assert.True(OwnershipCalendar.Covers(share.OwnershipStart, share.OwnershipEnd, end));
        Assert.False(OwnershipCalendar.Covers(share.OwnershipStart, share.OwnershipEnd, end.AddDays(1)));
        world.Flags.Setup(f => f.IsEnabled(FeatureFlags.OwnerMandateRepresentation)).Returns(true);
        var terms = Command(start, 15m) with { OwnershipId = share.Id, DocumentReference = "https://example.com/signed.pdf" };
        Task<OwnerMandate> Save(DateOnly until) => world.Service.CreateVersionAsync(OrgWide, owner, terms with { ValidTo = until }, null);
        await Assert.ThrowsAsync<DomainRuleException>(() => Save(start.AddDays(-1)));
        await Assert.ThrowsAsync<DomainRuleException>(() => Save(end.AddDays(1)));
        var general = await world.Service.CreateVersionAsync(OrgWide, owner, Command(start, 20m), null);
        var specific = await Save(end.AddDays(-1));
        var versions = await world.Service.ListAsync(OrgWide, owner);
        Assert.Equal(specific.Id, OwnerMandateRules.InForce(versions, owner, share.Id, end.AddDays(-1))!.Id);
        Assert.Equal(general.Id, OwnerMandateRules.InForce(versions, owner, share.Id, end)!.Id);
    }

    [Fact]
    public async Task OwnershipVersions_AreDocumentedScopedAndDoNotCloseGeneralTerms()
    {
        var world = World.Create();
        var start = new DateOnly(2026, 1, 1);
        var end = new DateOnly(2026, 7, 1);
        var owner = await world.OwnerAsync(start, end);
        var other = await world.OwnerAsync(start);
        var target = Assert.Single(await world.Service.ListOwnershipsAsync(OrgWide, owner));
        var general = await world.Service.CreateVersionAsync(OrgWide, owner, Command(start, 20m), null);
        var specific = Command(start, 15m) with { OwnershipId = target.Id, DocumentReference = "https://example.com/signed.pdf" };
        Task<OwnerMandate> Save(OwnerMandateCommand command) => world.Service.CreateVersionAsync(OrgWide, owner, command, null);
        await Assert.ThrowsAsync<DomainRuleException>(() => Save(specific));
        world.Flags.Setup(f => f.IsEnabled(FeatureFlags.OwnerMandateRepresentation)).Returns(true);
        await Assert.ThrowsAsync<DomainRuleException>(() => Save(specific with { DocumentReference = null }));
        await Assert.ThrowsAsync<DomainRuleException>(() => Save(specific with { ValidFrom = start.AddDays(-1) }));
        await Assert.ThrowsAsync<DomainRuleException>(() => Save(specific with { ValidFrom = end }));
        await Assert.ThrowsAsync<NotFoundException>(() => world.Service.CreateVersionAsync(OrgWide, other, specific, null));
        await Assert.ThrowsAsync<DomainRuleException>(() => world.Service.ApplyTemplateAsync(OrgWide, new() { Template = specific }, null));
        var first = await Save(specific);
        await Assert.ThrowsAsync<DomainConflictException>(() => Save(specific));
        var second = await Save(specific with { ValidFrom = start.AddMonths(1), CommissionPercent = 16m });
        Assert.Equal(start.AddMonths(1).AddDays(-1), first.ValidTo);
        Assert.Equal(end.AddDays(-1), second.ValidTo);
        Assert.Null(general.ValidTo);
        var list = await world.Service.ListAsync(OrgWide, owner);
        Assert.Equal(first.Id, OwnerMandateRules.InForce(list, owner, target.Id, start)!.Id);
        Assert.Equal(general.Id, OwnerMandateRules.InForce(list, owner, Guid.NewGuid(), start)!.Id);
        Assert.Equal(general.Id, OwnerMandateRules.InForce(list, owner, target.Id, end)!.Id);
    }

    [Theory]
    [InlineData(MandateRepresentation.WithRepresentation)]
    [InlineData(MandateRepresentation.WithoutRepresentation)]
    public async Task Representation_BelongsOnlyToTheConfirmedVersion(MandateRepresentation representation)
    {
        var world = World.Create();
        var owner = await world.OwnerAsync(new DateOnly(2025, 1, 1));
        var terms = Command(new DateOnly(2026, 1, 1), 15m) with { Representation = representation };
        await Assert.ThrowsAsync<DomainRuleException>(() => world.Service.CreateVersionAsync(OrgWide, owner, terms, null));

        world.Flags.Setup(f => f.IsEnabled(FeatureFlags.OwnerMandateRepresentation)).Returns(true);
        await Assert.ThrowsAsync<DomainRuleException>(() => world.Service.ApplyTemplateAsync(
            OrgWide, new OwnerMandateTemplateCommand { Template = terms }, null));
        await Assert.ThrowsAsync<DomainRuleException>(() => world.Service.CreateVersionAsync(
            OrgWide, owner, terms with { Representation = (MandateRepresentation)99 }, null));
        await world.Service.CreateVersionAsync(OrgWide, owner, terms, "auth0|admin");
        await world.Service.CreateVersionAsync(OrgWide, owner, Command(new DateOnly(2026, 3, 1), 15m), "auth0|admin");

        var versions = await world.Service.ListAsync(OrgWide, owner);
        Assert.Equal(2, versions.Count);
        Assert.Null(versions[0].Representation);
        Assert.Equal(representation, Casazen.Web.DTOs.Owners.OwnerMandateDto.From(versions[1]).Representation);
    }

    [Fact]
    public async Task Mandate_NewVersionClosesPrevious_NoOverlap_Test()
    {
        var world = World.Create();
        var owner = await world.OwnerAsync(start: new DateOnly(2025, 1, 1));

        var first = await world.Service.CreateVersionAsync(OrgWide, owner, Command(new DateOnly(2026, 1, 1), 15m), "auth0|admin");
        var second = await world.Service.CreateVersionAsync(OrgWide, owner, Command(new DateOnly(2026, 6, 1), 18m, cleaning: 45m), "auth0|admin");

        var versions = await world.Service.ListAsync(OrgWide, owner);
        Assert.Equal([second.Id, first.Id], versions.Select(v => v.Id));
        var closed = versions.Single(v => v.Id == first.Id);
        Assert.Equal((new DateOnly(2026, 1, 1), new DateOnly(2026, 5, 31)), (closed.ValidFrom, closed.ValidTo!.Value));
        Assert.Null(versions.Single(v => v.Id == second.Id).ValidTo);
        Assert.All(versions, v => Assert.Null(v.PropertyOwnershipId));
        Assert.Equal((CommissionBase.GrossExclTouristTax, false), (second.CommissionBase, second.CommissionIncludesVat));

        // The day before the new version is the old one's; the first day is the new one's: one mandate a day, never two, never none in between.
        Assert.Equal(15m, OwnerMandateRules.InForce(versions, owner, null, new DateOnly(2026, 5, 31))!.CommissionPercent);
        Assert.Equal(18m, OwnerMandateRules.InForce(versions, owner, null, new DateOnly(2026, 6, 1))!.CommissionPercent);
        Assert.Null(OwnerMandateRules.InForce(versions, owner, null, new DateOnly(2025, 12, 31)));
        Assert.Null(OwnerMandateRules.InForce(versions, Guid.NewGuid(), null, new DateOnly(2026, 7, 1)));

        var overlap = await Assert.ThrowsAsync<DomainConflictException>(
            () => world.Service.CreateVersionAsync(OrgWide, owner, Command(new DateOnly(2026, 6, 1), 20m), null));
        Assert.Equal(OwnerMandateErrors.MandateOverlap, overlap.Code);

        foreach (var (command, field) in new[]
                 {
                     (Command(new DateOnly(2026, 9, 1), 100.01m), "commissionPercent"),
                     (Command(new DateOnly(2026, 9, 1), 12.345m), "commissionPercent"),
                     (Command(new DateOnly(2026, 9, 1), 10m, cleaning: -1m), "cleaningFlatRate"),
                     (Command(default, 10m), "validFrom"),
                 })
        {
            var invalid = await Assert.ThrowsAsync<DomainRuleException>(() => world.Service.CreateVersionAsync(OrgWide, owner, command, null));
            Assert.Equal(OwnerMandateErrors.MandateInvalid, invalid.Code);
            Assert.Equal(field, invalid.Extensions["field"]);
        }

        Assert.Equal(2, await world.Db.OwnerMandates.CountAsync());

        await Assert.ThrowsAsync<NotFoundException>(() => world.Service.ListAsync(new HostScope(Guid.NewGuid()), owner));
    }

    [Fact]
    public async Task MandateTemplate_OnlyOwnersWithoutActiveMandate_Test()
    {
        var world = World.Create();
        var without = await world.OwnerAsync(start: new DateOnly(2025, 1, 1));
        var withMandate = await world.OwnerAsync(start: new DateOnly(2025, 1, 1));
        var sold = await world.OwnerAsync(start: new DateOnly(2020, 1, 1), end: new DateOnly(2025, 12, 31));
        var noProperty = await world.OwnerAsync(start: null);
        var existing = await world.Service.CreateVersionAsync(OrgWide, withMandate, Command(new DateOnly(2025, 1, 1), 22m), null);

        var template = Command(new DateOnly(2026, 1, 1), 15m, cleaning: 40m) with { PassthroughPaymentFees = true };
        var result = await world.Service.ApplyTemplateAsync(OrgWide, new OwnerMandateTemplateCommand { Template = template }, "auth0|admin");

        Assert.Equal((1, 3), (result.Created, result.Skipped));
        Assert.Equal([without], result.CreatedOwnerIds);
        Assert.Equal(new[] { withMandate, sold, noProperty }.Order(), result.SkippedOwnerIds.Order());
        var created = Assert.Single(await world.Db.OwnerMandates.AsNoTracking().Where(m => m.PropertyOwnerId == without).ToListAsync());
        Assert.Equal((15m, 40m, true, new DateOnly(2026, 1, 1), (DateOnly?)null), (created.CommissionPercent, created.CleaningFlatRate!.Value, created.PassthroughPaymentFees, created.ValidFrom, created.ValidTo));

        var kept = Assert.Single(await world.Db.OwnerMandates.AsNoTracking().Where(m => m.PropertyOwnerId == withMandate).ToListAsync());
        Assert.Equal((existing.Id, 22m, (DateOnly?)null), (kept.Id, kept.CommissionPercent, kept.ValidTo));

        var again = await world.Service.ApplyTemplateAsync(OrgWide, new OwnerMandateTemplateCommand { Template = template }, null);
        Assert.Equal((0, 4), (again.Created, again.Skipped));
        Assert.Equal(2, await world.Db.OwnerMandates.CountAsync());

        var other = await world.OwnerAsync(start: new DateOnly(2025, 1, 1));
        var empty = await Assert.ThrowsAsync<DomainRuleException>(
            () => world.Service.ApplyTemplateAsync(OrgWide, new OwnerMandateTemplateCommand { Template = template, OwnerIds = [] }, null));
        Assert.Equal(OwnerMandateErrors.TemplateOwnersEmpty, empty.Code);
        await Assert.ThrowsAsync<NotFoundException>(
            () => world.Service.ApplyTemplateAsync(OrgWide, new OwnerMandateTemplateCommand { Template = template, OwnerIds = [other, Guid.NewGuid()] }, null));
        Assert.False(await world.Db.OwnerMandates.AnyAsync(m => m.PropertyOwnerId == other));

        var listed = await world.Service.ApplyTemplateAsync(OrgWide, new OwnerMandateTemplateCommand { Template = template, OwnerIds = [other] }, null);
        Assert.Equal([other], listed.CreatedOwnerIds);
        Assert.Equal(0, listed.Skipped);
    }

    [Fact]
    public async Task ChannelRules_PartialScopeCannotSave_Test()
    {
        foreach (var restricted in new[] { new HostScope(OrgId, GrantedToUserId: "auth0|solo-alcuni"), new HostScope(OrgId, OwnerId: "auth0|solo-alcuni") })
        {
            var mandates = new Mock<IOwnerMandateService>(MockBehavior.Strict);
            var controller = new ChannelCommissionRulesController(mandates.Object, Org(), Scope(restricted)) { ControllerContext = Context() };

            var save = await controller.Put([new ChannelCommissionRuleCommand { Channel = BookingSource.BookingCom, Percent = 1m, ValidFrom = new DateOnly(2026, 1, 1) }]);
            var read = await controller.Get();

            Assert.IsType<ForbidResult>(save.Result);
            Assert.IsType<ForbidResult>(read.Result);
            mandates.VerifyNoOtherCalls();
        }

        var served = new Mock<IOwnerMandateService>();
        served.Setup(m => m.GetChannelRulesAsync(OrgId, It.IsAny<CancellationToken>())).ReturnsAsync(new ChannelCommissionRuleSet([], []));
        var allowed = new ChannelCommissionRulesController(served.Object, Org(), Scope(OrgWide)) { ControllerContext = Context() };
        Assert.IsType<OkObjectResult>((await allowed.Get()).Result);
    }

    [Fact]
    public async Task ChannelRules_DefaultsMarked_RuleReplacesIt_SameRuleKeepsItsId_Test()
    {
        var world = World.Create();

        var defaults = await world.Service.GetChannelRulesAsync(OrgId);
        Assert.Empty(defaults.Rules);
        var booking = defaults.Channels.Single(c => c.Channel == BookingSource.BookingCom);
        Assert.Equal((15m, true, CommissionBase.GrossExclTouristTax), (booking.Percent!.Value, booking.IsDefault, booking.Base!.Value));
        var airbnb = defaults.Channels.Single(c => c.Channel == BookingSource.Airbnb);
        Assert.Equal((15.5m, true), (airbnb.Percent!.Value, airbnb.IsDefault));
        var agoda = defaults.Channels.Single(c => c.Channel == BookingSource.Agoda);
        Assert.Equal(((decimal?)null, false), (agoda.Percent, agoda.IsDefault));
        Assert.DoesNotContain(defaults.Channels, c => c.Channel is BookingSource.Direct or BookingSource.Manual or BookingSource.Local);

        var saved = await world.Service.SaveChannelRulesAsync(
            OrgId,
            [
                new ChannelCommissionRuleCommand { Channel = BookingSource.BookingCom, Percent = 16m, ValidFrom = new DateOnly(2026, 1, 1) },
                new ChannelCommissionRuleCommand
                {
                    Channel = BookingSource.Agoda, Percent = 17.5m, Base = CommissionBase.GrossExclTouristTaxAndCleaning, ValidFrom = new DateOnly(2026, 1, 1),
                },
            ],
            "auth0|admin");
        var rule = saved.Rules.Single(r => r.Channel == nameof(BookingSource.BookingCom));
        var inForce = saved.Channels.Single(c => c.Channel == BookingSource.BookingCom);
        Assert.Equal((16m, false, rule.Id), (inForce.Percent!.Value, inForce.IsDefault, inForce.RuleId!.Value));
        Assert.Equal(17.5m, saved.Channels.Single(c => c.Channel == BookingSource.Agoda).Percent);

        var again = await world.Service.SaveChannelRulesAsync(
            OrgId, [new ChannelCommissionRuleCommand { Channel = BookingSource.BookingCom, Percent = 16m, ValidFrom = new DateOnly(2026, 1, 1) }], null);
        Assert.Equal(rule.Id, Assert.Single(again.Rules).Id);
        Assert.Null(again.Channels.Single(c => c.Channel == BookingSource.Agoda).Percent);

        foreach (var (rules, index, field) in new (ChannelCommissionRuleCommand[] Rules, int Index, string Field)[]
                 {
                     ([
                         new() { Channel = BookingSource.Vrbo, Percent = 8m, ValidFrom = new DateOnly(2026, 1, 1) },
                         new() { Channel = BookingSource.Vrbo, Percent = 9m, ValidFrom = new DateOnly(2026, 6, 1) },
                     ], 1, "validFrom"),
                     ([new() { Channel = BookingSource.Direct, Percent = 3m, ValidFrom = new DateOnly(2026, 1, 1) }], 0, "channel"),
                     ([new() { Channel = BookingSource.Expedia, Percent = 101m, ValidFrom = new DateOnly(2026, 1, 1) }], 0, "percent"),
                 })
        {
            var invalid = await Assert.ThrowsAsync<DomainRuleException>(() => world.Service.SaveChannelRulesAsync(OrgId, rules, null));
            Assert.Equal(OwnerMandateErrors.ChannelRulesInvalid, invalid.Code);
            Assert.Equal(index, invalid.Extensions["index"]);
            Assert.Equal(field, invalid.Extensions["field"]);
        }

        Assert.Equal(rule.Id, (await world.Db.OrgChannelCommissionRules.AsNoTracking().SingleAsync()).Id);
    }

    [Fact]
    public async Task OwnerAddress_OnlyAnOwnerWithinReach_IsSavedEncrypted_Test()
    {
        var world = World.Create();
        var inside = await world.OwnerAsync(start: new DateOnly(2025, 1, 1), propertyOwner: "auth0|solo-alcuni");
        var shared = await world.OwnerAsync(start: new DateOnly(2025, 1, 1), propertyOwner: "auth0|solo-alcuni");
        await world.PeriodAsync(shared, new DateOnly(2025, 1, 1), propertyOwner: "auth0|agency");
        var partial = new HostScope(OrgId, OwnerId: "auth0|solo-alcuni");
        var address = new OwnerAddressCommand { Street = "Via Nassa", BuildingNumber = "5", PostalCode = "6900", Town = "Lugano", Country = "ch" };

        var saved = await world.Service.SaveAddressAsync(partial, inside, address, "auth0|solo-alcuni");
        Assert.Equal(("Via Nassa", "5", "6900", "Lugano", "CH"), (saved.BillingStreet, saved.BillingCivic, saved.BillingPostalCode, saved.BillingCity, saved.BillingCountry));

        await Assert.ThrowsAsync<NotFoundException>(() => world.Service.SaveAddressAsync(partial, shared, address, null));
        await Assert.ThrowsAsync<NotFoundException>(() => world.Service.GetAddressAsync(partial, shared));
        Assert.Null((await world.Db.PropertyOwners.AsNoTracking().SingleAsync(o => o.Id == shared)).BillingStreet);
        Assert.Equal("Via Nassa", (await world.Service.GetAddressAsync(OrgWide, inside)).BillingStreet);

        var italian = await Assert.ThrowsAsync<DomainRuleException>(
            () => world.Service.SaveAddressAsync(OrgWide, shared, address with { Country = "IT", PostalCode = "20121", Town = "Milano" }, null));
        Assert.Equal(OwnerMandateErrors.AddressInvalid, italian.Code);
        Assert.Equal("province", italian.Extensions["field"]);
        var country = await Assert.ThrowsAsync<DomainRuleException>(() => world.Service.SaveAddressAsync(OrgWide, shared, address with { Country = "Svizzera" }, null));
        Assert.Equal("country", country.Extensions["field"]);

        Assert.True(Casazen.Infrastructure.Data.Encryption.EncryptedColumns.IsConfigured(world.Db));
        var column = world.Db.Model.FindEntityType(typeof(PropertyOwner))!.FindProperty(nameof(PropertyOwner.BillingStreet))!;
        var stored = (string)column.GetValueConverter()!.ConvertToProvider("Via Nassa")!;
        Assert.StartsWith(Casazen.Infrastructure.Data.Encryption.EncryptedColumns.ProtectedPayloadPrefix, stored);
    }

    [Fact]
    public async Task Mandates_PartialScope_ListCreateAndTemplateStayWithinReach_Test()
    {
        var world = World.Create();
        var inside = await world.OwnerAsync(start: new DateOnly(2025, 1, 1), propertyOwner: "auth0|solo-alcuni");
        var alsoInside = await world.OwnerAsync(start: new DateOnly(2025, 1, 1), propertyOwner: "auth0|solo-alcuni");
        var shared = await world.OwnerAsync(start: new DateOnly(2025, 1, 1), propertyOwner: "auth0|solo-alcuni");
        await world.PeriodAsync(shared, new DateOnly(2025, 1, 1), propertyOwner: "auth0|agency");
        var outside = await world.OwnerAsync(start: new DateOnly(2025, 1, 1), propertyOwner: "auth0|agency");
        var noProperty = await world.OwnerAsync(start: null);
        var partial = new HostScope(OrgId, OwnerId: "auth0|solo-alcuni");

        var created = await world.Service.CreateVersionAsync(partial, inside, Command(new DateOnly(2026, 1, 1), 15m), "auth0|solo-alcuni");
        Assert.Equal([created.Id], (await world.Service.ListAsync(partial, inside)).Select(v => v.Id));
        foreach (var hidden in new[] { shared, outside, noProperty })
        {
            await Assert.ThrowsAsync<NotFoundException>(() => world.Service.ListAsync(partial, hidden));
            await Assert.ThrowsAsync<NotFoundException>(() => world.Service.CreateVersionAsync(partial, hidden, Command(new DateOnly(2026, 1, 1), 15m), null));
        }

        Assert.Equal(1, await world.Db.OwnerMandates.CountAsync());

        var template = new OwnerMandateTemplateCommand { Template = Command(new DateOnly(2026, 1, 1), 12m) };
        var result = await world.Service.ApplyTemplateAsync(partial, template, null);
        Assert.Equal([alsoInside], result.CreatedOwnerIds);
        Assert.Equal([inside], result.SkippedOwnerIds);
        Assert.False(await world.Db.OwnerMandates.AnyAsync(m => m.PropertyOwnerId == shared || m.PropertyOwnerId == outside || m.PropertyOwnerId == noProperty));

        var before = await world.Db.OwnerMandates.CountAsync();
        var listed = new OwnerMandateTemplateCommand { Template = Command(new DateOnly(2026, 6, 1), 9m), OwnerIds = [alsoInside, shared] };
        await Assert.ThrowsAsync<NotFoundException>(() => world.Service.ApplyTemplateAsync(partial, listed, null));
        Assert.Equal(before, await world.Db.OwnerMandates.CountAsync());
    }

    [Fact]
    public void Mandates_AddressAndChannelRules_NeedTheirOwnPermission_Test()
    {
        static string? PolicyOf(Type controller, string action) =>
            controller.GetMethod(action)!.GetCustomAttributes(typeof(AuthorizeAttribute), false).Cast<AuthorizeAttribute>().Select(a => a.Policy).SingleOrDefault();

        static string? ClassPolicyOf(Type controller) =>
            controller.GetCustomAttributes(typeof(AuthorizeAttribute), false).Cast<AuthorizeAttribute>().Select(a => a.Policy).SingleOrDefault();

        Assert.Equal(CasazenPolicies.AgencyOwnerView, ClassPolicyOf(typeof(OwnersController)));
        Assert.Equal(CasazenPolicies.AgencyOwnerFinancialRead, PolicyOf(typeof(OwnersController), nameof(OwnersController.GetAddress)));
        Assert.Equal(CasazenPolicies.AgencyOwnerFinancialManage, PolicyOf(typeof(OwnersController), nameof(OwnersController.SaveAddress)));

        Assert.Equal(CasazenPolicies.AgencyOwnerView, ClassPolicyOf(typeof(OwnerMandatesController)));
        Assert.Null(PolicyOf(typeof(OwnerMandatesController), nameof(OwnerMandatesController.List)));
        Assert.Equal(CasazenPolicies.AgencyOwnerFinancialManage, PolicyOf(typeof(OwnerMandatesController), nameof(OwnerMandatesController.Create)));
        Assert.Equal(CasazenPolicies.AgencyOwnerFinancialManage, PolicyOf(typeof(OwnerMandatesController), nameof(OwnerMandatesController.ApplyTemplate)));

        Assert.Equal(CasazenPolicies.AgencyStatementView, ClassPolicyOf(typeof(ChannelCommissionRulesController)));
        Assert.Null(PolicyOf(typeof(ChannelCommissionRulesController), nameof(ChannelCommissionRulesController.Get)));
        Assert.Equal(CasazenPolicies.AgencyOwnerFinancialManage, PolicyOf(typeof(ChannelCommissionRulesController), nameof(ChannelCommissionRulesController.Put)));
    }

    [Fact]
    public async Task CommissionPercent_Omitted_IsRefused_NeverZero_Test()
    {
        var world = World.Create();
        var owner = await world.OwnerAsync(start: new DateOnly(2025, 1, 1));
        var withoutPercent = new OwnerMandateCommand { ValidFrom = new DateOnly(2026, 1, 1) };

        var version = await Assert.ThrowsAsync<DomainRuleException>(() => world.Service.CreateVersionAsync(OrgWide, owner, withoutPercent, null));
        Assert.Equal(OwnerMandateErrors.MandateInvalid, version.Code);
        Assert.Equal("commissionPercent", version.Extensions["field"]);

        var template = await Assert.ThrowsAsync<DomainRuleException>(
            () => world.Service.ApplyTemplateAsync(OrgWide, new OwnerMandateTemplateCommand { Template = withoutPercent }, null));
        Assert.Equal(OwnerMandateErrors.MandateInvalid, template.Code);
        Assert.Equal("commissionPercent", template.Extensions["field"]);

        var rules = new[] { new ChannelCommissionRuleCommand { Channel = BookingSource.BookingCom, ValidFrom = new DateOnly(2026, 1, 1) } };
        var rule = await Assert.ThrowsAsync<DomainRuleException>(() => world.Service.SaveChannelRulesAsync(OrgId, rules, null));
        Assert.Equal(OwnerMandateErrors.ChannelRulesInvalid, rule.Code);
        Assert.Equal(0, rule.Extensions["index"]);
        Assert.Equal("percent", rule.Extensions["field"]);

        Assert.False(await world.Db.OwnerMandates.AnyAsync());
        Assert.False(await world.Db.OrgChannelCommissionRules.AnyAsync());

        var zero = await world.Service.CreateVersionAsync(OrgWide, owner, withoutPercent with { CommissionPercent = 0m }, null);
        Assert.Equal(0m, zero.CommissionPercent);
    }

    private static OwnerMandateCommand Command(DateOnly from, decimal percent, decimal? cleaning = null) =>
        new() { ValidFrom = from, CommissionPercent = percent, CleaningFlatRate = cleaning };

    private static IOrgContextResolver Org()
    {
        var resolver = new Mock<IOrgContextResolver>();
        resolver.Setup(r => r.GetOrProvisionOrgIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync(OrgId);
        return resolver.Object;
    }

    private static IHostScopeResolver Scope(HostScope scope)
    {
        var resolver = new Mock<IHostScopeResolver>();
        resolver.Setup(r => r.ResolveAsync(It.IsAny<string>(), It.IsAny<IReadOnlySet<string>>(), OrgId, It.IsAny<CancellationToken>())).ReturnsAsync(scope);
        return resolver.Object;
    }

    private static ControllerContext Context()
    {
        var identity = new ClaimsIdentity([new Claim("sub", "auth0|solo-alcuni"), new Claim(ClaimTypes.NameIdentifier, "auth0|solo-alcuni")], "test");
        return new ControllerContext { HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(identity) } };
    }

    private sealed class World
    {
        private World(AppDbContext db)
        {
            Db = db;
            var options = new OwnerAccountingOptions();
            foreach (var (channel, percent) in new[] { ("BookingCom", 15m), ("Expedia", 18m), ("Airbnb", 15.5m), ("Vrbo", 8m) })
                options.ChannelCommissionDefaults[channel] = percent;
            Service = new OwnerMandateService(
                db,
                new FakeTimeProvider(new DateTimeOffset(2026, 11, 14, 10, 0, 0, TimeSpan.Zero)),
                Microsoft.Extensions.Options.Options.Create(options),
                NullLogger<OwnerMandateService>.Instance,
                Flags.Object);
        }

        public AppDbContext Db { get; }

        public Mock<IFeatureFlags> Flags { get; } = new();

        public OwnerMandateService Service { get; }

        public static World Using(AppDbContext db) => new(db);

        public static World Create() => new(new AppDbContext(
            new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"OwnerMandates_{Guid.NewGuid()}").Options,
            new MandateTenant(),
            TestDataProtection.Shared));

        public async Task<Guid> OwnerAsync(DateOnly? start, DateOnly? end = null, string propertyOwner = "auth0|agency")
        {
            var owner = new PropertyOwner { OrgId = OrgId, FirstName = "TEST", LastName = "Proprietario", Email = $"{Guid.NewGuid():N}@example.com" };
            Db.PropertyOwners.Add(owner);
            await Db.SaveChangesAsync();
            if (start is { } first)
                await PeriodAsync(owner.Id, first, end, propertyOwner);
            return owner.Id;
        }

        public async Task PeriodAsync(Guid owner, DateOnly start, DateOnly? end = null, string propertyOwner = "auth0|agency")
        {
            var property = new Property { OrgId = OrgId, OwnerId = propertyOwner, Name = "TEST Casa", Address = "Via 1", City = "Lugano", Currency = "CHF" };
            Db.Properties.Add(property);
            Db.PropertyOwnerships.Add(new PropertyOwnership
            {
                OrgId = OrgId,
                PropertyId = property.Id,
                PropertyOwnerId = owner,
                SharePercent = 100m,
                OwnershipStart = start.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
                OwnershipEnd = end?.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc),
            });
            await Db.SaveChangesAsync();
        }
    }
}

file sealed class MandateTenant : ITenantContext
{
    public Guid? OrgId => null;

    public bool FilterEnabled => false;
}
