using System.Net;
using System.Net.Http.Json;
using Casazen.Infrastructure.Services;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class WorkspaceSdiSettingsTests(StaffConsoleFactory factory) : IClassFixture<StaffConsoleFactory>
{
    private const string Api = "/api/admin/workspace-sdi";

    [Fact]
    public async Task IsolatedFromPlatform_WriteOnlyToken_StaleWritesAndUnverifiedActivationRejected()
    {
        using var admin = factory.CreateAuthenticatedClient("auth0|platform-admin", "Admin");
        using var host = factory.CreateAuthenticatedClient("auth0|workspace-owner", "PropertyOwner");
        const string key = "test-opaque-key";
        var update = new WorkspaceSdiUpdate(Guid.Empty, false, false, 50, 50, 16.90m, 12.90m, "", "", .125m, 30, key);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.GetAsync(Api + "/settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.GetAsync(Api + "/issuers")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await host.PutAsJsonAsync(Api + "/settings", update)).StatusCode);
        var saved = await admin.PutAsJsonAsync(Api + "/settings", update);
        saved.EnsureSuccessStatusCode();
        Assert.DoesNotContain(key, await saved.Content.ReadAsStringAsync());
        var setup = (await saved.Content.ReadFromJsonAsync<WorkspaceSdiSettings>())!;
        Assert.True(setup.Sandbox);
        Assert.Equal((12.9m, 20, 18.9m, 50), (setup.SupplierBusinessPrice, setup.SupplierBusinessDocuments,
            setup.SupplierProPrice, setup.SupplierProDocuments));
        var invalid = update with { Version = setup.Version, Token = null, SupplierBusinessPriceId = "price_same", SupplierProPriceId = "price_same" };
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await admin.PutAsJsonAsync(Api + "/settings", invalid)).StatusCode);
        Assert.True(setup.HasToken);
        Assert.NotNull(setup.TokenSetAt);
        Assert.NotNull(setup.UpdatedAt);
        Assert.False(setup.Checked);
        Assert.False(setup.Enabled);
        Assert.Equal(0, setup.ActiveIssuers);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync(Api + "/settings", update)).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity,
            (await admin.PutAsJsonAsync(Api + "/settings", update with { Enabled = true, Version = setup.Version, Token = null })).StatusCode);
        var platform = await admin.GetFromJsonAsync<PlatformSetup>("/api/admin/platform-issuance/settings");
        Assert.False(platform!.HasToken);
        var clear = await admin.PutAsJsonAsync(Api + "/settings", update with { Version = setup.Version, Token = null, ClearToken = true });
        clear.EnsureSuccessStatusCode();
        var cleared = (await clear.Content.ReadFromJsonAsync<WorkspaceSdiSettings>())!;
        Assert.False(cleared.HasToken);
        Assert.Null(cleared.TokenSetAt);
    }
}
