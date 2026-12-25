using Casazen.Core.Agents;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AgentFlowPlannerTests
{
    private static readonly IReadOnlyDictionary<string, bool> Nothing = new Dictionary<string, bool>();

    private static AgentFlowDefinition Flow(params AgentFlowStep[] steps) => new() { Steps = steps };

    private static AgentFlowStep Step(string key, string[]? after = null, string? when = null) =>
        new() { Key = key, Kind = AgentStepKind.Check, After = after ?? [], When = when };

    private static void End(AgentRunState state, string key, AgentStepOutcome outcome = AgentStepOutcome.Ok)
    {
        var step = state.Of(key);
        step.Outcome = outcome;
        step.State = outcome == AgentStepOutcome.Skipped ? AgentStepState.Skipped : outcome == AgentStepOutcome.Failed ? AgentStepState.Failed : AgentStepState.Done;
    }

    [Fact]
    public void Next_FollowsTheOrderThenEnds()
    {
        var flow = Flow(Step("b", after: ["a"]), Step("a"));
        var state = new AgentRunState();

        Assert.Equal("a", AgentFlowPlanner.Next(flow, state, Nothing).Step!.Key);
        End(state, "a");
        Assert.Equal("b", AgentFlowPlanner.Next(flow, state, Nothing).Step!.Key);
        End(state, "b");
        Assert.Equal(AgentPlanKind.Finished, AgentFlowPlanner.Next(flow, state, Nothing).Kind);
    }

    [Fact]
    public void Next_AStepUnderWayComesFirst()
    {
        var state = new AgentRunState();
        state.Of("b").State = AgentStepState.Active;

        Assert.Equal("b", AgentFlowPlanner.Next(Flow(Step("a"), Step("b")), state, Nothing).Step!.Key);
    }

    [Theory]
    [InlineData("step.a.failed", AgentStepOutcome.Failed, AgentPlanKind.Run)]
    [InlineData("step.a.failed", AgentStepOutcome.Ok, AgentPlanKind.Skip)]
    [InlineData("not:step.a.failed", AgentStepOutcome.Ok, AgentPlanKind.Run)]
    public void Next_ConditionOnAnotherStep_RunsOrSkips(string when, AgentStepOutcome outcome, AgentPlanKind expected)
    {
        var state = new AgentRunState();
        End(state, "a", outcome);

        var plan = AgentFlowPlanner.Next(Flow(Step("a"), Step("b", after: ["a"], when: when)), state, Nothing);

        Assert.Equal((expected, "b"), (plan.Kind, plan.Step!.Key));
    }

    [Fact]
    public void Next_ConditionNotTrueYet_LetsTheOthersGoAndIsRunWhenItBecomesTrue()
    {
        var flow = Flow(Step("avviso", when: "deadline.at_risk"), Step("a"));
        var state = new AgentRunState();
        var calm = new Dictionary<string, bool> { ["deadline.at_risk"] = false };

        Assert.Equal(["deadline.at_risk"], AgentFlowPlanner.Conditions(flow, state));
        Assert.Equal("a", AgentFlowPlanner.Next(flow, state, calm).Step!.Key);
        End(state, "a");
        Assert.Equal(AgentPlanKind.Finished, AgentFlowPlanner.Next(flow, state, calm).Kind);
        Assert.Equal("avviso", AgentFlowPlanner.Next(flow, state, new Dictionary<string, bool> { ["deadline.at_risk"] = true }).Step!.Key);
    }

    [Fact]
    public void Next_ConditionThatHoldsTheRest_IsSkippedOnceNothingElseIsLeft()
    {
        var flow = Flow(Step("avviso", when: "deadline.at_risk"), Step("fine", after: ["avviso"]));
        var state = new AgentRunState();

        var plan = AgentFlowPlanner.Next(flow, state, Nothing);
        Assert.Equal((AgentPlanKind.Skip, "avviso"), (plan.Kind, plan.Step!.Key));

        End(state, "avviso", AgentStepOutcome.Skipped);
        Assert.Equal("fine", AgentFlowPlanner.Next(flow, state, Nothing).Step!.Key);
    }

    [Fact]
    public void SendBack_ReopensTheStepAndWhatFollows_WithTheReason()
    {
        var flow = Flow(Step("a"), Step("b", after: ["a"]), Step("c", after: ["b"]), Step("d"));
        var state = new AgentRunState();
        foreach (var key in new[] { "a", "b", "c", "d" })
            End(state, key);

        AgentFlowPlanner.SendBack(flow, state, "b", "evidence.missing");

        Assert.Equal(AgentStepState.Done, state.Of("a").State);
        Assert.Equal(AgentStepState.Pending, state.Of("b").State);
        Assert.Equal(AgentStepState.Pending, state.Of("c").State);
        Assert.Equal(AgentStepState.Done, state.Of("d").State);
        Assert.Equal("evidence.missing", state.Of("b").Memory.Note);
    }
}
