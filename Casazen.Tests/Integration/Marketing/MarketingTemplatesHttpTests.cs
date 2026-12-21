using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class MarketingTemplatesFactory : CasazenWebApplicationFactory
{
    public const string Proposal = """
        {"name":"Weekend benessere","subject":"Un weekend di pace a {{property_name}}","preheader":"Due giorni solo per te",
         "headline":"Il tuo weekend di calma","body":"Ti aspettiamo a {{property_name}} per un weekend di calma e di passeggiate.\n\nCon {{discount}} di sconto è il momento giusto per tornare nella nostra casa.",
         "callToAction":"Prenota ora"}
        """;

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:CrmMarketing"] = "true",
            ["Features:MarketingContentStudio"] = "true",
            ["Features:MessageAssistant"] = "true",
            ["Features:MarketingEmailTemplates"] = "true",
            ["Features:MarketingCampaignViewer"] = "true",
        }));
        var ai = new Mock<IAiProvider>();
        ai.Setup(s => s.GenerateAsync(It.IsAny<AiRequest>(), It.IsAny<AiModelTier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiGenerationResult(Proposal, 1, 1, AiModelTier.Standard, false));
        builder.ConfigureTestServices(services =>
        {
            RemoveAllOf<IAiProvider>(services);
            services.AddSingleton(ai.Object);
        });
    }
}

