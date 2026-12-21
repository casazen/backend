using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class MarketingWorkflowFactory : CasazenWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(
            new Dictionary<string, string?> { ["Features:CrmMarketing"] = "true", ["Features:MessageAssistant"] = "true" }));
    }
}

public class MarketingStudioWorkflowHttpTests(MarketingWorkflowFactory factory) : IClassFixture<MarketingWorkflowFactory>
{
    [Fact]
    public async Task OwnerGrantLetsCollaboratorReadOnlyCampaignsAndRevocationTakesEffectImmediately()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var collaborator = await OrgTeamHttp.AddMemberAsync(factory, org, OrgRole.Collaborator, ["short-rent"]);
        using var ownerClient = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        using var delegateClient = factory.CreateAuthenticatedClient(collaborator, roles: "");
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var member = await db.OrgMembers.SingleAsync(m => m.OrgId == org && m.UserId == collaborator);
        Core.Entities.ApprovalQueueItem Item(string type) => new()
        {
            OrgId = org,
            ItemId = Guid.NewGuid(),
            ItemType = type,
            ContentText = "Test",
            ExpiresAt = DateTime.UtcNow.AddDays(1)
        };
        var campaign = Item(Core.Services.ApprovalItemTypes.Campaign);
        var message = Item(Core.Services.ApprovalItemTypes.MessageDraft);
        db.ApprovalQueueItems.AddRange(campaign, message);
        await db.SaveChangesAsync();

