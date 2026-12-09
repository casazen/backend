using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Jobs;
using Casazen.Infrastructure.Octorate;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Octorate;

public class OctorateWebhookSubscriptionJobTests
{
    private const string Secret = "0123456789abcdef0123456789abcdef-test";
    private const string ApiBase = "https://api.example.test";
    private const string Endpoint = ApiBase + "/api/webhooks/octorate/" + Secret;

    private static readonly Guid OrgA = Guid.Parse("11111111-6b5a-4978-8a1b-2c3d4e5f6a01");
    private static readonly Guid OrgB = Guid.Parse("22222222-6b5a-4978-8a1b-2c3d4e5f6a02");

    private readonly string _database = $"octorate-webhook-subscriptions-{Guid.NewGuid():N}";
    private readonly Mock<IOctorateApiClient> _client = new();
    private readonly OctorateOrgScope _scope = new(NullTenantContext.Instance);
    private readonly List<(Guid Org, string? Accommodation, string Call)> _calls = [];

    public OctorateWebhookSubscriptionJobTests()
    {
        _client.Setup(c => c.SubscribeWebhookAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Callback<string, string, CancellationToken>((name, _, _) => _calls.Add((_scope.OrgId, _scope.AddressedAccommodationId, name)))
            .ReturnsAsync((string name, string _, CancellationToken _) => new OctorateWebhookSubscription("1", name, null, true));
    }

    [Fact]
    public async Task EnsureAsync_RegistersOnlyTheEventsNotYetSubscribedToThisAddress_WithTheTokenOfAConnectedStructure()
    {
        await SeedAsync((OrgA, "20318", OctorateConnectionStatus.Connected));
        ListAnswers(
            new OctorateWebhookSubscription("1", "RESERVATION_CREATED", "api.example.test/api/webhooks/octorate/" + Secret, true),
            new OctorateWebhookSubscription("2", "RESERVATION_CHANGE", "https://prod.example.test/api/webhooks/octorate/other", true),
            new OctorateWebhookSubscription("3", "CONTENT_NOTIFICATION", Endpoint, false));

        var run = await Job().EnsureAsync(CancellationToken.None);

        Assert.Equal(new OctorateWebhookSubscriptionRun(InPlace: 1, Registered: 5, Failed: 0, Checked: true), run);
        Assert.Equal(
            ["RESERVATION_CONFIRMED", "RESERVATION_CHANGE", "RESERVATION_CANCELLED", "CONTENT_NOTIFICATION", "CHAT_MESSAGE_RECEIVED"],
            _calls.Where(c => c.Call != "list").Select(c => c.Call));
        Assert.All(_calls, c =>
        {
            Assert.Equal(OrgA, c.Org);
            Assert.Equal("20318", c.Accommodation);
        });
        _client.Verify(c => c.SubscribeWebhookAsync(It.IsAny<string>(), Endpoint, It.IsAny<CancellationToken>()), Times.Exactly(5));
    }

    [Fact]
    public async Task EnsureAsync_EverySubscriptionInPlace_MakesNone()
    {
        await SeedAsync((OrgA, "20318", OctorateConnectionStatus.Connected));
        ListAnswers(OctorateWebhookSubscriptionJob.Events.Select(e => new OctorateWebhookSubscription(null, e, Endpoint + "/", null)).ToArray());

        var run = await Job().EnsureAsync(CancellationToken.None);

        Assert.Equal(new OctorateWebhookSubscriptionRun(6, 0, 0, true), run);
        _client.Verify(c => c.SubscribeWebhookAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task EnsureAsync_ATokenThatCannotReadTheSubscriptions_LeavesItToTheNextStructure_AndADisconnectedOneIsNeverUsed()
    {
        await SeedAsync(
            (OrgA, "20318", OctorateConnectionStatus.Connected),
            (OrgB, "432090", OctorateConnectionStatus.Connected),
            (Guid.Parse("00000000-6b5a-4978-8a1b-2c3d4e5f6a00"), "999", OctorateConnectionStatus.Disconnected));
        _client.Setup(c => c.GetWebhookSubscriptionsAsync(It.IsAny<CancellationToken>()))
            .Callback(() => _calls.Add((_scope.OrgId, _scope.AddressedAccommodationId, "list")))
            .ReturnsAsync(() => _scope.OrgId == OrgA ? throw OctorateAuthException.NotConnected() : Array.Empty<OctorateWebhookSubscription>());

        var run = await Job().EnsureAsync(CancellationToken.None);

        Assert.Equal(new OctorateWebhookSubscriptionRun(0, 6, 0, true), run);
        Assert.Equal([(OrgA, "20318"), (OrgB, "432090")], _calls.Where(c => c.Call == "list").Select(c => (c.Org, c.Accommodation!)));
        Assert.All(_calls.Where(c => c.Call != "list"), c => Assert.Equal(OrgB, c.Org));
    }

    [Fact]
    public async Task EnsureAsync_AnEventOctorateRefuses_IsCounted_AndTheOthersAreStillMade()
    {
        await SeedAsync((OrgA, "20318", OctorateConnectionStatus.Connected));
        ListAnswers();
        _client.Setup(c => c.SubscribeWebhookAsync("CHAT_MESSAGE_RECEIVED", It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new OctorateRequestRejectedException(400));

        var run = await Job().EnsureAsync(CancellationToken.None);

        Assert.Equal(new OctorateWebhookSubscriptionRun(0, 5, 1, true), run);
    }

    [Theory]
    [InlineData(false, true, ApiBase, Secret)]
    [InlineData(true, false, ApiBase, Secret)]
    [InlineData(true, true, "http://api.example.test", Secret)]
    [InlineData(true, true, null, Secret)]
    [InlineData(true, true, ApiBase, "too-short")]
    [InlineData(true, true, ApiBase, null)]
    public async Task EnsureAsync_WithAFlagOff_OrNoHttpsAddress_OrNoUsableSecret_CallsNothing(
        bool connector, bool subscriptions, string? apiBase, string? secret)
    {
        await SeedAsync((OrgA, "20318", OctorateConnectionStatus.Connected));

        var run = await Job(connector, subscriptions, apiBase, secret).EnsureAsync(CancellationToken.None);

        Assert.False(run.Checked);
        _client.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task EnsureAsync_NoStructureAnswers_ChecksNothing()
    {
        await SeedAsync((OrgA, "20318", OctorateConnectionStatus.Connected));
        _client.Setup(c => c.GetWebhookSubscriptionsAsync(It.IsAny<CancellationToken>())).ThrowsAsync(new OctorateServerException(500));

        var run = await Job().EnsureAsync(CancellationToken.None);

        Assert.Equal(new OctorateWebhookSubscriptionRun(0, 0, 0, false), run);
        _client.Verify(c => c.SubscribeWebhookAsync(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("https://api.example.test/hook", "https://api.example.test/hook", true)]
    [InlineData("api.example.test/hook/", "https://api.example.test/hook", true)]
    [InlineData("https://api.example.test/HOOK", "https://api.example.test/hook", false)]
    [InlineData("https://prod.example.test/hook", "https://api.example.test/hook", false)]
    [InlineData(null, "https://api.example.test/hook", false)]
    public void SameAddress_IgnoresOnlyTheSchemeAndATrailingSlash(string? stored, string endpoint, bool same) =>
        Assert.Equal(same, OctorateWebhookSubscriptionJob.SameAddress(stored, endpoint));

    private void ListAnswers(params OctorateWebhookSubscription[] existing) =>
        _client.Setup(c => c.GetWebhookSubscriptionsAsync(It.IsAny<CancellationToken>()))
            .Callback(() => _calls.Add((_scope.OrgId, _scope.AddressedAccommodationId, "list")))
            .ReturnsAsync(existing);

    private OctorateWebhookSubscriptionJob Job(bool connector = true, bool subscriptions = true, string? apiBase = ApiBase, string? secret = Secret)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["App:ApiBaseUrl"] = apiBase, [OctorateWebhookVerifier.SecretKey] = secret })
            .Build();
        var flags = new Mock<IFeatureFlags>();
        flags.Setup(f => f.IsEnabled(FeatureFlags.OctorateConnector)).Returns(connector);
        flags.Setup(f => f.IsEnabled(FeatureFlags.OctorateWebhookSubscriptions)).Returns(subscriptions);
        return new OctorateWebhookSubscriptionJob(
            NewDb(),
            _client.Object,
            _scope,
            new OctorateWebhookVerifier(configuration),
            configuration,
            flags.Object,
            NullLogger<OctorateWebhookSubscriptionJob>.Instance);
    }

    private AppDbContext NewDb() =>
        new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(_database).Options, NullTenantContext.Instance);

    private async Task SeedAsync(params (Guid Org, string Accommodation, OctorateConnectionStatus Status)[] structures)
    {
        await using var db = NewDb();
        foreach (var (org, accommodation, status) in structures)
        {
            var connection = new OctorateConnection { OrgId = org, Environment = OctorateEnvironment.Production, Status = status };
            var property = new Property { OrgId = org, Name = "Sample", Address = "Test" };
            db.OctorateConnections.Add(connection);
            db.Properties.Add(property);
            db.OctorateListingMappings.Add(new OctorateListingMapping
            {
                ConnectionId = connection.Id,
                OrgId = org,
                PropertyId = property.Id,
                OctorateAccommodationId = accommodation,
                Status = OctorateMappingStatus.Confirmed,
            });
        }

        await db.SaveChangesAsync();
    }
}
