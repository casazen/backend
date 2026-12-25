using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Authorization;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Messages.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Tests.Integration.Agents.Stays;
using Casazen.Tests.Integration.Postgres;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Messages;

/// <summary>One answers a guest at a time: a person before an agent, an agent before the rest.</summary>
[Collection(StaySimulations.Name)]
public sealed class GuestConversationDeskPostgresTests(StaySimulationFactory factory)
{
    [PostgresFact]
    public async Task Read_KeepsWhatNobodyAnswered_AndAMessageSentAtItsHourAnswersNobody()
    {
        var world = await WorldAsync();
        Assert.Null(await ReadAsync(world));

        await world.GuestWritesAsync("C’è un parcheggio?");
        world.Wait(TimeSpan.FromMinutes(1));
        await world.InOrgAsync(services => services.GetRequiredService<IGuestMessageService>().ReplyAsAutomationAsync(world.StayId, "Ti aspettiamo!", Guid.NewGuid().ToString("N")));
        world.Wait(TimeSpan.FromMinutes(1));
        await world.GuestWritesAsync("E il wifi?");

        var asked = (await ReadAsync(world))!;
        Assert.Equal(["C’è un parcheggio?", "E il wifi?"], asked.Unanswered);
        Assert.Null(asked.Answer);
        Assert.Null(asked.PersonWroteAt);

        world.Wait(TimeSpan.FromMinutes(1));
        await world.HostWritesAsync("Sì, nel cortile.");

        var answered = (await ReadAsync(world))!;
        Assert.Empty(answered.Unanswered);
        Assert.Equal(MessageOrigin.Person, answered.Answer!.Origin);
    }

    // Twelve hours after the last word of a person, a new question of the guest is again for whoever answers first.
    [PostgresFact]
    public async Task Person_HoldsTheConversationForTwelveHours()
    {
        var world = await WorldAsync();
        await world.GuestWritesAsync("Buongiorno!");
        world.Wait(TimeSpan.FromMinutes(1));
        await world.HostWritesAsync("Buongiorno a voi.");
        world.Wait(TimeSpan.FromMinutes(1));
        await world.GuestWritesAsync("C’è un parcheggio?");

        var conversation = (await ReadAsync(world))!;

        Assert.True(conversation.IsHeldByPerson(world.Now));
        Assert.True(conversation.IsHeldByPerson(world.Now + GuestConversation.PersonHolds - TimeSpan.FromMinutes(2)));
        Assert.False(conversation.IsHeldByPerson(world.Now + GuestConversation.PersonHolds));
    }

    [PostgresFact]
    public async Task Answer_TwoAgentsToTheSameMessage_OnlyTheFirstIsWritten()
    {
        var world = await WorldAsync();
        await world.GuestWritesAsync("C’è un parcheggio?");
        var conversation = (await ReadAsync(world))!;

        var outcomes = await Task.WhenAll(AnswerAsync(world, conversation, "Sì, nel cortile."), AnswerAsync(world, conversation, "Sì, davanti alla casa."));
        var again = await AnswerAsync(world, conversation, (await world.AnswersToGuestAsync()).Single().Text);

        Assert.Equal([GuestAnswerOutcome.Sent, GuestAnswerOutcome.AlreadyAnswered], outcomes.Order());
        Assert.Equal(GuestAnswerOutcome.Sent, again);
        Assert.Single(await world.AnswersToGuestAsync());
    }

    [PostgresFact]
    public async Task Read_OutsideTheHousesOfThePerson_IsNothing()
    {
        var world = await WorldAsync();
        await world.GuestWritesAsync("C’è un parcheggio?");
        var other = await WorldAsync();

        Assert.Null(await ReadAsync(world, new HostScope(world.OrgId, OwnerId: "auth0|somebody-else")));
        Assert.Null(await other.InOrgAsync(services => services.GetRequiredService<IGuestConversationDesk>().ReadAsync(new HostScope(other.OrgId), world.StayId, CancellationToken.None)));
    }

    // Only a flow that can write to the guest keeps the routines and the assistant quiet: one that offers a night, or that is being tried, leaves them their answers.
    [PostgresFact]
    public async Task Followed_OnlyByAnActiveFlowThatAnswers_InItsHouses()
    {
        var world = await WorldAsync();
        var otherHouse = await world.AddHouseAsync("Casa Arancio");
        Assert.False(await FollowedAsync(world, world.HouseId));

        await world.PublishTemplateAsync(OneMoreNight.Key);
        Assert.False(await FollowedAsync(world, world.HouseId));

        await world.PublishAsync(SpecialistFlows.AnswersGuests);
        Assert.True(await FollowedAsync(world, world.HouseId));
        Assert.True(await FollowedAsync(world, otherHouse));

        await ChangeAsync(world, new AgentFlowChange(PropertyIds: [world.HouseId]));
        Assert.True(await FollowedAsync(world, world.HouseId));
        Assert.False(await FollowedAsync(world, otherHouse));

        await ChangeAsync(world, new AgentFlowChange(Autonomy: AgentAutonomy.TestOnly));
        Assert.False(await FollowedAsync(world, world.HouseId));

        await ChangeAsync(world, new AgentFlowChange(Autonomy: AgentAutonomy.WithinLimits));
        await world.InOrgAsync(services => services.GetRequiredService<IAgentFlowService>().PauseAsync(world.OrgId, world.OwnerId, world.FlowId, CancellationToken.None));
        Assert.False(await FollowedAsync(world, world.HouseId));
    }

    private async Task<StaySimulation> WorldAsync()
    {
        var world = new StaySimulation(factory);
        await world.BeginAsync(ProviderFault.None);
        await world.AddGuestStayAsync();
        return world;
    }

    private static Task<GuestConversation?> ReadAsync(StaySimulation world, HostScope? scope = null) =>
        world.InOrgAsync(services => services.GetRequiredService<IGuestConversationDesk>().ReadAsync(scope ?? new HostScope(world.OrgId), world.StayId, CancellationToken.None));

    private static Task<GuestAnswerOutcome> AnswerAsync(StaySimulation world, GuestConversation conversation, string text) =>
        world.InOrgAsync(services => services.GetRequiredService<IGuestConversationDesk>().AnswerAsync(new HostScope(world.OrgId), conversation, text, CancellationToken.None));

    private static Task<bool> FollowedAsync(StaySimulation world, Guid houseId) =>
        world.InOrgAsync(services => services.GetRequiredService<IGuestConversationDesk>().IsFollowedByAgentAsync(world.OrgId, houseId, null, CancellationToken.None));

    private static Task<AgentFlowView> ChangeAsync(StaySimulation world, AgentFlowChange change) =>
        world.InOrgAsync(services => services.GetRequiredService<IAgentFlowService>().UpdateAsync(world.OrgId, world.OwnerId, world.FlowId, change, CancellationToken.None));
}
