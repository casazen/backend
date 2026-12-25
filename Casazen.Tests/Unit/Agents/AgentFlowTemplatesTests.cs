using Casazen.Core.Agents;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Messages.Services;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentFlowTemplatesTests
{
    private static readonly AgentFlowTemplates Templates = new();

    // The names a flow may use, whatever is switched on today.
    private static readonly AgentFlowVocabulary Vocabulary = new(
        [.. AgentParts.Tools.Select(tool => tool.Name)],
        AgentParts.Checks,
        [.. AgentParts.Skills.Select(skill => skill.Name)],
        ["beforeCheckout", "checkoutOccurred", GuestConversationDesk.MessageReceived],
        ["beforeCheckout"]);

    public static TheoryData<string, string, int?> Definitions()
    {
        var cases = new TheoryData<string, string, int?>();
        foreach (var template in Templates.All)
        {
            foreach (var language in new[] { "it", "en" })
            {
                cases.Add(template.Key, language, null);
                cases.Add(template.Key, language, 60);
            }
        }

        return cases;
    }

    [Theory]
    [MemberData(nameof(Definitions))]
    public void Template_IsAFlowThatCanBeSavedAsItIs(string key, string language, int? maxAmount)
    {
        var definition = Templates.DefinitionOf(key, language, maxAmount)!;

        Assert.Empty(AgentFlowDefinitionValidator.Validate(definition, Vocabulary));
        Assert.Equal(AgentJson.Serialize(definition), AgentJson.Serialize(AgentFlowDefinition.FromStored(AgentJson.Serialize(definition))!));
        Assert.Equal(maxAmount, definition.Limits!.MaxAmount);
    }

    [Fact]
    public void Template_HasItsWordsInBothLanguages()
    {
        foreach (var template in Templates.All)
        {
            Assert.NotEqual(template.Name.It, template.Name.En);
            Assert.NotEqual(template.Description.It, template.Description.En);
            Assert.NotEqual(Templates.DefinitionOf(template.Key, "it", null)!.Goal!.Text, Templates.DefinitionOf(template.Key, "en", null)!.Goal!.Text);
            Assert.All(template.Flags, flag => Assert.Contains(flag, new[] { FeatureFlags.AgentEngine, FeatureFlags.GuestPortal }));
        }
    }

    [Fact]
    public void DefinitionOf_UnknownKey_IsNothing() => Assert.Null(Templates.DefinitionOf("other", "it", 60));

    // The agent chooses, the code judges: whatever decides that a cleaning is good is a control, and what a person has to accept is a question.
    [Fact]
    public void CleaningsBetweenStays_OneAgentAndControlsInCode()
    {
        var definition = Templates.DefinitionOf(CleaningsBetweenStays.Key, "it", 60)!;

        Assert.Single(definition.Steps.Where(step => step.Kind == AgentStepKind.Agent).Select(step => step.AgentName).Distinct());
        Assert.Equal(
            ["cleaning.accepted", "cleaning.completed", "cleaning.photosPresent", "guests.informed"],
            definition.Steps.Where(step => step.Kind == AgentStepKind.Check).SelectMany(step => step.Input));
        Assert.Equal(["cleaning.accepted", "cleaning.completed", "cleaning.photosPresent", "guests.informed"], definition.Goal!.Checks);
        Assert.Equal(["amount.over_limit", "cleaning.at_risk", "cleaning.photos_missing"], definition.Ask);
        Assert.Equal(
            [CleaningsBetweenStays.OrganizeStep, CleaningsBetweenStays.OrganizeStep, CleaningsBetweenStays.GuestStep],
            definition.Steps.Where(step => step.Kind == AgentStepKind.Check).Select(step => step.OnReject!.To));
    }

    // Who reads the words of the guest cannot write to anybody, and who writes never sees them.
    [Fact]
    public void OneMoreNight_WhoReadsTheGuestCannotWrite()
    {
        var definition = Templates.DefinitionOf(OneMoreNight.Key, "it", null)!;
        var writes = AgentParts.Tools.Where(tool => tool.Effect != AgentToolEffect.Read).Select(tool => tool.Name).ToHashSet(StringComparer.Ordinal);

        Assert.Equal([GuestReadMessageTool.Name], definition.Find(OneMoreNight.ReadStep)!.Tools);
        Assert.DoesNotContain(GuestReadMessageTool.Name, definition.Find(OneMoreNight.OfferStep)!.Tools);
        Assert.All(definition.Steps.Where(step => step.Tools.Contains(GuestReadMessageTool.Name)), step => Assert.Empty(step.Tools.Intersect(writes)));
    }

    // Everything a person reads while the flow works: a control, a reason or a question without words would show its code.
    [Fact]
    public void Controls_HaveTheirWordsInBothLanguages()
    {
        foreach (var language in new[] { "it", "en" })
        {
            foreach (var check in new[] { "cleaning.accepted", "cleaning.completed", "cleaning.photosPresent", "cleaning.at_risk", "cleaning.photos_missing", "guests.informed" })
                Assert.False(string.IsNullOrWhiteSpace(AgentParts.Text($"AgentCheck{AgentTextKeys.Pascal(check)}", language)), check);
            foreach (var question in new[] { "cleaning.at_risk", "cleaning.photos_missing" })
                Assert.False(string.IsNullOrWhiteSpace(AgentParts.Text($"AgentQuestion{AgentTextKeys.Pascal(question)}", language)), question);
        }
    }
}
