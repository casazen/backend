using System.Net;
using System.Text;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Octorate;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Casazen.Tests.Unit.Octorate;

public class OctorateWebhookSubscriptionClientTests
{
    private static readonly Guid OrgA = Guid.Parse("6c1e2d3c-6b5a-4978-8a1b-2c3d4e5f6a17");
    private const string Endpoint = "https://api.example.test/api/webhooks/octorate/0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task GetWebhookSubscriptionsAsync_ReadsTheListOfTheApplication_AndAnEventItDoesNotKnowHasNoName()
    {
        var h = new ClientHarness();
        h.Answer(
            HttpStatusCode.OK,
            """[ { "id": 11, "apiMember": 359, "type": "RESERVATION_CREATED", "endpoint": "api.example.test/hook", "enabled": true }, { "id": 12, "type": "XXX_NOT_USED_PORTAL_PROCESS_FAILED", "endpoint": "https://other.example.test/hook" } ]""");

        OctorateWebhookSubscription[] subscriptions;
        using (h.Scope.Use(OrgA))
            subscriptions = await h.Client.GetWebhookSubscriptionsAsync(CancellationToken.None);

        var read = Assert.Single(h.Requests);
        Assert.Equal(HttpMethod.Get, read.Method);
        Assert.EndsWith("/rest/v1/subscription", read.Uri.AbsolutePath);
        Assert.Equal(
            [new OctorateWebhookSubscription("11", "RESERVATION_CREATED", "api.example.test/hook", true), new OctorateWebhookSubscription("12", null, "https://other.example.test/hook", null)],
            subscriptions);
    }

    [Fact]
    public async Task GetWebhookSubscriptionsAsync_AnEmptyAnswerOrAWrappedList_IsRead()
    {
        foreach (var (answer, count) in new[] { ("", 0), ("[]", 0), ("""{ "data": [ { "id": 1, "type": "CHAT_MESSAGE_RECEIVED" } ] }""", 1) })
        {
            var h = new ClientHarness();
            h.Answer(HttpStatusCode.OK, answer);

            using (h.Scope.Use(OrgA))
                Assert.Equal(count, (await h.Client.GetWebhookSubscriptionsAsync(CancellationToken.None)).Length);
        }
    }

    [Fact]
    public async Task SubscribeWebhookAsync_PostsTheAddressAsTheFormOfTheOpenApi_ToThePathOfTheEvent()
    {
        var h = new ClientHarness();
        h.Answer(HttpStatusCode.OK, """{ "apiMember": 0, "createTime": "2026-12-09T14:46:08.693Z[UTC]", "endpoint": "api.example.test/hook", "id": 21, "type": "CONTENT_NOTIFICATION" }""");

        OctorateWebhookSubscription made;
        using (h.Scope.Use(OrgA))
            made = await h.Client.SubscribeWebhookAsync("content_notification", Endpoint, CancellationToken.None);

        var post = Assert.Single(h.Requests);
        Assert.Equal(HttpMethod.Post, post.Method);
        Assert.EndsWith("/rest/v1/subscription/CONTENT_NOTIFICATION", post.Uri.AbsolutePath);
        Assert.Equal("url=" + Uri.EscapeDataString(Endpoint), post.Body);
        Assert.Equal(new OctorateWebhookSubscription("21", "CONTENT_NOTIFICATION", "api.example.test/hook", null), made);
    }

    [Fact]
    public async Task SubscribeWebhookAsync_AnAnswerThatCannotBeRead_StillMeansTheSubscriptionWasMade()
    {
        foreach (var answer in new[] { "", "created" })
        {
            var h = new ClientHarness();
            h.Answer(HttpStatusCode.OK, answer);

            using (h.Scope.Use(OrgA))
                Assert.Equal(
                    new OctorateWebhookSubscription(null, "RESERVATION_CHANGE", null, null),
                    await h.Client.SubscribeWebhookAsync("RESERVATION_CHANGE", Endpoint, CancellationToken.None));
        }
    }

