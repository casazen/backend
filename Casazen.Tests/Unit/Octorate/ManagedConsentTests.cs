using System.Net;
using System.Text;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Octorate;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Octorate;

public class ManagedConsentTests
{
    private static readonly Guid Agency = Guid.NewGuid();
    private static readonly Guid OtherAgency = Guid.NewGuid();
    private static readonly Guid Master = Guid.NewGuid();
    private const string Staff = "staff-under-test";
    private const string Code = "OneTimeConsentCodeForTest";
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task FreshGrantReadsOnlyTheKnownAgencyStructuresAndIsSavedAfterAllReads()
    {
        await using var fixture = new Fixture();
        fixture.AddPreparation("101");
        fixture.AddPreparation("202");
        var connection = fixture.AddMapping("303");
        var otherProperty = fixture.AddPreparation("777", OtherAgency);
        // Older inconsistent rows must not extend this agency's verified IDs.
        fixture.Db.OctorateListingMappings.Add(new OctorateListingMapping
        {
            OrgId = Agency,
            ConnectionId = connection.Id,
            PropertyId = otherProperty.Id,
            Status = OctorateMappingStatus.Confirmed,
            OctorateAccommodationId = "777",
        });
        fixture.AddPreparation("888", Agency, OctorateEnvironment.Production);
        await fixture.Db.SaveChangesAsync();

        var state = await fixture.StartAsync();
        Assert.Matches($@"^staff\.{Agency:N}\.[A-Za-z0-9_-]{{43}}$", state);
        var result = await fixture.Service.CompleteAsync(Agency, Staff, Code, state, Ct);

        Assert.Equal(3, result.VerifiedCount);
        Assert.Equal(new[] { "101", "202" }, result.Pending.Select(row => row.AccommodationId).Order(StringComparer.Ordinal));
        Assert.Equal(new[] { "101", "202", "303" }, fixture.Provider.IdsRead.Order(StringComparer.Ordinal));
        Assert.Equal(1, fixture.Provider.Exchanges);
        Assert.Equal(1, fixture.Provider.ConfigurationReads);
        fixture.Tokens.Verify(t => t.SaveManagedConsentAsync(Agency, It.Is<OctorateTokenResponse>(pair =>
            pair.AccessToken == fixture.Provider.Access && pair.RefreshToken == fixture.Provider.Refresh), Ct), Times.Once);
        fixture.Tokens.VerifyNoOtherCalls();
        Assert.DoesNotContain(fixture.Provider.Access, JsonSerializer.Serialize(result));
        Assert.DoesNotContain(fixture.Provider.Refresh, JsonSerializer.Serialize(result));
    }

    [Fact]
    public async Task HostAndStaffStatesCannotBeInterchangedOrReplayedAcrossUsersOrAgencies()
    {
        await using var fixture = new Fixture();
        fixture.AddPreparation("101");
        fixture.AddPreparation("909", OtherAgency);
        await fixture.Db.SaveChangesAsync();
        var hostState = StateFrom(await fixture.HostConnect.StartAsync(Agency, Staff, Ct));
        var state = await fixture.StartAsync();

        await Assert.ThrowsAsync<OctorateOAuthStateInvalidException>(() => fixture.CompleteAsync(hostState));
        await Assert.ThrowsAsync<OctorateOAuthStateInvalidException>(() => fixture.HostConnect.CompleteAsync(Agency, Staff, Code, state, Ct));
        await Assert.ThrowsAsync<OctorateOAuthStateInvalidException>(() => fixture.Service.CompleteAsync(OtherAgency, Staff, Code, state, Ct));
        await Assert.ThrowsAsync<OctorateOAuthStateInvalidException>(() => fixture.Service.CompleteAsync(Agency, "a-different-admin", Code, state, Ct));
        Assert.Equal(0, fixture.Provider.Exchanges);

        await fixture.CompleteAsync(state);
        await Assert.ThrowsAsync<OctorateOAuthStateInvalidException>(() => fixture.CompleteAsync(state));
        Assert.Equal(1, fixture.Provider.Exchanges);
    }

