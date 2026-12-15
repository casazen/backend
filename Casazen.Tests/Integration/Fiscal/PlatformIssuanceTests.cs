using System.Net;
using System.Net.Http.Json;
using Casazen.Infrastructure.Services;
using Xunit;

namespace Casazen.Tests.Integration;

public class PlatformIssuanceTests(StaffConsoleFactory factory) : IClassFixture<StaffConsoleFactory>
{
    private const string Api = "/api/admin/platform-issuance";

    [Fact]
    public async Task AdminFlow_NoProvider_AllowsPreviewAndSavingButNeverIssues()
    {
        using var admin = factory.CreateAuthenticatedClient("auth0|platform-admin", "Admin");
        using var owner = factory.CreateAuthenticatedClient("auth0|workspace-owner", "PropertyOwner");
        var org = await factory.SeedOrgForOwnerAsync("invoice-draft-owner");
        var setup = await admin.GetFromJsonAsync<PlatformSetup>(Api + "/settings");
        Assert.True(setup!.Sandbox);
        Assert.False(setup.HasToken);
        var settings = setup.Settings with
        {
            LegalName = "TEST CasaZen",
            VatNumber = "01234567897",
            Regime = "RF01",
            Street = "Via Roma",
            City = "Roma",
            Province = "RM",
            Postal = "00100",
        };
        var update = new PlatformSettingsUpdate(settings);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PutAsJsonAsync(Api + "/settings", update)).StatusCode);
        (await admin.PutAsJsonAsync(Api + "/settings", update)).EnsureSuccessStatusCode();
        var initial = await admin.GetFromJsonAsync<PlatformDraftView>($"{Api}/draft?orgId={org.Id}");
        var draft = initial!.Draft with
        {
            Recipient = new("TEST Buyer", "IT09876543217", "", "Via Test", "1", "00100", "Roma", "RM", "IT", "ABC1234", ""),
            Lines = [new("Servizio CasaZen", 1, 100, 22, "")],
        };
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PutAsJsonAsync(Api + "/draft", draft)).StatusCode);
        var response = await admin.PutAsJsonAsync(Api + "/draft", draft);
        response.EnsureSuccessStatusCode();
        var saved = await response.Content.ReadFromJsonAsync<PlatformDraftView>();
        Assert.False(saved!.CanIssue);
        Assert.Contains("channel_unavailable", saved.Errors);
        Assert.NotNull(saved.PreviewXml);
        Assert.Equal(122, saved.Total);
        Assert.Null(saved.FiscalNumber);
        var reloaded = await admin.GetFromJsonAsync<PlatformDraftView>($"{Api}/draft?id={draft.Id}");
        Assert.Equal(saved.Draft.Version, reloaded!.Draft.Version);
        Assert.Equal(saved.PreviewHash, reloaded.PreviewHash);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PutAsJsonAsync(Api + "/draft", draft)).StatusCode);
        var confirmation = new PlatformIssue(draft.Id, saved.Draft.Version, saved.PreviewHash!, true);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PostAsJsonAsync(Api + "/issue", confirmation)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(Api + "/issue", confirmation)).StatusCode);
        var storage = $"{Api}/{draft.Id}/storage";
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.GetAsync(storage)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PostAsJsonAsync(storage, new { confirm = true })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PostAsJsonAsync(storage + "/refresh", new { })).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await admin.PostAsJsonAsync(storage, new { confirm = true })).StatusCode);
    }
}
