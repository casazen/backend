using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Casazen.Core.Services;
using Casazen.Web.BackgroundJobs;
using Hangfire;
using Hangfire.Common;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public class MarketingUnsubscribeIntegrationTests(CasazenWebApplicationFactory factory) : IClassFixture<CasazenWebApplicationFactory>
{
    private const string LinkSecret = "it-signed-link-secret-0123456789abcdef";

    [Fact]
    public async Task OneClickPost_OfTheCampaignLink_SuppressesTheAddress_ATamperedLinkIsRefused()
    {
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { [MarketingUnsubscribeLinks.SecretVariable] = LinkSecret })));
        var org = await factory.SeedOrgForOwnerAsync($"auth0|deb01-unsubscribe-{Guid.NewGuid():N}");
        var email = $"ospite.{Guid.NewGuid():N}@example.com";
        var link = host.Services.GetRequiredService<MarketingUnsubscribeLinks>().Create(org.Id, email);
        var oneClick = new Uri(link.OneClickUrl!).PathAndQuery;
        using var client = host.CreateClient();

        Assert.DoesNotContain("example.com", link.OneClickUrl!, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("example.com", link.PageUrl, StringComparison.OrdinalIgnoreCase);

        var tampered = await client.PostAsync(oneClick.Replace("signature=", "signature=0"), OneClickBody());
        await OrgTeamHttp.AssertProblemAsync(tampered, HttpStatusCode.UnprocessableEntity, "invalid_signature");
        using (var scope = host.Services.CreateScope())
            Assert.False(await scope.ServiceProvider.GetRequiredService<ISuppressionService>().IsSuppressedAsync(org.Id, email));

        var response = await client.PostAsync(oneClick, OneClickBody());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        using var verify = host.Services.CreateScope();
        Assert.True(await verify.ServiceProvider.GetRequiredService<ISuppressionService>().IsSuppressedAsync(org.Id, email));
    }

    [PostgresFact]
    public async Task OneClickPost_PostedTwiceAtOnce_BothAnswer200_AndTheAddressIsSuppressedOnce()
    {
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { [MarketingUnsubscribeLinks.SecretVariable] = LinkSecret })));
        var org = await factory.SeedOrgForOwnerAsync($"auth0|unsubscribe-twice-{Guid.NewGuid():N}");
        var email = $"ospite.{Guid.NewGuid():N}@example.com";
        var oneClick = new Uri(host.Services.GetRequiredService<MarketingUnsubscribeLinks>().Create(org.Id, email).OneClickUrl!).PathAndQuery;
        using var client = host.CreateClient();

        var responses = await Task.WhenAll(client.PostAsync(oneClick, OneClickBody()), client.PostAsync(oneClick, OneClickBody()));

        Assert.All(responses, response => Assert.Equal(HttpStatusCode.OK, response.StatusCode));
        await using var verify = host.Services.CreateAsyncScope();
        Assert.Single(await verify.ServiceProvider.GetRequiredService<AppDbContext>().SuppressionListEntries.AsNoTracking()
            .Where(e => e.OrgId == org.Id).ToListAsync());
    }

    [PostgresFact]
    public async Task OneClickPost_OfACampaignLink_TakesTheConsentToPromotionalRoutineMessages_ThoughTheFlagOfTheGuestStaysOn()
    {
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { [MarketingUnsubscribeLinks.SecretVariable] = LinkSecret })));
        var org = await factory.SeedOrgForOwnerAsync($"auth0|unsubscribe-routine-{Guid.NewGuid():N}");
        var email = $"Ospite.{Guid.NewGuid():N}@casazen-ospiti.it";
        var guest = new Guest { OrgId = org.Id, FirstName = "Alba", LastName = "Prova", Email = email, MarketingConsent = true };
        using (var seed = host.Services.CreateScope())
        {
            var db = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            var contactIndex = seed.ServiceProvider.GetRequiredService<ICrmContactIndex>();
            db.Guests.Add(guest);
            var address = CrmNormalizer.NormalizeEmail(email);
            db.GuestContacts.Add(new GuestContact
            {
                OrgId = org.Id,
                GuestId = guest.Id,
                Channel = GuestContactChannel.Email,
                Value = address,
                ValueHash = contactIndex.Hash(address),
                LegalBasis = GuestContactLegalBasis.Consent,
                Confirmation = GuestContactConfirmation.Confirmed,
            });
            await db.SaveChangesAsync();
        }

        async Task<bool> ConsentAsync()
        {
            using var scope = host.Services.CreateScope();
            return await CampaignConsent.IsGrantedAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), org.Id, guest.Id, CrmReachability.DoubleOptIn, default,
                scope.ServiceProvider.GetRequiredService<ICrmContactIndex>());
        }

        Assert.True(await ConsentAsync());
        var oneClick = new Uri(host.Services.GetRequiredService<MarketingUnsubscribeLinks>().Create(org.Id, email.ToLowerInvariant()).OneClickUrl!).PathAndQuery;
        using var client = host.CreateClient();

        var response = await client.PostAsync(oneClick, OneClickBody());

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.False(await ConsentAsync());
        using var verify = host.Services.CreateScope();
        Assert.True((await verify.ServiceProvider.GetRequiredService<AppDbContext>().Guests.IgnoreQueryFilters().AsNoTracking()
            .SingleAsync(g => g.Id == guest.Id)).MarketingConsent);
    }

    [Fact]
    public async Task SignedResendEvents_QueueTheDeliveryOutcome_OpensClicksAndUnsignedEventsQueueNothing()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Email:MarketingWebhookSecret"] = "whsec_" + Convert.ToBase64String(key) })));
        using var client = host.CreateClient();
        async Task<(HttpStatusCode Status, Guid DeliveryId)> Post(string eventType, object data, bool valid = true)
        {
            var deliveryId = Guid.NewGuid();
            var body = new Dictionary<string, object>(JsonSerializer.Deserialize<Dictionary<string, object>>(JsonSerializer.Serialize(data))!)
            {
                ["tags"] = new { campaign_delivery = deliveryId.ToString("N") },
            };
            var payload = JsonSerializer.Serialize(new { type = eventType, data = body });
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
            const string message = "msg_test";
            var signature = HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"{message}.{timestamp}.{payload}"));
            using var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/marketing/resend");
            request.Headers.Add("svix-id", message);
            request.Headers.Add("svix-timestamp", timestamp);
            request.Headers.Add("svix-signature", "v1," + Convert.ToBase64String(valid ? signature : new byte[32]));
            request.Content = new StringContent(payload, Encoding.UTF8, "application/json");
            using var response = await client.SendAsync(request);
            return (response.StatusCode, deliveryId);
        }
        List<object?[]> QueuedFor(Guid deliveryId) => factory.BackgroundJobClientMock.Invocations
            .Where(i => i.Method.Name == nameof(IBackgroundJobClient.Create))
            .Select(i => (Job)i.Arguments[0])
            .Where(job => job.Type == typeof(MarketingDeliveryEventJob) && job.Args.Contains(deliveryId))
            .Select(job => job.Args.ToArray())
            .ToList();

        var unsigned = await Post("email.complained", new { }, valid: false);
        Assert.Equal(HttpStatusCode.Unauthorized, unsigned.Status);
        Assert.Empty(QueuedFor(unsigned.DeliveryId));

        foreach (var (type, data, outcome) in new (string, object, MarketingDeliveryOutcome)[]
                 {
                     ("email.complained", new { }, MarketingDeliveryOutcome.Complained),
                     ("email.bounced", new { bounce = new { type = "Permanent", subType = "Suppressed" } }, MarketingDeliveryOutcome.HardBounce),
                     ("email.bounced", new { bounce = new { type = "Transient" } }, MarketingDeliveryOutcome.SoftBounce),
                     ("email.suppressed", new { suppressed = new { type = "OnAccountSuppressionList" } }, MarketingDeliveryOutcome.ProviderSuppressed),
                 })
        {
            var (status, deliveryId) = await Post(type, data);
            Assert.Equal(HttpStatusCode.NoContent, status);
            var args = Assert.Single(QueuedFor(deliveryId));
            Assert.Equal(outcome, args[1]);
            Assert.All(args.Take(2), arg => Assert.True(arg is Guid or MarketingDeliveryOutcome, "a job argument holds no address and no hash"));
        }

        foreach (var type in new[] { "email.opened", "email.clicked", "email.delivered" })
        {
            var (status, deliveryId) = await Post(type, new { click = new { userAgent = "Mozilla/5.0" } });
            Assert.Equal(HttpStatusCode.NoContent, status);
            Assert.Empty(QueuedFor(deliveryId));
        }
    }

    [Fact]
    public async Task ResendEvent_SignedWithTheHyphenSecretOfTheOldFixture_IsRefused()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        await using var host = factory.WithWebHostBuilder(builder => builder.ConfigureAppConfiguration((_, config) =>
            config.AddInMemoryCollection(new Dictionary<string, string?> { ["Email:MarketingWebhookSecret"] = "whsec-" + Convert.ToBase64String(key) })));
        using var client = host.CreateClient();
        const string payload = """{"type":"email.complained","data":{"tags":{"campaign_delivery":"0b6a1f0e5c1d4d7e9a513f2c1e0a1001"}}}""";
        var timestamp = DateTimeOffset.UtcNow.ToUnixTimeSeconds().ToString(System.Globalization.CultureInfo.InvariantCulture);
        using var request = new HttpRequestMessage(HttpMethod.Post, "/api/webhooks/marketing/resend");
        request.Headers.Add("svix-id", "msg_test");
        request.Headers.Add("svix-timestamp", timestamp);
        request.Headers.Add("svix-signature", "v1," + Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"msg_test.{timestamp}.{payload}"))));
        request.Content = new StringContent(payload, Encoding.UTF8, "application/json");

        using var response = await client.SendAsync(request);

        Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
    }

    private static FormUrlEncodedContent OneClickBody() => new([new KeyValuePair<string, string>("List-Unsubscribe", "One-Click")]);
}
