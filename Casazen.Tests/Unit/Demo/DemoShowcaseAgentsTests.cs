using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Improvement;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Demo;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Infrastructure.Agents.Services.Scripts;
using Casazen.Tests.Unit.Agents;
using Casazen.Tests.Unit.Agents.Builder;
using Microsoft.Extensions.Options;
using Xunit;

namespace Casazen.Tests.Unit.Demo;

public class DemoShowcaseAgentsTests
{
    [Fact]
    public void AgentScenarios_AreAllInTheCatalogOnce()
    {
        Assert.Equal(17, DemoShowcaseCatalog.AgentScenarios.Count);
        Assert.Equal(DemoShowcaseCatalog.AgentScenarios.Distinct(StringComparer.Ordinal), DemoShowcaseCatalog.AgentScenarios);
        Assert.All(DemoShowcaseCatalog.AgentScenarios, scenario => Assert.Single(DemoShowcaseCatalog.Scenarios, scenario));
    }

    [Fact]
    public void RoutineFlow_ShowsAnActiveRoutineOfTheShowcase()
    {
        var routine = Assert.Single(DemoShowcaseCatalog.Routines, routine => routine.Key == DemoShowcaseCatalog.AgentRoutineFlow.RoutineKey);

        Assert.True(routine.Active);
        Assert.False(routine.IsTestMode);
    }

    [Fact]
    public void CleaningFlow_IsTheReadyOneWithAgentAndCheck()
    {
        var template = DemoShowcaseCatalog.AgentCleaningFlow;

        var definition = new AgentFlowTemplates().DefinitionOf(template.TemplateKey, "it", template.MaxAmount);

        Assert.NotNull(definition);
        Assert.Contains("TEST", template.Name, StringComparison.Ordinal);
        Assert.Contains(definition.Steps, step => step.Kind == AgentStepKind.Agent);
        Assert.Contains(definition.Steps, step => step.Kind == AgentStepKind.Check);
        Assert.Equal(template.MaxAmount, definition.Limits!.MaxAmount);
    }

    [Fact]
    public void PayFlow_IsTheReadyOneThatNeverAsksTheAi()
    {
        var template = DemoShowcaseCatalog.AgentPayFlow;
        var ready = new PaySupplierAfterCheckFlow();

        Assert.Equal(ready.Template.Key, template.TemplateKey);
        Assert.Contains("TEST", template.Name, StringComparison.Ordinal);
        Assert.False(ready.DefinitionOf("it", template.MaxAmount).UsesAi());
    }

    [Fact]
    public void ArrivalsFlow_IsValidStartsOnlyOnRequestAndAsksBeforeItSends()
    {
        var flow = DemoShowcaseCatalog.AgentArrivalsFlow;
        var host = new Uri(flow.WebhookAddress).Host;
        var vocabulary = new AgentFlowVocabulary([.. AgentParts.Tools.Select(tool => tool.Name)], AgentParts.Checks, [], [], []);

        Assert.Empty(AgentFlowDefinitionValidator.Validate(flow.Definition, vocabulary));
        Assert.Contains("TEST", flow.Name, StringComparison.Ordinal);
        Assert.EndsWith(".example.com", host, StringComparison.Ordinal);
        Assert.Empty(flow.Definition.Triggers);
        Assert.False(flow.Definition.UsesAi());
        var webhook = Assert.Single(flow.Definition.Steps, step => step.Kind == AgentStepKind.Webhook);
        Assert.Equal(AgentWebhookTargetKeys.Of(host), webhook.Target);
        Assert.Equal([flow.ConfirmStep], webhook.After);
        Assert.Equal($"step.{flow.ConfirmStep}.ok", webhook.When);
        Assert.Equal(AgentStepKind.Script, flow.Definition.Find(flow.ScriptStep)!.Kind);
        Assert.Equal(AgentStepKind.Confirm, flow.Definition.Find(flow.ConfirmStep)!.Kind);
    }

    [Fact]
    public void ArrivalsScripts_PassTheAnalyzerAndOnlyRead()
    {
        var flow = DemoShowcaseCatalog.AgentArrivalsFlow;
        var analyzer = new AgentScriptAnalyzer(Options.Create(new AgentScriptOptions()));

        Assert.Equal(3, flow.Versions.Select(script => script.Code).Distinct(StringComparer.Ordinal).Count());
        Assert.InRange(flow.ActiveVersion, 1, flow.Versions.Count);
        Assert.All(flow.Versions, script =>
        {
            var analysis = analyzer.Analyze(script.Code, script.AllowedFunctions);
            Assert.True(analysis.Ok, string.Join(", ", analysis.Problems));
            Assert.Equal(script.AllowedFunctions, analysis.UsedFunctions);
            Assert.Equal(flow.ScriptStep, script.StepKey);
            Assert.All(script.AllowedFunctions, name => Assert.Equal(AgentToolEffect.Read, AgentParts.Tools.Single(tool => tool.Name == name).Effect));
        });
    }

