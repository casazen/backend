using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class WhatsAppNumberSettingsTests
{
    private const string Token = "test-number-token";
    private readonly IOptions<WhatsAppHubOptions> options = Options.Create(new WhatsAppHubOptions { AppId = "789", AppSecret = "test-app", VerifyToken = "test-webhook" });

    private sealed class Meta : HttpMessageHandler
    {
        internal bool Subscribed;
        internal string? Fault;
        internal int Subscriptions;
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var uri = request.RequestUri!;
            Assert.Equal("graph.facebook.com", uri.Host);
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            object response;
            if (uri.AbsolutePath == "/v22.0/debug_token")
            {
                Assert.Equal("789|test-app", request.Headers.Authorization!.Parameter);
                Assert.Contains("input_token=" + Token, uri.Query);
                response = new { data = new { is_valid = Fault != "access", app_id = "789", scopes = Fault == "permissions" ? new[] { "whatsapp_business_management" } : new[] { "whatsapp_business_management", "whatsapp_business_messaging" } } };
            }
            else
            {
                Assert.Equal(Token, request.Headers.Authorization?.Parameter);
                Assert.Contains("appsecret_proof=", uri.Query);
                if (Fault == "unavailable") return Task.FromResult(new HttpResponseMessage(HttpStatusCode.ServiceUnavailable));
                response = uri.AbsolutePath switch
                {
                    "/v22.0/456/phone_numbers" when !uri.Query.Contains("after=second") => new { data = Array.Empty<object>(), paging = new { next = "unused", cursors = new { after = "second" } } },
                    "/v22.0/456/phone_numbers" => new { data = new[] { new { id = "123", display_phone_number = "+39 0001", code_verification_status = Fault == "number" ? "NOT_VERIFIED" : "VERIFIED", status = "CONNECTED" } } },
                    "/v22.0/456/message_templates" => new { data = new[] { new { name = "welcome", language = "it", status = "APPROVED", components = new[] { new { type = "BODY", text = Fault == "template" ? "Hello {{1}}" : "Benvenuto" } } } } },
                    "/v22.0/456/subscribed_apps" when request.Method == HttpMethod.Post => Subscribe(),
                    "/v22.0/456/subscribed_apps" => new { data = Subscribed ? new[] { new { whatsapp_business_api_data = new { id = "789" } } } : [] },
                    _ => throw new InvalidOperationException(uri.AbsolutePath),
                };
            }
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = JsonContent.Create(response) });
        }

        private object Subscribe()
        {
            Subscriptions++;
            Subscribed = true;
            return new { success = true };
        }
    }

    [Theory]
    [InlineData("access")]
    [InlineData("permissions")]
    [InlineData("number")]
    [InlineData("template")]
    [InlineData("subscription")]
    [InlineData("unavailable")]
    public async Task ChecksNeverSubscribeOrReportSuccessOnPartialAccess(string fault)
    {
        var meta = new Meta { Fault = fault };
        using var http = new HttpClient(meta) { BaseAddress = new Uri("https://graph.facebook.com/") };
        var graph = new WhatsAppManagementClient(http, options);
        var error = await Assert.ThrowsAsync<DomainRuleException>(() => graph.CheckAsync("456", "123", Token, "welcome", "it", false, default));
        Assert.Equal("whatsapp_setup_" + fault, error.Code);
        Assert.Equal(0, meta.Subscriptions);
    }

    [PostgresFact]
    public async Task ConnectedNumberIsEncryptedRoutedAndIsolatedAndCanBeCheckedAndDisconnected()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var org = HostScopeScenario.NewOrg("Agency", "wa-settings-test");
        db.Orgs.Add(org);
        await db.SaveChangesAsync();
        var other = Guid.NewGuid();
        var meta = new Meta();
        using var http = new HttpClient(meta) { BaseAddress = new Uri("https://graph.facebook.com/") };
        var directory = new WhatsAppNumberDirectory(db, options, new EphemeralDataProtectionProvider(), new(http, options), TimeProvider.System);
        var input = new WhatsAppNumberInput("456", "welcome", "it", Token, null);
        await directory.SaveAsync(org.Id, "123", input, default);
        Assert.Equal(1, meta.Subscriptions);
        var settings = Assert.Single(await directory.ListAsync(org.Id, default));
        Assert.NotNull(settings.VerifiedAt);
        Assert.DoesNotContain(Token, JsonSerializer.Serialize(settings));
        Assert.DoesNotContain(Token, (await db.WhatsAppNumberConnections.IgnoreQueryFilters().AsNoTracking().SingleAsync()).ProtectedAccessToken!);
        Assert.Empty(await directory.ListAsync(other, default));
        Assert.Equal("Benvenuto", Assert.Single(await directory.SendersAsync(org.Id, default)).OpeningText);
        Assert.Equal(org.Id, (await directory.ResolveAsync("123", default))!.OrgId);
        await Assert.ThrowsAsync<DomainConflictException>(() => directory.SaveAsync(other, "123", input, default));
        await Assert.ThrowsAsync<DomainConflictException>(() => directory.DisconnectAsync(other, "123", settings.Revision, default));
        meta.Fault = "template";
        await Assert.ThrowsAsync<DomainRuleException>(() => directory.SaveAsync(org.Id, "123", input with { Revision = settings.Revision }, default));
        Assert.Equal(settings.Revision, (await directory.ListAsync(org.Id, default))[0].Revision);
        meta.Fault = null;
        await directory.VerifyAsync(org.Id, "123", default);
        Assert.Equal(1, meta.Subscriptions);
        await Assert.ThrowsAsync<DomainConflictException>(() => directory.DisconnectAsync(org.Id, "123", settings.Revision, default));
        var updated = Assert.Single(await directory.ListAsync(org.Id, default));
        await directory.DisconnectAsync(org.Id, "123", updated.Revision, default);
        Assert.Null(await directory.ResolveAsync("123", default));
        Assert.Empty(await directory.SendersAsync(org.Id, default));
        Assert.False((await directory.ListAsync(org.Id, default))[0].Connected);
    }
}
