using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration;

public class SdiDocumentQuotaTests
{
    private const string Vat = "01234567897";
    private const string OwnerVat = "12345678903";
    private static readonly IConfiguration Config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["Features:SdiQuota31"] = "true",
        ["Features:SdiSubmission"] = "true",
        ["Features:FiscalDocumentIssuance"] = "true",
        ["Sdi:Provider:Name"] = "invoicetronic",
        ["Sdi:Provider:ApiKey"] = "test",
        ["Sdi:Provider:WebhookSecret"] = new string('s', 40),
        ["Sdi:Quota:IndexKey"] = new string('i', 40),
    }).Build();

    private static AppDbContext Context(PostgresTestDatabase database) => new(database.CreateOptions(), null, TestDataProtection.Shared);

    private static async Task<(OrgEntity Org, SdiDocumentSubmission Company, SdiDocumentSubmission Owner)> SeedAsync(AppDbContext db, int seats)
    {
        var org = new OrgEntity
        {
            Name = "Quota",
            Slug = $"quota-{Guid.NewGuid():N}",
            HasPartitaIva = true,
            PartitaIvaNumber = Vat,
            CommercialCatalog = CommercialCatalogs.Base31,
            CommercialRoomAllowance = 1,
            CommercialVatAllowance = seats,
            CommercialPaymentConfirmed = true,
            CommercialPaidAddonsJson = """["sdi"]""",
            SubscriptionId = "sub_quota",
            SubscriptionStatus = SubscriptionStatus.Active,
            StripeCustomerId = "cus_quota",
            PlanTier = PlanTier.Agency,
            IsAgency = true,
            SdiChannel = SdiChannel.CasaZen,
        };
        var owner = new PropertyOwner { OrgId = org.Id, FirstName = "Test", LastName = "Owner", Email = "owner@example.com" };
        var main = new OrgFiscalIssuerProfile { OrgId = org.Id, SdiDelegationGrantedAt = DateTime.UtcNow, SdiDelegationVatNumber = Vat };
        var other = new OrgFiscalIssuerProfile { OrgId = org.Id, PropertyOwnerId = owner.Id, VatNumber = OwnerVat };
        db.Orgs.Add(org);
        db.PropertyOwners.Add(owner);
        db.OrgFiscalIssuerProfiles.AddRange(main, other);
        await db.SaveChangesAsync();
        return (org, new(org.Id, Guid.NewGuid(), main.Id, Vat, "Test", "a.xml", "test"),
            new(org.Id, Guid.NewGuid(), other.Id, OwnerVat, "Test", "b.xml", "test"));
    }

    private static async Task<string?> SendAsync(PostgresTestDatabase database, SdiDocumentSubmission submission, DateTime now, bool accepted = true)
    {
        await using var db = Context(database);
        await using var transaction = await db.Database.BeginTransactionAsync();
        try
        {
            var send = await SdiDocumentQuota.BeforeSubmissionAsync(db, Config, submission, now, default);
            Assert.NotNull(send);
            if (accepted)
                await SdiDocumentQuota.RecordSendAsync(db, send, default);
            await transaction.CommitAsync();
            return null;
        }
        catch (DomainConflictException ex)
        {
            return ex.Code;
        }
    }

    [PostgresFact]
    public async Task LastCredit_IsSerialisedAcrossDocuments_AndInboundContinuesOncePastLimit()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = Context(database);
        var (org, company, owner) = await SeedAsync(db, 2);
        var now = new DateTime(2027, 1, 21, 12, 0, 0, DateTimeKind.Utc);
        var batch = new SdiReceipt("incoming:1", "IT" + Vat, now, 49);
        Assert.True(await SdiDocumentQuota.RecordReceiptAsync(db, Config, batch, default));
        Assert.True(await SdiDocumentQuota.RecordReceiptAsync(db, Config, batch, default));
        Assert.Null(await SendAsync(database, company, now, accepted: false));

        var statuses = await Task.WhenAll(SendAsync(database, company, now),
            SendAsync(database, company with { DocumentId = Guid.NewGuid() }, now));
        Assert.Contains(SdiDocumentQuota.Exhausted, statuses);
        Assert.Single(statuses, s => s is null);

        Assert.True(await SdiDocumentQuota.RecordReceiptAsync(db, Config, batch with { Reference = "incoming:2", Documents = 1 }, default));
        Assert.Null(await SendAsync(database, owner, now));
        var quotas = await SdiDocumentQuota.MonthAsync(db, Config, org, SdiSendUsage.PeriodOf(now), default);
        Assert.Equal(2, quotas.Length);
        Assert.Equal((1, 50, 0), (quotas[0].Sent, quotas[0].Received, quotas[0].Remaining));
        Assert.Equal((OwnerVat, 49), (quotas[1].VatNumber, quotas[1].Remaining));
        Assert.Null(await SendAsync(database, company with { DocumentId = Guid.NewGuid() }, now.AddMonths(1)));
    }

    [PostgresFact]
    public async Task PaidVatSlots_CannotBeSharedWithAnUnlicensedOrUnrelatedIssuer()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = Context(database);
        var (org, company, owner) = await SeedAsync(db, 1);
        var now = DateTime.UtcNow;
        Assert.False(await SdiDocumentQuota.RecordReceiptAsync(db, Config, new SdiReceipt("unrelated", "55555555555", now, 50), default));
        Assert.Equal(SdiDocumentQuota.Unlicensed, await SendAsync(database, company with { IssuerFiscalId = OwnerVat }, now));
        Assert.Null(await SendAsync(database, company, now));
        Assert.Null(await SendAsync(database, company, now));
        Assert.Equal(SdiDocumentQuota.Unlicensed, await SendAsync(database, owner, now));
        var quota = Assert.Single(await SdiDocumentQuota.MonthAsync(db, Config, org, SdiSendUsage.PeriodOf(now), default));
        Assert.Equal((Vat, 49), (quota.VatNumber, quota.Remaining));
    }

    [PostgresFact]
    public async Task Checkout_RejectsWrongVatAndWrongAmount_AndUsesOnlyTheBoundCustomerAndPrice()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = Context(database);
        var (org, company, _) = await SeedAsync(db, 1);
        Assert.Null(await SendAsync(database, company, DateTime.UtcNow));
        var settings = new ConfigurationBuilder().AddConfiguration(Config).AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Stripe:SecretKey"] = "mock",
            ["Features:Base31Checkout"] = "true",
            ["Billing:Base31:Prices:sdi-topup"] = "price_sditopup",
        }).Build();
        var stripe = new Mock<Stripe.IStripeClient>();
        stripe.SetupGet(c => c.ApiBase).Returns("https://api.stripe.com");
        var price = new Stripe.Price
        {
            Id = "price_sditopup",
            Active = true,
            Type = "one_time",
            Currency = "eur",
            TaxBehavior = "exclusive",
            BillingScheme = "per_unit",
            UnitAmountDecimal = 890,
        };
        stripe.Setup(c => c.RequestAsync<Stripe.Price>(HttpMethod.Get, "/v1/prices/price_sditopup", It.IsAny<Stripe.BaseOptions>(),
            It.IsAny<Stripe.RequestOptions>(), It.IsAny<CancellationToken>())).ReturnsAsync(price);
        Stripe.Checkout.SessionCreateOptions? created = null;
        stripe.Setup(c => c.RequestAsync<Stripe.Checkout.Session>(HttpMethod.Post, "/v1/checkout/sessions", It.IsAny<Stripe.BaseOptions>(),
            It.IsAny<Stripe.RequestOptions>(), It.IsAny<CancellationToken>()))
            .Callback<HttpMethod, string, Stripe.BaseOptions, Stripe.RequestOptions, CancellationToken>((_, _, options, _, _) =>
                created = (Stripe.Checkout.SessionCreateOptions)options)
            .ReturnsAsync(new Stripe.Checkout.Session { Url = "https://checkout.stripe.com/test" });
        Task<string?> BuyAsync(string vat) => SdiCreditCheckout.CreateAsync(db, settings, org, vat, "https://example.com/success",
            "https://example.com/cancel", default, stripe.Object);

        Assert.Null(await BuyAsync(Vat));
        price.UnitAmountDecimal = 1290;
        Assert.Null(await BuyAsync(OwnerVat));
        Assert.Null(created);
        Assert.Equal("https://checkout.stripe.com/test", await BuyAsync(Vat));
        Assert.NotNull(created);
        Assert.Equal(org.StripeCustomerId, created.Customer);
        Assert.Equal("price_sditopup", Assert.Single(created.LineItems).Price);
        Assert.Equal(SdiDocumentQuota.Key(settings, org.Id, Vat), created.Metadata[SdiDocumentQuota.VatKeyMetadata]);
        Assert.DoesNotContain(Vat, created.Metadata.Values);
    }

    [PostgresFact]
    public async Task TopUp_RequiresPaidMatchingCustomerAndAmount_ReplaysCreditOnlyOnce()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = Context(database);
        var (org, company, _) = await SeedAsync(db, 1);
        var now = DateTime.UtcNow;
        Assert.True(await SdiDocumentQuota.RecordReceiptAsync(db, Config, new SdiReceipt("incoming:3", Vat, now, 50), default));
        var session = new Stripe.Checkout.Session
        {
            Id = "cs_sdi1",
            CustomerId = org.StripeCustomerId,
            Mode = "payment",
            Currency = "eur",
            AmountSubtotal = 1290,
            AmountTotal = 1574,
            PaymentStatus = "unpaid",
            Metadata = new()
            {
                [SdiDocumentQuota.TopUpKey] = org.Id.ToString(),
                [SdiDocumentQuota.VatKeyMetadata] = SdiDocumentQuota.Key(Config, org.Id, Vat),
            },
        };
        Assert.False(await SdiDocumentQuota.ApplyTopUpAsync(db, session, default));
        session.PaymentStatus = "paid";
        session.CustomerId = "cus_other";
        Assert.False(await SdiDocumentQuota.ApplyTopUpAsync(db, session, default));
        session.CustomerId = org.StripeCustomerId;
        session.AmountSubtotal = 1;
        Assert.False(await SdiDocumentQuota.ApplyTopUpAsync(db, session, default));
        Assert.Equal(SdiDocumentQuota.Exhausted, await SendAsync(database, company, now));
        session.AmountSubtotal = 1290;
        Assert.True(await SdiDocumentQuota.ApplyTopUpAsync(db, session, default));
        Assert.False(await SdiDocumentQuota.ApplyTopUpAsync(db, session, default));
        Assert.Null(await SendAsync(database, company, now));
        var quota = Assert.Single(await SdiDocumentQuota.MonthAsync(db, Config, org, SdiSendUsage.PeriodOf(now), default));
        Assert.Equal((50, 49), (quota.TopUpDocuments, quota.Remaining));
    }
}
