using Casazen.Core.Agents;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Services.Suggestions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class AutomationCoverageTests
{
    private static readonly Guid House = Guid.NewGuid();
    private static readonly OperatorActionKind Message = OperatorActionCatalog.Find(OperatorActionCodes.MessageSend)!;
    private static readonly OperatorActionKind Cleaning = OperatorActionCatalog.Find(OperatorActionCodes.CleaningRequest)!;

    private static AutomationCoverageOfOrg Org(string[] tools, CoveringFlow? flow = null, CoveringRoutine? routine = null, bool routinesOn = false)
    {
        var flags = new Mock<IFeatureFlags>();
        flags.Setup(f => f.IsEnabled(FeatureFlags.Routines)).Returns(routinesOn);
        return new AutomationCoverageOfOrg(tools.ToHashSet(StringComparer.Ordinal), flow is null ? [] : [flow], routine is null ? [] : [routine], flags.Object);
    }

    private static CoveringFlow Flow(string tool, AgentTriggerKind kind, string? eventName = null, Guid[]? houses = null) => new(houses, [tool], [new AgentTrigger { Kind = kind, EventType = eventName }]);

    [Fact]
    public void CanDo_OnlyWithAToolOfTheSameKind()
    {
        Assert.True(Org(["message.send"]).CanDo(Message));
        Assert.False(Org(["supplier.request"]).CanDo(Message));
        Assert.True(Org(["supplier.request"]).CanDo(Cleaning));
        Assert.False(Org([]).CanDo(Message));
        Assert.True(Org([], routinesOn: true).CanDo(Message));
    }

    [Theory]
    [InlineData(AgentTriggerKind.Event, "beforeCheckin", "arrival-1d", true)]
    [InlineData(AgentTriggerKind.Event, "checkoutOccurred", "arrival-1d", false)]
    [InlineData(AgentTriggerKind.Event, "checkoutOccurred", "departure+1d", true)]
    [InlineData(AgentTriggerKind.Schedule, null, "arrival-1d", true)]
    [InlineData(AgentTriggerKind.Request, null, "arrival-1d", false)]
    public void Covers_AMessage_OnlyAtTheSamePointOfTheStay(AgentTriggerKind kind, string? eventName, string moment, bool expected) =>
        Assert.Equal(expected, Org(["message.send"], Flow("message.send", kind, eventName)).Covers(Message, House, moment));

    [Fact]
    public void Covers_AFlowOfSomeHouses_OnlyInThoseHouses()
    {
        var org = Org(["cleaning.create"], Flow("cleaning.create", AgentTriggerKind.Event, "checkoutOccurred", [House]));

        Assert.True(org.Covers(Cleaning, House, null));
        Assert.False(org.Covers(Cleaning, Guid.NewGuid(), null));
        Assert.False(org.Covers(Cleaning, null, null));
        Assert.False(org.Covers(Message, House, "departure-0d"));
    }

    [Fact]
    public void Covers_ARoutineThatDoesTheSame()
    {
        var org = Org([], routine: new CoveringRoutine(RoutineEventType.CheckoutOccurred, [RoutineActionType.CreateCleaningRequest]), routinesOn: true);

        Assert.True(org.Covers(Cleaning, House, "departure-0d"));
        Assert.False(org.Covers(Message, House, "departure-0d"));
    }
}