        const string queue = "/api/approval-queue";
        var grant = $"/api/orgs/me/members/{member.Id}/marketing";
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await delegateClient.GetAsync(queue)).StatusCode);
        (await ownerClient.PutAsJsonAsync(grant, new { enabled = true })).EnsureSuccessStatusCode();
        var items = await delegateClient.GetFromJsonAsync<JsonElement>(queue);
        Assert.Equal(campaign.Id, Assert.Single(items.EnumerateArray()).GetProperty("id").GetGuid());
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await delegateClient.PostAsync($"{queue}/{message.Id}/approve", null)).StatusCode);
        (await ownerClient.PutAsJsonAsync(grant, new { enabled = false })).EnsureSuccessStatusCode();
        Assert.Equal(System.Net.HttpStatusCode.Forbidden, (await delegateClient.GetAsync(queue)).StatusCode);
        await db.Entry(message).ReloadAsync();
        Assert.Equal(ApprovalStatus.Pending, message.Status);
    }

    [Fact]
    public async Task ApprovingAndDismissingSocialAssetsStayWithinTheHostScope()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var (otherOwner, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var property = await factory.SeedPropertyAsync(owner);
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var approve = new Core.Entities.MarketingAsset
        {
            OrgId = org,
            PropertyId = property.Id,
            SegmentId = Guid.NewGuid(),
            Channel = "instagram",
            Body = "Post",
            Subject = "Ospitalit�"
        };
        var dismiss = new Core.Entities.MarketingAsset
        {
            OrgId = org,
            PropertyId = property.Id,
            SegmentId = approve.SegmentId,
            Channel = "facebook",
            Body = "Post",
            Subject = "Estate"
        };
        db.MarketingAssets.AddRange(approve, dismiss);
        await db.SaveChangesAsync();

        using var other = factory.CreateAuthenticatedClient(otherOwner, roles: "PropertyOwner");
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.PostAsync($"/api/campaigns/studio/assets/{approve.Id}/approve", null)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.PostAsync($"/api/campaigns/studio/assets/{dismiss.Id}/dismiss", null)).StatusCode);
        using var host = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        (await host.PostAsync($"/api/campaigns/studio/assets/{approve.Id}/approve", null)).EnsureSuccessStatusCode();
        (await host.PostAsync($"/api/campaigns/studio/assets/{dismiss.Id}/dismiss", null)).EnsureSuccessStatusCode();
        await db.Entry(approve).ReloadAsync();
        await db.Entry(dismiss).ReloadAsync();
        Assert.NotNull(approve.ApprovedAt);
        Assert.NotNull(dismiss.DismissedAt);
    }

    [Fact]
    public async Task OwnerCanCreateAudienceAndApproveDraftWithoutSending()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        var settings = await client.GetFromJsonAsync<JsonElement>("/api/campaigns/studio/settings");
        Assert.True(settings.GetProperty("canEdit").GetBoolean());
        Assert.Equal(2, settings.GetProperty("monthlyEmailLimit").GetInt32());
        var segment = await client.PostAsJsonAsync("/api/campaigns/segments", new
        {
            name = "Ospiti di ritorno",
            condition = new
            {
                version = "1.0",
                groups = new[] { new { @operator = "AND", rules = new[] {
                new { fieldId = "totalStays", @operator = "greaterThan", value = 1 } } } }
            }
        });
        segment.EnsureSuccessStatusCode();
        var segmentId = (await segment.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var preview = await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/segments/{segmentId}/preview");
        Assert.Equal(0, preview.GetProperty("count").GetInt32());
        var draft = await client.PostAsJsonAsync("/api/campaigns", new { segmentId, subject = "Novità", body = "Un invito per voi." });
        draft.EnsureSuccessStatusCode();
        var campaignId = (await draft.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        (await client.PostAsync($"/api/campaigns/{campaignId}/submit", null)).EnsureSuccessStatusCode();
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var item = await db.ApprovalQueueItems.AsNoTracking().SingleAsync(i => i.OrgId == org && i.ItemId == campaignId);
        (await client.PostAsync($"/api/approval-queue/{item.Id}/approve", null)).EnsureSuccessStatusCode();
        var campaign = await db.Campaigns.AsNoTracking().SingleAsync(c => c.Id == campaignId && c.OrgId == org);
        Assert.Equal(CampaignStatus.Approved, campaign.Status);
        Assert.False(await db.CampaignDeliveries.AnyAsync(d => d.CampaignId == campaignId));
    }
    private static async Task<(Guid Campaign, Guid Item)> SubmittedCampaignAsync(MarketingWorkflowFactory app, HttpClient client, Guid org, string body)
    {
        var segment = await client.PostAsJsonAsync("/api/campaigns/segments", new
        {
            name = "Tutti",
            condition = new { version = "1.0", groups = Array.Empty<object>() }
        });
        segment.EnsureSuccessStatusCode();
        var segmentId = (await segment.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var draft = await client.PostAsJsonAsync("/api/campaigns", new { segmentId, subject = "Novità", body });
        draft.EnsureSuccessStatusCode();
        var campaignId = (await draft.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        (await client.PostAsync($"/api/campaigns/{campaignId}/submit", null)).EnsureSuccessStatusCode();
        await using var scope = app.Services.CreateAsyncScope();
        var item = await scope.ServiceProvider.GetRequiredService<AppDbContext>().ApprovalQueueItems.AsNoTracking()
            .SingleAsync(i => i.OrgId == org && i.ItemId == campaignId);
        return (campaignId, item.Id);
    }

    [Fact]
    public async Task ACampaignBodyTypedAsTextInTheQueue_IsSentAsParagraphs_AndAnUnchangedOneClearsTheEdit()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var (stranger, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        using var other = factory.CreateAuthenticatedClient(stranger, roles: "PropertyOwner");
        var (campaignId, itemId) = await SubmittedCampaignAsync(factory, client, org, "<p>Un invito per voi.</p>");
        var edit = $"/api/approval-queue/{itemId}/edit";

        var invalid = await client.PutAsJsonAsync(edit, new { text = "Novità\n\nCiao", bodyFormat = "xml" });
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, invalid.StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await other.PutAsJsonAsync(edit, new { text = "Novità\n\nCiao", bodyFormat = "text" })).StatusCode);

        var typed = await client.PutAsJsonAsync(edit, new { text = "Novità d'autunno\n\nCiao <amici>,\nvi aspettiamo.\n\nA presto", bodyFormat = "text" });
        typed.EnsureSuccessStatusCode();
        var expected = Infrastructure.Marketing.MarketingEmailHtml.Paragraphs("Ciao <amici>,\nvi aspettiamo.\n\nA presto");
        Assert.Equal(Core.Services.ApprovalQueueRules.CampaignTextOf("Novità d'autunno", expected),
            (await typed.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("editedContentText").GetString());
        Assert.Contains("Ciao &lt;amici&gt;,<br>", expected);

        string originalText;
        await using (var read = factory.Services.CreateAsyncScope())
            originalText = (await read.ServiceProvider.GetRequiredService<AppDbContext>().ApprovalQueueItems.AsNoTracking().SingleAsync(i => i.Id == itemId)).ContentText;
        var original = await client.PutAsJsonAsync(edit, new { text = originalText });
        original.EnsureSuccessStatusCode();
        Assert.Equal(JsonValueKind.Null, (await original.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("editedContentText").ValueKind);

        (await client.PutAsJsonAsync(edit, new { text = "Novità d'autunno\n\nCiao amici", bodyFormat = "text" })).EnsureSuccessStatusCode();
        (await client.PostAsync($"/api/approval-queue/{itemId}/approve", null)).EnsureSuccessStatusCode();
        await using var scope = factory.Services.CreateAsyncScope();
        var campaign = await scope.ServiceProvider.GetRequiredService<AppDbContext>().Campaigns.AsNoTracking().SingleAsync(c => c.Id == campaignId);
        Assert.Equal((CampaignStatus.Approved, "Novità d'autunno", Infrastructure.Marketing.MarketingEmailHtml.Paragraphs("Ciao amici")),
            (campaign.Status, campaign.Subject, campaign.Body));
    }

    [Fact]
    public async Task ACampaignItemOfAPropertyOutOfReach_IsNotFound_BeforeItsFormatOrItsBodyIsLookedAt()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var collaborator = await OrgTeamHttp.AddMemberAsync(factory, org, OrgRole.Collaborator, ["short-rent"]);
        using var ownerClient = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        using var scoped = factory.CreateAuthenticatedClient(collaborator, roles: "");
        Core.Entities.ApprovalQueueItem reached, outOfReach;
        Guid memberId;
        await using (var scope = factory.Services.CreateAsyncScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var casaA = Unit.Services.HostScopeScenario.NewProperty(org, owner, "Casa A");
            var casaB = Unit.Services.HostScopeScenario.NewProperty(org, owner, "Casa B");
            db.Properties.AddRange(casaA, casaB);
            var member = await db.OrgMembers.IgnoreQueryFilters().SingleAsync(m => m.UserId == collaborator);
            member.PropertyScope = PropertyScope.Selected;
            db.PropertyMemberAccesses.Add(new Core.Entities.PropertyMemberAccess { OrgId = org, UserId = collaborator, PropertyId = casaA.Id });
            Core.Entities.ApprovalQueueItem CampaignOf(Guid propertyId) => new()
            {
                OrgId = org,
                ItemId = Guid.NewGuid(),
                ItemType = Core.Services.ApprovalItemTypes.Campaign,
                PropertyId = propertyId,
                ContentText = "Novità\n\n<p>Ciao</p>",
                ExpiresAt = DateTime.UtcNow.AddDays(1)
            };
            reached = CampaignOf(casaA.Id);
            outOfReach = CampaignOf(casaB.Id);
            db.ApprovalQueueItems.AddRange(reached, outOfReach);
            await db.SaveChangesAsync();
            memberId = member.Id;
        }
        (await ownerClient.PutAsJsonAsync($"/api/orgs/me/members/{memberId}/marketing", new { enabled = true })).EnsureSuccessStatusCode();

        var xml = new { text = "Novità\n\nCiao", bodyFormat = "xml" };
        var emptyOnceClean = new { text = "Novità\n\n<script>alert(1)</script>", bodyFormat = "html" };
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await scoped.PutAsJsonAsync($"/api/approval-queue/{reached.Id}/edit", xml)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await scoped.PutAsJsonAsync($"/api/approval-queue/{reached.Id}/edit", emptyOnceClean)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await scoped.PutAsJsonAsync($"/api/approval-queue/{outOfReach.Id}/edit", xml)).StatusCode);
        Assert.Equal(System.Net.HttpStatusCode.NotFound, (await scoped.PutAsJsonAsync($"/api/approval-queue/{outOfReach.Id}/edit", emptyOnceClean)).StatusCode);
    }

    [Fact]
    public async Task CampaignHtmlFromTheQueueOrTheApi_KeepsOnlySafeMarkup_AndAMessageDraftIsUntouched()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        var (campaignId, itemId) = await SubmittedCampaignAsync(factory, client, org,
            "<p>Ciao</p><script>alert(1)</script><img src=\"https://tracker.example.org/pixel.png\"><a href=\"javascript:alert(1)\">x</a>");
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var created = await db.Campaigns.AsNoTracking().SingleAsync(c => c.Id == campaignId);
        Assert.Contains("<p>Ciao</p>", created.Body);
        Assert.DoesNotContain("script", created.Body);
        Assert.DoesNotContain("tracker.example.org", created.Body);
        Assert.DoesNotContain("javascript:", created.Body);

        var edited = await client.PutAsJsonAsync($"/api/approval-queue/{itemId}/edit",
            new { text = "Novità\n\n<p>Nuovo testo</p><iframe src=\"https://evil.example.org\"></iframe>", bodyFormat = "html" });
        edited.EnsureSuccessStatusCode();
        var text = (await edited.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("editedContentText").GetString();
        Assert.StartsWith("Novità\n\n<p>Nuovo testo</p>", text);
        Assert.DoesNotContain("iframe", text);
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, (await client.PutAsJsonAsync($"/api/approval-queue/{itemId}/edit",
            new { text = "Novità\n\n<script>alert(1)</script>" })).StatusCode);

        var segmentId = created.SegmentId;
        var empty = await client.PostAsJsonAsync("/api/campaigns", new { segmentId, subject = "Vuota", body = "<script>alert(1)</script>" });
        Assert.Equal(System.Net.HttpStatusCode.UnprocessableEntity, empty.StatusCode);

        var message = new Core.Entities.ApprovalQueueItem
        {
            OrgId = org,
            ItemId = Guid.NewGuid(),
            ItemType = Core.Services.ApprovalItemTypes.MessageDraft,
            ContentText = "Gentile ospite, la aspettiamo.",
            ExpiresAt = DateTime.UtcNow.AddDays(1)
        };
        db.ApprovalQueueItems.Add(message);
        await db.SaveChangesAsync();
        var reply = await client.PutAsJsonAsync($"/api/approval-queue/{message.Id}/edit", new { text = "Gentile ospite, <b>a presto</b>.", bodyFormat = "xml" });
        reply.EnsureSuccessStatusCode();
        Assert.Equal("Gentile ospite, <b>a presto</b>.", (await reply.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("editedContentText").GetString());
    }
}
