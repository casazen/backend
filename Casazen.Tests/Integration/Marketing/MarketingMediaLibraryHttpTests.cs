using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class MarketingMediaLibraryFactory : CasazenWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:CrmMarketing"] = "true",
            ["Features:MarketingContentStudio"] = "true",
            ["Features:MarketingMediaLibrary"] = "true",
            ["Features:MarketingAllHomes"] = "true",
        }));
    }
}

public class MarketingMediaLibraryHttpTests(MarketingMediaLibraryFactory factory, MarketingContentStudioFactory libraryOff)
    : IClassFixture<MarketingMediaLibraryFactory>, IClassFixture<MarketingContentStudioFactory>
{
    private static readonly byte[] PngBytes = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    private static MultipartFormDataContent Form(byte[] content, string kind)
    {
        var form = new MultipartFormDataContent();
        var file = new ByteArrayContent(content);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "file", "grafica.png");
        form.Add(new StringContent(kind), "kind");
        form.Add(new StringContent("Sconto autunno"), "title");
        return form;
    }

    [Fact]
    public async Task TheLibraryIsHiddenWhileItsFlagIsOff()
    {
        var (owner, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(libraryOff);
        using var client = libraryOff.CreateAuthenticatedClient(owner, roles: "PropertyOwner");

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/campaigns/studio/library")).StatusCode);
        using var form = Form(PngBytes, "promo");
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsync("/api/campaigns/studio/library", form)).StatusCode);
    }

    [Fact]
    public async Task HostUploadsAGraphicReadsItBackAndAnotherOrgCannotSeeIt()
    {
        var (owner, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var (stranger, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        using var other = factory.CreateAuthenticatedClient(stranger, roles: "PropertyOwner");

        using var form = Form(PngBytes, "promo");
        var upload = await client.PostAsync("/api/campaigns/studio/library", form);
        upload.EnsureSuccessStatusCode();
        var item = await upload.Content.ReadFromJsonAsync<JsonElement>();
        var url = item.GetProperty("url").GetString()!;
        Assert.Equal("promo", item.GetProperty("kind").GetString());

        var list = await client.GetFromJsonAsync<JsonElement>("/api/campaigns/studio/library");
        Assert.Equal(url, Assert.Single(list.GetProperty("items").EnumerateArray()).GetProperty("url").GetString());
        Assert.StartsWith("#", list.GetProperty("brandColor").GetString());

        var image = await client.GetAsync($"/api/campaigns/studio/library/image?url={Uri.EscapeDataString(url)}");
        Assert.Equal(HttpStatusCode.OK, image.StatusCode);
        Assert.Equal("image/png", image.Content.Headers.ContentType?.MediaType);
        Assert.Equal(PngBytes.Length, (await image.Content.ReadAsByteArrayAsync()).Length);

        Assert.Empty((await other.GetFromJsonAsync<JsonElement>("/api/campaigns/studio/library")).GetProperty("items").EnumerateArray());
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/campaigns/studio/library/image?url={Uri.EscapeDataString(url)}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"/api/campaigns/studio/library/{item.GetProperty("id").GetGuid()}")).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/campaigns/studio/library/{item.GetProperty("id").GetGuid()}")).StatusCode);
        Assert.Empty((await client.GetFromJsonAsync<JsonElement>("/api/campaigns/studio/library")).GetProperty("items").EnumerateArray());
    }

    [Fact]
    public async Task AFileThatIsNotAnImage_IsRefusedWithItsCode()
    {
        var (owner, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");

        using var form = Form("<svg onload=alert(1)>"u8.ToArray(), "upload");
        var response = await client.PostAsync("/api/campaigns/studio/library", form);

        Assert.Equal(HttpStatusCode.UnprocessableEntity, response.StatusCode);
        Assert.Contains("marketing_media_file_invalid", await response.Content.ReadAsStringAsync());
    }
}
