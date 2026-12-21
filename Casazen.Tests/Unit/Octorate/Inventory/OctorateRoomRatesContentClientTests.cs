using System.Net;
using System.Text;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Octorate;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Casazen.Tests.Unit.Octorate;

public class OctorateRoomRatesContentClientTests
{
    private static readonly Guid OrgA = Guid.Parse("7d1e2d3c-6b5a-4978-8a1b-2c3d4e5f6a33");

    [Fact]
    public async Task GetContentRoomsAsync_ReadsTheSubroomsOfTheRoomOfRoomsAndRates()
    {
        var h = new ClientHarness();
        h.Answer(
            HttpStatusCode.OK,
            """[ { "id": 970168, "subRooms": [ { "id": 41, "roomId": 970168, "type": "BEDROOM", "roomNumber": 1, "maxGuests": 2, "privateSpace": true, "subRoomBeds": [ { "id": 7, "parentId": 41, "bedType": "QUEEN", "quantity": 1 } ] } ] } ]""");

        IReadOnlyList<OctorateContentRoom> rooms;
        using (h.Scope.Use(OrgA))
            rooms = await h.Client.GetContentRoomsAsync("20318", "970168", CancellationToken.None);

        var read = Assert.Single(h.Requests);
        Assert.Equal(HttpMethod.Get, read.Method);
        Assert.Equal("/connect/rest/v3/roomrates/20318", read.Uri.AbsolutePath);
        Assert.Equal("?ids%5B%5D=970168&fields=id,subRooms", read.Uri.Query);
        var room = Assert.Single(rooms);
        Assert.Equal(("BEDROOM", 1, 2), (room.Type, room.RoomNumber, room.MaxGuests));
        Assert.Equal(new OctorateContentBed("QUEEN", 1), Assert.Single(room.Beds));
    }

    [Fact]
    public async Task GetContentRoomsAsync_ARoomOctorateDoesNotFind_HasNoSubrooms()
    {
        var h = new ClientHarness();
        h.Answer(HttpStatusCode.NotFound, "{}");

        using (h.Scope.Use(OrgA))
            Assert.Empty(await h.Client.GetContentRoomsAsync("20318", "970168", CancellationToken.None));
    }

    [Fact]
    public async Task UpdateAmenitiesAsync_PatchesTheAmenitiesOfTheRoomOfRoomsAndRates_AndAnAnswerNotModifiedIsDone()
    {
        foreach (var status in new[] { HttpStatusCode.OK, HttpStatusCode.NotModified })
        {
            var h = new ClientHarness();
            h.Answer(status, status == HttpStatusCode.OK ? """{ "id": 970168 }""" : string.Empty);

            using (h.Scope.Use(OrgA))
                await h.Client.UpdateAmenitiesAsync("20318", "970168", [12, 3], CancellationToken.None);

            var patch = Assert.Single(h.Requests);
            Assert.Equal(HttpMethod.Patch, patch.Method);
            Assert.Equal("/connect/rest/v3/roomrates/20318/970168", patch.Uri.AbsolutePath);
            Assert.Equal("""{"amenities":[{"id":3},{"id":12}]}""", patch.Body);
        }
    }

    [Fact]
    public async Task UpdateAmenitiesAsync_NoAmenity_SendsNothing()
    {
        var h = new ClientHarness();

        using (h.Scope.Use(OrgA))
            await Assert.ThrowsAsync<ArgumentException>(() => h.Client.UpdateAmenitiesAsync("20318", "970168", [], CancellationToken.None));

        Assert.Empty(h.Requests);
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
