using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.GuestPortal;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Services;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public class GuestGuideMediaIntegrationTests(GuestPortalEnabledFactory factory) : IClassFixture<GuestPortalEnabledFactory>
{
    [PostgresFact]
    public async Task Publish_GuideFilesFollowTheirSectionAndSurviveLegacyTextSaves()
    {
        var (ownerId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        using var scope = factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var property = HostScopeScenario.NewProperty(orgId, ownerId, "Casa guida");
        var token = Guid.NewGuid().ToString("N");
        db.Properties.Add(property);
        db.PropertyWelcomeLinks.Add(new PropertyWelcomeLink { OrgId = orgId, PropertyId = property.Id, Token = token });
        await db.SaveChangesAsync();

        using var host = factory.CreateAuthenticatedClient(ownerId, roles: "PropertyOwner");
        using var guest = factory.CreateClient();
        var path = $"/api/properties/{property.Id}/guest-house-guide";
        var welcome = $"/api/public/welcome/{token}/guide";
        var before = (await host.GetFromJsonAsync<GuestHouseGuide>(path))!;
        var section = new GuestGuideSection(Guid.NewGuid(), "Piastre elettriche", null);
        var video = new GuestGuideMedia(Guid.NewGuid(), section.Id.ToString(), "Piastre.mp4", "video/mp4");
        var wifi = new GuestGuideMedia(Guid.NewGuid(), "wifi", "Rete.png", "image/png");
        var submitted = before with
        {
            Arrival = "Prima dopo",
            Content = new([section], [video, wifi])
            {
                Layout = new()
                {
                    ["arrival"] = [new("paragraph", [new(Size: 6, Style: 1), new(Src: "https://media.example.com/porta.png", Kind: "image"), new(Size: 4)])],
                    [section.Id.ToString()] = [new("paragraph", [new(File: video.Id)])],
                    ["wifi"] = [new("paragraph", [new(File: wifi.Id), new(Src: "https://media.example.com/wifi.mp4", Kind: "video")])],
                },
            },
        };
        byte[] mp4 = [0, 0, 0, 20, 102, 116, 121, 112, 105, 115, 111, 109, 0, 0, 0, 0, 109, 112, 52, 49];
        var png = Convert.FromBase64String("iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mP8/x8AAwMCAO+/l9kAAAAASUVORK5CYII=");

        using var invalid = Form(submitted, (video, png), (wifi, png));
        Assert.Equal(HttpStatusCode.BadRequest, (await host.PutAsync(path + "/content", invalid)).StatusCode);
        Assert.Null((await host.GetFromJsonAsync<GuestHouseGuide>(path))!.Content);

        using var form = Form(submitted, (video, mp4), (wifi, png));
        var published = await host.PutAsync(path + "/content", form);
        published.EnsureSuccessStatusCode();
        var saved = (await published.Content.ReadFromJsonAsync<GuestHouseGuide>())!;
        var savedVideo = saved.Content!.Media[0];
        var savedWifi = saved.Content.Media[1];
        Assert.NotEqual(video.Id, savedVideo.Id);
        Assert.Equal(section, Assert.Single(saved.Content.Sections));
        Assert.Equal(savedVideo.Id, saved.Content.Layout![section.Id.ToString()][0].Runs[0].File);
        Assert.Equal(1, saved.Content.Layout["arrival"][0].Runs[0].Style);

        using var stale = Form(before with { Content = GuestGuideContent.Empty });
        Assert.Equal(HttpStatusCode.Conflict, (await host.PutAsync(path + "/content", stale)).StatusCode);
        (await host.PutAsJsonAsync(path, new { arrival = "Porta principale" })).EnsureSuccessStatusCode();
        var visible = await guest.GetFromJsonAsync<JsonElement>(welcome);
        Assert.Equal("Porta principale", visible.GetProperty("guide").GetProperty("arrival").GetString());
        Assert.Equal(savedVideo.Id, Assert.Single(visible.GetProperty("guide").GetProperty("content").GetProperty("media").EnumerateArray()).GetProperty("id").GetGuid());
        var layout = visible.GetProperty("guide").GetProperty("content").GetProperty("layout");
        Assert.False(layout.TryGetProperty("wifi", out _));
        var arrivalRuns = layout.GetProperty("arrival")[0].GetProperty("runs");
        Assert.Equal("Porta principale".Length, arrivalRuns[0].GetProperty("size").GetInt32());
        Assert.False(arrivalRuns[0].TryGetProperty("style", out _));
        Assert.Equal("https://media.example.com/porta.png", arrivalRuns[1].GetProperty("src").GetString());
        Assert.Equal(savedVideo.Id, layout.GetProperty(section.Id.ToString())[0].GetProperty("runs")[0].GetProperty("file").GetGuid());
        Assert.Equal(mp4, await guest.GetByteArrayAsync($"{welcome}/media/{savedVideo.Id}"));
        Assert.Equal(HttpStatusCode.NotFound, (await guest.GetAsync($"{welcome}/media/{savedWifi.Id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await guest.GetAsync($"/api/public/welcome/{Guid.NewGuid():N}/guide/media/{savedVideo.Id}")).StatusCode);

        var latest = (await host.GetFromJsonAsync<GuestHouseGuide>(path))!;
        using var remove = Form(latest with { Content = GuestGuideContent.Empty });
        (await host.PutAsync(path + "/content", remove)).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NotFound, (await guest.GetAsync($"{welcome}/media/{savedVideo.Id}")).StatusCode);
    }

    private static MultipartFormDataContent Form(GuestHouseGuide guide, params (GuestGuideMedia Media, byte[] Bytes)[] files)
    {
        var form = new MultipartFormDataContent { { new StringContent(JsonSerializer.Serialize(guide, JsonSerializerOptions.Web)), "document" } };
        foreach (var (media, bytes) in files)
            form.Add(new ByteArrayContent(bytes), media.Id.ToString(), media.Name);
        return form;
    }
}
