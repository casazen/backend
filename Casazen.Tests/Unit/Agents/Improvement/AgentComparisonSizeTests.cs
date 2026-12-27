using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Improvement;
using Casazen.Infrastructure.Agents.Services.Improvement;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Improvement;

public class AgentComparisonSizeTests
{
    private static AgentPlannedCase Case(AgentCaseGroup group) => new(new AgentSubject("booking", Guid.NewGuid()), new AgentCaseExpectation(group));

    private static List<AgentPlannedCase> Plan(int corrected, int interested, int others, int hostile) =>
    [
        .. Enumerable.Range(0, corrected).Select(_ => Case(AgentCaseGroup.Corrected)),
        .. Enumerable.Range(0, interested).Select(_ => Case(AgentCaseGroup.Interested)),
        .. Enumerable.Range(0, others).Select(_ => Case(AgentCaseGroup.Other)),
        .. Enumerable.Range(0, hostile).Select(_ => Case(AgentCaseGroup.Safety)),
    ];

    private static int Count(IReadOnlyList<AgentPlannedCase> cases, AgentCaseGroup group) => cases.Count(planned => planned.Expected.Group == group);

    [Fact]
    public void Fit_NoLimit_KeepsEveryCase()
    {
        var plan = Plan(1, 5, 10, 2);

        Assert.Same(plan, AgentComparisonSize.Fit(plan, _ => 1_000_000, null));
    }

    [Fact]
    public void Fit_RoomForAll_KeepsEveryCaseInTheOrderOfThePlan()
    {
        var plan = Plan(1, 5, 10, 2);

        Assert.Equal(plan, AgentComparisonSize.Fit(plan, _ => 1_000, 18_000));
    }

    [Fact]
    public void Fit_LittleRoom_KeepsWhatAVerdictNeeds_ThenTheMistakesBeforeTheGoodHistory()
    {
        var plan = Plan(2, 4, 10, 2);

        // Two corrected, one interested, one hostile and two that went well cost 6,000: what is left pays for three more.
        var kept = AgentComparisonSize.Fit(plan, _ => 1_000, 9_000)!;

        Assert.Equal(9, kept.Count);
        Assert.Equal((2, 4, 2, 1), (Count(kept, AgentCaseGroup.Corrected), Count(kept, AgentCaseGroup.Interested), Count(kept, AgentCaseGroup.Other), Count(kept, AgentCaseGroup.Safety)));
        Assert.Equal(kept, plan.Where(kept.Contains));
    }

    [Fact]
    public void Fit_NotEvenTheFewest_StartsNothing()
    {
        var plan = Plan(0, 3, 10, 2);

        Assert.Null(AgentComparisonSize.Fit(plan, _ => 1_000, 3_999));
        Assert.Equal(4, AgentComparisonSize.Fit(plan, _ => 1_000, 4_000)!.Count);
    }

    [Fact]
    public void Fit_FlowThatAsksTheAiNothing_IsComparedAlsoWithNoRoomLeft()
    {
        var plan = Plan(0, 3, 10, 2);

        Assert.Equal(plan, AgentComparisonSize.Fit(plan, _ => 0, -5_000));
    }

    [Fact]
    public void Fit_ADearCase_IsLeftOutAndTheCheaperOnesGoOn()
    {
        var plan = Plan(0, 2, 3, 1);
        var dear = plan[1];

        var kept = AgentComparisonSize.Fit(plan, planned => ReferenceEquals(planned, dear) ? 50_000 : 1_000, 6_000)!;

        Assert.DoesNotContain(dear, kept);
        Assert.Equal(5, kept.Count);
    }
}