    [Theory]
    [InlineData("ApiSecurityException", "ApiSecurityException")]
    [InlineData("contains personally identifying data", null)]
    public async Task RefusalOnAnExistingMappingPreservesThePriorGrantAndReturnsOnlySafeDiagnostics(string vendorType, string? expectedType)
    {
        await using var fixture = new Fixture();
        fixture.AddPreparation("101");
        var existing = fixture.AddMapping("202");
        fixture.Provider.RefusedId = "202";
        fixture.Provider.ErrorType = vendorType;
        await fixture.Db.SaveChangesAsync();
        var state = await fixture.StartAsync();

        var refusal = await Assert.ThrowsAsync<OctorateManagedConsentRefusedException>(() => fixture.CompleteAsync(state));
        Assert.Equal(403, refusal.OctorateStatusCode);
        Assert.Equal(expectedType, refusal.UpstreamType);
        Assert.Equal("202", refusal.AccommodationId);
        Assert.DoesNotContain(FakeProvider.PrivateErrorBodyDetail, refusal.ToString());
        Assert.DoesNotContain(fixture.Provider.Access, refusal.ToString());
        Assert.DoesNotContain(fixture.Provider.Refresh, refusal.ToString());
        fixture.Tokens.VerifyNoOtherCalls();
        Assert.Equal(OctorateConnectionStatus.Connected, (await fixture.Db.OctorateConnections.AsNoTracking().SingleAsync(x => x.Id == existing.Id)).Status);
        await Assert.ThrowsAsync<OctorateOAuthStateInvalidException>(() => fixture.CompleteAsync(state));
        Assert.Equal(1, fixture.Provider.Exchanges);
    }

