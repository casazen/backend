using System.Net;
using System.Text;
using System.Text.Json;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Octorate;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Casazen.Tests.Unit.Octorate;

/// <summary>
/// The client call that cancels a reservation: the reservation is read; one that is cancelled already sends nothing; otherwise it is cancelled
/// with <c>DELETE</c>, as the OpenAPI documents it; every other answer is the typed error of the client.
/// </summary>
public class OctorateCancelReservationClientTests
{
    private static readonly OctorateBookingTarget Target = new("585492", "956528", "956527");
    private static readonly Guid OrgA = Guid.Parse("4f1e2d3c-6b5a-4978-8a1b-2c3d4e5f6a91");

    private const string ConfirmedReservation =
        """{ "id": 7001, "refer": "K7Q2M9X4TB", "channelId": 274, "status": "CONFIRMED", "product": 956528, "pmsProduct": 956527, "roomGross": 300.5, "updateTime": "2026-11-05T10:00:00+00:00[UTC]", "guests": [ { "type": "BOOKER", "givenName": "Giulia", "familyName": "Rossi" } ] }""";

    [Fact]
    public async Task CancelReservationAsync_AReservationCancelledAlready_SendsNothing()
    {
        var h = new ClientHarness();
        h.Answer(HttpStatusCode.OK, """{ "id": 7001, "status": "CANCELLED" }""");

        using (h.Scope.Use(OrgA))
            await h.Client.CancelReservationAsync(Target, "7001", CancellationToken.None);

        var read = Assert.Single(h.Requests);
        Assert.Equal(HttpMethod.Get, read.Method);
        Assert.EndsWith("/rest/v1/reservation/585492?ids%5B%5D=7001", read.Uri.PathAndQuery);
    }

    [Fact]
    public async Task CancelReservationAsync_AReservationStillAlive_IsCancelledWithTheDeleteOfTheOpenApi_AndNoPut()
    {
        foreach (var held in new[] { ConfirmedReservation, """{ "id": 7001, "status": "WAITING" }""", """{ "id": 7001 }""" })
        {
            var h = new ClientHarness();
            h.Answer(HttpStatusCode.OK, held);
            h.Answer(HttpStatusCode.OK, "{}");

            using (h.Scope.Use(OrgA))
                await h.Client.CancelReservationAsync(Target, "7001", CancellationToken.None);

            Assert.Equal([HttpMethod.Get, HttpMethod.Delete], h.Requests.Select(r => r.Method).ToList());
            Assert.EndsWith("/rest/v1/reservation/585492/7001", h.Requests[1].Uri.PathAndQuery);
            Assert.Empty(h.Requests[1].Body);
        }
    }

    [Fact]
    public async Task CancelReservationAsync_TheReadFails_IsTheTypedError_AndNothingIsDeleted()
    {
        foreach (var (status, expected) in new (HttpStatusCode, Type)[]
                 {
                     (HttpStatusCode.InternalServerError, typeof(OctorateServerException)),
                     (HttpStatusCode.NotFound, typeof(OctorateNotFoundException)),
                     (HttpStatusCode.Forbidden, typeof(OctorateAuthException)),
                 })
        {
            var h = new ClientHarness();
            h.Answer(status, "{}");

            using (h.Scope.Use(OrgA))
            {
                var error = await Assert.ThrowsAnyAsync<OctorateException>(() => h.Client.CancelReservationAsync(Target, "7001", CancellationToken.None));
                Assert.IsType(expected, error);
            }

            Assert.Equal([HttpMethod.Get], h.Requests.Select(r => r.Method).ToList());
        }
    }

    [Fact]
    public async Task CancelReservationAsync_AnyOtherAnswerOfTheDelete_IsTheTypedError()
    {
        foreach (var (status, expected) in new (HttpStatusCode, Type)[]
                 {
                     (HttpStatusCode.InternalServerError, typeof(OctorateServerException)),
                     (HttpStatusCode.Conflict, typeof(OctorateConflictException)),
                     (HttpStatusCode.NotFound, typeof(OctorateNotFoundException)),
                     (HttpStatusCode.Forbidden, typeof(OctorateAuthException)),
                     (HttpStatusCode.BadRequest, typeof(OctorateRequestRejectedException)),
                 })
        {
            var h = new ClientHarness();
            h.Answer(HttpStatusCode.OK, ConfirmedReservation);
            h.Answer(status, "{}");

            using (h.Scope.Use(OrgA))
            {
                var error = await Assert.ThrowsAnyAsync<OctorateException>(() => h.Client.CancelReservationAsync(Target, "7001", CancellationToken.None));
                Assert.IsType(expected, error);
            }

            Assert.Equal([HttpMethod.Get, HttpMethod.Delete], h.Requests.Select(r => r.Method).ToList());
        }
    }

    [Fact]
    public void ReservationOf_TakesTheReservationOfItsIdFromTheListReadById_AndAnAbsentOneIsNotFound()
    {
        Assert.Equal("/rest/v1/reservation/585492?ids%5B%5D=7001", OctorateApiClient.ReservationReadPath("585492", "7001"));

        using var page = JsonDocument.Parse("""{ "data": [ { "id": 7002, "status": "CONFIRMED" }, { "id": 7001, "status": "CANCELLED" } ] }""");
        Assert.Equal("CANCELLED", OctorateApiClient.ReservationOf(page.RootElement, "7001").GetProperty("status").GetString());

        using var array = JsonDocument.Parse("""[ { "id": "7001", "status": "CONFIRMED" } ]""");
        Assert.Equal("CONFIRMED", OctorateApiClient.ReservationOf(array.RootElement, "7001").GetProperty("status").GetString());

        using var single = JsonDocument.Parse("""{ "data": { "id": 7001, "status": "WAITING" } }""");
        Assert.Equal("WAITING", OctorateApiClient.ReservationOf(single.RootElement, "7001").GetProperty("status").GetString());

        using var empty = JsonDocument.Parse("""{ "data": [] }""");
        Assert.Throws<OctorateNotFoundException>(() => OctorateApiClient.ReservationOf(empty.RootElement, "7001"));
        using var other = JsonDocument.Parse("""[ { "id": 7002 } ]""");
        Assert.Throws<OctorateNotFoundException>(() => OctorateApiClient.ReservationOf(other.RootElement, "7001"));
    }

    private sealed class ClientHarness
    {
        public ClientHarness()
        {
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 6, 8, 0, 0, TimeSpan.Zero));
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