    [Fact]
    public async Task SubscribeWebhookAsync_AnUnknownEventOrAnAddressThatIsNotHttps_SendsNothing()
    {
        var h = new ClientHarness();

        using (h.Scope.Use(OrgA))
        {
            await Assert.ThrowsAsync<ArgumentException>(() => h.Client.SubscribeWebhookAsync("RESERVATION_DELETED", Endpoint, CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(
                () => h.Client.SubscribeWebhookAsync("RESERVATION_CREATED", "http://api.example.test/api/webhooks/octorate/x", CancellationToken.None));
            await Assert.ThrowsAsync<ArgumentException>(() => h.Client.SubscribeWebhookAsync("RESERVATION_CREATED", "/api/webhooks/octorate/x", CancellationToken.None));
        }

        Assert.Empty(h.Requests);
    }

    [Fact]
    public async Task SubscribeWebhookAsync_ARefusal_IsTheTypedErrorOfTheClient()
    {
        var h = new ClientHarness();
        h.Answer(HttpStatusCode.BadRequest, """{ "error": "invalid url" }""");

        using (h.Scope.Use(OrgA))
            await Assert.ThrowsAsync<OctorateRequestRejectedException>(() => h.Client.SubscribeWebhookAsync("RESERVATION_CREATED", Endpoint, CancellationToken.None));
    }

    private sealed class ClientHarness
    {
        public ClientHarness()
        {
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero));
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Octorate:ApiBaseUrl"] = "https://api.octorate.test/connect" })
                .Build();
            Scope = new OctorateOrgScope(NullTenantContext.Instance);
            Client = new OctorateApiClient(
                new HttpClient(Handler),
                new FakeTokens(),
                new OctorateRateLimiter(clock),
                Scope,
                configuration,
                clock,
                NullLogger<OctorateApiClient>.Instance);
        }

        public RecordingHandler Handler { get; } = new();

        public OctorateOrgScope Scope { get; }

        public OctorateApiClient Client { get; }

        public IReadOnlyList<RecordedRequest> Requests => Handler.Requests;

        public void Answer(HttpStatusCode status, string body) => Handler.Answers.Enqueue((status, body));
    }

    private sealed record RecordedRequest(HttpMethod Method, Uri Uri, string Body);

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public Queue<(HttpStatusCode Status, string Body)> Answers { get; } = new();

        public List<RecordedRequest> Requests { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken);
            Requests.Add(new RecordedRequest(request.Method, request.RequestUri!, body));
            var (status, answer) = Answers.Count > 0 ? Answers.Dequeue() : (HttpStatusCode.OK, "{}");
            return new HttpResponseMessage(status) { Content = new StringContent(answer, Encoding.UTF8, "application/json") };
        }
    }

    private sealed class FakeTokens : IOctorateTokenService
    {
        public Task<string> GetAccessTokenAsync(Guid orgId, CancellationToken ct) => Task.FromResult("token-" + orgId.ToString("N"));

        public Task<string> RefreshRejectedTokenAsync(Guid orgId, string rejectedAccessToken, CancellationToken ct) =>
            throw new InvalidOperationException("No token is refused in these tests.");

        public Task SaveTokensAsync(Guid orgId, OctorateTokenResponse tokens, CancellationToken ct) => Task.CompletedTask;
        public Task SaveManagedConsentAsync(Guid orgId, OctorateTokenResponse tokens, CancellationToken ct) => throw new NotSupportedException();

        public Task DisconnectAsync(Guid orgId, CancellationToken ct) => Task.CompletedTask;

        public Task<string> GetPartnerAccessTokenAsync(CancellationToken ct) =>
            throw new InvalidOperationException("No partner-level call is made in these tests.");

        public Task<string> RefreshRejectedPartnerTokenAsync(string rejectedAccessToken, CancellationToken ct) =>
            throw new InvalidOperationException("No partner-level call is made in these tests.");
    }
}