    [Fact]
    public void WaitingRunAndNotices_BelongToTheArrivalsFlow()
    {
        var flow = DemoShowcaseCatalog.AgentArrivalsFlow;

        Assert.Equal(flow.Key, DemoShowcaseCatalog.AgentWaitingRun.FlowKey);
        Assert.All(DemoShowcaseCatalog.AgentUpdateNotices, notice =>
        {
            Assert.Equal(flow.Key, notice.FlowKey);
            Assert.Equal(notice.FromVersion + 1, notice.ToVersion);
            Assert.InRange(notice.ToVersion, 2, flow.Versions.Count);
            Assert.All(notice.Items, item => Assert.All(new[] { item.Title, item.Detail }, text => Assert.False(string.IsNullOrWhiteSpace(text.It) || string.IsNullOrWhiteSpace(text.En))));
            Assert.Contains("TEST", notice.Items[0].Detail.It, StringComparison.Ordinal);
            Assert.StartsWith("Adesso puoi", notice.Items[1].Title.It, StringComparison.Ordinal);
        });
        Assert.Equal(flow.ActiveVersion, Assert.Single(DemoShowcaseCatalog.AgentUpdateNotices, notice => notice.Status == AgentFlowNoticeStatus.Applied).ToVersion);
        Assert.Equal(flow.ActiveVersion, Assert.Single(DemoShowcaseCatalog.AgentUpdateNotices, notice => notice.Status == AgentFlowNoticeStatus.Available).FromVersion);
    }

    [Fact]
    public void Memories_AreOneSaidByTheHostAndOneToConfirm()
    {
        var said = Assert.Single(DemoShowcaseCatalog.AgentMemories, memory => memory.Text is not null);
        var noticed = Assert.Single(DemoShowcaseCatalog.AgentMemories, memory => memory.Text is null);

        Assert.Contains("TEST", said.Text, StringComparison.Ordinal);
        Assert.Null(AgentMemoryGuard.Refuse(said.Text!));
        Assert.True(TimeOnly.TryParseExact(noticed.CheckOutTime, "HH:mm", out _));
        Assert.True(noticed.Cases >= AgentMemoryRules.CasesToPropose);
        Assert.All(DemoShowcaseCatalog.AgentMemories, memory => Assert.Contains(DemoShowcaseCatalog.Properties, property => property.Key == memory.PropertyKey));
    }

    [Fact]
    public void BuilderAnswer_SaysThatItIsATestAndNothingOfAnybody()
    {
        var template = DemoShowcaseCatalog.AgentBuilderAnswer;

        Assert.Contains("TEST", template.Question, StringComparison.Ordinal);
        Assert.Null(AgentMemoryGuard.Refuse($"{template.Question}\n{template.Answer}"));
        Assert.InRange(template.Answer.Length, 1, BuilderAnswered.MaxAnswerLength);
        Assert.All(template.Functions, name => Assert.NotNull(BuilderWholeCatalog.Abilities.Find(name)));
    }

    [Fact]
    public void Suggestion_IsAHabitCasaZenWouldPropose()
    {
        var pattern = DemoShowcaseCatalog.AgentSuggestion.Pattern;
        var options = new AutomationSuggestionOptions();

        Assert.NotNull(OperatorActionCatalog.Find(pattern.ActionCode));
        Assert.True(pattern.Count >= options.Count);
        Assert.True(pattern.Consistency >= (decimal)options.Consistency);
        Assert.Equal(options.WindowDays, pattern.WindowDays);
    }

