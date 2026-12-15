using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public class CampaignReportPostgresTests(MarketingWorkflowFactory factory) : IClassFixture<MarketingWorkflowFactory>
{
    [PostgresFact]
    public async Task CampaignReport_HasNoOpenOrClickFigures_AndCountsBouncesAndUnsubscribes()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var property = await factory.SeedPropertyAsync(owner);
        var campaign = await SeedCampaignAsync(org, property.Id, clicks: 4, withVisitLink: true, deliveries:
        [
            new() { Status = "Sent" },
            new() { Status = "Sent", Bounced = true },
            new() { Status = "Sent", UnsubscribedAt = DateTime.UtcNow },
        ]);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");

        var report = await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{campaign}/report");

        Assert.False(report.TryGetProperty("openedCount", out _));
        Assert.False(report.TryGetProperty("clickedCount", out _));
        Assert.Equal(1, report.GetProperty("bouncedCount").GetInt32());
        Assert.Equal(1, report.GetProperty("unsubscribeCount").GetInt32());
        Assert.Equal(4, report.GetProperty("visitCount").GetInt32());
    }

    [PostgresFact]
    public async Task CampaignReport_VisitCount_IsNull_WhenTheBodyHasNoVisitLink()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var property = await factory.SeedPropertyAsync(owner);
        var campaign = await SeedCampaignAsync(org, property.Id, clicks: 9, withVisitLink: false, deliveries: [new() { Status = "Sent" }]);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");

        var report = await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{campaign}/report");

        Assert.Equal(JsonValueKind.Null, report.GetProperty("visitCount").ValueKind);
        Assert.Equal(0, report.GetProperty("bouncedCount").GetInt32());
    }

    [PostgresFact]
    public async Task CampaignReport_OfAnotherOrgsCampaign_Is404()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var (otherOwner, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var property = await factory.SeedPropertyAsync(owner);
        var campaign = await SeedCampaignAsync(org, property.Id, clicks: 1, withVisitLink: true, deliveries: []);
        using var other = factory.CreateAuthenticatedClient(otherOwner, roles: "PropertyOwner");

        var response = await other.GetAsync($"/api/campaigns/{campaign}/report");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    private async Task<Guid> SeedCampaignAsync(Guid org, Guid propertyId, int clicks, bool withVisitLink, CampaignDelivery[] deliveries)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var segment = new GuestSegment { OrgId = org, Name = "Tutti", ConditionJson = """{"Version":"1.0","Groups":[]}""" };
        var asset = new MarketingAsset
        {
            OrgId = org,
            PropertyId = propertyId,
            Channel = "email",
            Subject = "Offerta",
            Body = "Offerta",
            Destination = "https://example.com/offerta",
            ApprovedAt = DateTime.UtcNow,
            Clicks = clicks,
        };
        var link = withVisitLink ? $"<p><a href=\"https://api.example.org/api/marketing/visit/{asset.Id:D}\">Scopri la struttura</a></p>" : "";
        var campaign = new Campaign
        {
            OrgId = org,
            SegmentId = segment.Id,
            Subject = "Offerta",
            Body = "<p>Offerta</p>" + link,
            Status = CampaignStatus.Sent,
            SentCount = deliveries.Length,
        };
        asset.CampaignId = campaign.Id;
        db.GuestSegments.Add(segment);
        db.Campaigns.Add(campaign);
        db.MarketingAssets.Add(asset);
        var slot = 0;
        foreach (var delivery in deliveries)
        {
            delivery.OrgId = org;
            delivery.CampaignId = campaign.Id;
            delivery.ProfileId = Guid.NewGuid();
            delivery.ContactId = Guid.NewGuid();
            delivery.Month = 202612;
            delivery.Slot = ++slot;
            delivery.CreatedAt = DateTime.UtcNow;
            db.CampaignDeliveries.Add(delivery);
        }

        await db.SaveChangesAsync();
        return campaign.Id;
    }
}
