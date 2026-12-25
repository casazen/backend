using System.Collections;
using System.Globalization;
using System.Reflection;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Services;
using Casazen.Core.Authorization;
using Casazen.Core.SupplierPayments;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Agents.Tools;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class SupplierPaymentAgentTests
{
    private static readonly PaySupplierAfterCheckFlow Flow = new();

    private static readonly string[] Codes = [.. typeof(SupplierPaymentCodes).GetFields(BindingFlags.Public | BindingFlags.Static).Where(field => field.IsLiteral).Select(field => (string)field.GetRawConstantValue()!)];

    private static Dictionary<string, string> Texts(string culture) => SupplierPaymentAgentTexts.Resources.GetResourceSet(culture.Length == 0 ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(culture), true, false)!
        .Cast<DictionaryEntry>().ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.Ordinal);

    [Fact]
    public void Texts_AreInBothLanguagesWithTheSameKeys()
    {
        var (italian, english) = (Texts(string.Empty), Texts("en"));

        Assert.Equal(italian.Keys.Order(StringComparer.Ordinal), english.Keys.Order(StringComparer.Ordinal));
        Assert.All(italian, text => Assert.NotEqual(text.Value, english[text.Key]));
        Assert.All(Codes, code => Assert.Contains($"AgentReason{AgentTextKeys.Pascal(code)}", italian.Keys));
    }

    [Fact]
    public void Tool_NeverPays_AndNeedsThePermissionOfWhoAsksTheSuppliers()
    {
        var tool = new SupplierPaymentPrepareTool(null!, null!).Descriptor;

        Assert.Equal((AgentToolEffect.ReversibleWrite, AgentConfirmation.Never, HostPermissions.ServiceRequestWrite), (tool.Effect, tool.Confirmation, tool.Permission));
        Assert.Contains("never pays", tool.Description, StringComparison.Ordinal);
    }

    // Whoever orders a cleaning must not be the one who says it can be paid.
    [Fact]
    public void Tool_IsOfTheAccounting_AndNotOfTheCleanings()
    {
        var who = AgentSpecialistCatalog.All.Where(specialist => specialist.Tools.Contains(SupplierPaymentPrepareTool.Name));

        Assert.Equal([AgentSpecialistKeys.Accounting], who.Select(specialist => specialist.Key));
    }

    [Theory]
    [InlineData("it")]
    [InlineData("en")]
    public void Flow_CanBeSavedAsItIs(string language)
    {
        var vocabulary = new AgentFlowVocabulary([.. AgentParts.Tools.Select(tool => tool.Name)], AgentParts.Checks, [.. AgentParts.Skills.Select(skill => skill.Name)], ["activityCompleted"], []);

        Assert.Empty(AgentFlowDefinitionValidator.Validate(Flow.DefinitionOf(language, null), vocabulary));
    }

    [Fact]
    public void Flow_IsDoneByRules_AndChecksBeforeItPrepares()
    {
        var definition = Flow.DefinitionOf("it", null);

        Assert.Equal(0, definition.Limits!.MaxTokens);
        Assert.Equal([AgentStepKind.Check, AgentStepKind.Builtin, AgentStepKind.Builtin], definition.Steps.Select(step => step.Kind));
        Assert.Equal([SupplierWorkCheck.Name], definition.Steps[0].Input);
        Assert.All(definition.Steps.Skip(1), step => Assert.Equal([PaySupplierAfterCheckFlow.CheckStep], step.After));
        Assert.All(definition.Steps.Skip(1), step => Assert.Equal(SupplierPaymentWork.Name, step.Target));
        Assert.Equal(["step.controllo.ok", "step.controllo.rejected"], definition.Steps.Skip(1).Select(step => step.When));
    }

    [Fact]
    public void Templates_OfferItWithItsWords()
    {
        var template = Assert.Single(new AgentFlowTemplates([Flow]).All, template => template.Key == PaySupplierAfterCheckFlow.Key);

        Assert.Equal(("Paga il fornitore dopo il controllo", "Pay the supplier after the check"), (template.Name.It, template.Name.En));
        Assert.Contains("Paghi sempre tu", template.Description.It, StringComparison.Ordinal);
    }
}
