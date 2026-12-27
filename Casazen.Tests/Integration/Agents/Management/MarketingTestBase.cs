using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Management;

/// <summary>A host with the marketing pages on, groups of guests and campaigns: the guests exist only as rows, and no test reads who they are.</summary>
public abstract class MarketingTestBase : ManagementTestBase, IDisposable
{
    protected const string Everybody = """{"Version":"1.0","Groups":[]}""";

    // Addresses on a reserved domain such as example.com are never delivered, so nobody there can be written to.
    protected const string NeverDelivered = "example.com";

    protected const string SecretName = "Ermenegilda";

    protected const string SecretPhone = "3000000000";

    protected MarketingTestBase(ManagementWorld world)
        : base(world)
    {
        Flags = MarketingFlags.On(world.Services);
    }

    private protected MarketingFlags Flags { get; }

    public void Dispose()
    {
        Flags.Dispose();
        GC.SuppressFinalize(this);
    }

    protected async Task<Guid> HouseAsync(Host host, string name)
    {
        var house = new Property
        {
            OrgId = host.OrgId,
            OwnerId = host.UserId,
            Name = name,
            Address = $"Via di Prova {Guid.NewGuid():N}",
            City = "Roma",
            PostalCode = "00184",
            Bedrooms = 1,
            Bathrooms = 1,
            MaxGuests = 4,
            NightlyRate = 100m,
            IsActive = true,
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        await InDbAsync(async db =>
        {
            db.Properties.Add(house);
            await db.SaveChangesAsync();
        });
        return house.Id;
    }

    protected async Task<Guid> GroupAsync(Host host, string name, string condition = Everybody)
    {
        var group = new GuestSegment { OrgId = host.OrgId, Name = name, ConditionJson = condition };
        await InDbAsync(async db =>
        {
            db.GuestSegments.Add(group);
            await db.SaveChangesAsync();
        });
        return group.Id;
    }

    /// <summary>Guests who gave their consent, each with a confirmed address: of a house when one is given, already written to twice this month when capped.</summary>
    protected Task GuestsAsync(
        Host host, int count, bool delivered = true, Guid? house = null, bool capped = false, Action<GuestContact>? change = null) => InDbAsync(async db =>
    {
        for (var i = 0; i < count; i++)
        {
            var profile = CampaignServiceTests.AddContact(db, host.OrgId, $"{Guid.NewGuid():N}@{(delivered ? CampaignServiceTests.GuestDomain : NeverDelivered)}");
            var contact = db.GuestContacts.Local.Single(row => row.GuestCrmProfileId == profile.Id);
            contact.DisplayName = $"{SecretName} TEST";
            change?.Invoke(contact);
            profile.TotalStays = 1;
            if (house is { } id)
            {
                profile.PropertyIdsJson = JsonSerializer.Serialize(new[] { id });
                db.GuestContactSources.Add(new GuestContactSource { OrgId = host.OrgId, GuestContactId = contact.Id, PropertyId = id });
            }

            if (capped)
            {
                db.CampaignDeliveries.AddRange(Enumerable.Range(1, 2).Select(slot => new CampaignDelivery
                {
                    OrgId = host.OrgId,
                    CampaignId = Guid.NewGuid(),
                    ProfileId = profile.Id,
                    ContactId = Guid.NewGuid(),
                    Month = Now.Year * 100 + Now.Month,
                    Slot = slot,
                    CreatedAt = Now,
                }));
            }
        }

        await db.SaveChangesAsync();
    });

    /// <summary>A campaign of the group as the product leaves it, with the content its link belongs to.</summary>
    protected async Task<(Guid Campaign, Guid Asset)> CampaignAsync(
        Host host, Guid group, CampaignStatus status, Guid? house = null, string subject = "Offerta di prova", int daysAgo = 1, Action<Campaign>? change = null,
        string? template = null, int clicks = 0)
    {
        var asset = new MarketingAsset
        {
            OrgId = host.OrgId,
            PropertyId = house,
            SegmentId = group,
            Channel = "email",
            Subject = subject,
            Body = "Offerta",
            ContentJson = """{"body":"Offerta"}""",
            Destination = "https://example.com/offerta",
            ApprovedAt = Now,
            TemplateKey = template,
            Clicks = clicks,
        };
        var campaign = new Campaign
        {
            OrgId = host.OrgId,
            PropertyId = house,
            SegmentId = group,
            Subject = subject,
            Body = $"<p>Offerta</p><p><a href=\"https://api.example.org/api/marketing/visit/{asset.Id:D}\">Scopri</a></p>",
            Status = status,
            SentAt = status == CampaignStatus.Sent ? Now.AddDays(-daysAgo) : null,
            CreatedAt = Now.AddDays(-daysAgo),
        };
        change?.Invoke(campaign);
        asset.CampaignId = campaign.Id;
        await InDbAsync(async db =>
        {
            db.Campaigns.Add(campaign);
            db.MarketingAssets.Add(asset);
            await db.SaveChangesAsync();
        });
        return (campaign.Id, asset.Id);
    }

    protected Task DeliveredAsync(Host host, Guid campaign, int plain, int bounced, int unsubscribed) => InDbAsync(async db =>
    {
        var slot = 0;
        CampaignDelivery Row() => new()
        {
            OrgId = host.OrgId,
            CampaignId = campaign,
            ProfileId = Guid.NewGuid(),
            ContactId = Guid.NewGuid(),
            Month = Now.Year * 100 + Now.Month,
            Slot = ++slot,
            Status = "Sent",
            CreatedAt = Now,
        };
        db.CampaignDeliveries.AddRange(Enumerable.Range(0, plain).Select(_ => Row()));
        db.CampaignDeliveries.AddRange(Enumerable.Range(0, bounced).Select(_ => Row()).Select(row => { row.Bounced = true; return row; }));
        db.CampaignDeliveries.AddRange(Enumerable.Range(0, unsubscribed).Select(_ => Row()).Select(row => { row.UnsubscribedAt = Now; return row; }));
        await db.SaveChangesAsync();
    });

    /// <summary>A stay booked from the link of a campaign's content.</summary>
    protected Task BookedAsync(Host host, Guid house, Guid asset, BookingStatus status, decimal total, int inDays) => InDbAsync(async db =>
    {
        var guest = new Guest { OrgId = host.OrgId, FirstName = "Ospite", LastName = "TEST", Email = $"{Guid.NewGuid():N}@{NeverDelivered}" };
        var checkIn = Now.Date.AddDays(inDays);
        db.AddRange(guest, new Booking
        {
            PropertyId = house,
            OrgId = host.OrgId,
            GuestId = guest.Id,
            CheckInDate = checkIn,
            CheckOutDate = checkIn.AddDays(2),
            NumberOfGuests = 1,
            Status = status,
            Source = BookingSource.Manual,
            BasePrice = total,
            TotalPrice = total,
            AttributionCampaign = asset.ToString("D"),
        });
        await db.SaveChangesAsync();
    });

    protected Task WithoutModuleAsync(Host host, string module) => InDbAsync(async db =>
    {
        var org = await db.Orgs.SingleAsync(row => row.Id == host.OrgId);
        org.CommercialPaidAddonsJson = JsonSerializer.Serialize(
            JsonSerializer.Deserialize<string[]>(org.CommercialPaidAddonsJson!)!.Where(code => !string.Equals(code, module, StringComparison.Ordinal)));
        await db.SaveChangesAsync();
    });

    /// <summary>A collaborator who sees only some houses, with or without the permission on marketing the owner grants.</summary>
    protected async Task<string> CollaboratorAsync(Host host, bool marketing, params Guid[] houses)
    {
        var userId = await OrgTeamHttp.AddMemberAsync(World, host.OrgId, OrgRole.Collaborator, ["short-rent"]);
        await InDbAsync(async db =>
        {
            var member = await db.OrgMembers.IgnoreQueryFilters().SingleAsync(row => row.UserId == userId);
            member.MarketingGranted = marketing;
            if (houses.Length > 0)
            {
                member.PropertyScope = PropertyScope.Selected;
                db.PropertyMemberAccesses.AddRange(houses.Select(house => new PropertyMemberAccess { OrgId = host.OrgId, UserId = userId, PropertyId = house }));
            }

            await db.SaveChangesAsync();
        });
        return userId;
    }

    protected Task<List<Campaign>> CampaignsOfAsync(Host host) =>
        FromDbAsync(db => db.Campaigns.IgnoreQueryFilters().AsNoTracking().Where(campaign => campaign.OrgId == host.OrgId).OrderBy(campaign => campaign.CreatedAt).ToListAsync());

    protected Task<List<MarketingAsset>> ContentsOfAsync(Host host) =>
        FromDbAsync(db => db.MarketingAssets.IgnoreQueryFilters().AsNoTracking().Where(asset => asset.OrgId == host.OrgId).ToListAsync());

    protected async Task<JsonElement> DoneAsync(Host host, string tool, object? input = null, IReadOnlyList<Guid>? houses = null, string? userId = null)
    {
        var result = await CallAsync(host, tool, input, houses: houses, userId: userId);

        Assert.True(result.Outcome == AgentStepOutcome.Ok, $"{tool}: {result.ReasonCode} {result.Output?.GetRawText()}");
        await AssertOutlineAsync(tool, result);
        return result.Output!.Value;
    }

    protected async Task AssertOutlineAsync(string tool, AgentToolResult result)
    {
        await using var scope = World.Services.CreateAsyncScope();
        ToolOutline.AssertHolds(scope.ServiceProvider.GetRequiredService<IAgentToolCatalog>().Find(tool)!.Descriptor, result.Output!.Value);
    }

    protected static void AssertRefused(string reason, AgentToolResult result) =>
        Assert.True(result is { Outcome: AgentStepOutcome.Rejected } && result.ReasonCode == reason, $"{result.Outcome} {result.ReasonCode} {result.Output?.GetRawText()}");

    protected static void AssertNobodyIn(string written)
    {
        Assert.DoesNotContain(SecretName, written, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(SecretPhone, written, StringComparison.Ordinal);
        Assert.DoesNotContain("@", written, StringComparison.Ordinal);
    }

    protected static string Written(AgentToolResult result) => AgentJson.Serialize(new { result.Output, result.Evidence, result.Confirmation });
}
