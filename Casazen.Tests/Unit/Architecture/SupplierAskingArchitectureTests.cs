using System.Reflection;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Models;
using Casazen.Core.Repositories;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Tools;
using Xunit;

namespace Casazen.Tests.Unit.Architecture;

/// <summary>A trial shows a past stay with nobody asked yet only to a flow that can ask: a tool that sends a request and is not in the list would find the job already given.</summary>
public class SupplierAskingArchitectureTests
{
    private static readonly Type[] CanReachASupplier = [typeof(ICleaningProofReminder), typeof(IBookingCleaningAssignmentService), typeof(IBookingCleaningScheduleService), typeof(IServiceRequestService), typeof(IServiceRequestRepository), typeof(ICleaningAutomationService)];

    [Fact]
    public void Tools_ThatCanReachASupplier_AreAllInOneOfTheLists()
    {
        var found = typeof(SupplierAsking).Assembly.GetTypes()
            .Where(type => type is { IsClass: true, IsAbstract: false } && type.IsAssignableTo(typeof(IAgentTool)))
            .Where(type => type.GetConstructors().SelectMany(constructor => constructor.GetParameters()).Any(parameter => CanReachASupplier.Contains(parameter.ParameterType)))
            .Select(type => type.GetField("Name", BindingFlags.Public | BindingFlags.Static)?.GetRawConstantValue() as string ?? type.Name)
            .Order(StringComparer.Ordinal);

        Assert.Equal(SupplierAsking.Tools.Concat(SupplierAsking.OnAJob).Order(StringComparer.Ordinal), found);
    }

    [Theory]
    [InlineData("cleaning.status", false)]
    [InlineData(SupplierRemindTool.Name, false)]
    [InlineData(SupplierRequestTool.Name, true)]
    [InlineData(SupplierReplaceTool.Name, true)]
    public void IsIn_AFunctionOfAStepOrOfAScript_Counts(string function, bool asks)
    {
        Assert.Equal(asks, SupplierAsking.IsIn([new AgentFlowStep { Key = "a", Kind = AgentStepKind.Agent, Tools = [function] }], [], []));
        Assert.Equal(asks, SupplierAsking.IsIn([new AgentFlowStep { Key = "a", Kind = AgentStepKind.Script, Script = "a" }], [function], []));
    }

    [Theory]
    [InlineData(RoutineActionType.CreateCleaningRequest, true)]
    [InlineData(RoutineActionType.NotifyStaff, false)]
    [InlineData(RoutineActionType.CreateActivity, false)]
    public void IsIn_AnActionOfARoutine_Counts(RoutineActionType action, bool asks)
    {
        Assert.True(RoutineAction.TryParseList($$$"""[{"type":"{{{action}}}"}]""", out var actions));

        Assert.Equal(asks, SupplierAsking.IsIn([new AgentFlowStep { Key = "a", Kind = AgentStepKind.Routine }], [], actions));
    }

    [Theory]
    [InlineData(AgentBuiltinKeys.UsualCleaning, true)]
    [InlineData(AgentBuiltinKeys.SupplierPayment, false)]
    public void IsIn_AWorkOfCasaZen_Counts(string target, bool asks) =>
        Assert.Equal(asks, SupplierAsking.IsIn([new AgentFlowStep { Key = "a", Kind = AgentStepKind.Builtin, Target = target }], [], []));
}
