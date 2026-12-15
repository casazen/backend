using System.Collections.Concurrent;
using System.Net;
using System.Net.Http.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Octorate;
using Casazen.Tests.Integration.Postgres;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.WebUtilities;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class PropertyGrantConnectorFactory : CasazenWebApplicationFactory
{
    public Func<string, CancellationToken, Task<HttpResponseMessage>> OnRefresh { get; set; }
        = (_, _) => throw new InvalidOperationException("Unexpected refresh in property grant test.");

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, configuration) => configuration.AddInMemoryCollection(
            new Dictionary<string, string?>
            {
                ["Features:OctorateConnector"] = "true",
                ["Octorate:ApiBaseUrl"] = "https://provider.example.test/connect",
                ["Octorate:AuthorizationEndpoint"] = "https://provider.example.test/consent",
                ["Octorate:RedirectUri"] = "https://casazen.example.test/app/short-rent/integrations/octorate",
                ["Octorate:ClientId"] = "property-test-client",
                ["Octorate:ClientSecret"] = "test-only",
            }));
        builder.ConfigureServices(services => services.AddHttpClient(OctorateTokenService.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new RefreshHandler(this)));
    }

    private sealed class RefreshHandler(PropertyGrantConnectorFactory factory) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Post, request.Method);
            Assert.Equal("https://provider.example.test/connect/rest/v1/identity/refresh", request.RequestUri?.AbsoluteUri);
            Assert.Equal("application/x-www-form-urlencoded", request.Content?.Headers.ContentType?.MediaType);
            var form = QueryHelpers.ParseQuery(await request.Content!.ReadAsStringAsync(ct));
            Assert.Equal(3, form.Count);
            Assert.Equal("property-test-client", form["client_id"].ToString());
            Assert.Equal("test-only", form["client_secret"].ToString());
            return await factory.OnRefresh(form["refresh_token"].ToString(), ct);
        }
    }
}

public sealed class OctoratePropertyGrantTests(PropertyGrantConnectorFactory factory) : IClassFixture<PropertyGrantConnectorFactory>
{
    [Fact]
    public async Task ReusesAccessAndSavesAnOptionalRenewedGrantOnlyOnItsOwnPreparation()
    {
        var first = await SeedAsync("replace", "initial-grant");
        var second = await SeedAsync("other", "other-grant");
        var submitted = new List<string>();
        factory.OnRefresh = (refresh, _) =>
        {
            submitted.Add(refresh);
            return Task.FromResult(refresh switch
            {
                "initial-grant" => Success(new { access_token = "first-access", refresh_token = "new-grant", expires_in = 7200 }),
                "new-grant" => Success(new { access_token = "second-access", expires_in = 7200 }),
                _ => throw new InvalidOperationException("Wrong property credential"),
            });
        };

        Assert.Equal("first-access", await ReadAsync(first.OrgId, first.Id));
        Assert.Equal("first-access", await ReadAsync(first.OrgId, first.Id));
        Assert.Equal("second-access", await ReadAsync(first.OrgId, first.Id, "first-access"));
        Assert.Equal("second-access", await ReadAsync(first.OrgId, first.Id, "first-access"));
        Assert.Equal(new[] { "initial-grant", "new-grant" }, submitted);
        var saved = await LoadAsync(first.Id);
        Assert.Equal("new-grant", saved.EncryptedRefreshToken);
        Assert.Equal("second-access", saved.EncryptedAccessToken);
        Assert.True(saved.TokenExpiresAt > DateTime.UtcNow);
        var untouched = await LoadAsync(second.Id);
        Assert.Equal("other-grant", untouched.EncryptedRefreshToken);
        Assert.Null(untouched.EncryptedAccessToken);

        await using var expire = factory.Services.CreateAsyncScope();
        var db = expire.ServiceProvider.GetRequiredService<AppDbContext>();
        var expiring = await db.OctoratePreparations.SingleAsync(p => p.Id == first.Id);
        expiring.TokenExpiresAt = DateTime.UtcNow.AddSeconds(5);
        await db.SaveChangesAsync();
        Assert.Equal("second-access", await ReadAsync(first.OrgId, first.Id));
        Assert.Equal(new[] { "initial-grant", "new-grant", "new-grant" }, submitted);
    }

