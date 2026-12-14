using System.Net;
using System.Text;
using Casazen.Core.Enums;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Octorate;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Casazen.Tests.Unit.Octorate;

public class AmenityCatalogCheckTests
{
    private static string CatalogOf(params string[] extra)
    {
        var items = AmenityCatalogMapper.Entries
            .Where(entry => entry.OctorateId is not null)
            .Select(entry => $$"""{ "id": {{entry.OctorateId}}, "internalName": "{{entry.OctorateName}}", "portals": [] }""")
            .Concat(extra);
        return "[" + string.Join(",", items) + "]";
    }

    [Fact]
    public void Compare_TheCatalogHasEveryIdWithItsName_AllMatch()
    {
        var comparison = AmenityCatalogCheck.Compare(
            CatalogOf("""{ "id": 999001, "internalName": "Something else" }""", """{ "id": "999002", "internalName": "Another" }"""));

        Assert.NotNull(comparison);
        var sent = AmenityCatalogMapper.Entries.Count(entry => entry.OctorateId is not null);
        Assert.Equal(sent + 2, comparison.CatalogCount);
        Assert.Equal(sent, comparison.Sent);
        Assert.Equal(sent, comparison.Matched);
        Assert.Empty(comparison.Missing);
        Assert.Empty(comparison.Renamed);
        Assert.Equal(["id", "internalName", "portals"], comparison.ItemFields);
    }

    [Fact]
    public void Compare_AnIdThatIsNotThere_OrNowNamesAnotherAmenity_IsReported()
    {
        var wifi = AmenityCatalogMapper.Get(PropertyAmenity.WiFi);
        var tv = AmenityCatalogMapper.Get(PropertyAmenity.TV);
        var body = CatalogOf()
            .Replace($$"""{ "id": {{wifi.OctorateId}}, """, """{ "id": 1, """, StringComparison.Ordinal)
            .Replace($$"""{ "id": {{tv.OctorateId}}, "internalName": "{{tv.OctorateName}}",""", $$"""{ "id": {{tv.OctorateId}}, "internalName": "SWIMMING POOL",""", StringComparison.Ordinal);

        var comparison = AmenityCatalogCheck.Compare("""{ "data": """ + body + " }");

        Assert.NotNull(comparison);
        Assert.Equal(new AmenityCatalogDifference(PropertyAmenity.WiFi, wifi.OctorateId!.Value, wifi.OctorateName, null), Assert.Single(comparison.Missing));
        Assert.Equal(new AmenityCatalogDifference(PropertyAmenity.TV, tv.OctorateId!.Value, tv.OctorateName, "SWIMMING POOL"), Assert.Single(comparison.Renamed));
        Assert.Equal(comparison.Sent - 2, comparison.Matched);
    }

    [Theory]
    [InlineData("")]
    [InlineData("not json")]
    [InlineData("[]")]
    [InlineData("""{ "type": "ApiSecurityException", "message": "No" }""")]
    public void Compare_AnAnswerWithNoCatalog_IsNotACatalog(string body) =>
        Assert.Null(AmenityCatalogCheck.Compare(body));

    [Fact]
    public async Task GetRaw_ACatalogUnderMeta_IsReadWithTheApplicationToken_NotThroughAnOrg()
    {
        var handler = new RecordingHandler();
        var clock = new FixedTimeProvider(new DateTimeOffset(2026, 12, 9, 8, 0, 0, TimeSpan.Zero));
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { ["Octorate:ApiBaseUrl"] = "https://api.octorate.test/connect" })
            .Build();
        var client = new OctorateApiClient(
            new HttpClient(handler),
            new PartnerOnlyTokens(),
            new OctorateRateLimiter(clock),
            new OctorateOrgScope(NullTenantContext.Instance),
            configuration,
            clock,
            NullLogger<OctorateApiClient>.Instance);

        var answer = await client.GetRawAsync("/rest/v1/meta/octorateAmenities", null, CancellationToken.None);

        Assert.Equal((200, "[]", false), (answer.StatusCode, answer.Body, answer.StructureToken));
        var (uri, authorization) = Assert.Single(handler.Requests);
        Assert.Equal("https://api.octorate.test/connect/rest/v1/meta/octorateAmenities", uri.ToString());
        Assert.Equal("Bearer partner-token", authorization);
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<(Uri Uri, string? Authorization)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Requests.Add((request.RequestUri!, request.Headers.Authorization?.ToString()));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]", Encoding.UTF8, "application/json") });
        }
    }

    private sealed class PartnerOnlyTokens : IOctorateTokenService
    {
        public Task<string> GetAccessTokenAsync(Guid orgId, CancellationToken ct) =>
            throw new InvalidOperationException("A catalog is not read with the token of an org.");

        public Task<string> RefreshRejectedTokenAsync(Guid orgId, string rejectedAccessToken, CancellationToken ct) =>
            throw new InvalidOperationException("No token is refused in these tests.");

        public Task SaveTokensAsync(Guid orgId, OctorateTokenResponse tokens, CancellationToken ct) => Task.CompletedTask;

        public Task SaveManagedConsentAsync(Guid orgId, OctorateTokenResponse tokens, CancellationToken ct) => throw new NotSupportedException();

        public Task DisconnectAsync(Guid orgId, CancellationToken ct) => Task.CompletedTask;

        public Task<string> GetPartnerAccessTokenAsync(CancellationToken ct) => Task.FromResult("partner-token");

        public Task<string> RefreshRejectedPartnerTokenAsync(string rejectedAccessToken, CancellationToken ct) =>
            throw new InvalidOperationException("No token is refused in these tests.");
    }
}