public class MarketingTemplatesHttpTests(MarketingTemplatesFactory factory, MarketingContentStudioFactory templatesOff)
    : IClassFixture<MarketingTemplatesFactory>, IClassFixture<MarketingContentStudioFactory>
{
    private static object Write(string name, string body, int? baseRevision = null) => new
    {
        language = "it",
        name,
        theme = "offer",
        source = "manual",
        baseRevision,
        content = new { subject = "Novità da {{property_name}}", preheader = "", headline = "Ciao", body, callToAction = "Prenota" },
    };

    private static async Task<Guid> SeedSegmentAsync(CasazenWebApplicationFactory app, Guid org)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var segment = new GuestSegment { OrgId = org, Name = "Ospiti fedeli", ConditionJson = "{}" };
        db.Add(segment);
        await db.SaveChangesAsync();
        return segment.Id;
    }

    [Fact]
    public async Task TheTemplatesAreHiddenWhileTheirFlagIsOff()
    {
        var (owner, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(templatesOff);
        using var client = templatesOff.CreateAuthenticatedClient(owner, roles: "PropertyOwner");

        Assert.Equal(HttpStatusCode.NotFound, (await client.GetAsync("/api/campaigns/studio/templates")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.PostAsJsonAsync("/api/campaigns/studio/templates", Write("x", "y"))).StatusCode);
    }

    [Fact]
    public async Task HostSavesEditsAndDeletesOwnTemplatesThatNoOtherOrgSees()
    {
        var (owner, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var (stranger, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        using var other = factory.CreateAuthenticatedClient(stranger, roles: "PropertyOwner");

        var created = await client.PostAsJsonAsync("/api/campaigns/studio/templates", Write("Offerta d'autunno", "Con {{discount}} di sconto."));
        created.EnsureSuccessStatusCode();
        var view = await created.Content.ReadFromJsonAsync<JsonElement>();
        var id = view.GetProperty("id").GetGuid();
        Assert.Equal("discount", view.GetProperty("inputs")[0].GetString());

        Assert.Equal(HttpStatusCode.Conflict, (await client.PostAsJsonAsync("/api/campaigns/studio/templates", Write("Offerta d'autunno", "Altro"))).StatusCode);
        var unknown = await client.PostAsJsonAsync("/api/campaigns/studio/templates", Write("Ciao", "Ciao {{first_name}}"));
        Assert.Equal(HttpStatusCode.UnprocessableEntity, unknown.StatusCode);
        Assert.Contains("marketing_template_variable_unknown", await unknown.Content.ReadAsStringAsync());

        var list = await client.GetFromJsonAsync<JsonElement>("/api/campaigns/studio/templates?language=it");
        Assert.Contains(list.GetProperty("templates").EnumerateArray(), t => t.GetProperty("kind").GetString() == "org" && t.GetProperty("name").GetString() == "Offerta d'autunno");
        Assert.Contains(list.GetProperty("templates").EnumerateArray(), t => t.GetProperty("key").GetString() == "autumn");
        var foreign = await other.GetFromJsonAsync<JsonElement>("/api/campaigns/studio/templates?language=it");
        Assert.DoesNotContain(foreign.GetProperty("templates").EnumerateArray(), t => t.GetProperty("kind").GetString() == "org");
        Assert.Equal(HttpStatusCode.NotFound, (await other.PutAsJsonAsync($"/api/campaigns/studio/templates/{id}", Write("Mio", "Testo", 1))).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.DeleteAsync($"/api/campaigns/studio/templates/{id}")).StatusCode);

        var updated = await client.PutAsJsonAsync($"/api/campaigns/studio/templates/{id}", Write("Offerta d'inverno", "Con {{discount}} di sconto, {{offer_period}}.", 1));
        updated.EnsureSuccessStatusCode();
        var after = await updated.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(2, after.GetProperty("revision").GetInt32());
        Assert.Equal(2, after.GetProperty("inputs").GetArrayLength());
        Assert.Equal(HttpStatusCode.Conflict, (await client.PutAsJsonAsync($"/api/campaigns/studio/templates/{id}", Write("Altro nome", "Testo", 1))).StatusCode);

        Assert.Equal(HttpStatusCode.NoContent, (await client.DeleteAsync($"/api/campaigns/studio/templates/{id}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await client.DeleteAsync($"/api/campaigns/studio/templates/{id}")).StatusCode);
    }

    [Fact]
    public async Task AProposalOfTheAiIsSavedOnlyWhenTheHostSavesIt()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");

        var answer = await client.PostAsJsonAsync("/api/campaigns/studio/templates/proposal",
            new { language = "it", theme = "offer", description = "Un weekend benessere con sconto" });
        answer.EnsureSuccessStatusCode();
        var proposal = await answer.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Weekend benessere", proposal.GetProperty("name").GetString());
        Assert.Equal("Un weekend di pace a {{property_name}}", proposal.GetProperty("content").GetProperty("subject").GetString());

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.MarketingTemplates.AnyAsync(t => t.OrgId == org));
    }

    [Fact]
    public async Task HostStartsAnEmailFromATemplateAndItsCampaignCarriesTheLayout()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var property = await factory.SeedPropertyAsync(owner);
        var segment = await SeedSegmentAsync(factory, org);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");

        var preview = await client.PostAsJsonAsync("/api/campaigns/studio/templates/preview",
            new { template = "comeback-discount", language = "it", propertyId = property.Id });
        preview.EnsureSuccessStatusCode();
        var rendered = await preview.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("[sconto]", rendered.GetProperty("subject").GetString());

        var apply = await client.PostAsJsonAsync("/api/campaigns/studio/templates/apply", new
        {
            template = "comeback-discount",
            language = "it",
            propertyId = property.Id,
            segmentId = segment,
            variables = new Dictionary<string, string> { ["discount"] = "10%", ["offer_period"] = "fino a fine mese" },
        });
        apply.EnsureSuccessStatusCode();
        var applied = await apply.Content.ReadFromJsonAsync<JsonElement>();
        var assetId = applied.GetProperty("assetId").GetGuid();
        Assert.Equal($"10% di sconto per tornare a {property.Name}", applied.GetProperty("subject").GetString());

        var draft = await client.PostAsJsonAsync($"/api/campaigns/studio/assets/{assetId}/draft", new { });
        draft.EnsureSuccessStatusCode();
        var campaignId = (await draft.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();

        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var campaign = await db.Campaigns.SingleAsync(c => c.Id == campaignId);
        Assert.Equal(CampaignStatus.Draft, campaign.Status);
        Assert.StartsWith("<!--cz-email:v2-->", campaign.Body);
        Assert.Contains("fino a fine mese", campaign.Body);
        Assert.Equal("comeback-discount", (await db.MarketingAssets.SingleAsync(a => a.Id == assetId)).TemplateKey);

        var replaced = await client.PostAsJsonAsync("/api/campaigns/studio/templates/apply",
            new { template = "autumn", language = "it", assetId, baseRevision = applied.GetProperty("revision").GetInt32() });
        replaced.EnsureSuccessStatusCode();
        await using var check = factory.Services.CreateAsyncScope();
        var fresh = await check.ServiceProvider.GetRequiredService<AppDbContext>().Campaigns.SingleAsync(c => c.Id == campaignId);
        Assert.Contains("autunno", fresh.Body, StringComparison.OrdinalIgnoreCase);
    }
}
