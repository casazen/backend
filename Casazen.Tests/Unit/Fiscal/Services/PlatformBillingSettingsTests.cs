using System.Net;
using System.Reflection;
using System.Text.Json;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.External.Sdi;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Controllers;
using Casazen.Web.HealthChecks;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public sealed class PlatformBillingSettingsTests : IDisposable
{
    private const string Token = "mock-sandbox-token";
    private const string Actor = "admin";
    private const string Active = """{"data":{"fiscal_id":"01234567897","active":true,"customer_invoice":true}}""";
    private static readonly PlatformSettings Issuer = new(
        Guid.Empty, "Demo SRL", "IT01234567897", "", "rf01", "Via Roma", "12", "00100", "Roma", "rm", "cz", 5, 22, true, false, "none");

    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
    private readonly TestFeatureFlags _flags = new(FeatureFlags.StaffConsole, FeatureFlags.PlatformFiscalAutomation, FeatureFlags.SdiSubmission);
    private readonly Mock<IWebHostEnvironment> _env = new();
    private readonly IConfiguration _config = new ConfigurationBuilder().AddInMemoryCollection().Build();
    private readonly Stub _stub = new();
    private readonly HttpClient _http;

    public PlatformBillingSettingsTests()
    {
        _env.SetupGet(e => e.EnvironmentName).Returns("Staging");
        _http = new HttpClient(_stub);
    }

    private PlatformBillingSettingsService Service() =>
        new(_db, _env.Object, _config, TimeProvider.System,
            new OpenapiSdiClient(_http, _env.Object, _config, NullLogger<OpenapiSdiClient>.Instance), _flags);

    public void Dispose()
    {
        _http.Dispose();
        _db.Dispose();
    }

    [Fact]
    public void Settings_AllActions_AdminOnlyAndNonCacheable()
    {
        var controller = typeof(PlatformBillingSettingsController);
        Assert.Equal(CasazenPolicies.AdminOnly, controller.GetCustomAttribute<AuthorizeAttribute>()?.Policy);
        Assert.True(controller.GetCustomAttribute<ResponseCacheAttribute>()?.NoStore);
        Assert.Equal([FeatureFlags.StaffConsole, FeatureFlags.PlatformFiscalAutomation],
            controller.GetCustomAttributes<FeatureGateAttribute>().Select(x => x.Flag));
        Assert.All(controller.GetMethods(BindingFlags.Instance | BindingFlags.Public | BindingFlags.DeclaredOnly),
            method => Assert.Null(method.GetCustomAttribute<AllowAnonymousAttribute>()));
    }

    [Fact]
    public async Task GetAsync_EmptySetup_DisabledAndNoNetworkAccess()
    {
        var service = Service();
        var setup = await service.GetAsync(default);
        Assert.True(setup.Sandbox);
        Assert.False(setup.IssuerReady);
        Assert.False(setup.HasToken);
        Assert.False(setup.ChannelReady);
        Assert.False(setup.Settings.Enabled);
        Assert.Equal("token_missing", (await service.TestAsync(Actor, default)).Code);
        Assert.Empty(_stub.Methods);
    }

    [Fact]
    public async Task SaveAsync_WriteOnlyToken_RemainsUntilExplicitlyCleared()
    {
        var service = Service();
        var command = new PlatformSettingsUpdate(Issuer, Token);
        var saved = await service.SaveAsync(command, Actor, default);
        Assert.True(saved.IssuerReady);
        Assert.False(saved.ChannelReady);
        Assert.Contains("connection_required", saved.Problems);
        Assert.Equal("01234567897", saved.Settings.VatNumber);
        Assert.Equal("CZ", saved.Settings.Series);
        Assert.DoesNotContain(Token, JsonSerializer.Serialize(saved));
        Assert.DoesNotContain(Token, command.ToString());
        var changed = await service.SaveAsync(new(saved.Settings with { Civic = "11" }), Actor, default);
        Assert.True(changed.HasToken);
        Assert.Equal(Token, await service.TokenAsync(default, changed.Settings.Version));
        Assert.Null(await service.TokenAsync(default, saved.Settings.Version));
        await Assert.ThrowsAsync<DomainConflictException>(() => service.SaveAsync(new(saved.Settings, ClearToken: true), Actor, default));
        var cleared = await service.SaveAsync(new(changed.Settings, ClearToken: true), Actor, default);
        Assert.False(cleared.HasToken);
        Assert.Null(await service.TokenAsync(default));
        Assert.Empty(_stub.Methods);
    }

    [Fact]
    public async Task SaveAsync_CheckedCredential_CannotFollowEnvironmentOrRotateWithoutTestingAgain()
    {
        _env.SetupGet(e => e.EnvironmentName).Returns("Production");
        _config["RAILWAY_ENVIRONMENT_NAME"] = "test";
        var service = Service();
        await service.SaveAsync(new(Issuer, Token), Actor, default);
        Assert.True((await service.TestAsync(Actor, default)).Ok);
        var tested = await service.GetAsync(default);
        Assert.True(tested.ChannelReady);
        var enabled = await service.SaveAsync(new(tested.Settings with { Enabled = true }), Actor, default);
        Assert.True(enabled.Settings.Enabled);
        var rotated = await service.SaveAsync(new(enabled.Settings with { Enabled = false }, "another-token"), Actor, default);
        Assert.False(rotated.ChannelReady);
        Assert.True((await service.TestAsync(Actor, default)).Ok);
        _config["RAILWAY_ENVIRONMENT_NAME"] = "production";
        var moved = await service.GetAsync(default);
        Assert.False(moved.Sandbox);
        Assert.False(moved.HasToken);
        Assert.Contains("environment_changed", moved.Problems);
        Assert.Null(await service.TokenAsync(default));
        Assert.Equal("token_missing", (await service.TestAsync(Actor, default)).Code);
        Assert.Equal([HttpMethod.Get, HttpMethod.Get], _stub.Methods);
    }

    [Fact]
    public async Task ActivateAsync_RequiresPriorTestAndExplicitConsent_ThenRechecksWithoutSendingInvoice()
    {
        const string email = "staff@example.org";
        var service = Service();
        var initial = await service.SaveAsync(new(Issuer, Token), Actor, default);
        await Assert.ThrowsAsync<DomainRuleException>(() => service.ActivateAsync(initial.Settings.Version, email, true, Actor, default));

        _stub.MissingCompany = true;
        Assert.Equal("openapi_issuer_missing", (await service.TestAsync(Actor, default)).Code);
        var version = (await service.GetAsync(default)).Settings.Version;
        await Assert.ThrowsAsync<DomainRuleException>(() => service.ActivateAsync(version, email, false, Actor, default));
        await Assert.ThrowsAsync<DomainRuleException>(() => service.ActivateAsync(version, "bad", true, Actor, default));
        Assert.Single(_stub.Methods);

        Assert.True((await service.ActivateAsync(version, email, true, Actor, default)).Ok);
        await Assert.ThrowsAsync<DomainConflictException>(() => service.ActivateAsync(version, email, true, Actor, default));
        Assert.Equal([HttpMethod.Get, HttpMethod.Get, HttpMethod.Post, HttpMethod.Get], _stub.Methods);
        var active = await service.GetAsync(default);
        Assert.True(active.ChannelReady);
        Assert.False(active.Settings.Enabled);
    }

    [Fact]
    public async Task SaveAsync_InvalidFieldsAndSequenceRegression_AreRejected()
    {
        var service = Service();
        var saved = await service.SaveAsync(new(Issuer), Actor, default);
        var settings = saved.Settings;
        await Check(new(settings with { VatNumber = "12345678901" }), "vatNumber");
        await Check(new(settings with { FiscalCode = "NOT-A-CODE" }), "fiscalCode");
        await Check(new(settings with { CommissionVatPercent = 120 }), "commissionVatPercent");
        await Check(new(settings with { Province = "123" }), "province");
        await Check(new(settings with { Postal = "123ab" }), "postal");
        await Check(new(settings with { LastNumber = 2 }), "lastNumber");
        await Check(new(settings with { Preservation = "openapi" }), "preservation");
        await Check(new(settings, Token, true), "token");
        await Check(new(settings with { Enabled = true }), "enabled");

        async Task Check(PlatformSettingsUpdate update, string field)
        {
            var ex = await Assert.ThrowsAsync<DomainRuleException>(() => service.SaveAsync(update, Actor, default));
            Assert.Equal(field, ex.Extensions["field"]);
        }
    }

    [Fact]
    public async Task LiveCheckoutAndHealth_RequireVerifiedOpenapiAndPreservation_RespectSendSwitch()
    {
        _env.SetupGet(e => e.EnvironmentName).Returns("Production");
        _config["Stripe:SecretKey"] = "sk_live_mock";
        var service = Service();
        var gate = new BillingEntryGate(_config, _env.Object, new UnconfiguredSdiEInvoiceProvider(), NullLogger<BillingEntryGate>.Instance, _flags, service);
        var health = new EInvoicingConfigurationHealthCheck(_config, new UnconfiguredSdiEInvoiceProvider(), _flags, service);
        await service.SaveAsync(new(Issuer, Token), Actor, default);
        await service.TestAsync(Actor, default);
        var settings = (await service.GetAsync(default)).Settings;
        await Assert.ThrowsAsync<BillingGateClosedException>(() => gate.AssertCanChargeAsync());
        Assert.Equal(HealthStatus.Degraded, (await health.CheckHealthAsync(new())).Status);
        await Assert.ThrowsAsync<DomainRuleException>(() => service.SaveAsync(new(settings with { Enabled = true }), Actor, default));
        await service.SaveAsync(new(settings with { Enabled = true, Preservation = "external" }), Actor, default);
        await gate.AssertCanChargeAsync();
        Assert.Equal(HealthStatus.Healthy, (await health.CheckHealthAsync(new())).Status);

        _flags.Set(FeatureFlags.SdiSubmission, false);
        await Assert.ThrowsAsync<BillingGateClosedException>(() => gate.AssertCanChargeAsync());
        Assert.Equal(HealthStatus.Degraded, (await health.CheckHealthAsync(new())).Status);
        Assert.Equal("channel_disabled", (await service.TestAsync(Actor, default)).Code);
        Assert.Single(_stub.Methods);
    }

    private sealed class Stub : HttpMessageHandler
    {
        public List<HttpMethod> Methods { get; } = [];
        public bool MissingCompany { get; set; }
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.StartsWith("/IT-configurations", request.RequestUri!.AbsolutePath);
            Methods.Add(request.Method);
            if (request.Method == HttpMethod.Post) MissingCompany = false;
            return Task.FromResult(MissingCompany
                ? new HttpResponseMessage(HttpStatusCode.NotFound)
                : new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(Active) });
        }
    }
}