    [Fact]
    public async Task WrongTenantAndEnvironmentNeverUseAStoredCredentialAndARefusalPreservesIt()
    {
        var own = await SeedAsync("refused", "refused-grant");
        var other = await SeedAsync("foreign", "foreign-grant");
        var wrongEnvironment = await SeedAsync("refused", "prod-grant", OctorateEnvironment.Production);
        var submitted = new List<string>();
        factory.OnRefresh = (refresh, _) =>
        {
            submitted.Add(refresh);
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.Forbidden)
            {
                Content = JsonContent.Create(new { type = "ApiSecurityException", suggestion = "errRefreshTokenInvalid" }),
            });
        };
        await Assert.ThrowsAsync<OctorateAuthException>(() => ReadAsync(own.OrgId, other.Id));
        await Assert.ThrowsAsync<OctorateAuthException>(() => ReadAsync(own.OrgId, wrongEnvironment.Id));
        Assert.Empty(submitted);
        var refusal = await Assert.ThrowsAsync<OctorateAuthException>(() => ReadAsync(own.OrgId, own.Id));
        Assert.Equal(403, refusal.OctorateStatusCode);
        Assert.True(refusal.FromPropertyRefresh);
        Assert.Equal(new[] { "refused-grant" }, submitted);
        var saved = await LoadAsync(own.Id);
        Assert.Equal("refused-grant", saved.EncryptedRefreshToken);
        Assert.Null(saved.EncryptedAccessToken);
    }

    [PostgresFact]
    public async Task IndependentWorkersShareOneExchangeForTheSameProperty()
    {
        var row = await SeedAsync("parallel", "parallel-grant");
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exchanges = new ConcurrentQueue<string>();
        factory.OnRefresh = async (refresh, ct) =>
        {
            exchanges.Enqueue(refresh);
            entered.TrySetResult();
            await release.Task.WaitAsync(ct);
            return Success(new { access_token = "shared-access", expires_in = 7200 });
        };
        var first = ReadAsync(row.OrgId, row.Id);
        await entered.Task.WaitAsync(TimeSpan.FromSeconds(30));
        var second = ReadAsync(row.OrgId, row.Id);
        release.SetResult();
        Assert.Equal(new[] { "shared-access", "shared-access" }, await Task.WhenAll(first, second));
        Assert.Equal(new[] { "parallel-grant" }, exchanges.ToArray());
    }

    private async Task<string> ReadAsync(Guid orgId, Guid rowId, string? rejected = null)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        var grants = scope.ServiceProvider.GetRequiredService<OctoratePropertyGrantService>();
        return rejected is null ? await grants.GetAsync(orgId, rowId, default)
            : await grants.RefreshRejectedAsync(orgId, rowId, rejected, default);
    }

    private async Task<OctoratePreparation> SeedAsync(string owner, string refresh, OctorateEnvironment environment = OctorateEnvironment.Test)
    {
        var property = await factory.SeedPropertyAsync("auth0|grant-" + owner);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var row = new OctoratePreparation
        {
            OrgId = property.OrgId,
            PropertyId = property.Id,
            BatchId = Guid.NewGuid(),
            AccommodationId = Guid.NewGuid().ToString("N"),
            Environment = environment,
            Status = OctoratePreparationStatus.WaitingForLicense,
            EncryptedRefreshToken = refresh,
            UpdatedAt = DateTime.UtcNow,
        };
        db.OctoratePreparations.Add(row);
        await db.SaveChangesAsync();
        return row;
    }

    private async Task<OctoratePreparation> LoadAsync(Guid rowId)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        return await scope.ServiceProvider.GetRequiredService<AppDbContext>().OctoratePreparations.AsNoTracking().SingleAsync(p => p.Id == rowId);
    }

    private static HttpResponseMessage Success(object tokens) =>
        new(HttpStatusCode.OK) { Content = JsonContent.Create(tokens) };
}
