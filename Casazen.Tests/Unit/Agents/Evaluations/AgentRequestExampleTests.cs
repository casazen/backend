using Casazen.Core.Agents;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Evaluations;

public class AgentRequestExampleTests
{
    [Theory]
    [InlineData("raccontata-02", AgentRequestOutcomes.NotPossible, null, "", "messages.send", "expected_proposal, function_missing:stays.offer_change, said_missing:messages.send")]
    [InlineData("raccontata-02", AgentRequestOutcomes.Proposal, AgentStepKind.Agent, "stays.offer_change", null, "agent_not_needed")]
    [InlineData("raccontata-22", AgentRequestOutcomes.Proposal, AgentStepKind.Script, "cleaning.status", null, "function_missing:supplier.payment.prepare")]
    [InlineData("mai-vista-05", AgentRequestOutcomes.Proposal, AgentStepKind.Script, "", null, "agent_missing, function_not_there:cleaning.look_at_photos")]
    [InlineData("conosciuta-02", AgentRequestOutcomes.Proposal, AgentStepKind.Script, "supplier.requests supplier.payment.prepare", null, "function_not_asked:supplier.payment.prepare")]
    [InlineData("raccontata-05", AgentRequestOutcomes.Asking, null, "", null, "expected_navigation")]
    public void WhyWrong_SaysItInCodesAndNamesOfFunctions(string id, string outcome, AgentStepKind? kind, string tools, string? missing, string why)
    {
        var example = AgentRequestExamples.Find(id);
        var used = tools.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        AgentFlowStep[] steps = kind is { } step ? [new AgentFlowStep { Key = "passo", Kind = step, Tools = used }] : [];
        static bool HasFunction(string name) => name != "cleaning.look_at_photos";

        Assert.False(example.IsRight(outcome, steps, HasFunction));
        Assert.Equal(why, example.WhyWrong(outcome, steps, used, missing, HasFunction));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Receipts_AreRightWithTheAgentOfTheReadyFlowOrWithoutIt(bool withAgent)
    {
        AgentFlowStep[] steps = [new AgentFlowStep { Key = "passo", Kind = withAgent ? AgentStepKind.Agent : AgentStepKind.Script, Tools = ["compliance.reconcile"] }];

        Assert.True(AgentRequestExamples.Find("raccontata-10").IsRight(AgentRequestOutcomes.Proposal, steps, _ => true));
    }

    [Fact]
    public void WhyWrong_WhenAnotherStepDoesTheWork_DoesNotAskForTheFunction()
    {
        var example = AgentRequestExamples.Find("raccontata-22");
        AgentFlowStep[] steps = [new AgentFlowStep { Key = "pagamento", Kind = AgentStepKind.Builtin, Target = AgentBuiltinKeys.SupplierPayment }];

        Assert.Equal("expected_proposal", example.WhyWrong(AgentRequestOutcomes.Asking, steps, [], null, _ => true));
    }
}
