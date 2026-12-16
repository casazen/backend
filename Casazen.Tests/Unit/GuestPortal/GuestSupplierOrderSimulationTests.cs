using System.Security.Claims;
using Casazen.Core.Authorization;
using Moq;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.GuestPortal;
using Casazen.Core.Features;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.GuestPortal;
using Casazen.Tests.Unit.Services;
using Casazen.Web.Controllers;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Unit.GuestPortal;

public class GuestSupplierOrderSimulationTests
{
    [Fact]
    public async Task Calendar_OnlyScheduledOrdersInThePropertyScopeAndDateRange()
    {
        using var world = new GuestPortalTestWorld();
        var stay = await world.ContextAsync();
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [GuestSupplierOrders.SimulationSetting] = "true"
        }).Build();
        var orgs = new Mock<IOrgContextResolver>();
        orgs.Setup(o => o.GetOrProvisionOrgIdAsync(default)).ReturnsAsync(stay.OrgId);
        var scopes = new Mock<IHostScopeResolver>();
        var scope = new HostScope(stay.OrgId, OwnerId: world.Property.OwnerId);
        scopes.Setup(s => s.ResolveAsync("host", It.IsAny<IReadOnlySet<string>>(), stay.OrgId, default))
            .ReturnsAsync(() => scope);
        var controller = new HostGuestSupplierOrdersController(world.Db, new GuestSupplierOrders(world.Db, world.Clock),
            config, null!, null!, null!, orgs.Object, null!, null!, null!, null!)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext { User = new ClaimsPrincipal(new ClaimsIdentity([new Claim("sub", "host")])) }
            }
        };
        var date = new DateOnly(2026, 10, 9);
        var utc = new DateTime(2026, 10, 8, 22, 0, 0, DateTimeKind.Utc);
        GuestSupplierOrder Order(Guid host, DateTime when, GuestSupplierOrderState state) => new()
        {
            HostOrgId = host,
            BookingId = stay.BookingId,
            PropertyId = stay.PropertyId,
            SupplierName = "Taxi",
            ServiceName = "Transfer",
            RequestedFor = when,
            State = state,
            RequestId = Guid.NewGuid()
        };
        var valid = Order(stay.OrgId, utc, GuestSupplierOrderState.Accepted);
        world.Db.AddRange(valid, Order(stay.OrgId, utc.AddDays(1), GuestSupplierOrderState.Completed),
            Order(stay.OrgId, utc, GuestSupplierOrderState.Quoted), Order(Guid.NewGuid(), utc, GuestSupplierOrderState.Accepted));
        await world.Db.SaveChangesAsync();
        async Task<List<HostGuestSupplierOrdersController.CalendarOrder>> ReadAsync() =>
            Assert.IsType<List<HostGuestSupplierOrdersController.CalendarOrder>>(
                Assert.IsType<OkObjectResult>(await controller.Calendar(date, date, scopes.Object, default)).Value);

        Assert.Equal(valid.Id, Assert.Single(await ReadAsync()).Id);
        scope = new HostScope(stay.OrgId, OwnerId: "other");
        Assert.Empty(await ReadAsync());
        Assert.IsType<BadRequestResult>(await controller.Calendar(date, date.AddDays(93), scopes.Object, default));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void DocumentPlanSeparatesFullGuestPriceFromSupplierCommission(bool hostOrigin)
    {
        using var world = new GuestPortalTestWorld();
        var service = new GuestSupplierOrders(world.Db, TimeProvider.System);
        var order = new GuestSupplierOrder
        {
            SupplierOrgId = Guid.NewGuid(),
            HostOrgId = Guid.NewGuid(),
            SupplierName = "Transfer",
            ServiceName = "Airport transfer",
            State = GuestSupplierOrderState.Resolved,
            HostOrigin = hostOrigin,
            SupplierPriceCents = 10000,
            CommissionCents = 1000,
            RefundCents = 5500,
            BankLossCents = 2500,
            StripeCardFeeCents = 90
        };

        var plan = Assert.IsType<GuestSupplierOrders.ServiceDocumentPlan>(service.View(order, true).DocumentPlan);
        Assert.Equal(order.SupplierOrgId, plan.SellerOrgId);
        Assert.Equal(11000, plan.GuestGrossCents);
        Assert.Equal(5500, plan.GuestRefundCents);
        Assert.Equal(new GuestSupplierOrders.CommissionDocumentPlan(hostOrigin ? "host" : "platform",
            hostOrigin ? order.HostOrgId : null, order.SupplierOrgId, 1000, 500), plan.Commission);
        Assert.Null(service.View(order).DocumentPlan);
        order.CommissionCents = 0;
        Assert.Null(service.View(order, true).DocumentPlan!.Commission);
        order.SupplierPriceCents = 0;
        Assert.Null(service.View(order, true).DocumentPlan);
    }

    [Fact]
    public void CatalogLookupByOfferIdTranslatesOnPostgres()
    {
        using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseNpgsql("Host=localhost;Database=casazen_design;Username=postgres;Password=postgres").Options);
        var sql = new GuestSupplierOrders(db, TimeProvider.System)
            .Catalog(Guid.NewGuid(), Guid.NewGuid(), true, Guid.NewGuid())
            .Take(2).ToQueryString();

        Assert.Contains(".\"Id\" = @", sql, StringComparison.Ordinal);
        Assert.Contains(".\"HostOrgId\" = @", sql, StringComparison.Ordinal);
        Assert.Contains(".\"PropertyId\" = @", sql, StringComparison.Ordinal);
    }

    [Fact]
    public async Task PrivateSupplierStaysWithItsHostAfterPartnershipAndRequiresAssignedProperty()
    {
        using var world = new GuestPortalTestWorld();
        var stay = await world.ContextAsync();
        var partner = new SupplierProfile
        {
            OrgId = Guid.NewGuid(),
            LegalName = "Local",
            GuestPortalMarketplaceEnabled = false,
            Status = SupplierStatus.Active
        };
        var listing = new SupplierServiceListing
        {
            OrgId = partner.OrgId,
            Category = "cleaning",
            Slug = "cleaning",
            Name = "Cleaning",
            PriceFromCents = 5000,
            PricesIncludeVat = true,
            GuestPortalApproved = true,
            Status = SupplierServiceListingStatus.Active
        };
        var trusted = new TrustedSupplier
        {
            OrgId = stay.OrgId,
            SupplierOrgId = partner.OrgId,
            CreatedAt = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc),
            AssignedPropertyIds = [stay.PropertyId]
        };
        world.Db.AddRange(partner, listing, trusted);
        await world.Db.SaveChangesAsync();
        var orders = new GuestSupplierOrders(world.Db, TimeProvider.System);
        var otherOrg = Guid.NewGuid();
        var otherProperty = HostScopeScenario.NewProperty(otherOrg, "auth0|altro-titolare", "Casa Altrui");
        world.Db.Properties.Add(otherProperty);
        await world.Db.SaveChangesAsync();
        Assert.Empty(await orders.ManagementListings(otherOrg, stay.PropertyId, true).ToListAsync());
        Assert.Empty(await orders.ManagementListings(stay.OrgId, Guid.NewGuid(), false).ToListAsync());
        Assert.True((await orders.ManagementListings(stay.OrgId, stay.PropertyId, false).SingleAsync()).HostOrigin);
        listing.PubliclyListed = true;
        await world.Db.SaveChangesAsync();
        Assert.False((await orders.ManagementListings(otherOrg, otherProperty.Id, true).SingleAsync()).HostOrigin);
        Assert.True((await orders.ManagementListings(stay.OrgId, stay.PropertyId, false).SingleAsync()).HostOrigin);
        listing.PubliclyListed = false;
        await world.Db.SaveChangesAsync();
        Assert.Empty(await orders.ManagementListings(otherOrg, otherProperty.Id, true).ToListAsync());
        listing.PubliclyListed = null;
        partner.GuestPortalMarketplaceEnabled = true;
        partner.GuestPortalMarketplaceFirstPublishedAt = trusted.CreatedAt.AddHours(1);
        await world.Db.SaveChangesAsync();
        Assert.True((await orders.ManagementListings(stay.OrgId, stay.PropertyId, false).SingleAsync()).HostOrigin);
        Assert.False((await orders.ManagementListings(otherOrg, otherProperty.Id, true).SingleAsync()).HostOrigin);
        Assert.Empty(await orders.ManagementListings(otherOrg, otherProperty.Id, false).ToListAsync());
    }

    [Fact]
    public async Task PublishedTrustedServiceIsVisibleWithoutCommissionConsentOrCheckout()
    {
        using var world = new GuestPortalTestWorld();
        var stay = await world.ContextAsync();
        var supplier = new SupplierProfile { OrgId = Guid.NewGuid(), LegalName = "Laundry", Status = SupplierStatus.Active };
        var listing = new SupplierServiceListing
        {
            OrgId = supplier.OrgId,
            Name = "Linen",
            PriceFromCents = 10000,
            PricesIncludeVat = true,
            Slug = "linen",
            Category = "cleaning",
            Status = SupplierServiceListingStatus.Active
        };
        var offer = new GuestSupplierOffer
        {
            HostOrgId = stay.OrgId,
            PropertyId = stay.PropertyId,
            ServiceId = listing.Id,
            SupplierOrgId = supplier.OrgId,
            HostOrigin = true,
            Enabled = true,
            Accepted = false,
            CommissionBasisPoints = 1000
        };
        world.Db.AddRange(supplier, listing, offer, new TrustedSupplier
        {
            OrgId = stay.OrgId,
            SupplierOrgId = supplier.OrgId,
            AssignedPropertyIds = [stay.PropertyId]
        });
        await world.Db.SaveChangesAsync();
        var orders = new GuestSupplierOrders(world.Db, world.Clock);
        var published = orders.PublishedTrustedServices(stay.OrgId, stay.PropertyId);
        var available = orders.ManagementListings(stay.OrgId, stay.PropertyId, false);
        Assert.Empty(await available.ToListAsync());
        Assert.Empty(await published.ToListAsync());
        listing.GuestPortalApproved = true;
        await world.Db.SaveChangesAsync();
        Assert.Equal(listing.Id, (await available.SingleAsync()).Id);
        Assert.Equal("Linen", (await published.SingleAsync()).ServiceName);
        var orderable = orders.Catalog(stay.OrgId, stay.PropertyId, false);
        Assert.Equal(1000, (await orderable.SingleAsync()).CommissionBasisPoints);
        offer.CommissionBasisPoints = 725;
        await world.Db.SaveChangesAsync();
        Assert.Equal(725, (await orderable.SingleAsync()).CommissionBasisPoints);
        foreach (var (unit, price, quote, includesVat) in new (SupplierServicePriceUnit, int?, bool, bool)[]
        {
            (SupplierServicePriceUnit.PerJob, 10000, true, true),
            (SupplierServicePriceUnit.PerHour, 10000, false, true),
            (SupplierServicePriceUnit.PerJob, null, false, true),
            (SupplierServicePriceUnit.PerJob, 0, false, true),
            (SupplierServicePriceUnit.PerJob, 10000, false, false)
        })
        {
            (listing.PriceUnit, listing.PriceFromCents, listing.RequiresQuote, listing.PricesIncludeVat) = (unit, price, quote, includesVat);
            await world.Db.SaveChangesAsync();
            Assert.Empty(await available.ToListAsync());
            Assert.Empty(await published.ToListAsync());
            Assert.Empty(await orderable.ToListAsync());
        }
        listing.PricesIncludeVat = true;
        await world.Db.SaveChangesAsync();
        Assert.Equal(10725, (await published.SingleAsync()).TotalCents);
        Assert.Empty(await orders.PublishedTrustedServices(stay.OrgId, Guid.NewGuid()).ToListAsync());
        Assert.Empty(await orders.PublishedTrustedServices(Guid.NewGuid(), stay.PropertyId).ToListAsync());
        var guest = new GuestPortalSupplierOrdersController(world.Db, orders, new ConfigurationBuilder().Build(), [new DefaultGuestPortalPolicy()]);
        using var services = new ServiceCollection().AddSingleton<IGuestPortalContextAccessor>(new TestPortalAccessor(stay)).BuildServiceProvider();
        guest.ControllerContext = new ControllerContext { HttpContext = new DefaultHttpContext { RequestServices = services } };
        Assert.IsType<OkObjectResult>(await guest.List(CancellationToken.None));
        var overview = await world.OverviewService(flags: new TestFeatureFlags(Casazen.Core.Features.FeatureFlags.GuestPortalSupplierServices)).GetAsync(stay);
        Assert.True(overview!.Features.SupplierServices);
        offer.Enabled = false;
        await world.Db.SaveChangesAsync();
        Assert.Empty(await published.ToListAsync());
        Assert.IsType<NotFoundResult>(await guest.List(CancellationToken.None));
        offer.Enabled = true;
        listing.GuestPortalApproved = false;
        await world.Db.SaveChangesAsync();
        Assert.Empty(await available.ToListAsync());
        Assert.Empty(await orderable.ToListAsync());
        Assert.Empty(await published.ToListAsync());
        listing.GuestPortalApproved = true;
        listing.Status = SupplierServiceListingStatus.Paused;
        await world.Db.SaveChangesAsync();
        Assert.Empty(await published.ToListAsync());
    }

    [Fact]
    public async Task FixedPrice_Authorize_Accept_Complete_Dispute_AndRefundAreScopedToTheParticipants()
    {
        var clock = new FakeTimeProvider(GuestPortalTestWorld.Now);
        using var world = new GuestPortalTestWorld { Clock = clock };
        var context = await world.ContextAsync();
        var supplierId = Guid.NewGuid();
        var listing = new SupplierServiceListing
        {
            OrgId = supplierId,
            Name = "Transfer",
            Category = "transport",
            Slug = "transfer",
            RequiresQuote = true,
            Status = SupplierServiceListingStatus.Active
        };
        world.Db.SupplierProfiles.Add(new SupplierProfile
        {
            OrgId = supplierId,
            LegalName = "Example Supplier",
            Email = "supplier@example.com",
            GuestPortalMarketplaceEnabled = true,
            Status = SupplierStatus.Active
        });
        world.Db.SupplierServiceListings.Add(listing);
        var offer = new GuestSupplierOffer
        {
            HostOrgId = context.OrgId,
            PropertyId = context.PropertyId,
            ServiceId = listing.Id,
            SupplierOrgId = supplierId,
            Enabled = true,
            CommissionBasisPoints = 1000
        };
        world.Db.GuestSupplierOffers.Add(offer);
        await world.Db.SaveChangesAsync(CancellationToken.None);

        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [GuestSupplierOrders.SimulationSetting] = "true"
        }).Build();
        var service = new GuestSupplierOrders(world.Db, world.Clock,
            payments: Microsoft.Extensions.Options.Options.Create(new Casazen.Core.Options.SupplierPaymentsOptions { CommissionPercent = 10m }));
        var guest = new GuestPortalSupplierOrdersController(world.Db, service, config, [new DefaultGuestPortalPolicy()]);
        var accessor = new TestPortalAccessor(context);
        using var services = new ServiceCollection().AddSingleton<IGuestPortalContextAccessor>(accessor).BuildServiceProvider();
        guest.ControllerContext = new ControllerContext
        {
            HttpContext = new DefaultHttpContext { RequestServices = services }
        };
        var ct = CancellationToken.None;
        var input = new GuestPortalSupplierOrdersController.CreateOrder(Guid.NewGuid(), offer.Id,
            new DateTimeOffset(2026, 10, 10, 12, 0, 0, TimeSpan.Zero), "At the station");
        Assert.IsType<NotFoundResult>(await guest.Create(input, ct));
        var supplier = new SupplierGuestOrdersController(world.Db, service, config, new SupplierOrg(supplierId));
        var consent = new SupplierGuestOrdersController.ConsentTerms(true, 1000, offer.Version);
        Assert.IsType<OkObjectResult>(await supplier.Consent(offer.Id, consent, ct));

        var property = await world.Db.Properties.FindAsync([context.PropertyId], ct);
        property!.GuestPortalSetupJson = new GuestPortalSetup { RegionalSuppliers = false }.Write();
        await world.Db.SaveChangesAsync(ct);
        Assert.IsType<NotFoundResult>(await guest.Create(input, ct));
        property.GuestPortalSetupJson = new GuestPortalSetup { RegionalSuppliers = true }.Write();
        await world.Db.SaveChangesAsync(ct);

        Assert.IsType<NotFoundResult>(await guest.Create(input, ct));
        listing.RequiresQuote = false;
        listing.PricesIncludeVat = true;
        listing.PriceFromCents = 12345;
        offer.CommissionBasisPoints = 725; // An older marketplace offer cannot override the current rate on a new order.
        await world.Db.SaveChangesAsync(ct);
        var host = await world.Db.Orgs.SingleAsync(org => org.Id == context.OrgId, ct);
        host.PlanTier = PlanTier.Starter;
        world.Db.Orgs.Add(CommercialTestWorkspace.Create(Guid.NewGuid()));
        await world.Db.SaveChangesAsync(ct);
        var overview = world.OverviewService(flags: new TestFeatureFlags(FeatureFlags.GuestPortalSupplierServices), configuration: config);
        var starterStay = await overview.GetAsync(context, ct);
        Assert.True(starterStay!.Features.PaidServices);
        Assert.False(starterStay.Features.SupplierServices);
        Assert.IsType<ConflictResult>(await guest.Create(input, ct));
        Assert.False(await service.ForStay(context).AnyAsync(ct));

        host.PlanTier = PlanTier.Pro;
        await world.Db.SaveChangesAsync(ct);
        Assert.True((await overview.GetAsync(context, ct))!.Features.SupplierServices);
        var order = View(await guest.Create(input, ct));
        host.SubscriptionStatus = SubscriptionStatus.Canceled;
        await world.Db.SaveChangesAsync(ct);
        Assert.IsType<ConflictResult>(await guest.Create(input with { RequestId = Guid.NewGuid() }, ct));
        var existingStay = await overview.GetAsync(context, ct);
        Assert.False(existingStay!.Features.PaidServices);
        Assert.True(existingStay.Features.SupplierServices);
        Assert.Equal("Quoted", order.State);
        Assert.Equal(order.Id, View(await guest.Create(input, ct)).Id);
        var outsider = new SupplierGuestOrdersController(world.Db, service, config, new SupplierOrg(Guid.NewGuid()));
        Assert.IsType<NotFoundResult>(await outsider.Transition(order.Id, new("accept", null, null), ct));
        Assert.Equal(13580, order.TotalCents);
        Assert.True(order.Guaranteed);
        Assert.Equal(order.TotalCents, order.MaxRefundCents);
        Assert.IsType<ConflictResult>(await guest.AuthorizeOrder(order.Id, new(order.TotalCents - 1), ct));

        accessor.Value = context with { BookingId = Guid.NewGuid() };
        Assert.IsType<NotFoundResult>(await guest.AuthorizeOrder(order.Id, new(order.TotalCents), ct));
        accessor.Value = context;
        Assert.Equal("Authorized", View(await guest.AuthorizeOrder(order.Id, new(order.TotalCents), ct)).State);
        Assert.Equal("Accepted", View(await supplier.Transition(order.Id, new("accept", null, null), ct)).State);
        const string report = "Transfer effettuato fino alla stazione";
        Assert.IsType<UnprocessableEntityObjectResult>(await supplier.Transition(order.Id, new("complete", null, report), ct));
        clock.SetUtcNow(order.ScheduledEndUtc!.Value);
        Assert.IsType<UnprocessableEntityObjectResult>(await supplier.Transition(order.Id, new("complete", null, "OK"), ct));
        var completed = View(await supplier.Transition(order.Id, new("complete", null, report), ct));
        Assert.Equal("Completed", completed.State);
        Assert.Equal(report, completed.CompletionReport);
        Assert.Equal("Disputed", View(await guest.Dispute(order.Id, new("Service did not match the offer"), ct)).State);
        Assert.Equal("Supplier evidence", View(await supplier.Transition(order.Id, new("reply", null, "Supplier evidence"), ct)).SupplierReply);

        var cases = new GuestSupplierCaseFiles(world.Db, Moq.Mock.Of<Casazen.Core.Services.IFileStorage>(), world.Clock);
        Assert.IsType<OkObjectResult>(await guest.CaseDetails(order.Id, cases, ct));
        accessor.Value = context with { BookingId = Guid.NewGuid() };
        Assert.IsType<NotFoundResult>(await guest.CaseDetails(order.Id, cases, ct));
        Assert.IsType<NotFoundResult>(await guest.OpenCasePhoto(order.Id, Guid.NewGuid(), cases, ct));
        accessor.Value = context;
        var otherSupplier = new SupplierGuestOrdersController(world.Db, service, config, new SupplierOrg(Guid.NewGuid()));
        Assert.IsType<NotFoundResult>(await otherSupplier.CaseDetails(order.Id, cases, ct));
        var admin = new AdminGuestSupplierOrdersController(world.Db, service, config);
        Assert.IsType<ConflictResult>(await admin.Resolve(order.Id, new(order.TotalCents + 1, "Invalid refund"), ct));
        var decision = View(await admin.Resolve(order.Id, new(6790, "Partial refund"), ct));
        Assert.Equal("Resolved", decision.State);
        Assert.Equal(6790, decision.RefundCents);
        Assert.Equal(618, decision.CommissionRefundCents);
    }

    private static GuestSupplierOrders.GuestSupplierOrderView View(IActionResult result) =>
        Assert.IsType<GuestSupplierOrders.GuestSupplierOrderView>(Assert.IsType<OkObjectResult>(result).Value);

    private sealed class TestPortalAccessor(PortalContext value) : IGuestPortalContextAccessor
    {
        public PortalContext Value { get; set; } = value;
        public PortalContext Current => Value;
    }

    private sealed class SupplierOrg(Guid id) : ISupplierOrgContextResolver
    {
        public Task<Guid?> GetOrProvisionSupplierOrgIdAsync(CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException();

        public Task<Guid?> GetLinkedSupplierOrgIdAsync(CancellationToken cancellationToken = default) => Task.FromResult<Guid?>(id);
    }
}
