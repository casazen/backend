using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.External.Sdi;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Stripe;
using PlanTier = Casazen.Core.Entities.Enums.PlanTier;
using Session = Stripe.Checkout.Session;
using SessionCreateOptions = Stripe.Checkout.SessionCreateOptions;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public sealed class WorkspaceSdiBillingTests : IDisposable
{
    private readonly AppDbContext db = new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly FakeTimeProvider clock = new(new DateTimeOffset(2026, 12, 31, 22, 59, 0, TimeSpan.Zero));
    private readonly Mock<IStripeClient> stripe = new();
    private readonly HttpClient http = new();
    private readonly IConfiguration config = new ConfigurationBuilder().AddConfiguration(CommercialTestWorkspace.Configuration)
        .AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:SdiChannelChoice"] = "true",
            ["Features:SdiSubmission"] = "true",
            ["Stripe:SecretKey"] = "sk_test_unused",
        }).Build();

    public void Dispose()
    {
        db.Dispose();
        http.Dispose();
    }

    private static Price PriceOf(string kind) => new()
    {
        Active = true,
        Id = "price_" + kind,
        Type = kind == "topup" ? "one_time" : "recurring",
        Currency = "eur",
        TaxBehavior = "exclusive",
        BillingScheme = "per_unit",
        UnitAmountDecimal = kind switch { "subscription" => 1690, "pro" => 1890, _ => 1290 },
        Recurring = kind != "topup" ? new() { Interval = "month", IntervalCount = 1, UsageType = "licensed" } : null,
    };

    private WorkspaceSdiBillingService Service()
    {
        var env = Mock.Of<IHostEnvironment>(e => e.EnvironmentName == "Staging");
        var flags = new TestFeatureFlags(FeatureFlags.FiscalDocumentIssuance, FeatureFlags.SdiSubmission, FeatureFlags.SdiChannelChoice);
        var api = new OpenapiSdiClient(http, env, config, NullLogger<OpenapiSdiClient>.Instance);
        var platform = new PlatformBillingSettingsService(db, env, config, clock, api, flags);
        var access = new WorkspaceSdiAccess(db, platform, api, env, config, clock, flags, Mock.Of<IServiceProvider>());
        var links = new PublicSiteLinks(Options.Create(new PublicSiteOptions { PublicSiteBaseUrl = "https://app.example.test/" }));
        var billing = new Mock<IStripeBillingService>();
        billing.Setup(b => b.ListSubscriptionsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        billing.Setup(b => b.ListOpenCheckoutSessionsAsync(It.IsAny<string>(), It.IsAny<CancellationToken>())).ReturnsAsync([]);
        billing.Setup(b => b.EnsureCustomerAsync(It.IsAny<OrgEntity>(), It.IsAny<CancellationToken>())).ReturnsAsync("cus_org");
        stripe.SetupGet(c => c.ApiBase).Returns("https://api.stripe.com");
        foreach (var kind in new[] { "subscription", "topup", "business", "pro" })
            stripe.Setup(c => c.RequestAsync<Price>(HttpMethod.Get, "/v1/prices/price_" + kind,
                It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(PriceOf(kind));
        return new(db, config, billing.Object, Mock.Of<IBillingEntryGate>(), links, access, clock, stripe.Object);
    }

    private async Task<(OrgEntity, Guid)> SeedAsync(OrgType type, bool enabled = true)
    {
        var org = type == OrgType.Host ? CommercialTestWorkspace.Create(Guid.NewGuid()) :
            new OrgEntity { Id = Guid.NewGuid(), Slug = "supplier", OrgType = OrgType.Supplier };
        if (type == OrgType.Host)
        {
            org.PlanTier = PlanTier.Agency;
            org.SubscriptionId = "sub_main";
            org.CommercialRoomAllowance = 85;
        }
        org.HasPartitaIva = true;
        org.PartitaIvaNumber = "IT09876543217";
        org.StripeCustomerId = "cus_org";
        db.Orgs.Add(org);
        var profile = new OrgFiscalIssuerProfile { Id = Guid.NewGuid(), OrgId = org.Id };
        db.OrgFiscalIssuerProfiles.Add(profile);
        db.WorkspaceSdiConfigurations.Add(new WorkspaceSdiConfiguration
        {
            Sandbox = true,
            Enabled = enabled,
            VerifiedAt = clock.GetUtcNow().UtcDateTime,
            Token = "sample",
            MonthlyPriceId = "price_subscription",
            TopUpPriceId = "price_topup",
            SupplierBusinessPriceId = "price_business",
            SupplierProPriceId = "price_pro",
        });
        db.PlatformBillingConfigurations.Add(new PlatformBillingConfiguration
        {
            Sandbox = true,
            Data = JsonSerializer.Serialize(new PlatformSettings(Guid.Empty, "Demo SRL",
                "IT01234567897", "", "RF01", "Via Roma", "12", "00100", "Roma", "RM", "CZ", 5, 22, true, false, "none")),
        });
        await db.SaveChangesAsync();
        return (org, profile.Id);
    }

    [Fact]
    public async Task DisabledProviderNeverOffersCheckoutAndBaseXmlDoesNotGrantSdi()
    {
        var (org, id) = await SeedAsync(OrgType.Host, false);
        var service = Service();
        var offer = await service.OfferAsync(org.Id, org.OrgType, null, default);
        Assert.Equal("configuration_missing", offer.Reason);
        Assert.False(offer.Available);
        await Assert.ThrowsAsync<DomainConflictException>(() => service.StartAsync(org.Id, org.OrgType, id, "subscription", "", default));
        Assert.Null(FiscalAddonService.Offer(org, true, config));
        Assert.Throws<DomainRuleException>(() => CommercialAddonPurchaseService.Prepare(config, org, "sdi", new()));
        org.PlanTier = PlanTier.Pro;
        Assert.Contains("fiscal", CommercialEntitlements.Resolve(org, config).Modules);
        Assert.DoesNotContain("sdi", CommercialEntitlements.Resolve(org, config).Modules);
        org.CommercialPaidAddonsJson = """["fiscal","sdi"]""";
        await db.SaveChangesAsync();
        Assert.True(await service.IsActiveAsync(org.Id, id, default));
    }

    [Fact]
    public async Task PlatformVatAndRegistrationsInOtherWorkspacesAreExcludedBeforePayment()
    {
        var (org, id) = await SeedAsync(OrgType.Host);
        var service = Service();
        org.PartitaIvaNumber = "01234567897";
        await db.SaveChangesAsync();
        Assert.False((await service.OfferAsync(org.Id, org.OrgType, id, default)).Available);
        org.PartitaIvaNumber = "09876543217";
        var registration = new WorkspaceSdiIssuer
        {
            OrgId = Guid.NewGuid(),
            IssuerProfileId = Guid.NewGuid(),
            Sandbox = true,
            ActivatedBy = "another",
            VatHash = WorkspaceSdiAccess.VatHash(org.PartitaIvaNumber),
        };
        db.WorkspaceSdiIssuers.Add(registration);
        await db.SaveChangesAsync();
        Assert.False((await service.OfferAsync(org.Id, org.OrgType, id, default)).Available);
        registration.RevokedAt = clock.GetUtcNow().UtcDateTime;
        await db.SaveChangesAsync();
        Assert.True((await service.OfferAsync(org.Id, org.OrgType, id, default)).Available);
    }

    [Fact]
    public async Task SupplierNeedsAnExplicitSellablePlanAndCannotUseHostPrice()
    {
        var (org, id) = await SeedAsync(OrgType.Supplier);
        var service = Service();
        var offer = await service.OfferAsync(org.Id, org.OrgType, id, default);
        foreach (var invalid in new string?[] { null, "free", "smart", "subscription", "price_subscription", "unknown" })
            await Assert.ThrowsAsync<DomainConflictException>(() =>
                service.StartAsync(org.Id, org.OrgType, id, "subscription", offer.Version, default, invalid));
        var settings = await db.WorkspaceSdiConfigurations.SingleAsync();
        settings.SupplierBusinessPriceId = settings.MonthlyPriceId;
        await db.SaveChangesAsync();
        var revised = await service.OfferAsync(org.Id, org.OrgType, id, default);
        Assert.True(revised.Available);
        Assert.False(revised.Plans!.Single(p => p.Code == "business").Available);
        Assert.NotEqual(offer.Version, revised.Version);
        await Assert.ThrowsAsync<DomainConflictException>(() =>
            service.StartAsync(org.Id, org.OrgType, id, "subscription", revised.Version, default, "business"));
        settings.SupplierProPriceId = "";
        await db.SaveChangesAsync();
        Assert.False((await service.OfferAsync(org.Id, org.OrgType, id, default)).Available);
        Assert.Empty(await db.WorkspaceSdiPurchases.ToListAsync());
    }

    [Theory]
    [InlineData(OrgType.Supplier, "business", 1290, 20)]
    [InlineData(OrgType.Supplier, "pro", 1890, 50)]
    [InlineData(OrgType.Host, null, 1690, 50)]
    public async Task IndependentMonthlyCheckoutAndTopupArePaidOncePerIssuer(OrgType type, string? plan, int amount, int documents)
    {
        var (org, profileId) = await SeedAsync(type);
        var service = Service();
        var offer = await service.OfferAsync(org.Id, type, null, default);
        Assert.True(offer.Available, offer.Reason);
        Assert.False(offer.Active);
        if (type == OrgType.Supplier)
        {
            Assert.Equal(new[]
            {
                new WorkspaceSdiPlan("business", 12.90m, 20, true),
                new WorkspaceSdiPlan("pro", 18.90m, 50, true),
            }, offer.Plans);
        }
        else
        {
            Assert.Null(offer.Plans);
            Assert.Equal(16.90m, offer.MonthlyPrice);
            Assert.Equal(50, offer.MonthlyDocuments);
            await Assert.ThrowsAsync<DomainConflictException>(() =>
                service.StartAsync(org.Id, type, profileId, "subscription", offer.Version, default, "business"));
        }
        Assert.Equal(profileId, offer.IssuerProfileId);
        Assert.Equal("issuer_required", (await service.OfferAsync(org.Id, type, Guid.NewGuid(), default)).Reason);
        await Assert.ThrowsAsync<DomainConflictException>(() => service.StartAsync(org.Id, type, profileId, "topup", offer.Version, default));
        await Assert.ThrowsAsync<DomainConflictException>(() => service.StartAsync(org.Id, type, profileId, "subscription", "stale", default));
        foreach (var kind in new[] { "subscription", "topup" })
        {
            var choice = kind == "subscription" ? plan : null;
            SessionCreateOptions? options = null;
            var session = new Session { Id = "cs_" + kind, CustomerId = "cus_org", Status = "open", Url = "https://checkout.stripe.com/" };
            stripe.Setup(c => c.RequestAsync<Session>(HttpMethod.Post, "/v1/checkout/sessions", It.IsAny<BaseOptions>(),
                It.Is<RequestOptions>(r => r.IdempotencyKey.StartsWith("sdi-")), It.IsAny<CancellationToken>()))
                .Callback<HttpMethod, string, BaseOptions, RequestOptions, CancellationToken>((_, _, o, _, _) =>
                    options = (SessionCreateOptions)o).ReturnsAsync(session);
            stripe.Setup(c => c.RequestAsync<Session>(HttpMethod.Get, "/v1/checkout/sessions/" + session.Id, It.IsAny<BaseOptions>(),
                It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(session);
            Assert.Equal(session.Url, await service.StartAsync(org.Id, type, profileId, kind, offer.Version, default, choice));
            Assert.NotNull(options);
            Assert.Equal(1L, Assert.Single(options.LineItems).Quantity);
            Assert.Equal("price_" + (choice ?? kind), options.LineItems[0].Price);
            Assert.Equal(choice, options.Metadata.GetValueOrDefault("sdiPlan"));
            Assert.Equal(kind == "subscription" ? "subscription" : "payment", options.Mode);
            Assert.Contains(type == OrgType.Supplier ? "/app/supplier/settings" : "/app/short-rent/settings/billing", options.SuccessUrl);
            Assert.Equal(profileId.ToString("N"), options.Metadata["issuerProfileId"]);
            session.Metadata = options.Metadata;
            Assert.Equal(session.Url, await service.StartAsync(org.Id, type, profileId, kind, offer.Version, default, choice));
            var order = await db.WorkspaceSdiPurchases.SingleAsync(p => p.Kind == kind);
            Assert.Equal("open", order.Status);
            Assert.Equal(choice, order.Plan);
            Assert.Equal(kind == "subscription" ? documents : 50, order.Documents);
            Assert.Equal(kind == "subscription" ? amount : 1290, order.UnitAmount);
            if (choice != null)
            {
                var swapped = Paid(order);
                swapped.Subscription.Metadata["sdiPlan"] = choice == "business" ? "pro" : "business";
                WorkspaceSdiBillingService.ApplyPayment(order, swapped, false, clock.GetUtcNow().UtcDateTime);
                Assert.Null(order.PaidAt);
            }
            var paid = Paid(order);
            stripe.Setup(c => c.RequestAsync<Session>(HttpMethod.Get, "/v1/checkout/sessions/" + session.Id,
                It.IsAny<BaseOptions>(), It.IsAny<RequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(paid);
            await service.HandleCheckoutAsync(paid, false, default);
            await service.HandleCheckoutAsync(paid, false, default);
            Assert.True(await service.IsActiveAsync(org.Id, profileId, default));
            Assert.False(await service.IsActiveAsync(Guid.NewGuid(), profileId, default));
            Assert.Equal(type == OrgType.Host ? "sub_main" : null, org.SubscriptionId);
            offer = await service.OfferAsync(org.Id, type, null, default);
            Assert.True(offer.Active);
            Assert.Equal(plan, offer.ActivePlan);
            Assert.Equal(documents, offer.MonthlyDocuments);
            Assert.Equal(amount / 100m, offer.MonthlyPrice);
            await Assert.ThrowsAsync<DomainConflictException>(() =>
                service.StartAsync(org.Id, type, profileId, "subscription", offer.Version, default, plan));
            Assert.Equal(12.90m, offer.TopUpPrice);
            Assert.Equal(kind == "subscription" ? 0 : 50, offer.ExtraDocuments);
        }
        clock.Advance(TimeSpan.FromMinutes(2)); // midnight in Rome
        Assert.Equal(0, await service.ExtrasAsync(org.Id, profileId, default));
        org.PartitaIvaNumber = "12345678903";
        await db.SaveChangesAsync();
        Assert.False(await service.IsActiveAsync(org.Id, profileId, default));
    }

    [Theory]
    [InlineData("smart", 0)]
    [InlineData("business", 20)]
    [InlineData("pro", 50)]
    public async Task UnifiedSupplierPlanPreventsASecondSubscription(string tier, int documents)
    {
        var (org, profileId) = await SeedAsync(OrgType.Supplier);
        org.CommercialPaymentConfirmed = true;
        org.SubscriptionId = "sub_main";
        org.SubscriptionStatus = Casazen.Core.Entities.Enums.SubscriptionStatus.Active;
        org.CommercialPaidAddonsJson = JsonSerializer.Serialize(new[] { "supplier_" + tier, "supplier_ai" });
        await db.SaveChangesAsync();
        var service = Service();
        var offer = await service.OfferAsync(org.Id, org.OrgType, profileId, default);
        Assert.Equal(documents > 0, offer.Active);
        if (documents > 0)
        {
            Assert.Equal(tier, offer.ActivePlan);
            Assert.Equal(documents, offer.MonthlyDocuments);
        }
        await Assert.ThrowsAsync<DomainConflictException>(() =>
            service.StartAsync(org.Id, org.OrgType, profileId, "subscription", offer.Version, default, "business"));
        Assert.Empty(await db.WorkspaceSdiPurchases.ToListAsync());
    }

    [Fact]
    public async Task LegacySupplierSubscription_ReconcilesOnlyItsOwnPlan()
    {
        var (org, profileId) = await SeedAsync(OrgType.Supplier);
        var order = Order("subscription");
        order.OrgId = org.Id;
        order.IssuerProfileId = profileId;
        order.CustomerId = org.StripeCustomerId!;
        order.Plan = "business";
        order.SubscriptionId = "sub_legacy";
        order.Status = "active";
        var now = clock.GetUtcNow().UtcDateTime;
        order.PaidAt = now;
        order.CurrentPeriodEnd = now.AddMonths(1);
        WorkspaceSdiBillingService.ApplyLegacySupplierPlan(org, order, now);
        Assert.Equal(20, Casazen.Core.Suppliers.SupplierPlans.For(org).SdiLimit);
        order.Status = "canceled";
        WorkspaceSdiBillingService.ApplyLegacySupplierPlan(org, order, now);
        Assert.False(Casazen.Core.Suppliers.SupplierPlans.For(org).Smart);
        org.SubscriptionId = "sub_unified";
        order.Status = "active";
        WorkspaceSdiBillingService.ApplyLegacySupplierPlan(org, order, now);
        Assert.False(Casazen.Core.Suppliers.SupplierPlans.For(org).Smart);
    }

    private static Session Paid(WorkspaceSdiPurchase order)
    {
        var price = PriceOf(order.Plan ?? order.Kind);
        var session = new Session
        {
            Id = order.SessionId,
            CustomerId = order.CustomerId,
            Currency = "eur",
            Metadata = WorkspaceSdiBillingService.Metadata(order),
            Status = "complete",
            PaymentStatus = "paid",
            Mode = order.Kind == "subscription" ? "subscription" : "payment",
            AmountSubtotal = order.UnitAmount,
            AmountTotal = order.UnitAmount,
            LineItems = new() { Data = [new() { Quantity = 1, Price = price }] },
        };
        if (order.Kind == "subscription")
            session.Subscription = new Subscription
            {
                Id = "sub_module",
                Status = "active",
                CustomerId = order.CustomerId,
                Metadata = WorkspaceSdiBillingService.Metadata(order),
                Items = new() { Data = [new() { Quantity = 1, Price = price, CurrentPeriodEnd = DateTime.UtcNow.AddYears(10) }] },
                LatestInvoice = new()
                {
                    Id = "in_one",
                    Status = "paid",
                    AmountPaid = order.UnitAmount,
                    Currency = "eur",
                    CustomerId = order.CustomerId,
                    Parent = new() { SubscriptionDetails = new() { SubscriptionId = "sub_module" } },
                },
            };
        else
            session.PaymentIntent = new PaymentIntent
            {
                Id = "pi_topup",
                Status = "succeeded",
                Currency = "eur",
                AmountReceived = order.UnitAmount,
                CustomerId = order.CustomerId,
                Metadata = WorkspaceSdiBillingService.Metadata(order),
                LatestCharge = new() { Id = "ch_one", Paid = true, Captured = true, CustomerId = order.CustomerId, PaymentIntentId = "pi_topup" },
            };
        return session;
    }

    private static WorkspaceSdiPurchase Order(string kind) => new()
    {
        Kind = kind,
        OrgId = Guid.NewGuid(),
        IssuerProfileId = Guid.NewGuid(),
        Sandbox = true,
        CustomerId = "cus_org",
        SessionId = "cs_sample",
        PriceId = "price_" + kind,
        VatHash = "demo",
        Documents = 50,
        UnitAmount = kind == "subscription" ? 1690 : 1290,
    };

    [Fact]
    public void TopUpRequiresExactMetadataCustomerEnvironmentPriceAndCapturedPayment()
    {
        var order = Order("topup");
        Action<Session>[] mutations =
        [
            s => s.Metadata["orgId"] = Guid.NewGuid().ToString(), s => s.PaymentIntent.Metadata["issuerProfileId"] = "different",
            s => s.Metadata["sdiMode"] = "live", s => s.Livemode = true, s => s.PaymentIntent.Livemode = true,
            s => s.CustomerId = "cus_wrong", s => s.PaymentIntent.CustomerId = "cus_wrong", s => s.LineItems.Data[0].Quantity = 2,
            s => s.LineItems.Data[0].Price.TaxBehavior = "inclusive", s => s.LineItems.Data[0].Price.Id = "price_wrong",
            s => s.Currency = "usd", s => s.PaymentIntent.AmountReceived = 5, s => s.PaymentIntent.Status = "processing",
            s => s.PaymentIntent.LatestCharge.Captured = false,
        ];
        foreach (var mutate in mutations)
        {
            var session = Paid(order);
            mutate(session);
            WorkspaceSdiBillingService.ApplyPayment(order, session, false, DateTime.UtcNow);
            Assert.Null(order.PaidAt);
        }
        var paid = Paid(order);
        WorkspaceSdiBillingService.ApplyPayment(order, paid, false, DateTime.UtcNow);
        Assert.Equal("paid", order.Status);
        paid.PaymentIntent.LatestCharge.AmountRefunded = order.UnitAmount;
        WorkspaceSdiBillingService.ApplyPayment(order, paid, false, DateTime.UtcNow);
        WorkspaceSdiBillingService.ApplyPayment(order, Paid(order), false, DateTime.UtcNow);
        Assert.Equal("refunded", order.Status);
    }

    [Fact]
    public void RecurringRequiresOneLicensedMonthlyPriceAndStopsOnNonPaymentOrCancellation()
    {
        var order = Order("subscription");
        var session = Paid(order);
        var recurring = session.LineItems.Data[0].Price.Recurring;
        recurring.UsageType = "metered";
        WorkspaceSdiBillingService.ApplyPayment(order, session, false, DateTime.UtcNow);
        Assert.Null(order.PaidAt);
        recurring.UsageType = "licensed";
        session.Subscription.LatestInvoice.Status = "open";
        WorkspaceSdiBillingService.ApplyPayment(order, session, false, DateTime.UtcNow);
        Assert.Null(order.PaidAt);
        session.Subscription.LatestInvoice.Status = "paid";
        WorkspaceSdiBillingService.ApplyPayment(order, session, false, DateTime.UtcNow);
        Assert.Equal("active", order.Status);
        foreach (var state in new[] { "past_due", "unpaid", "canceled" })
        {
            session.Subscription.Status = state;
            WorkspaceSdiBillingService.ApplyPayment(order, session, false, DateTime.UtcNow);
            Assert.Equal(state, order.Status);
        }
    }
}
