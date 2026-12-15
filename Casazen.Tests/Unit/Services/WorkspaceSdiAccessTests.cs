using System.Net;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External.Sdi;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public sealed class WorkspaceSdiAccessTests : IDisposable
{
    private const string Vat = "09876543217";
    private const string Actor = "test-admin";
    private const string Email = "test@example.com";
    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly HttpClient _http;
    private readonly Stub _stub = new();
    private readonly WorkspaceSdiAccess _access;
    private readonly WorkspaceSdiBillingService _billing;
    private readonly WorkspaceSdiUpdate _update = new(Guid.Empty, false, false, 50, 50, 16.90m, 12.90m, "", "", .125m, 30, "test-workspace");
    private readonly Casazen.Core.Entities.Org _org = new()
    {
        Name = "TEST",
        DisplayName = "TEST",
        Slug = "supplier-test",
        OrgType = OrgType.Supplier,
        HasPartitaIva = true,
        PartitaIvaNumber = Vat,
        StripeCustomerId = "cus_mock",
    };
    private readonly OrgFiscalIssuerProfile _profile;
    private readonly FiscalDelegationService _delegation;

    public WorkspaceSdiAccessTests()
    {
        var config = new ConfigurationBuilder().AddConfiguration(CommercialTestWorkspace.Configuration).Build();
        var env = Mock.Of<IHostEnvironment>(e => e.EnvironmentName == "Staging");
        var features = new TestFeatureFlags(FeatureFlags.StaffConsole, FeatureFlags.FiscalDocumentIssuance,
            FeatureFlags.SdiSubmission, FeatureFlags.SdiChannelChoice, FeatureFlags.PlatformFiscalAutomation);
        _http = new HttpClient(_stub);
        var client = new OpenapiSdiClient(_http, env, config, NullLogger<OpenapiSdiClient>.Instance);
        var platform = new PlatformBillingSettingsService(_db, env, config, TimeProvider.System, client, features);
        var services = new Mock<IServiceProvider>();
        _access = new(_db, platform, client, env, config, TimeProvider.System, features, services.Object);
        _billing = new WorkspaceSdiBillingService(_db, config, null!, null!, null!, _access, TimeProvider.System);
        _delegation = new FiscalDelegationService(_db, null!, TimeProvider.System, _billing);
        services.Setup(s => s.GetService(typeof(WorkspaceSdiBillingService))).Returns(_billing);
        services.Setup(s => s.GetService(typeof(IFiscalDelegationService))).Returns(_delegation);
        _profile = new OrgFiscalIssuerProfile
        {
            OrgId = _org.Id,
            LegalName = "Demo",
            AddressStreet = "Via Test",
            PostalCode = "00100",
            CountryCode = "IT",
            Province = "RM",
            City = "Roma",
        };
        _db.Orgs.Add(_org);
        _db.OrgFiscalIssuerProfiles.Add(_profile);
        _db.PlatformBillingConfigurations.Add(new PlatformBillingConfiguration
        {
            Sandbox = true,
            OpenapiToken = "platform-only",
            Data = JsonSerializer.Serialize(new PlatformSettings(Guid.NewGuid(), "CasaZen", "01234567897", "", "RF01",
                "Via Test", "", "00100", "Roma", "RM", "CZ", 0, null, null, true, "external")),
        });
        _db.SaveChanges();
    }

    private WorkspaceSdiPurchase Purchase(string kind) => new()
    {
        OrgId = _org.Id,
        IssuerProfileId = _profile.Id,
        Sandbox = true,
        VatHash = WorkspaceSdiAccess.VatHash(Vat),
        Kind = kind,
        Status = kind == "topup" ? "paid" : "active",
        Documents = 1,
        PriceId = "price_mock",
        SubscriptionId = kind == "topup" ? null : "sub_mock",
        PaymentIntentId = kind == "topup" ? "pi_mock" : null,
        CustomerId = "cus_mock",
        SessionId = "cs_" + kind,
        PaidAt = DateTime.UtcNow,
        CurrentPeriodEnd = DateTime.UtcNow.AddDays(28),
    };

    private async Task EnableAsync()
    {
        await _access.SaveAsync(_update, Actor, default);
        Assert.True((await _access.CheckAsync(Actor, default)).Ok);
        var row = await _access.GetSettingsAsync(default);
        await _access.SaveAsync(_update with { Enabled = true, Version = row.Version, Token = null }, Actor, default);
    }

    private Task<PlatformConnection> ActivateAsync() =>
        _access.ActivateAsync(_org.Id, OrgType.Supplier, _profile.Id, Email, true, Actor, default);

    [Fact]
    public async Task Connection_RequiresIndependentConsentAndPaidVatIdentity()
    {
        Assert.False(await _access.IsAvailableAsync(default));
        Assert.False((await ActivateAsync()).Ok);
        Assert.Empty(_stub.Requests);
        await EnableAsync();
        Assert.False((await ActivateAsync()).Ok);
        _db.WorkspaceSdiPurchases.Add(Purchase("subscription"));
        await _db.SaveChangesAsync();
        Assert.False((await ActivateAsync()).Ok);
        await _delegation.SetAsync(_org.Id, true, Actor, default);
        Assert.False((await _access.ActivateAsync(Guid.NewGuid(), OrgType.Supplier, _profile.Id, Email, true, Actor, default)).Ok);
        Assert.True((await ActivateAsync()).Ok);
        Assert.True((await ActivateAsync()).Ok);
        Assert.Equal(2, _stub.Requests.Count);
        Assert.True(await _access.IsIssuerActiveAsync(_org.Id, _profile.Id, default));
        var submission = new SdiDocumentSubmission(_org.Id, Guid.NewGuid(), _profile.Id, Vat, "Demo", "file.xml", "");
        Assert.Null(await _access.PermitAsync(submission with { IssuerFiscalId = "01234567897" }, default));
        Assert.NotNull(await _access.PermitAsync(submission, default));
        Assert.Null(await _access.PollAsync(false, default));
        await _access.RevokeAsync(_org.Id, OrgType.Supplier, _profile.Id, Actor, default);
        Assert.Null(await _access.PermitAsync(submission, default));
        Assert.NotNull(await _access.PollAsync(true, default));
    }

    [Fact]
    public async Task Quota_ReservesUncertainOnlyInSameMonthAndRestoresAfterVerifiedTopUp()
    {
        await EnableAsync();
        _db.WorkspaceSdiPurchases.Add(Purchase("subscription"));
        await _db.SaveChangesAsync();
        var op = new WorkspaceSdiOperation
        {
            OrgId = _org.Id,
            IssuerProfileId = _profile.Id,
            Sandbox = true,
            VatHash = WorkspaceSdiAccess.VatHash("IT" + Vat),
            Status = "uncertain",
            DocumentId = Guid.NewGuid(),
            XmlHash = "demo",
            CreatedAt = DateTime.UtcNow.AddMonths(-2),
        };
        _db.WorkspaceSdiOperations.Add(op);
        await _db.SaveChangesAsync();
        Assert.True(await _access.HasQuotaAsync(_org.Id, _profile.Id, default));
        op.CreatedAt = DateTime.UtcNow;
        await _db.SaveChangesAsync();
        Assert.False(await _access.HasQuotaAsync(_org.Id, _profile.Id, default));
        var extra = Purchase("topup");
        _db.WorkspaceSdiPurchases.Add(extra);
        await _db.SaveChangesAsync();
        Assert.True(await _access.HasQuotaAsync(_org.Id, _profile.Id, default));
        extra.Status = "refunded";
        await _db.SaveChangesAsync();
        Assert.False(await _access.HasQuotaAsync(_org.Id, _profile.Id, default));
        Assert.Single((await _access.DescribeAsync(_org.Id, OrgType.Supplier, default)).Issuers, i => i.Remaining == 0);
    }

    [Theory]
    [InlineData("business", 20)]
    [InlineData("pro", 50)]
    public async Task UnifiedSupplierPlan_UsesTheSameBalanceForReceiptsAndSends(string plan, int limit)
    {
        await EnableAsync();
        _org.SubscriptionId = "sub_unified";
        _org.SubscriptionStatus = SubscriptionStatus.Active;
        _org.CommercialPaymentConfirmed = true;
        _org.CommercialPaidAddonsJson = JsonSerializer.Serialize(new[] { $"supplier_{plan}" });
        await _db.SaveChangesAsync();
        await _delegation.SetAsync(_org.Id, true, Actor, default);
        Assert.True((await ActivateAsync()).Ok);
        var now = DateTime.UtcNow;
        await _access.RecordReceiptAsync(Vat, "sdi-test", now, limit, default);
        await _access.RecordReceiptAsync(Vat, "sdi-test", now, limit, default);
        Assert.False(await _access.HasQuotaAsync(_org.Id, _profile.Id, default));
        var state = Assert.Single((await _access.DescribeAsync(_org.Id, OrgType.Supplier, default)).Issuers);
        Assert.Equal((limit, limit, 0), (state.Included, state.Used, state.Remaining));
        await _access.RecordReceiptAsync(Vat, "sdi-late", now, 1, default);
        Assert.Equal(limit + 1, Assert.Single((await _access.DescribeAsync(_org.Id, OrgType.Supplier, default)).Issuers).Used);
        _org.CommercialPaidAddonsJson = """["supplier_smart"]""";
        await _db.SaveChangesAsync();
        Assert.False(await _access.HasQuotaAsync(_org.Id, _profile.Id, default));
        Assert.NotNull(await _access.PollAsync(true, default));
    }

    [Fact]
    public async Task InvalidPriceOrEmptyConfirmation_RejectedBeforeCallingProvider()
    {
        await Assert.ThrowsAsync<DomainRuleException>(() => _access.SaveAsync(_update with { TopUpPrice = -1 }, Actor, default));
        await Assert.ThrowsAsync<DomainRuleException>(() =>
            _access.ActivateAsync(_org.Id, OrgType.Supplier, _profile.Id, Email, false, Actor, default));
        Assert.Empty(_stub.Requests);
    }

    public void Dispose()
    {
        _db.Dispose();
        _http.Dispose();
    }

    private sealed class Stub : HttpMessageHandler
    {
        public List<string> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal("test.invoice.openapi.com", request.RequestUri!.Host);
            Assert.Equal("test-workspace", request.Headers.Authorization?.Parameter);
            Requests.Add(request.RequestUri.AbsolutePath);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(request.RequestUri.AbsolutePath.EndsWith(Vat, StringComparison.Ordinal)
                    ? """{"data":{"fiscal_id":"09876543217","active":true,"customer_invoice":true}}"""
                    : """{"data":[]}"""),
            });
        }
    }
}
