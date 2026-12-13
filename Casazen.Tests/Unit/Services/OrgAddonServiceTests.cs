using System.Data.Common;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class OrgAddonServiceTests
{
    private static readonly Dictionary<string, string?> Prices = new()
    {
        ["Billing:Addons:revenue:PriceId"] = "price_revenue",
        ["Billing:Addons:revenue:PriceMonthly"] = "29",
        ["Billing:Addons:channels:PriceId"] = "price_channels",
        ["Billing:Addons:channels:PriceMonthly"] = "15",
        ["Billing:Addons:channels:PerPropertyPriceId"] = "price_channels_property",
        ["Billing:Addons:channels:PricePerPropertyMonthly"] = "4",
        ["Billing:Addons:sdi:PriceId"] = "price_sdi",
        ["Billing:Addons:fiscal:PriceId"] = "price_fiscal",
        ["Features:OctorateConnector"] = "true",
        ["Features:FiscalDocumentIssuance"] = "true",
    };

    private sealed class World
    {
        public DbContextOptions<AppDbContext> Options { get; private set; } = new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase($"org-addons-{Guid.NewGuid()}")
            .ConfigureWarnings(w => w.Ignore(Microsoft.EntityFrameworkCore.Diagnostics.InMemoryEventId.TransactionIgnoredWarning))
            .Options;

        public Mock<IStripeBillingService> Stripe { get; } = new();

        public List<string> Calls { get; } = [];

        public Exception? ItemFailure { get; set; }
        public bool LoseApplyResponse { get; set; }
        public bool FailCompensation { get; set; }
        public Func<Task>? BeforeApply { get; set; }
        public Action? AfterApply { get; set; }
        public StripeAddonSnapshot Snapshot { get; set; } = null!;

        public Guid OrgId { get; private set; }

        public IConfiguration Configuration { get; } = new ConfigurationBuilder().AddInMemoryCollection(Prices).Build();

        public static async Task<World> CreateAsync(
            string profile = "owner",
            string tier = "Pro",
            string[]? selected = null,
            string[]? paid = null,
            bool subscribed = true,
            int properties = 3,
            DbContextOptions<AppDbContext>? options = null)
        {
            var world = new World();
            if (options is not null) world.Options = options;
            var signup = new CommercialSignup
            {
                Profile = profile,
                PlanTier = tier,
                AgencyName = profile == "agency" ? "Agenzia" : null,
                Rooms = profile == "agency" ? 12 : 1,
                Addons = selected ?? [],
            };
            var org = new OrgEntity
            {
                Name = "Org",
                Slug = $"org-{Guid.NewGuid():N}",
                DisplayName = "Org",
                ContactEmail = "o@example.com",
                PlanTier = Enum.Parse<PlanTier>(tier),
                SubscriptionId = subscribed ? "sub_test" : null,
                SubscriptionStatus = subscribed ? SubscriptionStatus.Active : SubscriptionStatus.None,
                CommercialSignupJson = signup.Serialize(),
                CommercialPaymentConfirmed = subscribed,
                CommercialPaidAddonsJson = JsonSerializer.Serialize(paid ?? selected ?? []),
                IsActive = true,
            };
            await using var db = world.NewDb();
            db.Orgs.Add(org);
            for (var i = 0; i < properties; i++)
                db.Properties.Add(new Property { OwnerId = "auth0|owner", OrgId = org.Id, Name = $"P{i}", Address = "A", City = "Rome" });
            await db.SaveChangesAsync();
            world.OrgId = org.Id;

            world.Snapshot = new StripeAddonSnapshot(signup.Fingerprint, null, "active", null, []);
            world.Stripe.Setup(s => s.ReadAddonSubscriptionAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()))
                .ReturnsAsync(() => world.Snapshot);
            world.Stripe.Setup(s => s.UpdateAddonSubscriptionAsync(It.IsAny<string>(), It.IsAny<StripeAddonSnapshot>(),
                    It.IsAny<IReadOnlyDictionary<string, long>>(), It.IsAny<string>(), It.IsAny<string>(),
                    It.IsAny<string>(), It.IsAny<DateTime>(), It.IsAny<CancellationToken>()))
                .Returns(async (string subscription, StripeAddonSnapshot current, IReadOnlyDictionary<string, long> quantities,
                    string? fingerprint, string? purchaseId, string key, DateTime _, CancellationToken ct) =>
                {
                    ct.ThrowIfCancellationRequested();
                    var compensating = key.EndsWith(":compensate", StringComparison.Ordinal);
                    if (!compensating && world.BeforeApply is { } beforeApply)
                        await beforeApply();
                    if (compensating && world.FailCompensation)
                        throw new InvalidOperationException("compensation failed");
                    if (!compensating && world.ItemFailure is { } failure)
                        throw new StripeAddonMutationRejectedException(failure);

                    var items = current.Items.ToList();
                    foreach (var (price, quantity) in quantities)
                    {
                        var item = items.SingleOrDefault(i => i.PriceId == price);
                        if (item is not null) items.Remove(item);
                        if (quantity > 0) items.Add(new StripeAddonItem(item?.Id ?? $"si_{price}", price, quantity));
                    }
                    world.Snapshot = current with { Fingerprint = fingerprint, PurchaseId = purchaseId, Items = items };
                    world.Calls.Add($"metadata:{subscription}:{fingerprint}");
                    world.Calls.AddRange(quantities.Select(q => $"item:{subscription}:{q.Key}:{q.Value}"));
                    if (!compensating)
                    {
                        world.AfterApply?.Invoke();
                        ct.ThrowIfCancellationRequested();
                        if (world.LoseApplyResponse)
                            throw new TimeoutException("Stripe response lost");
                    }
                });
            return world;
        }

        public AppDbContext NewDb(params IInterceptor[] interceptors) => interceptors.Length == 0
            ? new(Options)
            : new(new DbContextOptionsBuilder<AppDbContext>(Options).AddInterceptors(interceptors).Options);

        public OrgAddonService Service(AppDbContext db) =>
            new(db, Stripe.Object, new EntitlementService(db, Configuration), Configuration, NullLogger<OrgAddonService>.Instance);

        public async Task<OrgEntity> OrgAsync()
        {
            await using var db = NewDb();
            return await db.Orgs.AsNoTracking().SingleAsync(o => o.Id == OrgId);
        }

        public string FingerprintWith(CommercialSignup before, string code) => (before with { Addons = [.. before.Addons, code] }).Fingerprint;
    }

    [Fact]
    public async Task ListAsync_ShowsThePriceOfWhatIsNotInThePlan_AndSaysWhatIsAlreadyIncluded()
    {
        var w = await World.CreateAsync(selected: []);

        await using var db = w.NewDb();
        var offers = (await w.Service(db).ListAsync(w.OrgId)).ToDictionary(o => o.Code);

        var revenue = offers["revenue"];
        Assert.Equal((OrgAddonStates.Available, false, 29m, null), (revenue.State, revenue.IncludedInPlan, revenue.PriceMonthly, revenue.PricePerPropertyMonthly));

        var channels = offers["channels"];
        Assert.Equal((15m, 4m), (channels.PriceMonthly, channels.PricePerPropertyMonthly));

        var included = offers["direct-booking"];
        Assert.Equal((OrgAddonStates.Available, true, (decimal?)null), (included.State, included.IncludedInPlan, included.PriceMonthly));

        Assert.Equal((OrgAddonStates.Unavailable, OrgAddonReasons.NotOffered), (offers["crm"].State, offers["crm"].Reason));
        Assert.Equal((OrgAddonStates.Unavailable, OrgAddonReasons.RequiresOther), (offers["sdi"].State, offers["sdi"].Reason));
        Assert.Equal([CommercialAddon.Fiscal], offers["sdi"].Requires);
    }

    [Fact]
    public async Task ListAsync_MarksActiveTheAddonsTheSubscriptionPaysFor_AndNothingIsOfferedWithoutASubscriptionOrOnAnAgency()
    {
        var active = await World.CreateAsync(selected: ["revenue"]);
        await using (var db = active.NewDb())
            Assert.Equal(OrgAddonStates.Active, (await active.Service(db).ListAsync(active.OrgId)).Single(o => o.Code == "revenue").State);

        var unpaid = await World.CreateAsync(subscribed: false);
        await using (var db = unpaid.NewDb())
            Assert.All(await unpaid.Service(db).ListAsync(unpaid.OrgId), o => Assert.Equal(OrgAddonReasons.NoSubscription, o.Reason));

        var starter = await World.CreateAsync(tier: "Starter");
        await using (var db = starter.NewDb())
            Assert.All(await starter.Service(db).ListAsync(starter.OrgId), o => Assert.Equal(OrgAddonReasons.PlanTooLow, o.Reason));

        var agency = await World.CreateAsync(profile: "agency", tier: "Agency");
        await using (var db = agency.NewDb())
            Assert.All(await agency.Service(db).ListAsync(agency.OrgId), o => Assert.Equal(OrgAddonReasons.NotSelfService, o.Reason));
    }

    [Fact]
    public async Task ListAsync_IsEmptyForAnOrgThatNeverWentThroughTheCommercialSignup()
    {
        var w = await World.CreateAsync();
        await using (var db = w.NewDb())
        {
            var org = await db.Orgs.SingleAsync();
            org.CommercialSignupJson = null;
            await db.SaveChangesAsync();
        }

        await using var read = w.NewDb();
        Assert.Empty(await w.Service(read).ListAsync(w.OrgId));
    }

    [Fact]
    public async Task PurchaseAsync_AddsThePriceToTheSubscription_MovesTheFingerprint_AndTurnsTheAddonOn()
    {
        var w = await World.CreateAsync(selected: []);
        var before = CommercialSignup.Read((await w.OrgAsync()).CommercialSignupJson)!;

        await using (var db = w.NewDb())
        {
            var enabled = await w.Service(db).PurchaseAsync(w.OrgId, "revenue");
            Assert.Contains("revenue", enabled);
        }

        Assert.Equal([$"metadata:sub_test:{w.FingerprintWith(before, "revenue")}", "item:sub_test:price_revenue:1"], w.Calls);
        var org = await w.OrgAsync();
        Assert.Equal(["revenue"], CommercialSignup.Read(org.CommercialSignupJson)!.Addons);
        Assert.Equal(["revenue"], JsonSerializer.Deserialize<string[]>(org.CommercialPaidAddonsJson!)!);
        Assert.True(CommercialAddon.Grants(org, "revenue"));
    }

    [Fact]
    public async Task PurchaseAsync_AnAddonThePlanIncludes_OnlyTurnsOn_AndChargesNothing()
    {
        var w = await World.CreateAsync(selected: []);

        await using (var db = w.NewDb())
            await w.Service(db).PurchaseAsync(w.OrgId, "direct-booking");

        Assert.Single(w.Calls);
        Assert.StartsWith("metadata:", w.Calls[0]);
        Assert.True(CommercialAddon.Grants(await w.OrgAsync(), "direct-booking"));
    }

    [Fact]
    public async Task PurchaseAsync_TheChannelManager_AlsoAddsOneUnitForEachProperty()
    {
        var w = await World.CreateAsync(selected: [], properties: 3);

        await using (var db = w.NewDb())
            await w.Service(db).PurchaseAsync(w.OrgId, "channels");

        Assert.Equal(["item:sub_test:price_channels:1", "item:sub_test:price_channels_property:3"], w.Calls.Where(c => c.StartsWith("item:", StringComparison.Ordinal)));
    }

    [Fact]
    public async Task PurchaseAsync_AFailureOnStripe_PutsTheFingerprintBack_AndLeavesTheOrgAsItWas()
    {
        var w = await World.CreateAsync(selected: []);
        var before = await w.OrgAsync();
        w.ItemFailure = new InvalidOperationException("stripe is down");

        await using (var db = w.NewDb())
            await Assert.ThrowsAsync<StripeAddonMutationRejectedException>(() => w.Service(db).PurchaseAsync(w.OrgId, "revenue"));

        var original = CommercialSignup.Read(before.CommercialSignupJson)!;
        Assert.Empty(w.Calls);
        Assert.Equal(original.Fingerprint, w.Snapshot.Fingerprint);
        Assert.Empty(w.Snapshot.Items);
        var after = await w.OrgAsync();
        Assert.Equal((before.CommercialSignupJson, before.CommercialPaidAddonsJson), (after.CommercialSignupJson, after.CommercialPaidAddonsJson));
    }

    [Fact]
    public async Task PurchaseAsync_LostAtomicResponse_RestoresBothPricesAndPreservesExistingItem()
    {
        var w = await World.CreateAsync(selected: []);
        var previous = w.Snapshot with { Items = [new StripeAddonItem("si_other", "price_other", 7),
            new StripeAddonItem("si_channels", "price_channels", 2)] };
        w.Snapshot = previous;
        w.LoseApplyResponse = true;

        await using (var db = w.NewDb())
            await Assert.ThrowsAsync<TimeoutException>(() => w.Service(db).PurchaseAsync(w.OrgId, "channels"));

        Assert.Equal(previous.Fingerprint, w.Snapshot.Fingerprint);
        Assert.Equal(previous.Items.OrderBy(i => i.Id), w.Snapshot.Items.OrderBy(i => i.Id));
        Assert.False(CommercialAddon.Grants(await w.OrgAsync(), "channels"));
        Assert.Contains("item:sub_test:price_channels_property:0", w.Calls);
        Assert.Contains("item:sub_test:price_channels:2", w.Calls);
    }

    [Fact]
    public async Task PurchaseAsync_RejectedTwoPriceMutation_LeavesNeitherPrice()
    {
        var w = await World.CreateAsync(selected: []);
        w.ItemFailure = new InvalidOperationException("invalid property price");
        await using var db = w.NewDb();
        await Assert.ThrowsAsync<StripeAddonMutationRejectedException>(() => w.Service(db).PurchaseAsync(w.OrgId, "channels"));
        Assert.Empty(w.Snapshot.Items);
        Assert.False(CommercialAddon.Grants(await w.OrgAsync(), "channels"));
    }

    private sealed class RejectSave : SaveChangesInterceptor
    {
        public override ValueTask<InterceptionResult<int>> SavingChangesAsync(DbContextEventData eventData,
            InterceptionResult<int> result, CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("injected local persistence failure");
    }

    private sealed class LoseCommitResponse : DbTransactionInterceptor
    {
        public override Task TransactionCommittedAsync(DbTransaction transaction, TransactionEndEventData eventData,
            CancellationToken cancellationToken = default) =>
            throw new InvalidOperationException("injected lost commit response");
    }

    [PostgresFact]
    public async Task PurchaseAsync_LostCommitResponse_DoesNotCompensateACommittedPurchase()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        var w = await World.CreateAsync(options: database.CreateOptions());
        await using (var db = w.NewDb(new LoseCommitResponse()))
            await Assert.ThrowsAsync<InvalidOperationException>(() => w.Service(db).PurchaseAsync(w.OrgId, "channels"));

        Assert.Equal(2, w.Snapshot.Items.Count);
        Assert.True(CommercialAddon.Grants(await w.OrgAsync(), "channels"));
        await using var retry = w.NewDb();
        Assert.False(await AddonPurchaseJournal.IsBlockedAsync(retry, w.OrgId, default));
        await Assert.ThrowsAsync<DomainConflictException>(() => w.Service(retry).PurchaseAsync(w.OrgId, "channels"));
        Assert.Equal(2, w.Snapshot.Items.Count);
    }

    [PostgresFact]
    public async Task PurchaseAsync_CancelledAfterApply_UsesIndependentCompensationToken()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        var w = await World.CreateAsync(options: database.CreateOptions());
        using var cts = new CancellationTokenSource();
        w.AfterApply = cts.Cancel;
        await using (var db = w.NewDb())
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => w.Service(db).PurchaseAsync(w.OrgId, "channels", cts.Token));

        Assert.Empty(w.Snapshot.Items);
        Assert.False(CommercialAddon.Grants(await w.OrgAsync(), "channels"));
    }

    [PostgresFact]
    public async Task PurchaseAsync_DatabaseFailure_CompensatesAndRetainsBillingReview()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        var w = await World.CreateAsync(options: database.CreateOptions());

        await using (var db = w.NewDb(new RejectSave()))
            await Assert.ThrowsAsync<InvalidOperationException>(() => w.Service(db).PurchaseAsync(w.OrgId, "channels"));

        Assert.Empty(w.Snapshot.Items);
        Assert.False(CommercialAddon.Grants(await w.OrgAsync(), "channels"));
        await using var verify = w.NewDb();
        Assert.True(await AddonPurchaseJournal.IsBlockedAsync(verify, w.OrgId, default));
        Assert.Null(await AddonPurchaseJournal.LoadAsync(verify, w.OrgId, default));
        await Assert.ThrowsAsync<DomainConflictException>(() => w.Service(verify).PurchaseAsync(w.OrgId, "revenue"));
    }

    [PostgresFact]
    public async Task PurchaseAsync_FailedCompensation_IsRecoveredByIndependentContext()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        var w = await World.CreateAsync(options: database.CreateOptions());
        w.LoseApplyResponse = true;
        w.FailCompensation = true;

        await using (var db = w.NewDb())
            await Assert.ThrowsAsync<TimeoutException>(() => w.Service(db).PurchaseAsync(w.OrgId, "channels"));

        Assert.Equal(2, w.Snapshot.Items.Count);
        Assert.False(CommercialAddon.Grants(await w.OrgAsync(), "channels"));
        w.FailCompensation = false;
        await using var recovery = w.NewDb();
        await w.Service(recovery).RecoverPendingPurchasesAsync();
        Assert.Empty(w.Snapshot.Items);
        Assert.True(await AddonPurchaseJournal.IsBlockedAsync(recovery, w.OrgId, default));
        Assert.Null(await AddonPurchaseJournal.LoadAsync(recovery, w.OrgId, default));
    }

    [PostgresFact]
    public async Task PurchaseAsync_ConcurrentRequests_DoNotMutateTheSubscriptionTwice()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        var w = await World.CreateAsync(options: database.CreateOptions());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        w.BeforeApply = async () => { entered.TrySetResult(); await release.Task; };
        await using var first = w.NewDb();
        await using var second = w.NewDb();
        var purchase = w.Service(first).PurchaseAsync(w.OrgId, "channels");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await Assert.ThrowsAsync<DomainConflictException>(() => w.Service(second).PurchaseAsync(w.OrgId, "channels"));
        }
        finally
        {
            release.TrySetResult();
            await purchase;
        }

        Assert.Equal(2, w.Snapshot.Items.Count);
        Assert.True(CommercialAddon.Grants(await w.OrgAsync(), "channels"));
        await using var retry = w.NewDb();
        await Assert.ThrowsAsync<DomainConflictException>(() => w.Service(retry).PurchaseAsync(w.OrgId, "channels"));
        Assert.Equal(2, w.Snapshot.Items.Count);
        Assert.False(await AddonPurchaseJournal.IsBlockedAsync(retry, w.OrgId, default));
    }

    [PostgresFact]
    public async Task PurchaseAsync_DifferentAddonAfterConcurrentConflict_PreservesBothSelections()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        var w = await World.CreateAsync(options: database.CreateOptions());
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        w.BeforeApply = async () => { entered.TrySetResult(); await release.Task; };
        await using var first = w.NewDb();
        await using var second = w.NewDb();
        var purchase = w.Service(first).PurchaseAsync(w.OrgId, "channels");
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(15));
            await Assert.ThrowsAsync<DomainConflictException>(() => w.Service(second).PurchaseAsync(w.OrgId, "revenue"));
        }
        finally
        {
            release.TrySetResult();
            await purchase;
        }

        w.BeforeApply = null;
        await using var retry = w.NewDb();
        await w.Service(retry).PurchaseAsync(w.OrgId, "revenue");
        Assert.Equal(3, w.Snapshot.Items.Count);
        var org = await w.OrgAsync();
        Assert.True(CommercialAddon.Grants(org, "channels"));
        Assert.True(CommercialAddon.Grants(org, "revenue"));
    }

    [Fact]
    public async Task PurchaseAsync_RejectedMutation_CanRetryWithoutDuplicateItems()
    {
        var w = await World.CreateAsync();
        w.ItemFailure = new InvalidOperationException("invalid property price");
        await using (var failed = w.NewDb())
            await Assert.ThrowsAsync<StripeAddonMutationRejectedException>(() => w.Service(failed).PurchaseAsync(w.OrgId, "channels"));
        w.ItemFailure = null;
        await using var retry = w.NewDb();
        await w.Service(retry).PurchaseAsync(w.OrgId, "channels");
        Assert.Equal(2, w.Snapshot.Items.Count);
        Assert.True(CommercialAddon.Grants(await w.OrgAsync(), "channels"));
    }

    [Theory]
    [InlineData("revenue", "Pro", "owner", true, typeof(DomainConflictException), "addon_already_active")]
    [InlineData("revenue", "Pro", "owner", false, typeof(DomainConflictException), "addon_no_subscription")]
    [InlineData("revenue", "Starter", "owner", true, typeof(DomainRuleException), "addon_plan_too_low")]
    [InlineData("revenue", "Agency", "agency", true, typeof(DomainRuleException), "addon_not_self_service")]
    [InlineData("crm", "Pro", "owner", true, typeof(DomainRuleException), "addon_not_offered")]
    [InlineData("sdi", "Pro", "owner", true, typeof(DomainRuleException), "addon_requires_other")]
    [InlineData("nope", "Pro", "owner", true, typeof(NotFoundException), "addon_unknown")]
    public async Task PurchaseAsync_RefusesWhatCannotBeBought_WithoutTouchingStripe(
        string code, string tier, string profile, bool subscribed, Type exception, string expected)
    {
        var w = await World.CreateAsync(profile: profile, tier: tier, selected: expected == "addon_already_active" ? [code] : [], subscribed: subscribed);

        await using var db = w.NewDb();
        var thrown = await Assert.ThrowsAnyAsync<Exception>(() => w.Service(db).PurchaseAsync(w.OrgId, code));

        Assert.IsType(exception, thrown);
        Assert.Equal(expected, thrown is DomainException domain ? domain.Code : ((NotFoundException)thrown).Code);
        Assert.Empty(w.Calls);
    }
}
