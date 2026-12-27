using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Marketing;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Services.Outside;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Jobs;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Management;

/// <summary>The three marketing tools against the database: who can be written to, how the campaigns went, and a campaign left to the approval of a person.</summary>
[Collection(ManagementCollection.Name)]
public class MarketingToolsPostgresTests(ManagementWorld world) : MarketingTestBase(world)
{
    private const string Audiences = MarketingAudiencesTool.Name;
    private const string Campaigns = MarketingCampaignsTool.Name;
    private const string Prepare = MarketingPrepareCampaignTool.Name;

    [PostgresFact]
    public async Task Audiences_List_HasTheReadyGroupsWithTheirKey_ThenTheOwn_ThenThoseOfTheHouses()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        var own = await GroupAsync(host, "Ospiti affezionati");

        var output = await DoneAsync(host, Audiences);

        var groups = Rows(output, "groups");
        Assert.Equal(MarketingSystemSegments.Fixed.Select(ready => ready.Key), groups.Take(MarketingSystemSegments.Fixed.Count).Select(row => row.GetProperty("key").GetString()!));
        Assert.Equal(own, groups[^2].GetProperty("segmentId").GetGuid());
        Assert.False(groups[^2].TryGetProperty("key", out _));
        Assert.Equal(MarketingSystemSegments.PropertyKey(house), groups[^1].GetProperty("key").GetString());
        Assert.Equal(groups.Count, output.GetProperty("total").GetInt32());
        Assert.False(output.TryGetProperty("more", out _));
    }

    [PostgresFact]
    public async Task Audiences_ManyGroups_AreCutWithTheCountOfTheOthers_AndFitInAResult()
    {
        var host = await HostAsync();
        for (var i = 0; i < 15; i++)
            await GroupAsync(host, $"{i:D2} {new string('g', 90)}");

        var output = await DoneAsync(host, Audiences);

        Assert.Equal(30, Rows(output, "groups").Count);
        Assert.Equal(output.GetProperty("total").GetInt32() - 30, output.GetProperty("more").GetInt32());
        Assert.InRange(output.GetRawText().Length, 1, 6_000);
    }

    [PostgresFact]
    public async Task Audiences_Group_CountsOnlyWhoCanBeWrittenTo_AsThePageDoes()
    {
        var host = await HostAsync();
        var group = await GroupAsync(host, "Tutti");
        await GuestsAsync(host, 2);
        await GuestsAsync(host, 1, capped: true);
        await GuestsAsync(host, 1, delivered: false);
        await GuestsAsync(host, 1, change: contact => contact.Confirmation = GuestContactConfirmation.Unconfirmed);
        await GuestsAsync(host, 1, change: contact => contact.LegalBasis = GuestContactLegalBasis.None);
        await GuestsAsync(host, 1, change: contact => contact.IsSuppressed = true);

        var output = await DoneAsync(host, Audiences, new { segmentId = group });

        Assert.Equal((7, 3, 2), Numbers(output));
        var reasons = output.GetProperty("notReached").EnumerateObject().ToDictionary(reason => reason.Name, reason => reason.Value.GetInt32());
        Assert.Equal(new Dictionary<string, int> { ["capped"] = 1, ["no_basis"] = 1, ["not_confirmed"] = 1, ["suppressed"] = 1, ["test_address"] = 1 }, reasons.OrderBy(reason => reason.Key).ToDictionary());
        using var client = PersonOf(host.UserId);
        var page = await client.GetFromJsonAsync<JsonElement>($"/api/campaigns/segments/{group}/preview");
        Assert.Equal((7, 3, 2), (page.GetProperty("matching").GetInt32(), page.GetProperty("eligible").GetInt32(), page.GetProperty("count").GetInt32()));
    }

    [PostgresFact]
    public async Task Audiences_WithAHouse_CountsOnlyItsGuests_AndListsNoGroupOfTheOthers()
    {
        var host = await HostAsync();
        var mare = await HouseAsync(host, "Casa Mare TEST");
        var monte = await HouseAsync(host, "Casa Monte TEST");
        var group = await GroupAsync(host, "Tutti");
        await GuestsAsync(host, 2, house: mare);
        await GuestsAsync(host, 3, house: monte);

        Assert.Equal((2, 2, 2), Numbers(await DoneAsync(host, Audiences, new { segmentId = group, propertyId = mare })));
        Assert.Equal((5, 5, 5), Numbers(await DoneAsync(host, Audiences, new { segmentId = group })));
        var keys = KeysOf(await DoneAsync(host, Audiences, new { propertyId = mare }));
        Assert.Contains(MarketingSystemSegments.PropertyKey(mare), keys);
        Assert.DoesNotContain(MarketingSystemSegments.PropertyKey(monte), keys);
    }

    [PostgresFact]
    public async Task Audiences_WithoutTheInsightsOfThePage_HasTheOwnGroupsAndNoReasons()
    {
        var host = await HostAsync();
        var group = await GroupAsync(host, "Tutti");
        await GuestsAsync(host, 1);
        await GuestsAsync(host, 1, delivered: false);
        Flags.Turn(FeatureFlags.MarketingAudienceInsights, on: false);

        Assert.Equal(group, Assert.Single(Rows(await DoneAsync(host, Audiences), "groups")).GetProperty("segmentId").GetGuid());
        var counted = await DoneAsync(host, Audiences, new { segmentId = group });

        Assert.Equal(1, counted.GetProperty("reachable").GetInt32());
        Assert.False(counted.TryGetProperty("notReached", out _));
    }

    [PostgresFact]
    public async Task Audiences_FlowForOneHouse_SeesAndCountsOnlyThatHouse()
    {
        var host = await HostAsync();
        var mare = await HouseAsync(host, "Casa Mare TEST");
        var monte = await HouseAsync(host, "Casa Monte TEST");
        var group = await GroupAsync(host, "Tutti");
        await GuestsAsync(host, 1, house: mare);
        await GuestsAsync(host, 4, house: monte);

        var all = Rows(await DoneAsync(host, Audiences), "groups");
        var ofMonte = all.Single(row => Text(row, "key") == MarketingSystemSegments.PropertyKey(monte)).GetProperty("segmentId").GetGuid();

        Assert.DoesNotContain(MarketingSystemSegments.PropertyKey(monte), KeysOf(await DoneAsync(host, Audiences, houses: [mare])));
        Assert.Equal((1, 1, 1), Numbers(await DoneAsync(host, Audiences, new { segmentId = group }, houses: [mare])));
        AssertRefused(MarketingToolCodes.GroupNotFound, await CallAsync(host, Audiences, new { segmentId = ofMonte }, houses: [mare]));
        AssertRefused(AgentReasons.ToolOutOfScope, await CallAsync(host, Audiences, new { segmentId = group, propertyId = monte }, houses: [mare]));
    }

    [PostgresFact]
    public async Task EveryTool_ForWhoSeesOnlySomeHouses_StaysWithinThem()
    {
        var host = await HostAsync();
        var mare = await HouseAsync(host, "Casa Mare TEST");
        var lago = await HouseAsync(host, "Casa Lago TEST");
        var monte = await HouseAsync(host, "Casa Monte TEST");
        var group = await GroupAsync(host, "Tutti");
        await GuestsAsync(host, 1, house: mare);
        await GuestsAsync(host, 4, house: monte);
        var (seen, _) = await CampaignAsync(host, group, CampaignStatus.Sent, mare);
        var (hidden, _) = await CampaignAsync(host, group, CampaignStatus.Sent, monte);
        var (ofAll, _) = await CampaignAsync(host, group, CampaignStatus.Sent);
        var person = await CollaboratorAsync(host, marketing: true, mare, lago);

        Assert.Equal((1, 1, 1), Numbers(await DoneAsync(host, Audiences, new { segmentId = group, propertyId = mare }, userId: person)));
        AssertRefused(MarketingToolCodes.HouseNeeded, await CallAsync(host, Audiences, new { segmentId = group }, userId: person));
        Assert.Equal(seen, Assert.Single(Rows(await DoneAsync(host, Campaigns, userId: person), "campaigns")).GetProperty("campaignId").GetGuid());
        Assert.All(new[] { hidden, ofAll }, id => AssertRefused(MarketingToolCodes.CampaignNotFound, CallAsync(host, Campaigns, new { campaignId = id }, userId: person).GetAwaiter().GetResult()));
        AssertRefused(MarketingToolCodes.HouseNeeded, await CallAsync(host, Prepare, new { segmentId = group, template = "winter" }, userId: person));
        var outside = await CallAsync(host, Prepare, new { segmentId = group, template = "winter", propertyId = monte }, userId: person);
        Assert.Equal(AgentStepOutcome.Rejected, outside.Outcome);
        Assert.Equal(3, (await CampaignsOfAsync(host)).Count);
    }

    [PostgresFact]
    public async Task EveryTool_WithTheFlagOff_TheModuleMissingOrNoPermission_IsRefusedAndWritesNothing()
    {
        var host = await HostAsync();
        var group = await GroupAsync(host, "Tutti");
        await GuestsAsync(host, 1);
        var person = await CollaboratorAsync(host, marketing: false);
        (string Tool, object Input)[] calls = [(Audiences, new { }), (Campaigns, new { }), (Prepare, new { segmentId = group, template = "winter" })];

        foreach (var (tool, input) in calls)
            AssertRefused(AgentReasons.ToolForbidden, await CallAsync(host, tool, input, userId: person));

        Flags.Turn(FeatureFlags.CrmMarketing, on: false);
        foreach (var (tool, input) in calls)
            AssertRefused(AgentReasons.ToolDisabled, await CallAsync(host, tool, input));
        Flags.Turn(FeatureFlags.CrmMarketing, on: true);

        await WithoutModuleAsync(host, "crm");
        foreach (var (tool, input) in calls)
            AssertRefused(AgentReasons.ToolModuleMissing, await CallAsync(host, tool, input));

        Assert.Empty(await CampaignsOfAsync(host));
        Assert.Empty(await ContentsOfAsync(host));
    }

    [PostgresFact]
    public async Task EveryTool_NeverReachesAnotherOrganization()
    {
        var host = await HostAsync();
        var other = await HostAsync();
        var house = await HouseAsync(other, "Casa Altrui TEST");
        var theirs = await GroupAsync(other, "Gruppo altrui");
        var mine = await GroupAsync(host, "Tutti");
        await GuestsAsync(other, 5, house: house);
        await GuestsAsync(host, 1);
        var (campaign, _) = await CampaignAsync(other, theirs, CampaignStatus.Sent);

        AssertRefused(MarketingToolCodes.GroupNotFound, await CallAsync(host, Audiences, new { segmentId = theirs }));
        AssertRefused(AgentReasons.ToolOutOfScope, await CallAsync(host, Audiences, new { segmentId = mine, propertyId = house }));
        Assert.Equal((1, 1, 1), Numbers(await DoneAsync(host, Audiences, new { segmentId = mine })));
        Assert.DoesNotContain(theirs.ToString(), (await DoneAsync(host, Audiences)).GetRawText(), StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, (await DoneAsync(host, Campaigns)).GetProperty("total").GetInt32());
        AssertRefused(MarketingToolCodes.CampaignNotFound, await CallAsync(host, Campaigns, new { campaignId = campaign }));
        AssertRefused(MarketingToolCodes.GroupNotFound, await CallAsync(host, Prepare, new { segmentId = theirs, template = "winter" }));
        AssertRefused(AgentReasons.ToolOutOfScope, await CallAsync(host, Prepare, new { segmentId = mine, template = "winter", propertyId = house }));
        Assert.Empty(await CampaignsOfAsync(host));
        Assert.Single(await CampaignsOfAsync(other));
    }

    [PostgresFact]
    public async Task EveryTool_NeverSaysWhoTheGuestsAre()
    {
        var host = await HostAsync();
        var group = await GroupAsync(host, $"Scrivere a {SecretName.ToLowerInvariant()}@{NeverDelivered} o al {SecretPhone}");
        await GuestsAsync(host, 2);
        var (campaign, _) = await CampaignAsync(host, group, CampaignStatus.Sent, subject: $"Per {SecretName.ToLowerInvariant()}@{NeverDelivered}");
        await DeliveredAsync(host, campaign, plain: 2, bounced: 1, unsubscribed: 1);

        var written = string.Join('\n', new[]
        {
            await CallAsync(host, Audiences),
            await CallAsync(host, Audiences, new { segmentId = group }),
            await CallAsync(host, Campaigns),
            await CallAsync(host, Campaigns, new { campaignId = campaign }),
            await CallAsync(host, Prepare, new { segmentId = group, template = "winter" }, dryRun: true),
            await CallAsync(host, Prepare, new { segmentId = group, template = "winter" }),
            await CallAsync(host, Prepare, new { segmentId = group, template = "winter" }),
        }.Select(result =>
        {
            Assert.Equal(AgentStepOutcome.Ok, result.Outcome);
            return Written(result);
        }));

        AssertNobodyIn(written);
    }

    [PostgresFact]
    public async Task Campaigns_List_IsNewestFirst_WithItsGroup_AndCutAtTwenty()
    {
        var host = await HostAsync();
        var group = await GroupAsync(host, "Ospiti affezionati");
        for (var day = 1; day <= 22; day++)
            await CampaignAsync(host, group, day == 1 ? CampaignStatus.PendingApproval : CampaignStatus.Sent, subject: $"{day:D2} {new string('s', 120)}", daysAgo: day);

        var output = await DoneAsync(host, Campaigns);

        var rows = Rows(output, "campaigns");
        Assert.Equal((22, 20, 2), (output.GetProperty("total").GetInt32(), rows.Count, output.GetProperty("more").GetInt32()));
        Assert.Equal(Enumerable.Range(1, 20).Select(day => $"{day:D2}"), rows.Select(row => Text(row, "subject")![..2]));
        Assert.All(rows, row =>
        {
            Assert.Equal((group, "Ospiti affezionati", 80), (row.GetProperty("segmentId").GetGuid(), Text(row, "audience"), Text(row, "subject")!.Length));
        });
        Assert.Equal(("pendingApproval", null), (Text(rows[0], "status"), Text(rows[0], "sentAt")));
        Assert.Equal(("sent", "2027-02-08"), (Text(rows[1], "status"), Text(rows[1], "sentAt")));
        Assert.Equal(1, (await DoneAsync(host, Campaigns, new { status = "pendingApproval" })).GetProperty("total").GetInt32());
        Assert.InRange(output.GetRawText().Length, 1, 6_000);
    }

    [PostgresFact]
    public async Task Campaigns_One_HasTheNumbersOfItsPage_AndTheRevenueOnlyAsAReference()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        var group = await GroupAsync(host, "Ospiti affezionati");
        var (campaign, asset) = await CampaignAsync(host, group, CampaignStatus.Sent, change: sent => (sent.SentCount, sent.ErrorCount) = (7, 1), clicks: 12);
        await DeliveredAsync(host, campaign, plain: 4, bounced: 1, unsubscribed: 2);
        await BookedAsync(host, house, asset, BookingStatus.Confirmed, 300m, inDays: 10);
        await BookedAsync(host, house, asset, BookingStatus.Confirmed, 250m, inDays: 20);
        await BookedAsync(host, house, asset, BookingStatus.Cancelled, 900m, inDays: 30);

        var result = await CallAsync(host, Campaigns, new { campaignId = campaign });

        await AssertOutlineAsync(Campaigns, result);
        var output = result.Output!.Value;
        int Of(string name) => output.GetProperty(name).GetInt32();
        Assert.Equal((7, 1, 1, 2, 12, 2), (Of("sent"), Of("errors"), Of("bounced"), Of("unsubscribed"), Of("visits"), Of("bookings")));
        var reference = Assert.Single(Rows(output, "revenue")).GetString()!;
        Assert.Equal(AgentAmountOf(550m), output.GetProperty("cite").GetProperty(reference).GetString());
        Assert.Equal($"/app/short-rent/crm/campaigns/{campaign:D}", Assert.Single(result.Evidence!).Reference);
    }

    [PostgresFact]
    public async Task Campaigns_One_WithoutThePageOfTheResults_HasOnlyTheDeliveryNumbers()
    {
        var host = await HostAsync();
        var group = await GroupAsync(host, "Ospiti affezionati");
        var (campaign, _) = await CampaignAsync(host, group, CampaignStatus.Sent, change: sent => sent.SentCount = 3);
        Flags.Turn(FeatureFlags.MarketingCampaignViewer, on: false);

        var result = await CallAsync(host, Campaigns, new { campaignId = campaign });

        var output = result.Output!.Value;
        Assert.Equal(3, output.GetProperty("sent").GetInt32());
        Assert.False(output.TryGetProperty("bookings", out _) || output.TryGetProperty("revenue", out _));
        Assert.Equal("/app/short-rent/crm/campaigns", Assert.Single(result.Evidence!).Reference);
    }

    [PostgresFact]
    public async Task Prepare_LeavesTheCampaignToAPerson_AndNothingIsSentOrScheduled_NotEvenByTheApproval()
    {
        var host = await HostAsync();
        var group = await GroupAsync(host, "Ospiti affezionati");
        await GuestsAsync(host, 2);
        await GuestsAsync(host, 1, delivered: false);

        var result = await CallAsync(host, Prepare, new { segmentId = group, template = "winter" });

        Assert.Equal((AgentStepOutcome.Ok, MarketingToolCodes.Prepared), (result.Outcome, result.ReasonCode));
        await AssertOutlineAsync(Prepare, result);
        var output = result.Output!.Value;
        Assert.Equal((3, 2, 2), Numbers(output));
        Assert.Equal(("pendingApproval", "Ospiti affezionati"), (Text(output, "status"), Text(output, "group")));
        Assert.False(output.TryGetProperty("discountOnlyInWords", out _) || output.TryGetProperty("already", out _));
        var campaign = Assert.Single(await CampaignsOfAsync(host));
        Assert.Equal((output.GetProperty("campaignId").GetGuid(), CampaignStatus.PendingApproval), (campaign.Id, campaign.Status));
        Assert.Equal(["/app/short-rent/approval-queue", $"/app/short-rent/crm/campaigns/{campaign.Id:D}"], result.Evidence!.Select(page => page.Reference));
        Assert.Equal(campaign.Id, Assert.Single(await ContentsOfAsync(host)).CampaignId);
        await AssertNothingLeftAsync(host);

        var item = await FromDbAsync(db => db.ApprovalQueueItems.IgnoreQueryFilters().AsNoTracking().SingleAsync(row => row.OrgId == host.OrgId && row.ItemId == campaign.Id));
        Assert.Equal((ApprovalItemTypes.Campaign, ApprovalStatus.Pending), (item.ItemType, item.Status));
        using var client = PersonOf(host.UserId);
        (await client.PostAsync($"/api/approval-queue/{item.Id}/approve", null)).EnsureSuccessStatusCode();

        Assert.Equal(CampaignStatus.Approved, Assert.Single(await CampaignsOfAsync(host)).Status);
        await AssertNothingLeftAsync(host);
    }

    [PostgresFact]
    public async Task Prepare_DryRun_SaysWhatItWouldPrepare_AndCreatesNothing()
    {
        var host = await HostAsync();
        var group = await GroupAsync(host, "Ospiti affezionati");
        await GuestsAsync(host, 2);

        var result = await CallAsync(host, Prepare, new { segmentId = group, template = "winter" }, dryRun: true);

        Assert.Equal((AgentStepOutcome.Ok, MarketingToolCodes.Prepared), (result.Outcome, result.ReasonCode));
        await AssertOutlineAsync(Prepare, result);
        var output = result.Output!.Value;
        Assert.Equal((2, 2, 2), Numbers(output));
        Assert.False(string.IsNullOrWhiteSpace(Text(output, "subject")));
        Assert.False(output.TryGetProperty("campaignId", out _) || output.TryGetProperty("status", out _));
        Assert.Empty(await CampaignsOfAsync(host));
        Assert.Empty(await ContentsOfAsync(host));
        Assert.Equal(Text(output, "subject"), Text(await DoneAsync(host, Prepare, new { segmentId = group, template = "winter" }), "subject"));
    }

    [PostgresFact]
    public async Task Prepare_NobodyReachable_IsRefusedWithTheNumbers_AndCreatesNothing()
    {
        var host = await HostAsync();
        var group = await GroupAsync(host, "Ospiti affezionati");
        await GuestsAsync(host, 1, delivered: false);
        await GuestsAsync(host, 1, capped: true);

        var result = await CallAsync(host, Prepare, new { segmentId = group, template = "winter" });

        AssertRefused(MarketingToolCodes.NobodyReachable, result);
        Assert.Equal((2, 1, 0), Numbers(result.Output!.Value));
        Assert.Empty(await CampaignsOfAsync(host));
        Assert.Empty(await ContentsOfAsync(host));
    }

    [PostgresFact]
    public async Task Prepare_WordsOfTheAi_EnterAsAnEditOfTheStudio_WithNoMarkupOfTheirOwn()
    {
        var host = await HostAsync();
        var group = await GroupAsync(host, "Ospiti affezionati");
        await GuestsAsync(host, 1);

        await DoneAsync(host, Prepare, new { segmentId = group, template = "winter", subject = "  L'inverno da noi ", text = "Vi aspettiamo <script>alert(1)</script>\r\n\r\nA presto & grazie" });

        var campaign = Assert.Single(await CampaignsOfAsync(host));
        Assert.Equal("L'inverno da noi", campaign.Subject);
        Assert.DoesNotContain("<script", campaign.Body, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("A presto &amp; grazie", campaign.Body, StringComparison.Ordinal);
        Assert.Contains("/api/marketing/visit/", campaign.Body, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Prepare_Discount_IsWrittenInTheEmail_AndSaidToBeOnlyWords()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        var group = await GroupAsync(host, "Ospiti affezionati");
        await GuestsAsync(host, 1, house: house);

        var output = await DoneAsync(host, Prepare, new
        {
            segmentId = group,
            template = "last-minute",
            propertyId = house,
            offer = new { discount = "15%", period = "dal 1 al 20 marzo", minNights = 3 },
        });

        Assert.True(output.GetProperty("discountOnlyInWords").GetBoolean());
        var campaign = Assert.Single(await CampaignsOfAsync(host));
        Assert.Equal(house, campaign.PropertyId);
        Assert.Contains("15%", campaign.Body, StringComparison.Ordinal);
        Assert.Contains("dal 1 al 20 marzo", campaign.Body, StringComparison.Ordinal);
        Assert.Equal(100m, await FromDbAsync(db => db.Properties.IgnoreQueryFilters().Where(row => row.Id == house).Select(row => row.NightlyRate).SingleAsync()));
    }

    [PostgresFact]
    public async Task Prepare_InputTheTemplateCannotUse_IsRefused_AndCreatesNothing()
    {
        var host = await HostAsync();
        var group = await GroupAsync(host, "Ospiti affezionati");
        await GuestsAsync(host, 1);

        var needed = await CallAsync(host, Prepare, new { segmentId = group, template = "last-minute", offer = new { discount = "15%" } });
        AssertRefused(MarketingToolCodes.OfferNeeded, needed);
        Assert.Equal(["period", "minNights"], Rows(needed.Output!.Value, "needs").Select(field => field.GetString()));
        var notUsed = await CallAsync(host, Prepare, new { segmentId = group, template = "winter", offer = new { discount = "15%" } });
        AssertRefused(MarketingToolCodes.OfferNotUsed, notUsed);
        Assert.Equal("discount", Assert.Single(Rows(notUsed.Output!.Value, "notUsed")).GetString());
        AssertRefused(AgentReasons.ToolInputInvalid, await CallAsync(host, Prepare, new { segmentId = group, template = "winter", text = "Solo {{prezzo}} a notte" }));
        AssertRefused(AgentReasons.ToolInputInvalid, await CallAsync(host, Prepare, new { segmentId = group, template = "winter", subject = "Prima riga\nseconda riga" }));
        AssertRefused(AgentReasons.ToolInputInvalid, await CallAsync(host, Prepare, new { segmentId = group, template = "comeback-discount", offer = new { discount = "{{sconto}}", period = "marzo" } }));
        AssertRefused(MarketingToolCodes.OfferNeeded, await CallAsync(host, Prepare, new { segmentId = group, template = "comeback-discount", offer = new { discount = " ", period = "marzo" } }));
        AssertRefused(AgentReasons.ToolInputInvalid, await CallAsync(host, Prepare, new { segmentId = group, template = "blank" }));
        AssertRefused(AgentReasons.ToolInputInvalid, await CallAsync(host, Prepare, new { segmentId = group, template = "winter", subject = new string('a', 121) }));
        AssertRefused(AgentReasons.ToolInputInvalid, await CallAsync(host, Prepare, new { segmentId = group, template = "winter", text = new string('a', 2001) }));

        Assert.Empty(await CampaignsOfAsync(host));
        Assert.Empty(await ContentsOfAsync(host));
    }

    [PostgresFact]
    public async Task Prepare_WithoutTheTemplatesOrACampaignForEveryHouse_FollowsTheFlagsOfThePage()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        var group = await GroupAsync(host, "Ospiti affezionati");
        await GuestsAsync(host, 1, house: house);

        Flags.Turn(FeatureFlags.MarketingEmailTemplates, on: false);
        AssertRefused(AgentReasons.ToolDisabled, await CallAsync(host, Prepare, new { segmentId = group, template = "winter", propertyId = house }));
        Flags.Turn(FeatureFlags.MarketingEmailTemplates, on: true);
        Flags.Turn(FeatureFlags.MarketingAllHomes, on: false);
        AssertRefused(MarketingToolCodes.HouseNeeded, await CallAsync(host, Prepare, new { segmentId = group, template = "winter" }));
        Assert.Empty(await CampaignsOfAsync(host));

        await DoneAsync(host, Prepare, new { segmentId = group, template = "winter", propertyId = house });
        Assert.Single(await CampaignsOfAsync(host));
    }

    [PostgresFact]
    public async Task Prepare_FlowForOneHouse_SpeaksOnlyOfIt()
    {
        var host = await HostAsync();
        var mare = await HouseAsync(host, "Casa Mare TEST");
        var monte = await HouseAsync(host, "Casa Monte TEST");
        var group = await GroupAsync(host, "Ospiti affezionati");
        await GuestsAsync(host, 1, house: mare);
        await GuestsAsync(host, 3, house: monte);

        AssertRefused(AgentReasons.ToolOutOfScope, await CallAsync(host, Prepare, new { segmentId = group, template = "winter", propertyId = monte }, houses: [mare]));
        var output = await DoneAsync(host, Prepare, new { segmentId = group, template = "winter" }, houses: [mare]);

        Assert.Equal((1, 1, 1), Numbers(output));
        Assert.Equal(mare, Assert.Single(await CampaignsOfAsync(host)).PropertyId);
    }

    [PostgresFact]
    public async Task Prepare_AskedAgainWhileOneWaits_GivesThatOne_AndAnotherOnlyForAnotherTemplateGroupOrHouse()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        var group = await GroupAsync(host, "Ospiti affezionati");
        var second = await GroupAsync(host, "Tutti gli altri");
        await GuestsAsync(host, 1, house: house);
        // One the host made by hand from the same template is theirs: it does not stop the agent.
        await CampaignAsync(host, group, CampaignStatus.Draft, template: "winter");
        var first = await DoneAsync(host, Prepare, new { segmentId = group, template = "winter" });

        var again = await CallAsync(host, Prepare, new { segmentId = group, template = "winter", subject = "Altre parole" });

        Assert.Equal((AgentStepOutcome.Ok, MarketingToolCodes.AlreadyPrepared), (again.Outcome, again.ReasonCode));
        await AssertOutlineAsync(Prepare, again);
        Assert.Equal(first.GetProperty("campaignId").GetGuid(), again.Output!.Value.GetProperty("campaignId").GetGuid());
        Assert.True(again.Output.Value.GetProperty("already").GetBoolean());
        Assert.Equal(Text(first, "subject"), Text(again.Output.Value, "subject"));
        Assert.Equal(2, (await CampaignsOfAsync(host)).Count);
        Assert.Equal(MarketingToolCodes.AlreadyPrepared, (await CallAsync(host, Prepare, new { segmentId = group, template = "winter" }, dryRun: true)).ReasonCode);

        await DoneAsync(host, Prepare, new { segmentId = group, template = "summer" });
        await DoneAsync(host, Prepare, new { segmentId = second, template = "winter" });
        await DoneAsync(host, Prepare, new { segmentId = group, template = "winter", propertyId = house });
        Assert.Equal(5, (await CampaignsOfAsync(host)).Count);
    }

    [PostgresFact]
    public async Task Prepare_UntilTheFirstOneIsSent_DoesNotPrepareAnother()
    {
        var host = await HostAsync();
        var group = await GroupAsync(host, "Ospiti affezionati");
        await GuestsAsync(host, 1);
        var campaign = (await DoneAsync(host, Prepare, new { segmentId = group, template = "winter" })).GetProperty("campaignId").GetGuid();
        await InOrgAsync(host.OrgId, async services =>
        {
            await services.GetRequiredService<ICampaignService>().ReturnToDraftAsync(campaign, host.OrgId);
            return true;
        });

        var asked = await CallAsync(host, Prepare, new { segmentId = group, template = "winter" });

        var sentBack = asked.Output!.Value;
        Assert.Equal($"/app/short-rent/crm/campaigns/{campaign:D}", Assert.Single(asked.Evidence!).Reference);
        Assert.Equal((campaign, "draft"), (sentBack.GetProperty("campaignId").GetGuid(), Text(sentBack, "status")));
        Assert.Equal(CampaignStatus.Draft, Assert.Single(await CampaignsOfAsync(host)).Status);

        foreach (var status in new[] { CampaignStatus.Approved, CampaignStatus.Scheduled })
        {
            await SetStatusAsync(status);
            Assert.Equal(campaign, (await CallAsync(host, Prepare, new { segmentId = group, template = "winter" })).Output!.Value.GetProperty("campaignId").GetGuid());
        }

        await SetStatusAsync(CampaignStatus.Sent);
        Task SetStatusAsync(CampaignStatus status) => InDbAsync(db => db.Campaigns.IgnoreQueryFilters().Where(row => row.Id == campaign).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, status)));
        Assert.NotEqual(campaign, (await DoneAsync(host, Prepare, new { segmentId = group, template = "winter" })).GetProperty("campaignId").GetGuid());
    }

    [PostgresFact]
    public async Task Prepare_ForAnotherEvent_IsNotStoppedByTheOneAlreadyApproved()
    {
        var host = await HostAsync();
        var group = await GroupAsync(host, "Ospiti affezionati");
        await GuestsAsync(host, 1);
        object Invite(string name) => new { segmentId = group, template = "local-event", offer = new { eventName = name, eventDate = "20 giugno" } };
        var festival = (await DoneAsync(host, Prepare, Invite("Festival TEST"))).GetProperty("campaignId").GetGuid();
        Assert.Equal(MarketingToolCodes.AlreadyPrepared, (await CallAsync(host, Prepare, Invite("Fiera TEST"))).ReasonCode);
        await InDbAsync(db => db.Campaigns.IgnoreQueryFilters().Where(row => row.Id == festival).ExecuteUpdateAsync(set => set.SetProperty(row => row.Status, CampaignStatus.Approved)));

        var again = await CallAsync(host, Prepare, Invite("Festival TEST"));
        var fair = await CallAsync(host, Prepare, Invite("Fiera TEST"));

        Assert.Equal((MarketingToolCodes.AlreadyPrepared, festival), (again.ReasonCode, again.Output!.Value.GetProperty("campaignId").GetGuid()));
        Assert.Equal(MarketingToolCodes.Prepared, fair.ReasonCode);
        Assert.Equal(2, (await CampaignsOfAsync(host)).Count);
    }

    [PostgresFact]
    public async Task Prepare_TwoCallsAtOnce_LeaveOneCampaign()
    {
        var host = await HostAsync();
        var group = await GroupAsync(host, "Ospiti affezionati");
        await GuestsAsync(host, 1);

        var results = await Task.WhenAll(Enumerable.Range(0, 4).Select(_ => CallAsync(host, Prepare, new { segmentId = group, template = "winter" })));

        Assert.Single(results, result => result.ReasonCode == MarketingToolCodes.Prepared);
        Assert.All(results, result => Assert.Contains(result.ReasonCode, new[] { MarketingToolCodes.Prepared, MarketingToolCodes.AlreadyPrepared, AgentReasons.ToolBusy }));
        Assert.Single(await CampaignsOfAsync(host));
        Assert.Single(await ContentsOfAsync(host));
    }

    [PostgresFact]
    public async Task Prepare_RepeatedAfterACrash_FinishesItsOwnContent()
    {
        var host = await HostAsync();
        var group = await GroupAsync(host, "Ospiti affezionati");
        await GuestsAsync(host, 1);
        var key = $"test:{Guid.NewGuid():N}";
        var started = await InOrgAsync(host.OrgId, services => services.GetRequiredService<MarketingStudio>().ApplyTemplateAsync(
            new HostScope(host.OrgId), new TemplateApply("winter", null, null, group), host.UserId, CancellationToken.None,
            MarketingPrepareCampaignTool.AgentOccurrence + LetterCode.Of(key, 32)));

        var finished = await CallAsync(host, Prepare, new { segmentId = group, template = "winter", text = "Vi aspettiamo" }, key: key);
        var repeated = await CallAsync(host, Prepare, new { segmentId = group, template = "winter", text = "Vi aspettiamo" }, key: key);

        Assert.Equal(MarketingToolCodes.Prepared, finished.ReasonCode);
        Assert.Equal(finished.Output!.Value.GetRawText(), repeated.Output!.Value.GetRawText());
        Assert.Equal(started.AssetId, Assert.Single(await ContentsOfAsync(host)).Id);
        var campaign = Assert.Single(await CampaignsOfAsync(host));
        Assert.Equal(CampaignStatus.PendingApproval, campaign.Status);
        Assert.Contains("Vi aspettiamo", campaign.Body, StringComparison.Ordinal);
    }

    // The call that left it is not coming back: whoever asks next finds a draft nobody was ever asked about.
    [PostgresFact]
    public async Task Prepare_AfterACallThatStoppedBeforeAskingTheApproval_AsksIt()
    {
        var host = await HostAsync();
        var group = await GroupAsync(host, "Ospiti affezionati");
        await GuestsAsync(host, 1);
        var left = await InOrgAsync(host.OrgId, async services =>
        {
            var (studio, scope) = (services.GetRequiredService<MarketingStudio>(), new HostScope(host.OrgId));
            var content = await studio.ApplyTemplateAsync(scope, new TemplateApply("winter", null, null, group), host.UserId, CancellationToken.None, $"{MarketingPrepareCampaignTool.AgentOccurrence}stopped");
            return await studio.DraftAsync(scope, content.AssetId, null, CancellationToken.None, host.UserId);
        });

        var again = await CallAsync(host, Prepare, new { segmentId = group, template = "winter" });

        Assert.Equal(MarketingToolCodes.AlreadyPrepared, again.ReasonCode);
        Assert.Equal((left, "pendingApproval"), (again.Output!.Value.GetProperty("campaignId").GetGuid(), Text(again.Output.Value, "status")));
        Assert.Equal(CampaignStatus.PendingApproval, Assert.Single(await CampaignsOfAsync(host)).Status);
        Assert.Equal(1, await FromDbAsync(db => db.ApprovalQueueItems.IgnoreQueryFilters().CountAsync(row => row.OrgId == host.OrgId && row.ItemId == left)));
    }

    [PostgresFact]
    public async Task Prepare_RepeatedAfterACrash_LeavesTheWordsOfThePerson_AndFindsItsCampaignEvenIfNobodyCanBeReachedAnyMore()
    {
        var host = await HostAsync();
        var group = await GroupAsync(host, "Ospiti affezionati");
        await GuestsAsync(host, 1);
        var key = $"test:{Guid.NewGuid():N}";
        var input = new { segmentId = group, template = "winter", text = "Vi aspettiamo" };
        var campaign = (await CallAsync(host, Prepare, input, key: key)).Output!.Value.GetProperty("campaignId").GetGuid();
        var content = Assert.Single(await ContentsOfAsync(host)).Id;
        await InOrgAsync(host.OrgId, async services =>
        {
            await services.GetRequiredService<ICampaignService>().ReturnToDraftAsync(campaign, host.OrgId);
            await services.GetRequiredService<MarketingStudio>().DraftAsync(new HostScope(host.OrgId), content, new StudioEdit("Parole della persona", "Testo della persona"), CancellationToken.None, host.UserId);
            return true;
        });
        await InDbAsync(async db =>
        {
            await db.AgentToolExecutions.IgnoreQueryFilters().Where(row => row.OrgId == host.OrgId && row.Key == key).ExecuteUpdateAsync(set => set.SetProperty(row => row.Outcome, (AgentStepOutcome?)null));
            await db.GuestContacts.IgnoreQueryFilters().Where(row => row.OrgId == host.OrgId).ExecuteUpdateAsync(set => set.SetProperty(row => row.IsSuppressed, true));
        });

        var repeated = await CallAsync(host, Prepare, input, key: key);

        Assert.Equal((AgentStepOutcome.Ok, MarketingToolCodes.Prepared), (repeated.Outcome, repeated.ReasonCode));
        var kept = Assert.Single(await CampaignsOfAsync(host));
        Assert.Equal((campaign, "Parole della persona", CampaignStatus.Draft), (kept.Id, kept.Subject, kept.Status));
        Assert.Contains("Testo della persona", kept.Body, StringComparison.Ordinal);
    }

    // Two contents saved at once may fail one another in the database: it is a matter of trying again, never the end of the step.
    [PostgresFact]
    public async Task Prepare_DifferentCampaignsAtOnce_AreAllPreparedOrTriedAgain()
    {
        var host = await HostAsync();
        var group = await GroupAsync(host, "Ospiti affezionati");
        await GuestsAsync(host, 1);
        string[] templates = ["winter", "summer", "autumn", "christmas", "easter", "new-year", "thanks-review", "loyal-thanks"];

        // Two by two: each call holds more than one connection of the small pool of the tests.
        var results = new List<AgentToolResult>();
        foreach (var pair in templates.Chunk(2))
            results.AddRange(await Task.WhenAll(pair.Select(template => CallAsync(host, Prepare, new { segmentId = group, template }, key: $"test:{host.OrgId:N}:{template}"))));

        Assert.All(results, result => Assert.Contains((result.Outcome, result.ReasonCode), new[] { (AgentStepOutcome.Ok, MarketingToolCodes.Prepared), (AgentStepOutcome.Failed, AgentReasons.ToolBusy) }));
        foreach (var template in templates)
            Assert.Equal(AgentStepOutcome.Ok, (await CallAsync(host, Prepare, new { segmentId = group, template }, key: $"test:{host.OrgId:N}:{template}")).Outcome);
        Assert.Equal(templates.Length, (await CampaignsOfAsync(host)).Count(campaign => campaign.Status == CampaignStatus.PendingApproval));
    }

    // An outside assistant that asks for a campaign shows the person the group by its name, and the one of others as it was written.
    [PostgresFact]
    public async Task Prepare_AskedFromOutside_NamesTheGroupToThePerson()
    {
        var host = await HostAsync();
        var other = await HostAsync();
        var group = await GroupAsync(host, "Ospiti affezionati");
        var theirs = await GroupAsync(other, "Gruppo altrui");

        Task<string> SaidAsync(Guid segment) => InOrgAsync(host.OrgId, async services => (await services.GetRequiredService<AgentOutsideWords>().OfAsync(
            host.OrgId, host.UserId, services.GetRequiredService<IAgentToolCatalog>().Find(Prepare)!.Descriptor, AgentJson.ToElement(new { segmentId = segment, template = "winter" }), null,
            CancellationToken.None)).Text);

        var said = await SaidAsync(group);
        Assert.Contains("Ospiti affezionati", said, StringComparison.Ordinal);
        Assert.DoesNotContain(group.ToString(), said, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("Gruppo altrui", await SaidAsync(theirs), StringComparison.Ordinal);
    }

    private HttpClient PersonOf(string userId) => World.CreateAuthenticatedClient(userId, roles: "PropertyOwner");

    private async Task AssertNothingLeftAsync(Host host)
    {
        Assert.All(await CampaignsOfAsync(host), campaign => Assert.Equal((null, null, 0), (campaign.ScheduledAt, campaign.SentAt, campaign.SentCount)));
        Assert.False(await FromDbAsync(db => db.CampaignDeliveries.IgnoreQueryFilters().AnyAsync(delivery => delivery.OrgId == host.OrgId)));
        Assert.DoesNotContain(World.BackgroundJobClientMock.Invocations.ToArray(), call => call.Arguments.OfType<Hangfire.Common.Job>().Any(job => job.Type == typeof(CampaignSendJob)));
    }

    private static string AgentAmountOf(decimal amount) => AgentAmounts.Format(amount, "EUR");

    private static (int Matching, int Eligible, int Reachable) Numbers(JsonElement output) =>
        (output.GetProperty("matching").GetInt32(), output.GetProperty("eligible").GetInt32(), output.GetProperty("reachable").GetInt32());

    private static List<JsonElement> Rows(JsonElement output, string name) => [.. output.GetProperty(name).EnumerateArray()];

    private static List<string?> KeysOf(JsonElement output) => [.. Rows(output, "groups").Select(row => Text(row, "key"))];

    private static string? Text(JsonElement row, string name) => row.TryGetProperty(name, out var value) ? value.GetString() : null;
}
