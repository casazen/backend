using System.Collections;
using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Options;
using Casazen.Core.Authorization;
using Casazen.Core.Regulatory;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Agents.Services.Scripts;
using Casazen.Infrastructure.Agents.Tools;
using Microsoft.Extensions.Options;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class ComplianceAgentTests
{
    private static readonly IAgentTool[] Tools =
    [
        new ComplianceExpectedTool(null!), new AlloggiatiReceiptFetchTool(null!, null!, null!), new IstatOutcomeFetchTool(null!), new ComplianceProofAttachTool(null!, null!),
        new ComplianceReconcileTool(null!, null!), new IstatMonthRoutesTool(null!, null!, null!, null!), new IstatMonthSendTool(null!, null!), new IstatReceiptFetchTool(null!, null!),
        new IstatMonthHandOverTool(null!, null!),
    ];

    private static readonly ReceiptsAndSubmissions Flow = new();

    private static readonly IstatMonthFlow Month = new();

    public static TheoryData<string, string> Flows() => new() { { ReceiptsAndSubmissions.Key, "it" }, { ReceiptsAndSubmissions.Key, "en" }, { IstatMonthFlow.Key, "it" }, { IstatMonthFlow.Key, "en" } };

    private static Dictionary<string, string> Texts(string culture) => ComplianceAgentTexts.Resources.GetResourceSet(culture.Length == 0 ? CultureInfo.InvariantCulture : CultureInfo.GetCultureInfo(culture), true, false)!
        .Cast<DictionaryEntry>().ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.Ordinal);

    [Fact]
    public void Texts_AreInBothLanguagesWithTheSameKeys()
    {
        var (italian, english) = (Texts(string.Empty), Texts("en"));

        Assert.Equal(italian.Keys.Order(StringComparer.Ordinal), english.Keys.Order(StringComparer.Ordinal));
        Assert.All(italian, text =>
        {
            Assert.False(string.IsNullOrWhiteSpace(text.Value), text.Key);
            Assert.NotEqual(text.Value, english[text.Key]);
        });
    }

    [Fact]
    public void Tools_BelongToTheModule_AndOnlyWhoMaySendChangesSomething() => Assert.All(Tools, tool =>
    {
        Assert.Equal("compliance", Assert.IsAssignableFrom<IAgentToolModule>(tool).Module);
        Assert.Equal(tool.Descriptor.Effect == AgentToolEffect.Read ? "booking.read" : HostPermissions.AlloggiatiSubmit, tool.Descriptor.Permission);
    });

    [Fact]
    public void Tools_OnlyOneSendsToAnAuthorityAndItAlwaysAsks()
    {
        var sends = Assert.Single(Tools, tool => tool.Descriptor.Effect is AgentToolEffect.ExternalSend or AgentToolEffect.SensitiveWrite).Descriptor;

        Assert.Equal((IstatMonthDesk.SendTool, AgentConfirmation.Always), (sends.Name, sends.Confirmation));
    }

    [Fact]
    public void ReasonsAndControls_HaveTheirWords()
    {
        string[] codes =
        [
            ComplianceAgentCodes.Proven, ComplianceAgentCodes.OnlyWaiting, ComplianceAgentCodes.ToCheck, ComplianceAgentCodes.Assigned, ComplianceAgentCodes.Unassigned, ComplianceAgentCodes.DownloadOff,
            ComplianceAgentCodes.CredentialsRefused, ComplianceAgentCodes.PortalSilent, ComplianceAgentCodes.RegionToVerify, .. IstatMonthCodes.All,
        ];

        Assert.All(codes, code => Assert.NotEmpty(ComplianceAgentTexts.Get($"AgentReason{AgentTextKeys.Pascal(code)}", "it")));
        Assert.All(new[] { ComplianceProvenCheck.Name, ComplianceAccountedCheck.Name, IstatMonthAccountedCheck.Name }, code => Assert.NotEmpty(ComplianceAgentTexts.Get($"AgentCheck{AgentTextKeys.Pascal(code)}", "it")));
    }

    [Theory]
    [InlineData(IstatMonthCodes.AskDirect)]
    [InlineData(IstatMonthCodes.AskSite)]
    public void Questions_SayWhatIsAboutToLeaveAlsoWithoutTheirNumbers(string code)
    {
        foreach (var language in new[] { "it", "en" })
        {
            var (title, detail) = ($"AgentQuestion{AgentTextKeys.Pascal(code)}", $"AgentQuestion{AgentTextKeys.Pascal(code)}Detail");

            Assert.Contains("{period", ComplianceAgentTexts.Get(title, language), StringComparison.Ordinal);
            Assert.DoesNotContain("{", ComplianceAgentTexts.Get($"{title}Short", language), StringComparison.Ordinal);
            Assert.All(new[] { "{houses}", "{arrivals}", "{departures}", "{nights}" }, fact => Assert.Contains(fact, ComplianceAgentTexts.Get(detail, language), StringComparison.Ordinal));
        }
    }

    [Theory]
    [MemberData(nameof(Flows))]
    public void Flow_CanBeSavedAsItIs(string key, string language)
    {
        IAgentFlowTemplateSource flow = key == IstatMonthFlow.Key ? Month : Flow;
        var vocabulary = new AgentFlowVocabulary([.. AgentParts.Tools.Select(tool => tool.Name)], AgentParts.Checks, [.. AgentParts.Skills.Select(skill => skill.Name)], [], []);

        var definition = flow.DefinitionOf(language, null);

        Assert.Empty(AgentFlowDefinitionValidator.Validate(definition, vocabulary));
        Assert.Equal(definition.Steps.Where(s => s.Kind == AgentStepKind.Script).Select(s => s.Key), flow.ScriptsOf(language).Select(s => s.StepKey));
        var analyzer = new AgentScriptAnalyzer(Options.Create(new AgentScriptOptions()));
        Assert.All(flow.ScriptsOf(language), script =>
        {
            var analysis = analyzer.Analyze(script.Code, script.AllowedFunctions);
            Assert.True(analysis.Ok, $"{script.StepKey}: {string.Join(", ", analysis.Problems)}");
            Assert.Equal(script.AllowedFunctions.Order(StringComparer.Ordinal), analysis.UsedFunctions.Order(StringComparer.Ordinal));
        });
    }

    // The agent may only read and explain: what is filed, opened or asked again is done by the scripts and the person.
    [Fact]
    public void Flow_TheAgentOnlyReads()
    {
        var agent = Assert.Single(Flow.DefinitionOf("it", null).Steps, step => step.Kind == AgentStepKind.Agent);
        var writes = Tools.Where(t => t.Descriptor.Effect != AgentToolEffect.Read).Select(t => t.Descriptor.Name);

        Assert.Empty(agent.Tools.Intersect(writes));
        Assert.Equal($"step.{ReceiptsAndSubmissions.CheckStep}.rejected", agent.When);
    }

    // Whatever leaves goes through the question of the tool: no model is asked, and the step says before the yes which tools it can use.
    [Fact]
    public void Month_IsDoneByRulesAndSaysWhatItUses()
    {
        var definition = Month.DefinitionOf("it", null);

        Assert.DoesNotContain(definition.Steps, step => step.Kind == AgentStepKind.Agent);
        Assert.Equal(0, definition.Limits!.MaxTokens);
        Assert.Equal(IstatMonthJob.Name, Assert.Single(definition.Steps, step => step.Kind == AgentStepKind.Builtin).Target);
        Assert.Contains(IstatMonthDesk.SendTool, definition.Steps.SelectMany(step => step.Tools));
    }

    [Fact]
    public void Templates_OfferItNextToTheOthers()
    {
        var templates = new AgentFlowTemplates([Flow]);

        Assert.Equal([.. new AgentFlowTemplates().All.Select(t => t.Key), ReceiptsAndSubmissions.Key], templates.All.Select(t => t.Key));
        Assert.NotNull(templates.DefinitionOf(ReceiptsAndSubmissions.Key, "it", null));
        Assert.NotEmpty(templates.ScriptsOf(ReceiptsAndSubmissions.Key, "it"));
        Assert.Empty(templates.ScriptsOf(CleaningsBetweenStays.Key, "it"));
        Assert.Null(templates.DefinitionOf("other", "it", null));
        Assert.DoesNotContain(new AgentFlowTemplates().All, t => t.Key == ReceiptsAndSubmissions.Key);
    }

    [Theory]
    [InlineData(20, 0, 21)]
    [InlineData(15, 0, 20)]
    [InlineData(19, 30, 21)]
    public void Deadline_OfAFlowWithATime_IsJustBeforeItsNextStart(int hour, int minute, int lastDay)
    {
        var started = new DateTime(2027, 1, 20, hour, minute, 0, DateTimeKind.Utc);

        var deadline = AgentRunDeadline.Of(null, started, new AgentEngineOptions(), Flow.DefinitionOf("it", null), waits: TimeSpan.Zero);

        Assert.Equal(new DateTime(2027, 1, lastDay, 19, 55, 0, DateTimeKind.Utc), deadline);
    }
}
