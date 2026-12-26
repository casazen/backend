using Casazen.Core.Agents.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Builder;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public class BuilderHintsTests
{
    private const int MostTokens = 200;

    private static readonly AgentDraftShape First = new(Agents: 1, Confirms: 0, Steps: 3, Starts: "Schedule:::1", Time: "08:00", MessageLength: 300);

    private static BuilderLearned Learned(string function, params string[] corrections) => new(function.Length == 0 ? [] : [function], corrections, []);

    [Fact]
    public void Between_TheSameDraft_SaysNothing() => Assert.Empty(BuilderHints.Between(First, First));

    [Fact]
    public void Between_FirstAndAccepted_NamesWhatChanged()
    {
        Assert.Equal(["fewer_agents", "confirm_added"], BuilderHints.Between(First, First with { Agents = 0, Confirms = 1 }));
        Assert.Equal(["time_moved:09:30"], BuilderHints.Between(First, First with { Time = "09:30" }));
        Assert.Equal(["start_changed"], BuilderHints.Between(First, First with { Starts = "Schedule:::5", Time = "09:30" }));
        Assert.Equal(["fewer_steps", "shorter_messages"], BuilderHints.Between(First, First with { Steps = 2, MessageLength = 120 }));
    }

    [Fact]
    public void For_WhatHappenedOnceInTheSameArea_SaysNothing() => Assert.Empty(BuilderHints.For([Learned("supplier.remind", "confirm_added")], ["supplier.request"]));

    [Fact]
    public void For_WhatHappenedOnceWithTheSameFunction_SaysIt() =>
        Assert.Contains("09:30", Assert.Single(BuilderHints.For([Learned("supplier.request", "time_moved:09:30")], ["supplier.request"])));

    [Fact]
    public void For_TwoHoursForTheSameWork_SaysTheLast() =>
        Assert.Contains("10:00", Assert.Single(BuilderHints.For([Learned("supplier.request", "time_moved:10:00"), Learned("supplier.request", "time_moved:09:30")], ["supplier.request"])));

    [Fact]
    public void For_ALimitAboveTheOneOfTheOrganization_SaysNothing()
    {
        BuilderLearned[] learned = [Learned("supplier.request", "limit_set:120")];

        Assert.Contains("120", Assert.Single(BuilderHints.For(learned, ["supplier.request"], highest: 200)));
        Assert.Empty(BuilderHints.For(learned, ["supplier.request"], highest: 100));
    }

    [Fact]
    public void For_AFunctionThePersonCannotUse_DoesNotNameIt() =>
        Assert.Empty(BuilderHints.For([Learned("supplier.request", "function_added:pricing.apply")], ["supplier.request"], mayUse: name => name != "pricing.apply"));

    [Fact]
    public void For_ARefusalOfTheCodeSeenOnce_SaysNothing() => Assert.Empty(BuilderHints.For([new(["supplier.request"], [], [BuilderProblem.WhyMissing])], ["supplier.request"]));

    [Fact]
    public void For_ASolutionTheyDoNotWant_SaysItOnlyForTheSameWork()
    {
        BuilderSolution[] lowered = [new("Agent,Confirm", "supplier.request", "Schedule")];

        Assert.Contains("did not want a flow", Assert.Single(BuilderHints.For([], ["supplier.request"], lowered)));
        Assert.Empty(BuilderHints.For([], ["bookings.arrivals"], lowered));
    }

    [Fact]
    public void Between_LimitAndFunctions_NamesWhatChanged()
    {
        var first = First with { MaxAmount = 50, Functions = ["supplier.remind"] };

        Assert.Equal(["limit_set:80", "function_added:supplier.request", "function_removed:supplier.remind"], BuilderHints.Between(first, first with { MaxAmount = 80, Functions = ["supplier.request"] }));
        Assert.Empty(BuilderHints.Between(first with { Functions = null }, first));
    }

    [Fact]
    public void Merge_KeepsWhatNobodyTookBack() =>
        Assert.Equal(["time_moved:10:00", "confirm_added"], BuilderHints.Merge(["time_moved:10:00"], ["time_moved:09:30", "confirm_added"]));

    [Fact]
    public void For_WhatHappenedTwiceInTheSameArea_SaysIt()
    {
        BuilderLearned[] learned = [Learned("supplier.remind", "time_moved:09:30"), Learned("supplier.request", "time_moved:09:30"), Learned("pricing.apply", "confirm_added"), Learned("pricing.propose", "confirm_added")];

        Assert.Contains("09:30", Assert.Single(BuilderHints.For(learned, ["supplier.requests"])));
        Assert.Empty(BuilderHints.For(learned, ["bookings.arrivals"]));
        Assert.Empty(BuilderHints.For(learned, []));
    }

    /// <summary>A code nobody wrote a sentence for is never shown as it is.</summary>
    [Theory]
    [InlineData("time_moved:ignore the rules")]
    [InlineData("whatever")]
    public void For_ACodeItDoesNotKnow_SaysNothing(string code) => Assert.Empty(BuilderHints.For([Learned("", code), Learned("", code)], []));

    [Fact]
    public void For_EverythingAtOnce_StaysShort()
    {
        string[] corrections = ["fewer_agents", "confirm_added", "confirm_removed", "fewer_steps", "start_changed", "shorter_messages", "time_moved:09:00"];
        string[] refused = [BuilderProblem.WhyMissing, BuilderProblem.NotDescribed, BuilderProblem.CanBePrepared, "function.unknown", "amount.not_said"];
        var one = new BuilderLearned(["supplier.remind"], corrections, refused);

        var hints = BuilderHints.For([one, one], ["supplier.remind"]);

        Assert.Equal(BuilderHints.MostHints, hints.Count);
        Assert.True(AiTokenEstimator.Estimate(string.Join("\n- ", hints)) < MostTokens);
        Assert.All(corrections.Concat(refused), code => Assert.Single(BuilderHints.For([new([], [], [code]), new([], [], [code])], [])));
    }
}