    [Theory]
    [InlineData("code")]
    [InlineData("access")]
    [InlineData("refresh")]
    public async Task VendorTypeThatContainsAnExchangeSecretIsWithheld(string part)
    {
        await using var fixture = new Fixture();
        fixture.AddPreparation("101");
        await fixture.Db.SaveChangesAsync();
        var state = await fixture.StartAsync();
        var secret = part switch
        {
            "code" => Code,
            "access" => fixture.Provider.Access,
            _ => fixture.Provider.Refresh,
        };
        fixture.Provider.RefusedId = "101";
        fixture.Provider.ErrorType = "Api" + secret;

        var refusal = await Assert.ThrowsAsync<OctorateManagedConsentRefusedException>(() => fixture.CompleteAsync(state));
        Assert.Null(refusal.UpstreamType);
        Assert.DoesNotContain(secret, refusal.ToString());
        fixture.Tokens.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task MappingsAddedDuringVerificationRequireAnotherConsentBeforeSavingTheGrant()
    {
        await using var fixture = new Fixture();
        fixture.AddPreparation("101");
        await fixture.Db.SaveChangesAsync();
        var state = await fixture.StartAsync();
        fixture.Provider.AfterRead = async () =>
        {
            fixture.AddMapping("303");
            await fixture.Db.SaveChangesAsync();
        };

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() => fixture.CompleteAsync(state));
        Assert.Equal("octorate_managed_consent_unavailable", ex.Code);
        Assert.Equal("101", Assert.Single(fixture.Provider.IdsRead));
        fixture.Tokens.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task RenewingAManagedGrantChecksExistingMappingsEvenWhenNoPreparationIsPending()
    {
        await using var fixture = new Fixture();
        fixture.AddMapping("303");
        await fixture.Db.SaveChangesAsync();
        var state = await fixture.StartAsync();

        var result = await fixture.Service.CompleteAsync(Agency, Staff, Code, state, Ct);
        Assert.Empty(result.Pending);
        Assert.Equal(1, result.VerifiedCount);
        Assert.Equal("303", Assert.Single(fixture.Provider.IdsRead));
        fixture.Tokens.Verify(t => t.SaveManagedConsentAsync(Agency, It.IsAny<OctorateTokenResponse>(), Ct), Times.Once);
    }

    [Fact]
    public async Task WrongPropertyInSuccessResponsePreventsSavingTheGrant()
    {
        await using var fixture = new Fixture();
        fixture.AddPreparation("101");
        fixture.Provider.ReturnedId = "999";
        await fixture.Db.SaveChangesAsync();
        var state = await fixture.StartAsync();

        await Assert.ThrowsAsync<OctorateServerException>(() => fixture.CompleteAsync(state));
        Assert.Equal("101", Assert.Single(fixture.Provider.IdsRead));
        fixture.Tokens.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task WrongProviderEnvironmentStopsBeforeReadingPropertiesOrSavingAGrant()
    {
        await using var fixture = new Fixture();
        fixture.AddPreparation("101");
        fixture.Provider.Environment = "PRODUCTION";
        await fixture.Db.SaveChangesAsync();
        var state = await fixture.StartAsync();

        await Assert.ThrowsAsync<OctorateWrongEnvironmentException>(() => fixture.CompleteAsync(state));
        Assert.Empty(fixture.Provider.IdsRead);
        fixture.Tokens.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StaffCannotStartConsentOnTheMasterOrAnIndependentlyConnectedAgency(bool master)
    {
        await using var fixture = new Fixture();
        var target = master ? Master : Agency;
        fixture.AddPreparation("101", target);
        if (!master)
            fixture.Db.OctorateConnections.Add(new OctorateConnection
            {
                OrgId = target,
                UsesMasterAccount = false,
                Environment = OctorateEnvironment.Test,
                Status = OctorateConnectionStatus.Connected,
            });
        await fixture.Db.SaveChangesAsync();

        var error = await Assert.ThrowsAsync<DomainRuleException>(() => fixture.Service.StartAsync(target, Staff, Ct));
        Assert.Equal("octorate_managed_consent_unavailable", error.Code);
        Assert.Empty(await fixture.Db.OctorateOAuthStates.ToListAsync());
        Assert.Equal(0, fixture.Provider.Exchanges);
        fixture.Tokens.VerifyNoOtherCalls();
    }

    private static string StateFrom(string url) => QueryHelpers.ParseQuery(new Uri(url).Query)["state"].ToString();

    private sealed class Fixture : IAsyncDisposable
    {
        public AppDbContext Db { get; } = new(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
        public FakeProvider Provider { get; } = new();
        public Mock<IOctorateTokenService> Tokens { get; } = new(MockBehavior.Strict);
        public OctorateConnectService HostConnect { get; }
        public OctorateManagedConsentService Service { get; }

        public Fixture()
        {
            var settings = Options.Create(new OctorateOptions
            {
                MasterOrganizationId = Master,
                BillingNetworkName = "example-network",
                ApiBaseUrl = "https://api.example.test",
                RedirectUri = "https://app.example.test/return",
                AuthorizationEndpoint = "https://login.example.test/consent",
                ClientId = "test-client",
                ClientSecret = Guid.NewGuid().ToString("N"),
            });
            var host = Mock.Of<IHostEnvironment>(h => h.EnvironmentName == "Staging");
            var clock = TimeProvider.System;
            var http = new Mock<IHttpClientFactory>();
            http.Setup(f => f.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(Provider, disposeHandler: false));
            var states = new OctorateOAuthStateService(Db, settings, host, clock, NullLogger<OctorateOAuthStateService>.Instance);
            HostConnect = new OctorateConnectService(Db, states, Tokens.Object, Mock.Of<IOctorateApiClient>(MockBehavior.Strict),
                Mock.Of<IOctorateOrgScope>(MockBehavior.Strict), http.Object, settings, host, clock, NullLogger<OctorateConnectService>.Instance);
            Service = new OctorateManagedConsentService(Db, HostConnect, Tokens.Object, http.Object, settings, host, new OctorateRateLimiter(clock));
            Tokens.Setup(t => t.SaveManagedConsentAsync(Agency, It.IsAny<OctorateTokenResponse>(), Ct)).Returns(Task.CompletedTask);
        }

        public async Task<string> StartAsync() => StateFrom(await Service.StartAsync(Agency, Staff, Ct));

        public Task CompleteAsync(string state) => Service.CompleteAsync(Agency, Staff, Code, state, Ct);

        public Property AddPreparation(string id, Guid? orgId = null, OctorateEnvironment environment = OctorateEnvironment.Test)
        {
            var property = AddProperty(orgId ?? Agency);
            Db.OctoratePreparations.Add(new OctoratePreparation
            {
                OrgId = property.OrgId,
                PropertyId = property.Id,
                AccommodationId = id,
                BatchId = Guid.NewGuid(),
                Environment = environment,
                Status = OctoratePreparationStatus.WaitingForLicense,
                ErrorCode = "octorate_auth_failed",
                LastFailedOperation = OctoratePreparationOperation.ReadAccommodation,
                LastUpstreamStatusCode = 403,
            });
            return property;
        }

        public OctorateConnection AddMapping(string id)
        {
            var property = AddProperty(Agency);
            var connection = new OctorateConnection
            {
                OrgId = Agency,
                UsesMasterAccount = true,
                Environment = OctorateEnvironment.Test,
                Status = OctorateConnectionStatus.Connected,
            };
            Db.OctorateConnections.Add(connection);
            Db.OctorateListingMappings.Add(new OctorateListingMapping
            {
                OrgId = Agency,
                PropertyId = property.Id,
                ConnectionId = connection.Id,
                Status = OctorateMappingStatus.Confirmed,
                OctorateAccommodationId = id,
                OctorateProductId = "one-room",
            });
            return connection;
        }

        private Property AddProperty(Guid orgId)
        {
            var property = new Property { OrgId = orgId, Name = "Example flat", OwnerId = "owner", RentalMode = RentalMode.Short, IsActive = true, PublishedOnSite = true };
            Db.Properties.Add(property);
            return property;
        }

        public ValueTask DisposeAsync() => Db.DisposeAsync();
    }

    private sealed class FakeProvider : HttpMessageHandler
    {
        public const string PrivateErrorBodyDetail = "sample confidential supplementary vendor data";
        public string Access { get; } = Guid.NewGuid().ToString("N");
        public string Refresh { get; } = Guid.NewGuid().ToString("N");
        public int Exchanges { get; private set; }
        public int ConfigurationReads { get; private set; }
        public List<string> IdsRead { get; } = [];
        public Func<Task>? AfterRead { get; set; }
        public string? RefusedId { get; set; }
        public string? ErrorType { get; set; }
        public string? ReturnedId { get; set; }
        public string Environment { get; set; } = "SANDBOX";

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var path = request.RequestUri!.AbsolutePath;
            if (path == "/rest/v1/identity/token")
            {
                Assert.Equal(HttpMethod.Post, request.Method);
                var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(cancellationToken));
                Assert.Equal(Code, form["code"].ToString());
                Assert.Equal("code", form["grant_type"].ToString());
                Exchanges++;
                return Json(new { access_token = Access, refresh_token = Refresh, expires_in = 7200 });
            }

            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Contains(request.Headers.Accept, header => header.MediaType == "application/json");
            Assert.Equal("Bearer", request.Headers.Authorization?.Scheme);
            Assert.Equal(Access, request.Headers.Authorization?.Parameter);
            if (path == "/rest/v1/api/configuration")
            {
                ConfigurationReads++;
                return Json(new { environment = Environment });
            }

            const string prefix = "/rest/v1/accommodation/";
            Assert.StartsWith(prefix, path, StringComparison.Ordinal);
            var id = path[prefix.Length..];
            Assert.DoesNotContain('/', id);
            IdsRead.Add(id);
            if (AfterRead is not null)
                await AfterRead();
            return id == RefusedId
                ? Json(new { type = ErrorType, detail = PrivateErrorBodyDetail }, HttpStatusCode.Forbidden)
                : Json(new { id = ReturnedId ?? id, name = "Example flat" });
        }

        private static HttpResponseMessage Json(object body, HttpStatusCode status = HttpStatusCode.OK) =>
            new(status) { Content = new StringContent(JsonSerializer.Serialize(body), Encoding.UTF8, "application/json") };
    }
}
