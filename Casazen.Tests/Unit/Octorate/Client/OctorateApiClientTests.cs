using System.Net;
using System.Text;
using Casazen.Core.Entities;
using Casazen.Core.Multitenancy;
using Casazen.Core.Octorate;
using Casazen.Core.Services;
using Casazen.Infrastructure.Octorate;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Casazen.Tests.Unit.Octorate;

/// <summary>
/// The proofs of the Octorate client (E02/F01/US01/T02): every call acts for the org of <see cref="IOctorateOrgScope"/>, with that org's
/// token and bucket and never another's, and no call is made for no org (ADR-023-R4, R15); the rate limit is per org (ADR-023-R8, R14).
/// The HTTP answer is a stub: what is proven is which token and which bucket a call uses, not Octorate.
/// </summary>
public class OctorateApiClientTests
{
    private static readonly Guid OrgA = Guid.Parse("0f5b8f0e-1a7e-4c55-9c38-3b0a2f6c1a01");
    private static readonly Guid OrgB = Guid.Parse("7d2c4e91-58b3-4f0a-a6e2-9c1d0b3e4f02");

    [Fact]
    public async Task UnpublishedRoomCheck_RequiresItsPropertyGrantBeforeSendingAnything()
    {
        var h = new Harness();
        var room = new OctorateRoomCreate { Name = "Apartment", RateNames = new Dictionary<string, string>() };
        using (h.Scope.UsePreparation(OrgA, "101"))
        {
            await Assert.ThrowsAsync<OctorateAuthException>(() => h.Client.CreateUnpublishedRoomForVerificationAsync("102", room, default));
            var missingGrant = await h.Client.CreateUnpublishedRoomForVerificationAsync("101", room, default);
            Assert.Null(missingGrant.StatusCode);
            Assert.Equal(OctorateAuthException.NotConnectedCode, missingGrant.Message);
        }
        Assert.Empty(h.Handler.Addresses);
        Assert.Empty(h.Tokens.RequestedOrgs);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("""{"data":null}""")]
    [InlineData("""[{"id":"100"},{}]""")]
    public async Task GetRooms_DoesNotTreatAnUnrecognizedInventoryAsAnEmptyOrCompleteList(string body)
    {
        var h = new Harness();
        h.Handler.Body = body;
        using (h.Scope.Use(OrgA))
            await Assert.ThrowsAsync<OctorateServerException>(() => h.Client.GetRoomsAsync("100", CancellationToken.None));
    }

    [Fact]
    public async Task OctorateClient_OrgScope_NeverUsesAnotherOrgsToken_Test()
    {
        var h = new Harness();

        using (h.Scope.Use(OrgA))
            await h.Client.GetConfigurationAsync(CancellationToken.None);
        using (h.Scope.Use(OrgB))
            await h.Client.GetPropertyAsync("4711", CancellationToken.None);

        Assert.Equal(new[] { OrgA, OrgB }, h.Tokens.RequestedOrgs);
        Assert.Equal(new[] { "Bearer " + FakeTokens.TokenOf(OrgA), "Bearer " + FakeTokens.TokenOf(OrgB) }, h.Handler.Authorizations);
        Assert.Equal(OctorateRateLimiter.RequestsPerMinute - 1, h.Limiter.AvailableCalls(OrgA));
        Assert.Equal(OctorateRateLimiter.RequestsPerMinute - 1, h.Limiter.AvailableCalls(OrgB));

        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Client.GetConfigurationAsync(CancellationToken.None));
        Assert.Equal(2, h.Tokens.RequestedOrgs.Count);
        Assert.Equal(2, h.Handler.Authorizations.Count);