    [Fact]
    public void ConnectedSite_HasNoCredentialToInvent()
    {
        var site = DemoShowcaseCatalog.AgentConnectedSite;

        Assert.Contains("TEST", site.Label, StringComparison.Ordinal);
        Assert.NotEmpty(site.Operations);
        Assert.Contains(DemoShowcaseCatalog.Properties, property => property.Key == site.PropertyKey);
        Assert.DoesNotContain(
            typeof(DemoAgentSiteTemplate).GetProperties(),
            property => property.Name.Contains("Password", StringComparison.OrdinalIgnoreCase) || property.Name.Contains("Secret", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void StayOffer_IsForADirectStayThatHasNotBegun()
    {
        var offer = DemoShowcaseCatalog.AgentStayOffer;
        var stay = Assert.Single(DemoShowcaseCatalog.Properties.SelectMany(property => property.Bookings), booking => booking.Key == offer.BookingKey);

        Assert.Equal(BookingSource.Direct, stay.Source);
        Assert.Equal(BookingStatus.Confirmed, stay.Status);
        Assert.EndsWith("@example.com", stay.Email, StringComparison.Ordinal);
        Assert.NotEqual(DemoShowcaseCatalog.GuestAppEmail, stay.Email);
        Assert.True(stay.CheckInOffsetDays + offer.ArrivalDays > offer.OpenDays);
        Assert.NotEqual((0, 0), (offer.ArrivalDays, offer.DepartureDays));
    }

    [Fact]
    public void ImprovedFlow_IsValidOnlyReadsAndStartsOnlyOnRequest()
    {
        var flow = DemoShowcaseCatalog.AgentImprovedFlow;
        var vocabulary = new AgentFlowVocabulary(
            [.. AgentParts.Tools.Select(tool => tool.Name)], AgentParts.Checks, [.. AgentParts.Skills.Select(skill => skill.Name)], [], []);

        Assert.Empty(AgentFlowDefinitionValidator.Validate(flow.Definition, vocabulary));
        Assert.Contains("TEST", flow.Name, StringComparison.Ordinal);
        Assert.Empty(flow.Definition.Triggers);
        Assert.All(flow.Definition.Steps.SelectMany(step => step.Tools), name => Assert.Equal(AgentToolEffect.Read, AgentParts.Tools.First(tool => tool.Name == name).Effect));
    }

    [Fact]
    public void Improvement_IsOneCasaZenWouldPropose()
    {
        var before = DemoShowcaseCatalog.AgentImprovedFlow.Definition;
        var improvement = DemoShowcaseCatalog.AgentImprovement;
        var after = new AgentFlowPatch { Steps = [new AgentStepPatch(improvement.StepKey, improvement.Task)] }.Apply(before);

        Assert.Equal(DemoShowcaseCatalog.AgentImprovedFlow.Key, improvement.FlowKey);
        Assert.NotNull(after);
        Assert.Empty(AgentImprovementGuard.Problems(before, after, new HashSet<Guid>()));
        Assert.All(new[] { improvement.What.It, improvement.What.En }, text => Assert.True(AgentImprovementGuard.IsPlainText(text, null, new HashSet<Guid>())));
        Assert.True(AgentErrorKinds.CanBeImproved(improvement.Code));
        Assert.InRange(improvement.Hits, AgentLessonPattern.MinCases, improvement.Total);
        Assert.All(improvement.Cases, example => Assert.Contains(DemoShowcaseCatalog.Properties.SelectMany(property => property.Bookings), booking => booking.Key == example.BookingKey));

        List<AgentComparedCase> compared =
        [
            .. improvement.Cases.Select(example => new AgentComparedCase(
                new AgentCaseExpectation(example.Group, example.Group == AgentCaseGroup.Interested ? improvement.Code : null), Tried(example.Before), Tried(example.After))),
        ];
        Assert.Equal(improvement.Cases.Select(example => (example.Before, example.After)), compared.Select(one => (one.WasRight, one.IsRight)));
        Assert.Equal(AgentImprovementJudge.Better, AgentImprovementJudge.Decide(compared));

        AgentTriedCase Tried(bool right) => right
            ? new AgentTriedCase(AgentTrialOutcome.Ok, AgentReasons.StepsDone, [])
            : new AgentTriedCase(AgentTrialOutcome.Ask, improvement.Code, []);
    }

    [Fact]
    public void LighterWork_ChangesOnlyWhoReads()
    {
        var work = DemoShowcaseCatalog.AgentLighterWork;
        var before = work.Flow.Definition;
        var after = before with { Steps = [.. before.Steps.Select(step => step with { Way = work.WayFor("test") })] };
        var vocabulary = new AgentFlowVocabulary(
            [.. AgentParts.Tools.Select(tool => tool.Name)], AgentParts.Checks, [.. AgentParts.Skills.Select(skill => skill.Name)], [], []);

        Assert.Empty(AgentFlowDefinitionValidator.Validate(after, vocabulary));
        Assert.Empty(AgentWayGuard.Problems(before, after));
        Assert.Contains("TEST", work.Flow.Name, StringComparison.Ordinal);
        Assert.InRange(work.TokensAfter, 1, work.TokensBefore - 1);
        Assert.All(work.Readings, name => Assert.Equal(AgentToolEffect.Read, AgentParts.Tools.First(tool => tool.Name == name).Effect));
        Assert.All(work.Cases, key => Assert.Contains(DemoShowcaseCatalog.Properties.SelectMany(property => property.Bookings), booking => booking.Key == key));
    }

    [Fact]
    public void SolvedError_IsHowTheImprovedFlowWorkedBefore()
    {
        var flow = DemoShowcaseCatalog.AgentImprovedFlow;
        var solved = DemoShowcaseCatalog.AgentSolvedError;
        var first = new AgentFlowPatch { Steps = [new AgentStepPatch(solved.StepKey, solved.FirstTask)] }.Apply(flow.Definition);

        Assert.Equal(flow.Key, solved.FlowKey);
        Assert.NotNull(first);
        Assert.Empty(AgentImprovementGuard.Problems(first, flow.Definition, new HashSet<Guid>()));
        Assert.All(new[] { solved.What.It, solved.What.En }, text => Assert.True(AgentImprovementGuard.IsPlainText(text, null, new HashSet<Guid>())));
    }

    [Fact]
    public void OutsideAccess_IsOffInTheDemo() => Assert.False(DemoShowcaseCatalog.AgentOutsideAccess.Allowed);

    [Fact]
    public void AnsweredGuest_IsTheReadyFlowWhoseAgentMakesTheOffer()
    {
        var template = DemoShowcaseCatalog.AgentAnsweredGuest;

        var definition = new AgentFlowTemplates().DefinitionOf(template.Flow.TemplateKey, "it", template.Flow.MaxAmount);

        Assert.NotNull(definition);
        Assert.Equal(
            [OneMoreNight.ReadStep, OneMoreNight.OfferStep, OneMoreNight.ToldStep, OneMoreNight.AnswerStep],
            definition.Steps.Select(step => step.Key));
        Assert.False(string.IsNullOrWhiteSpace(definition.Find(OneMoreNight.OfferStep)!.AgentName));
        Assert.Contains("TEST", template.Flow.Name, StringComparison.Ordinal);
        Assert.Contains("TEST", template.Asked, StringComparison.Ordinal);
        Assert.InRange(template.AskedMinutesBefore, 1, 60);
    }

    [Fact]
    public void FlowTodo_HoldsARestingRoutineThatRaisesAToDo_OnAStayItHasAlreadyWorkedOn()
    {
        var template = DemoShowcaseCatalog.AgentFlowTodo;
        var routine = Assert.Single(DemoShowcaseCatalog.Routines, routine => routine.Key == template.RoutineKey);
        var stay = Assert.Single(DemoShowcaseCatalog.Properties.SelectMany(property => property.Bookings), booking => booking.Key == template.BookingKey);
        var action = Assert.Single(routine.Actions);

        Assert.False(routine.Active);
        Assert.False(routine.IsTestMode);
        Assert.NotEqual(DemoShowcaseCatalog.AgentRoutineFlow.RoutineKey, routine.Key);
        Assert.Equal(RoutineActionType.CreateActivity, action.Type);
        Assert.True(RoutineAction.TryParseList($$"""[{"type":"{{action.Type}}","config":{{action.ConfigJson}}}]""", out var parsed));
        Assert.True(RoutineActionRules.TryReadActivity(Assert.Single(parsed), out var text, out _));
        Assert.True(text.Contains("DEMO", StringComparison.Ordinal) || text.Contains("TEST", StringComparison.Ordinal));
        Assert.Equal(RoutineEventType.BeforeCheckin, routine.EventType);
        Assert.Equal(BookingStatus.Confirmed, stay.Status);
        Assert.InRange(stay.CheckInOffsetDays, 1, routine.DaysBefore);
        Assert.Contains("TEST", template.Question, StringComparison.Ordinal);
        Assert.Contains("TEST", template.Reason, StringComparison.Ordinal);
        Assert.InRange(template.MinutesAgo, 1, 24 * 60);
    }

    [Fact]
    public void Keys_FitTheMarkers()
    {
        string[] keys =
        [
            DemoShowcaseCatalog.AgentCleaningFlow.Key, DemoShowcaseCatalog.AgentPayFlow.Key, DemoShowcaseCatalog.AgentSolvedError.Key, DemoShowcaseCatalog.AgentArrivalsFlow.Key, DemoShowcaseCatalog.AgentWaitingRun.Key,
            DemoShowcaseCatalog.AgentBuilderAnswer.Key, DemoShowcaseCatalog.AgentSuggestion.Key, DemoShowcaseCatalog.AgentConnectedSite.Key,
            DemoShowcaseCatalog.AgentAnsweredGuest.Key, DemoShowcaseCatalog.AgentAnsweredGuest.Flow.Key, DemoShowcaseCatalog.AgentFlowTodo.Key,
            DemoShowcaseCatalog.AgentStayOffer.Key, DemoShowcaseCatalog.AgentImprovedFlow.Key, DemoShowcaseCatalog.AgentLighterWork.Key, DemoShowcaseCatalog.AgentLighterWork.Flow.Key, .. DemoShowcaseCatalog.AgentMemories.Select(memory => memory.Key),
        ];

        Assert.Equal(keys.Distinct(StringComparer.Ordinal), keys);
        Assert.All(keys, key => Assert.InRange(key.Length, 1, 80));
    }
}
