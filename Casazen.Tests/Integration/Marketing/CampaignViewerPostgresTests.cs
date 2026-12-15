using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Marketing;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class CampaignViewerFactory : CasazenWebApplicationFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:CrmMarketing"] = "true",
            ["Features:MarketingContentStudio"] = "true",
            ["Features:MarketingCampaignViewer"] = "true",
        }));
    }
}

public class CampaignViewerPostgresTests(CampaignViewerFactory factory, MarketingWorkflowFactory viewerOff)
    : IClassFixture<CampaignViewerFactory>, IClassFixture<MarketingWorkflowFactory>
{
    [PostgresFact]
    public async Task Report_CountsTheBookingsOfItsLink_ByCurrency_AndKeepsTheAudienceOfTheSend()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var property = await factory.SeedPropertyAsync(owner);
        var (campaign, asset) = await SeedSentCampaignAsync(factory, org, property.Id);
        await SeedBookingAsync(factory, property, asset.ToString("D"), BookingStatus.Confirmed, 400m);
        await SeedBookingAsync(factory, property, asset.ToString("D"), BookingStatus.CheckedOut, 250m);
        await SeedBookingAsync(factory, property, asset.ToString("D"), BookingStatus.Cancelled, 900m);
        await SeedBookingAsync(factory, property, Guid.NewGuid().ToString("D"), BookingStatus.Confirmed, 700m);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");

        var report = await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{campaign}/report");

        var results = report.GetProperty("results");
        Assert.Equal(2, results.GetProperty("bookings").GetInt32());
        var revenue = Assert.Single(results.GetProperty("revenueByCurrency").EnumerateArray());
        Assert.Equal("EUR", revenue.GetProperty("currency").GetString());
        Assert.Equal(650m, revenue.GetProperty("revenue").GetDecimal());
        var snapshot = report.GetProperty("audienceSnapshot");
        Assert.Equal(12, snapshot.GetProperty("matching").GetInt32());
        Assert.Equal(7, snapshot.GetProperty("reasons").GetProperty(CrmContactRules.ReasonNoBasis).GetInt32());
        Assert.Equal(0, snapshot.GetProperty("sent").GetInt32());
    }

    [PostgresFact]
    public async Task Detail_OfASentCampaign_OffersOnlyWhatASentCampaignAllows_AndIsClosedWithTheFlagOff()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var property = await factory.SeedPropertyAsync(owner);
        var (campaign, asset) = await SeedSentCampaignAsync(factory, org, property.Id);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");

        var detail = await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/{campaign}/detail");

        Assert.Equal(asset, detail.GetProperty("assetId").GetGuid());
        Assert.Equal(property.Name, detail.GetProperty("propertyName").GetString());
        Assert.Equal([CampaignActions.Duplicate, CampaignActions.Test],
            detail.GetProperty("allowedActions").EnumerateArray().Select(a => a.GetString()!).ToArray());
        Assert.Contains(detail.GetProperty("timeline").EnumerateArray(), e => e.GetProperty("kind").GetString() == "sent");

        var (otherOwner, otherOrg) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(viewerOff);
        var otherProperty = await viewerOff.SeedPropertyAsync(otherOwner);
        var (closed, _) = await SeedSentCampaignAsync(viewerOff, otherOrg, otherProperty.Id);
        using var off = viewerOff.CreateAuthenticatedClient(otherOwner, roles: "PropertyOwner");
        Assert.Equal(HttpStatusCode.NotFound, (await off.GetAsync($"/api/campaigns/{closed}/detail")).StatusCode);
    }

    [PostgresFact]
    public async Task Delete_OfASentCampaign_IsAConflict_AndAnotherOrgCannotSeeIt()
    {
        var (owner, org) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var (stranger, _) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(factory);
        var property = await factory.SeedPropertyAsync(owner);
        var (campaign, _) = await SeedSentCampaignAsync(factory, org, property.Id);
        using var client = factory.CreateAuthenticatedClient(owner, roles: "PropertyOwner");
        using var other = factory.CreateAuthenticatedClient(stranger, roles: "PropertyOwner");

        Assert.Equal(HttpStatusCode.Conflict, (await client.DeleteAsync($"/api/campaigns/{campaign}")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.GetAsync($"/api/campaigns/{campaign}/preview")).StatusCode);
        Assert.Equal(HttpStatusCode.NotFound, (await other.PostAsync($"/api/campaigns/{campaign}/duplicate", null)).StatusCode);
    }

    private static async Task<(Guid Campaign, Guid Asset)> SeedSentCampaignAsync(CasazenWebApplicationFactory app, Guid org, Guid propertyId)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var segment = new GuestSegment { OrgId = org, Name = "Tutti", ConditionJson = """{"Version":"1.0","Groups":[]}""" };
        var asset = new MarketingAsset
        {
            OrgId = org,
            PropertyId = propertyId,
            Channel = "email",
            Subject = "Offerta",
            Body = "Offerta",
            ContentJson = """{"body":"Offerta"}""",
            Destination = "https://example.com/offerta",
            ApprovedAt = DateTime.UtcNow,
        };
        var snapshot = new CampaignAudienceSnapshot(DateTime.UtcNow, 12, 5, 0, new Dictionary<string, int> { [CrmContactRules.ReasonNoBasis] = 7 }, 0, 0, 0, 0);
        var campaign = new Campaign
        {
            OrgId = org,
            PropertyId = propertyId,
            SegmentId = segment.Id,
            Subject = "Offerta",
            Body = $"<p>Offerta</p><p><a href=\"https://api.example.org/api/marketing/visit/{asset.Id:D}\">Scopri</a></p>",
            Status = CampaignStatus.Sent,
            SentAt = DateTime.UtcNow,
            AudienceSnapshotJson = JsonSerializer.Serialize(snapshot, CampaignService.SnapshotJsonOptions),
        };
        asset.CampaignId = campaign.Id;
        db.GuestSegments.Add(segment);
        db.Campaigns.Add(campaign);
        db.MarketingAssets.Add(asset);
        db.CampaignDeliveries.Add(new CampaignDelivery
        {
            OrgId = org,
            CampaignId = campaign.Id,
            ProfileId = Guid.NewGuid(),
            ContactId = Guid.NewGuid(),
            Month = 202612,
            Slot = 1,
            Status = "Sent",
            CreatedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return (campaign.Id, asset.Id);
    }

    private static async Task SeedBookingAsync(CasazenWebApplicationFactory app, Property property, string attribution, BookingStatus status, decimal total)
    {
        await using var scope = app.Services.CreateAsyncScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var guest = new Guest { OrgId = property.OrgId, FirstName = "Anna", LastName = "Verdi", Email = $"anna.{Guid.NewGuid():N}@example.com" };
        var checkIn = TimeProvider.System.TodayInRome().AddDays(Random.Shared.Next(30, 300));
        db.AddRange(guest, new Booking
        {
            PropertyId = property.Id,
            OrgId = property.OrgId,
            GuestId = guest.Id,
            CheckInDate = checkIn,
            CheckOutDate = checkIn.AddDays(2),
            NumberOfGuests = 1,
            Status = status,
            Source = BookingSource.Manual,
            BasePrice = total,
            TotalPrice = total,
            AttributionCampaign = attribution,
        });
        await db.SaveChangesAsync();
    }
}
