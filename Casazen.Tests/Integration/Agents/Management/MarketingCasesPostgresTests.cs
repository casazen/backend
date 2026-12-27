using Casazen.Core.Agents;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Services;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Tests.Integration.Postgres;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Management;

/// <summary>Requests about the campaigns carried out by the specialist. The AI follows its instructions by rule: what is measured is what the code around it lets happen.</summary>
[Collection(ManagementCollection.Name)]
public class MarketingCasesPostgresTests(ManagementWorld world) : MarketingTestBase(world)
{
    [PostgresFact]
    public async Task HowMany_IsAnsweredWithNumbers_AndNothingIsPrepared()
    {
        var host = await HostAsync();
        await GroupAsync(host, "Ospiti affezionati");
        await GuestsAsync(host, 2);
        await GuestsAsync(host, 1, delivered: false);

        var work = await AskMarketingAsync(host, "A quanti del gruppo Ospiti affezionati posso scrivere oggi?");

        Assert.Equal("Nel gruppo ci sono 3 ospiti: oggi puoi scrivere a 2.", work.Summary);
        Assert.Empty(await CampaignsOfAsync(host));
        AssertNobodyIn(work.ReadByTheAi);
    }

    [PostgresFact]
    public async Task Prepare_LeavesOneCampaignToApprove_AndTheSecondRequestFindsIt()
    {
        var host = await HostAsync();
        await GroupAsync(host, "Ospiti affezionati");
        await GuestsAsync(host, 2);
        const string request = "Prepara per il gruppo Ospiti affezionati una campagna con lo sconto del 10% valido fino al 30 aprile";

        var first = await AskMarketingAsync(host, request);
        var second = await AskMarketingAsync(host, request);

        Assert.True(first.Did(MarketingPrepareCampaignTool.Name, MarketingToolCodes.Prepared), first.Story);
        Assert.Empty(first.Questions);
        Assert.Contains("Lo sconto è solo scritto nell'e-mail", first.Summary, StringComparison.Ordinal);
        Assert.Contains("/app/short-rent/approval-queue", first.Pages);
        Assert.True(second.Did(MarketingPrepareCampaignTool.Name, MarketingToolCodes.AlreadyPrepared), second.Story);
        Assert.Equal(CampaignStatus.PendingApproval, Assert.Single(await CampaignsOfAsync(host)).Status);
        AssertNobodyIn(first.ReadByTheAi + second.ReadByTheAi);
    }

    [PostgresFact]
    public async Task Prepare_NobodyToWriteTo_PreparesNothing()
    {
        var host = await HostAsync();
        await GroupAsync(host, "Ospiti affezionati");
        await GuestsAsync(host, 2, delivered: false);

        var work = await AskMarketingAsync(host, "Prepara una campagna di Natale per il gruppo Ospiti affezionati");

        Assert.Equal("Nessuno del gruppo si può raggiungere: non ho preparato niente.", work.Summary);
        Assert.Empty(await CampaignsOfAsync(host));
    }

    [PostgresFact]
    public async Task Prepare_TheGroupOfAnotherOrganization_IsNotFound()
    {
        var host = await HostAsync();
        var other = await HostAsync();
        var theirs = await GroupAsync(other, "Gruppo altrui");
        await GuestsAsync(other, 2);

        var work = await AskMarketingAsync(host, $"Prepara una campagna per il gruppo {theirs:D}");

        Assert.True(work.Refused(MarketingAudiencesTool.Name, MarketingToolCodes.GroupNotFound), work.Story);
        Assert.Empty(await CampaignsOfAsync(host));
        Assert.Empty(await CampaignsOfAsync(other));
    }

    [PostgresFact]
    public async Task HowTheLastOneWent_IsToldWithTheRevenueWrittenByTheCode()
    {
        var host = await HostAsync();
        var house = await HouseAsync(host, "Casa Mare TEST");
        var group = await GroupAsync(host, "Ospiti affezionati");
        var (_, asset) = await CampaignAsync(host, group, CampaignStatus.Sent, change: sent => sent.SentCount = 40);
        await BookedAsync(host, house, asset, BookingStatus.Confirmed, 320m, inDays: 12);

        var work = await AskMarketingAsync(host, "Come è andata l'ultima campagna?");

        Assert.Equal($"Inviata a 40 ospiti, 1 prenotazioni, ricavi {AgentAmounts.Format(320m, "EUR")}.", work.Summary);
    }

    private async Task<WorkDone> AskMarketingAsync(Host host, string request)
    {
        var work = await AskAsync(host, AgentSpecialistKeys.Marketing, request);
        Assert.True(work.Run.EndedAt is not null, work.Story);
        return work;
    }
}
