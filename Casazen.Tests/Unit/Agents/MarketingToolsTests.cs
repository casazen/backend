using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Services;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Marketing;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Marketing;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class MarketingToolsTests
{
    private static readonly Guid Casa = Guid.NewGuid();

    private static readonly Guid Villa = Guid.NewGuid();

    private static readonly AgentToolDescriptor Audiences = new MarketingAudiencesTool(null!, null!, null!).Descriptor;

    private static readonly AgentToolDescriptor Campaigns = new MarketingCampaignsTool(null!, null!, null!, null!, null!).Descriptor;

    private static readonly AgentToolDescriptor Prepare = new MarketingPrepareCampaignTool(null!, null!, null!, null!, null!, null!).Descriptor;

    [Fact]
    public void HouseOf_NoHouseAskedByWhoSeesEveryHouse_IsEveryHouse() =>
        Assert.Equal(new MarketingHouse(null, null), MarketingDesk.HouseOf(new HouseScope(null!, null), null));

    [Fact]
    public void HouseOf_NoHouseAskedByWhoSeesOne_IsThatHouse() =>
        Assert.Equal(new MarketingHouse(Casa, null), MarketingDesk.HouseOf(new HouseScope(null!, [Casa]), null));

    [Theory]
    [InlineData(0)]
    [InlineData(2)]
    public void HouseOf_NoHouseAskedByWhoSeesNotExactlyOne_AsksForTheHouse(int houses)
    {
        var reach = new HouseScope(null!, [.. new[] { Casa, Villa }.Take(houses)]);

        Assert.Equal(new MarketingHouse(null, MarketingToolCodes.HouseNeeded), MarketingDesk.HouseOf(reach, null));
    }

    [Fact]
    public void HouseOf_AHouseWithinReach_IsThatHouse()
    {
        Assert.Equal(new MarketingHouse(Villa, null), MarketingDesk.HouseOf(new HouseScope(null!, [Casa, Villa]), Villa));
        Assert.Equal(new MarketingHouse(Villa, null), MarketingDesk.HouseOf(new HouseScope(null!, null), Villa));
    }

    [Fact]
    public void HouseOf_AHouseOutsideReach_IsRefused() =>
        Assert.Equal(new MarketingHouse(null, AgentReasons.ToolOutOfScope), MarketingDesk.HouseOf(new HouseScope(null!, [Casa]), Villa));

    [Fact]
    public void EveryTool_HasTheGatesOfTheMarketingPages()
    {
        IAgentToolModule[] tools =
        [
            new MarketingAudiencesTool(null!, null!, null!),
            new MarketingCampaignsTool(null!, null!, null!, null!, null!),
            new MarketingPrepareCampaignTool(null!, null!, null!, null!, null!, null!),
        ];

        Assert.All(tools, tool => Assert.Equal("crm", tool.Module));
        Assert.All(new[] { Audiences, Campaigns, Prepare }, tool =>
        {
            Assert.Equal(HostPermissions.Marketing, tool.Permission);
            Assert.Equal(FeatureFlags.CrmMarketing, tool.FeatureFlag);
            Assert.Equal(AgentConfirmation.Never, tool.Confirmation);
        });
        Assert.Equal(AgentToolEffect.Read, Audiences.Effect);
        Assert.Equal(AgentToolEffect.Read, Campaigns.Effect);
        Assert.Equal(AgentToolEffect.ReversibleWrite, Prepare.Effect);
    }

    // The campaign waits for a person in the approval queue whatever happens: the question before preparing it is asked only by a flow that wants it.
    [Theory]
    [InlineData(AgentAutonomy.WithinLimits)]
    [InlineData(AgentAutonomy.Ask)]
    public void Prepare_AsksNobodyByItself_AndAsksWhenTheFlowWantsIt(AgentAutonomy autonomy)
    {
        var limits = new AgentExecutionLimits(20, 40_000, null, "EUR", autonomy, [MarketingPrepareCampaignTool.Name], null);
        var preview = new AgentToolResult(AgentStepOutcome.Ok, MarketingToolCodes.Prepared)
        {
            Confirmation = new AgentConfirmationRequest(MarketingPrepareCampaignTool.Name, null, null, new Dictionary<string, string>(), null),
        };

        Assert.Null(AgentConfirmationRule.Of(Prepare, preview, limits, askedByFlow: false));
        Assert.Equal(MarketingPrepareCampaignTool.Name, AgentConfirmationRule.Of(Prepare, preview, limits, askedByFlow: true));
    }

    [Fact]
    public void Prepare_Offer_HasAFieldForEveryValueAHostFillsInATemplate()
    {
        using var schema = JsonDocument.Parse(Prepare.InputSchema);
        var fields = schema.RootElement.GetProperty("properties").GetProperty("offer").GetProperty("properties").EnumerateObject().Select(field => field.Name).ToList();

        Assert.Equal(MarketingTemplateVariables.HostInputs, MarketingPrepareCampaignTool.OfferFields.Select(field => field.Variable));
        Assert.Equal(MarketingPrepareCampaignTool.OfferFields.Select(field => field.Field), fields);
        Assert.All(MarketingTemplateVariables.HostInputs, variable => Assert.Contains(MarketingPrepareCampaignTool.FieldOf(variable), fields));
    }

    // The skill is where the AI reads which templates want an offer: a template that changes must be told there too.
    [Fact]
    public void Skill_NamesTheOfferOfEveryTemplateThatWantsOne()
    {
        var instructions = string.Join(' ', AgentSkills.All.Single(skill => skill.Name == AgentSkillNames.Marketing).Instructions.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        var wanted = MarketingTemplateCatalog.All.Where(template => template.Listed)
            .Select(template => (template.Key, Needs: MarketingTemplateVariables.InputsOf(MarketingTemplateTexts.Content(template.Key, MarketingTemplateCatalog.Languages[0]))))
            .Where(template => template.Needs.Count > 0)
            .Select(template => $"{template.Key} ({string.Join(", ", template.Needs.Select(MarketingPrepareCampaignTool.FieldOf))})")
            .ToList();

        Assert.Equal(3, wanted.Count);
        Assert.All(wanted, offer => Assert.Contains(offer, instructions, StringComparison.Ordinal));
    }

    [Fact]
    public void Prepare_Template_IsOneOfTheReadyTemplatesOfThePage()
    {
        using var schema = JsonDocument.Parse(Prepare.InputSchema);
        var offered = schema.RootElement.GetProperty("properties").GetProperty("template").GetProperty("enum").EnumerateArray().Select(key => key.GetString()).ToList();

        Assert.Equal(MarketingTemplateCatalog.All.Where(template => template.Listed).Select(template => template.Key), offered);
        Assert.DoesNotContain(MarketingTemplateCatalog.Blank, offered);
    }

    [Fact]
    public void Prepare_WordsOfTheAi_AreCutBeforeTheyReachTheStudio()
    {
        using var schema = JsonDocument.Parse(Prepare.InputSchema);
        var fields = schema.RootElement.GetProperty("properties");

        Assert.Equal(120, fields.GetProperty("subject").GetProperty("maxLength").GetInt32());
        Assert.Equal(2000, fields.GetProperty("text").GetProperty("maxLength").GetInt32());
        Assert.Equal(["segmentId", "template"], schema.RootElement.GetProperty("required").EnumerateArray().Select(name => name.GetString()));
        Assert.DoesNotContain(fields.EnumerateObject(), field => field.Name is "sendAt" or "language");
    }

    [Fact]
    public void Campaigns_Status_IsEveryStateOfACampaign_AsTheResultWritesIt()
    {
        using var schema = JsonDocument.Parse(Campaigns.InputSchema);
        var states = schema.RootElement.GetProperty("properties").GetProperty("status").GetProperty("enum").EnumerateArray().Select(state => state.GetString()!).ToList();
        var written = Enum.GetValues<CampaignStatus>().Select(state => AgentJson.ToElement(state).GetString()!).ToList();

        Assert.Equal(written.Order(StringComparer.Ordinal), states.Order(StringComparer.Ordinal));
        Assert.All(written, state => Assert.Contains(state, Campaigns.Gives, StringComparison.Ordinal));
    }

    [Fact]
    public void Audiences_Outline_NamesEveryReasonAGuestIsNotReached()
    {
        var reasons = CrmContactRules.AudienceReasons.Where(reason => reason != CrmContactRules.ReasonReachable).ToList();

        Assert.Equal(8, reasons.Count);
        Assert.All(reasons, reason => Assert.Contains(reason + "?", Audiences.Gives, StringComparison.Ordinal));
    }

    [Fact]
    public void RowOf_AReadyGroup_HasItsStableKey_AndAnOwnGroupHasNone()
    {
        var ready = new GuestSegment { Name = "Ospiti già tornati", SystemKey = "returning", ConditionJson = """{"Version":"1.0","Groups":[]}""" };
        var own = new GuestSegment { Name = "Amici della casa", ConditionJson = """{"Version":"1.0","Groups":[]}""" };

        var readyRow = AgentJson.ToElement(MarketingDesk.RowOf(ready));
        var ownRow = AgentJson.ToElement(MarketingDesk.RowOf(own));

        Assert.Equal("returning", readyRow.GetProperty("key").GetString());
        Assert.Equal("system", readyRow.GetProperty("kind").GetString());
        Assert.Equal(ready.Id, readyRow.GetProperty("segmentId").GetGuid());
        Assert.Equal("own", ownRow.GetProperty("kind").GetString());
        Assert.False(ownRow.TryGetProperty("key", out _));
    }

    [Fact]
    public void NameOf_AndSubjectOf_DropAnAddressOrAPhone_AndCutLongWords()
    {
        var group = new GuestSegment { Name = "Scrivere a ospite@example.com o al 3000000000" };

        Assert.Equal("Scrivere a [email] o al [tel]", MarketingDesk.NameOf(group));
        Assert.Equal("Offerta per [email]", MarketingDesk.SubjectOf("Offerta per ospite@example.com"));
        Assert.Equal(40, MarketingDesk.NameOf(new GuestSegment { Name = new string('a', 90) }).Length);
        Assert.EndsWith("…", MarketingDesk.SubjectOf(new string('a', 200)), StringComparison.Ordinal);
        Assert.Equal(MarketingDesk.MostSubject, MarketingDesk.SubjectOf(new string('a', 200)).Length);
    }

    [Fact]
    public void RowOf_ATagWithAnAddressOrAPhone_DropsThem()
    {
        var group = new GuestSegment
        {
            Name = "Amici",
            ConditionJson = """{"Version":"1.0","Groups":[{"Operator":"AND","Rules":[{"FieldId":"tag","Operator":"in","Value":["o@example.com","3000000000"]}]}]}""",
        };

        var who = AgentJson.ToElement(MarketingDesk.RowOf(group)).GetProperty("who").GetString()!;

        Assert.StartsWith("interests and tags", who, StringComparison.Ordinal);
        Assert.DoesNotContain("@", who, StringComparison.Ordinal);
        Assert.DoesNotContain("3000000", who, StringComparison.Ordinal);
    }

    [Fact]
    public void Evidence_LeadsToThePagesOfTheProduct()
    {
        var campaign = Guid.NewGuid();

        Assert.Equal("/app/short-rent/approval-queue", MarketingDesk.ApprovalsPage.Reference);
        Assert.Equal("/app/short-rent/crm/segments", MarketingDesk.GroupsPage.Reference);
        Assert.Equal($"/app/short-rent/crm/campaigns/{campaign:D}", MarketingDesk.CampaignPage(campaign, hasOwnPage: true).Reference);
        Assert.Equal(MarketingDesk.CampaignsPage, MarketingDesk.CampaignPage(campaign, hasOwnPage: false));
    }
}
