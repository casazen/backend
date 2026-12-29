using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Builder;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public class BuilderPlanReaderTests
{
    private const string Shop = "ordini.example.com";
    private const string Window = "cleaning.find_window";
    private const string Reason = "I messaggi degli ospiti sono sempre diversi.";

    private static readonly AgentFlowTrigger Departure = new() { Kind = AgentTriggerKind.Event, Event = "checkoutOccurred" };

    private static readonly BuilderReadyFlow Ready = new("pulizie-pronte", "Pulizie", "Pulisce", AgentFlowDefinition.Parse(JsonDocument.Parse(AgentFlowSamples.Cleaning).RootElement), []);

    private static readonly BuilderAbilities Abilities = BuilderSamples.Abilities with
    {
        Tools = [new AgentToolDescriptor(Window, 1, AgentToolEffect.Read, "property.read", null, """{"type":"object"}""", AgentConfirmation.Never, "Finds a window.")],
        Kinds = new HashSet<AgentStepKind> { AgentStepKind.Agent, AgentStepKind.Check, AgentStepKind.Confirm, AgentStepKind.Webhook },
        Targets = new Dictionary<AgentStepKind, IReadOnlyList<AgentStepTarget>> { [AgentStepKind.Webhook] = [new AgentStepTarget(Shop, "the shop")] },
        Ready = [Ready],
    };

    private static readonly AgentRequestState Conversation = AgentRequestState.StartingFrom("Chiama prima Marco Riva") with { Names = [BuilderSamples.MarcoRiva] };

    private static BuilderDraft Read(PlanAnswer plan, BuilderAbilities? abilities = null) =>
        BuilderPlanReader.Read(plan with { Name = "Prova", Goal = plan.Ready is null ? "Una prova" : null }, BuilderSamples.Context(Conversation, abilities ?? Abilities), null, null, null, 7);

    private static PlanStep Agent(string message) => new() { Key = "chiama", Kind = "agent", Tools = [Window], Why = Reason, Message = message };

    private static PlanStep Ask(string? when = null) => new() { Key = "si", Kind = "confirm", Message = "Mando l'ordine?", When = when };

    private static PlanStep Send(string? when = null) => new() { Key = "ordine", Kind = "webhook", Target = Shop, After = ["si"], Spends = true, When = when };

    [Theory]
    [InlineData(true, "askFirst")]
    [InlineData(false, "cannot")]
    public void Agent_WhoseTaskNamesSomebody_GoesBack(bool withScripts, string way)
    {
        var abilities = withScripts ? Abilities with { Kinds = Abilities.Kinds.Append(AgentStepKind.Script).ToHashSet() } : Abilities;

        var draft = Read(new PlanAnswer { Starts = [Departure], Steps = [Agent("Chiama prima supplier_1.")] }, abilities);

        Assert.Null(draft.Proposal);
        var problem = Assert.Single(draft.Problems);
        Assert.Equal((BuilderProblem.NamesSomebody, "steps[0].message"), (problem.Code, problem.Path));
        Assert.Contains(way, problem.Text);
    }

    /// <summary>The model reads what the member is for, and never the code alone: it would have to guess what to write instead.</summary>
    [Fact]
    public void Shape_ThatIsRefused_IsExplainedToTheModel()
    {
        var draft = Read(new PlanAnswer { Starts = [Departure], Steps = [Ask() with { OnReject = new AgentFlowReject("si", 1) }] });

        var problem = Assert.Single(draft.Problems);
        Assert.Equal(("step.on_reject_invalid", "steps[0].onReject"), (problem.Code, problem.Path));
        Assert.Contains("step.KEY.rejected", problem.Text, StringComparison.Ordinal);
    }

    [Fact]
    public void Shape_WithNoWordsOfItsOwn_IsSaidWithItsCode() => Assert.Equal("limits.missing", BuilderPlanFaults.Of("limits.missing"));

    [Fact]
    public void Shapes_ThatAreExplained_SayMoreThanTheirCode() =>
        Assert.All(BuilderPlanFaults.Explained, code => Assert.True(BuilderPlanFaults.Of(code).Contains(' ', StringComparison.Ordinal) && !BuilderPlanFaults.Of(code).Contains(code, StringComparison.Ordinal), code));

    [Fact]
    public void Agent_WithATaskOfItsOwn_KeepsItAndWhatItReads()
    {
        var draft = Read(new PlanAnswer { Starts = [Departure], Steps = [Ask(), Agent("Chiama chi è libero prima delle 14.") with { After = ["si"], Input = ["si"] }] });

        var agent = draft.Proposal!.Definition.Find("chiama")!;
        Assert.Equal(("Chiama chi è libero prima delle 14.", "si"), (agent.Message, Assert.Single(agent.Input)));
        Assert.Equal(Reason, draft.Proposal.Why["chiama"]);
    }

    [Theory]
    [InlineData(null, null, true)]
    [InlineData("cleaning.completed", null, false)]
    [InlineData("cleaning.completed", "step.si.ok", true)]
    [InlineData("cleaning.completed", "not:step.si.rejected", false)]
    public void Spending_AfterAQuestionThatCanBeSkipped_WaitsForItsYes(string? asksWhen, string? sendsWhen, bool isAccepted)
    {
        var draft = Read(new PlanAnswer { Starts = [Departure], Steps = [Ask(asksWhen), Send(sendsWhen)] });

        Assert.Equal(isAccepted, draft.Proposal is not null);
        if (!isAccepted)
            Assert.StartsWith("steps[1]", Assert.Single(draft.Problems).Path);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Start_FromAnotherService_IsThereOnlyWhereCallsAreTaken(bool takesCalls)
    {
        var call = new AgentFlowTrigger { Kind = AgentTriggerKind.Webhook, Fields = ["bookingId", "bookingId", "note"] };

        var draft = Read(new PlanAnswer { Starts = [call], Steps = [Ask()] }, Abilities with { TakesCalls = takesCalls });

        Assert.Equal(takesCalls, draft.Proposal is not null);
        if (takesCalls)
            Assert.Equal(["bookingId", "note"], Assert.Single(draft.Proposal!.Definition.Triggers).Fields);
    }

    [Fact]
    public void Ready_OnlyAnActiveFlowDoingTheSameWorkAtTheSameTime_CoversTheRequest()
    {
        var flow = BuilderSamples.Flow("Pulizie", Ready.Definition);
        flow.Flow.Status = AgentFlowStatus.Paused;
        Assert.False(BuilderReadyPlan.IsAlready(flow, Ready, []));

        flow.Flow.Status = AgentFlowStatus.Active;
        Assert.True(BuilderReadyPlan.IsAlready(flow, Ready, []));
        var otherTime = Ready.Definition with { Triggers = [new AgentFlowTrigger { Kind = AgentTriggerKind.Event, Event = "beforeCheckin", OffsetHours = 12 }] };
        Assert.False(BuilderReadyPlan.IsAlready(flow with { Definition = otherTime }, Ready, []));

        var otherJob = Ready.Definition with { Steps = [Ready.Definition.Steps[0] with { Tools = [Window] }, .. Ready.Definition.Steps.Skip(1)] };
        Assert.False(BuilderReadyPlan.IsAlready(flow with { Definition = otherJob }, Ready, []));
        flow.Flow.PropertyIds = [Guid.Parse(BuilderSamples.Trastevere.Id!)];
        Assert.True(BuilderReadyPlan.IsAlready(flow, Ready, [BuilderSamples.Trastevere]));
        Assert.False(BuilderReadyPlan.IsAlready(flow, Ready, [BuilderSamples.Trastevere, BuilderSamples.Navigli]));
    }

    [Fact]
    public void Ready_LeavesWhatThePlanDoesNotSay()
    {
        var known = Ready.Definition;

        var draft = Read(new PlanAnswer { Ready = Ready.Key, Steps = [.. known.Steps.Select(step => new PlanStep { Key = step.Key, Keep = true }), new PlanStep { Key = "ok", Kind = "confirm", Message = "Va bene così?", After = [known.Steps[^1].Key] }] });

        Assert.Empty(draft.Problems);
        var written = draft.Proposal!.Definition;
        Assert.Equal([.. known.Steps.Select(step => step.Key), "ok"], written.Steps.Select(step => step.Key));
        Assert.Equal((known.Goal!.Text, known.Goal.Deadline, known.Triggers.Count), (written.Goal!.Text, written.Goal.Deadline, written.Triggers.Count));
        Assert.Equal(known.Goal.Checks, written.Goal.Checks);
    }

    [Fact]
    public void Ready_ThatIsNotThere_GoesBack() =>
        Assert.Equal("ready", Assert.Single(Read(new PlanAnswer { Ready = "inventato", Steps = [Ask()] }).Problems).Path);

    [Theory]
    [InlineData("spendi fino a 80 euro", 80)]
    [InlineData("al massimo 59,90 €", 59.90)]
    [InlineData("al massimo 59.90 €", 59.90)]
    [InlineData("fino a 1.200 euro", 1200)]
    [InlineData("up to 1,200 euros", 1200)]
    public void Numbers_AreReadAsAPersonWritesThem(string text, decimal amount) => Assert.Contains(amount, BuilderPlanReader.Numbers(text));

    [Fact]
    public void Numbers_NobodyWroteAreNotThere() => Assert.DoesNotContain(900m, BuilderPlanReader.Numbers("un po' di più, ogni 7 giorni"));

    [Theory]
    [InlineData("  Pulizie  ", 20, "Pulizie")]
    [InlineData("Pulizie della domenica", 10, "Pulizie d…")]
    [InlineData("   ", 10, null)]
    public void Cut_KeepsAReadableText(string text, int most, string? expected) => Assert.Equal(expected, BuilderPlanReader.Cut(text, most));
}