        var requestScope = new OctorateOrgScope(new RequestTenant(OrgA));
        Assert.Equal(OrgA, requestScope.OrgId);
        Assert.Throws<InvalidOperationException>(() => requestScope.Use(OrgB));
        using (requestScope.Use(OrgA))
            Assert.Equal(OrgA, requestScope.OrgId);
    }

    [Fact]
    public async Task OctorateConnector_RateLimit_EnforcedPerOrg_Test()
    {
        var h = new Harness();

        using (h.Scope.Use(OrgA))
        {
            for (var i = 0; i < OctorateRateLimiter.RequestsPerMinute; i++)
                await h.Client.GetConfigurationAsync(CancellationToken.None);

            // The 101st call of the minute is refused by CasaZen itself: it never reaches Octorate.
            var refused = await Assert.ThrowsAsync<OctorateRateLimitException>(
                () => h.Client.GetConfigurationAsync(CancellationToken.None));
            Assert.Null(refused.OctorateStatusCode);
            Assert.Equal("octorate_rate_limited", refused.Code);
        }

        Assert.Equal(OctorateRateLimiter.RequestsPerMinute, h.Handler.Authorizations.Count);

        using (h.Scope.Use(OrgB))
            await h.Client.GetConfigurationAsync(CancellationToken.None);

        Assert.Equal(OctorateRateLimiter.RequestsPerMinute + 1, h.Handler.Authorizations.Count);
        Assert.Equal(0, h.Limiter.AvailableCalls(OrgA));
        Assert.Equal(OctorateRateLimiter.RequestsPerMinute - 1, h.Limiter.AvailableCalls(OrgB));
    }

    [Fact]
    public async Task OctorateCheckIn_PayloadHasNoDocumentImage_Test()
    {
        var dataTypes = new[] { typeof(string), typeof(int), typeof(bool), typeof(bool?), typeof(decimal?), typeof(DateOnly?) };
        Assert.All(typeof(OctorateCheckInGuestUpsert).GetProperties(), property =>
        {
            Assert.Contains(property.PropertyType, dataTypes);
            Assert.DoesNotMatch("(?i)image|photo|picture|scan|file|stream|byte|base64", property.Name);
        });

        var photos = new DocumentImage
        {
            FrontImageUrl = "https://storage.test/documents/front-0001.jpg",
            BackImageUrl = "https://storage.test/documents/back-0001.jpg",
        };
        var guest = new StayGuest
        {
            Position = 0,
            Type = StayGuestType.SingleGuest,
            FirstName = "Ospite",
            LastName = "Di Prova",
            Gender = Gender.Male,
            DateOfBirth = new DateTime(1980, 7, 1, 0, 0, 0, DateTimeKind.Utc),
            BornInItaly = true,
            BirthComuneName = "Como",
            CitizenshipCode = OctorateCheckInMapper.ItalyStateCode,
            CitizenshipName = "ITALIA",
            ResidenceInItaly = true,
            ResidenceComuneName = "Como",
            DocumentType = GuestDocumentType.Passport,
            DocumentNumber = "YA0000001",
            DocumentIssuePlaceName = "Como",
            DocumentExpiresOn = new DateOnly(2031, 3, 1),
        };
        var upsert = OctorateCheckInMapper.Map(guest, new DateOnly(2026, 11, 20), new DateOnly(2026, 11, 23), draft: false, null, null);
        var h = new Harness();

        using (h.Scope.Use(OrgA))
            await h.Client.UpsertCheckInGuestsAsync("4711", "7001", [upsert], CancellationToken.None);

        var body = Assert.Single(h.Handler.Bodies);
        Assert.Equal("https://api.octorate.test/connect/rest/v2/checkin/4711/7001/guest", Assert.Single(h.Handler.Addresses).ToString());
        Assert.Contains("\"documentCode\":\"YA0000001\"", body, StringComparison.Ordinal);
        Assert.Contains("\"documentType\":\"PASOR\"", body, StringComparison.Ordinal);

        Assert.Contains("\"birthDate\":\"1980-07-01\"", body, StringComparison.Ordinal);
        Assert.Contains("\"documentExpire\":\"2031-03-01T00:00:00\"", body, StringComparison.Ordinal);

        Assert.DoesNotContain(photos.FrontImageUrl, body, StringComparison.Ordinal);
        Assert.DoesNotContain(photos.BackImageUrl!, body, StringComparison.Ordinal);
        Assert.DoesNotMatch("(?i)image|photo|base64|data:", body);
    }

    [Fact]
    public async Task OctorateClient_PoliceAccount_IsAskedForByNameAndTheCardKeepsItsAddress_Test()
    {
        var h = new Harness();
        h.Handler.Body = """{"id":"4711","policeAccount":{"codice":"TEST","wsCode":"TEST","valid":true,"autorun":true,"lastCron":"2026-11-05T22:00:00Z"}}""";

        OctoratePoliceAccount account;
        using (h.Scope.Use(OrgA))
        {
            account = await h.Client.GetPoliceAccountAsync("4711", CancellationToken.None);
            await h.Client.GetPropertyAsync("4711", CancellationToken.None);
        }

        Assert.Equal(
            new[]
            {
                "https://api.octorate.test/connect/rest/v1/accommodation/4711?fields=policeAccount",
                "https://api.octorate.test/connect/rest/v1/accommodation/4711",
            },
            h.Handler.Addresses.Select(address => address.AbsoluteUri).ToArray());
        Assert.Equal<(bool?, bool?)>((true, true), (account.Valid, account.Autorun));
        Assert.Equal<DateTime?>(new DateTime(2026, 11, 5, 22, 0, 0, DateTimeKind.Utc), account.LastCron);
    }

    /// <summary>
    /// Proof (trust, E10/F01/US03/T01, AC-NF107-3): what only means «CasaZen cannot tell» is never an exception and never a verdict. The account is
    /// read as <c>Readable</c> with <c>valid</c> true or false; the field absent (an accommodation created through the API has none), without
    /// <c>valid</c>, a read Octorate refused and an accommodation it does not know are <c>Readable</c> false. A failure worth a retry keeps its typed
    /// error, so a caller never takes it for a verdict.
    /// </summary>
    [Theory]
    [InlineData("""{"id":"4711","policeAccount":{"codice":"TEST","valid":true,"autorun":false,"lastCron":"2026-11-05T22:00:00Z"}}""", HttpStatusCode.OK, true, true)]
    [InlineData("""{"id":"4711","policeAccount":{"valid":false,"autorun":true}}""", HttpStatusCode.OK, true, false)]
    [InlineData("""{"id":"4711","name":"Casa creata via API"}""", HttpStatusCode.OK, false, null)]
    [InlineData("""{"id":"4711","policeAccount":{"autorun":true,"lastCron":"2026-11-05T22:00:00Z"}}""", HttpStatusCode.OK, false, null)]
    [InlineData("""{"type":"ApiResourceNotFound"}""", HttpStatusCode.NotFound, false, null)]
    [InlineData("""{"type":"ApiSecurityException"}""", HttpStatusCode.Forbidden, false, null)]
    public async Task OctorateClient_PoliceAccountStatus_ReadsValid_AndCannotTellIsNeverAVerdict_Test(
        string body,
        HttpStatusCode status,
        bool readable,
        bool? valid)
    {
        var h = new Harness();
        h.Handler.Body = body;
        h.Handler.StatusCode = status;

        OctoratePoliceAccountStatus account;
        using (h.Scope.Use(OrgA))
            account = await h.Client.GetPoliceAccountStatusAsync("4711", CancellationToken.None);

        Assert.Equal(readable, account.Readable);
        Assert.Equal(valid, account.Valid);
        if (!readable)
        {
            Assert.Null(account.Autorun);
            Assert.Null(account.LastCron);
        }

        Assert.Equal(
            "https://api.octorate.test/connect/rest/v1/accommodation/4711?fields=policeAccount",
            Assert.Single(h.Handler.Addresses).AbsoluteUri);
    }

    [Fact]
    public async Task OctorateClient_PoliceAccountStatus_KeepsTheMembersOfAReadableAccount_AndRetryableFailuresKeepTheirTypedError_Test()
    {
        var h = new Harness();
        h.Handler.Body = """{"id":"4711","policeAccount":{"codice":"TEST","wsCode":"TEST","valid":true,"autorun":false,"lastCron":"2026-11-05T22:00:00Z"}}""";

        using (h.Scope.Use(OrgA))
        {
            var readable = await h.Client.GetPoliceAccountStatusAsync("4711", CancellationToken.None);
            Assert.Equal(new OctoratePoliceAccountStatus(true, true, false, new DateTime(2026, 11, 5, 22, 0, 0, DateTimeKind.Utc)), readable);

            h.Handler.StatusCode = HttpStatusCode.InternalServerError;
            h.Handler.Body = """{"message":"boom"}""";
            await Assert.ThrowsAsync<OctorateServerException>(() => h.Client.GetPoliceAccountStatusAsync("4711", CancellationToken.None));
        }

        await Assert.ThrowsAsync<InvalidOperationException>(() => h.Client.GetPoliceAccountStatusAsync("4711", CancellationToken.None));
    }

    [Theory]
    [InlineData(HttpStatusCode.Forbidden, """{"message":"The system has detected an attempt to access an unauthorized resource.","nested":[],"type":"ApiSecurityException"}""", true)]
    [InlineData(HttpStatusCode.Unauthorized, """{"type":"ApiSecurityException"}""", false)]
    [InlineData(HttpStatusCode.Forbidden, "<html><body>HTTP Status 403 - Forbidden</body></html>", false)]
    public async Task OctorateClient_ARefusalOfOneAccommodationToATokenOctorateTakes_IsTheAccommodationsOwn_Test(
        HttpStatusCode status,
        string body,
        bool resourceRefused)
    {
        var h = new Harness();
        h.Handler.StatusCode = status;
        h.Handler.Body = body;

        OctorateAuthException refused;
        using (h.Scope.Use(OrgA))
        {
            refused = await Assert.ThrowsAsync<OctorateAuthException>(
                () => h.Client.GetCalendarAsync("520897", ["970168"], new DateOnly(2026, 12, 8), new DateOnly(2027, 12, 8), CancellationToken.None));
        }

        Assert.Equal(resourceRefused, refused.IsResourceRefused);
        Assert.Equal(OctorateAuthException.RefusedCode, refused.Code);
        Assert.Equal(resourceRefused, !OctorateOrgFailure.StopsTheOrg(refused));
    }

    [Theory]
    [InlineData(OctorateWrongEnvironmentException.OctorateErrorType, typeof(OctorateWrongEnvironmentException))]
    [InlineData(OctorateRateLimitException.QuotaErrorType, typeof(OctorateRateLimitException))]
    public async Task OctorateClient_AWrongEnvironmentOrASpentQuota_StopsTheOrg_WhateverTheResource_Test(string type, Type expected)
    {
        var h = new Harness();
        h.Handler.StatusCode = HttpStatusCode.Forbidden;
        h.Handler.Body = $$"""{"type":"{{type}}"}""";

        Exception error;
        using (h.Scope.Use(OrgA))
        {
            error = await Assert.ThrowsAnyAsync<OctorateException>(
                () => h.Client.GetCalendarAsync("520897", ["970168"], new DateOnly(2026, 12, 8), new DateOnly(2027, 12, 8), CancellationToken.None));
        }

        Assert.IsType(expected, error);
        Assert.True(OctorateOrgFailure.StopsTheOrg(error));
    }

    [Fact]
    public void OctorateClient_TheRefusalOfATokenRefresh_IsNeverTheRefusalOfOneResource_Test()
    {
        var refused = Assert.IsType<OctorateAuthException>(
            OctorateApiClient.ErrorOf(403, "ApiSecurityException", """{"type":"ApiSecurityException","suggestion":"errOtherReason"}"""));

        Assert.False(refused.IsResourceRefused);
        Assert.True(OctorateOrgFailure.StopsTheOrg(refused));
        Assert.True(OctorateOrgFailure.StopsTheOrg(OctorateAuthException.NotConnected()));
        Assert.False(OctorateOrgFailure.StopsTheOrg(new OctorateServerException(500)));
    }

    private sealed class Harness
    {
        public Harness()
        {
            var clock = new FixedTimeProvider(new DateTimeOffset(2026, 11, 5, 10, 0, 0, TimeSpan.Zero));
            var configuration = new ConfigurationBuilder()
                .AddInMemoryCollection(new Dictionary<string, string?> { ["Octorate:ApiBaseUrl"] = "https://api.octorate.test/connect" })
                .Build();
            Limiter = new OctorateRateLimiter(clock);
            Scope = new OctorateOrgScope(NullTenantContext.Instance);
            Client = new OctorateApiClient(
                new HttpClient(Handler),
                Tokens,
                Limiter,
                Scope,
                configuration,
                clock,
                NullLogger<OctorateApiClient>.Instance);
        }

        public FakeTokens Tokens { get; } = new();

        public RecordingHandler Handler { get; } = new();

        public OctorateRateLimiter Limiter { get; }

        public OctorateOrgScope Scope { get; }

        public OctorateApiClient Client { get; }
    }

    private sealed class FakeTokens : IOctorateTokenService
    {
        public List<Guid> RequestedOrgs { get; } = [];

        public static string TokenOf(Guid orgId) => "token-" + orgId.ToString("N");

        public Task<string> GetAccessTokenAsync(Guid orgId, CancellationToken ct)
        {
            RequestedOrgs.Add(orgId);
            return Task.FromResult(TokenOf(orgId));
        }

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

    private sealed class RecordingHandler : HttpMessageHandler
    {
        public List<string> Authorizations { get; } = [];

        public List<string> Bodies { get; } = [];

        public List<Uri> Addresses { get; } = [];

        public string Body { get; set; } = """{"id":"4711","name":"Casa Prova","environment":"SANDBOX","quotaLimit":180,"quotaStatus":57}""";

        public HttpStatusCode StatusCode { get; set; } = HttpStatusCode.OK;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Authorizations.Add(request.Headers.Authorization?.ToString() ?? "(none)");
            Addresses.Add(request.RequestUri!);
            if (request.Content is not null)
                Bodies.Add(await request.Content.ReadAsStringAsync(cancellationToken));
            return new HttpResponseMessage(StatusCode)
            {
                Content = new StringContent(Body, Encoding.UTF8, "application/json"),
            };
        }
    }

    private sealed class RequestTenant(Guid orgId) : ITenantContext
    {
        public Guid? OrgId { get; } = orgId;

        public bool FilterEnabled => true;
    }
}
