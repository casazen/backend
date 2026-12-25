using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

public class AutomationSuggestionPostgresTests(AgentLearningFactory factory) : AgentLearningTestBase(factory), IClassFixture<AgentLearningFactory>
{
    private const string Url = "/api/agents/suggestions";
    private const string Late = $"{OperatorActionConditions.ChoiceByHand} {OperatorActionConditions.LateArrival}";

    private static readonly int[] FiveDays = [1, 4, 8, 13, 20];

    private Task DidAsync(Workspace workspace, string code, IEnumerable<int> daysAgo, string? conditions, string? moment = null, string? userId = null, Guid? house = null) =>
        Factory.WithDbAsync(async db =>
        {
            db.OperatorActions.AddRange(daysAgo.Select(days => new OperatorAction
            {
                OrgId = workspace.OrgId,
                UserId = userId ?? workspace.OwnerId,
                ActionCode = code,
                SubjectType = AgentSubjectTypes.Booking,
                PropertyId = house ?? workspace.House.Id,
                Moment = moment,
                Conditions = conditions,
                OccurredAt = RomeCalendar.StartOfDayUtc(RomeCalendar.DateInRome(Now).AddDays(-days)).AddHours(1),
            }));
            await db.SaveChangesAsync();
        });

    private Task WroteToLateGuestsAsync(Workspace workspace, string? userId = null) => DidAsync(workspace, OperatorActionCodes.MessageSend, FiveDays, Late, "arrival-1d", userId);

    private Task RecognizeAsync(Workspace workspace, string? justDone = null, string? userId = null) =>
        InOrgAsync(workspace.OrgId, services => services.GetRequiredService<IAutomationSuggestions>().RecognizeAsync(workspace.OrgId, userId ?? workspace.OwnerId, justDone, CancellationToken.None));

    private async Task<List<JsonElement>> ListAsync(string userId)
    {
        using var client = Client(userId);
        return [.. (await ReadAsync(await client.GetAsync(Url))).EnumerateArray()];
    }

    private static string? Field(JsonElement suggestion, string name) => suggestion.GetProperty(name).GetString();

    private static Guid IdOf(JsonElement suggestion) => suggestion.GetProperty("id").GetGuid();

    [PostgresFact]
    public async Task Habit_OfFiveTimesInAMonth_IsProposedWithTheShapeOfTheContract()
    {
        var workspace = await SeedAsync();
        await WroteToLateGuestsAsync(workspace);

        await RecognizeAsync(workspace, OperatorActionCodes.MessageSend);

        var suggestion = Assert.Single(await ListAsync(workspace.OwnerId));
        Assert.Equal(("proposed", "popup", 5, 30), (Field(suggestion, "status"), Field(suggestion, "kind"), suggestion.GetProperty("count").GetInt32(), suggestion.GetProperty("windowDays").GetInt32()));
        Assert.All(new[] { "title", "detail", "when", "what", "signature" }, name => Assert.False(string.IsNullOrWhiteSpace(Field(suggestion, name)), name));
        Assert.Contains("5 volte", Field(suggestion, "detail"), StringComparison.Ordinal);
        Assert.Equal([IdOf(suggestion)], Factory.Inbox.Of(workspace.OwnerId));

        await RecognizeAsync(workspace, OperatorActionCodes.MessageSend);
        Assert.Single(await SuggestionsAsync(workspace.OrgId));
        Assert.Single(Factory.Inbox.Of(workspace.OwnerId));
    }

    [PostgresFact]
    public async Task Habit_BelowTheThresholdOrOfAColleague_IsNotProposed()
    {
        var workspace = await SeedAsync();
        var colleague = await MemberAsync(workspace);
        await DidAsync(workspace, OperatorActionCodes.MessageSend, [1, 4, 8, 13], Late, "arrival-1d");
        await DidAsync(workspace, OperatorActionCodes.MessageSend, [2, 5], Late, "arrival-1d", colleague);

        await RecognizeAsync(workspace, OperatorActionCodes.MessageSend);
        await RecognizeAsync(workspace, OperatorActionCodes.MessageSend, colleague);
        Assert.Empty(await SuggestionsAsync(workspace.OrgId));

        await WroteToLateGuestsAsync(workspace, colleague);
        await RecognizeAsync(workspace, userId: colleague);
        Assert.Empty(await ListAsync(workspace.OwnerId));
        var theirs = IdOf(Assert.Single(await ListAsync(colleague)));
        using var client = Client(workspace.OwnerId);
        await ProblemAsync(await client.PostAsync($"{Url}/{theirs}/accept", null), HttpStatusCode.NotFound, "agent_suggestion_not_found");
        await ProblemAsync(await client.PostAsync($"{Url}/{theirs}/snooze", null), HttpStatusCode.NotFound, "agent_suggestion_not_found");
    }

    [PostgresFact]
    public async Task Habit_OfFourWeeksInARow_IsCountedByTheDayInRome()
    {
        var workspace = await SeedAsync();
        await DidAsync(workspace, OperatorActionCodes.ServiceRequest, [0, 7, 14, 21], "category.linen");

        await RecognizeAsync(workspace);

        var suggestion = Assert.Single(await SuggestionsAsync(workspace.OrgId));
        Assert.Equal(AgentMemoryVocabulary.DayTopic(RomeCalendar.DateInRome(Now).DayOfWeek), AutomationSuggestionDetail.FromStored(suggestion.DetailJson).Weekday);
        Assert.Equal((4, 28), (suggestion.Count, suggestion.WindowDays));
        Assert.Empty(Factory.Inbox.Of(workspace.OwnerId));
    }

    [PostgresFact]
    public async Task Habit_NoToolCanDo_IsNotProposed()
    {
        var workspace = await SeedAsync();
        await DidAsync(workspace, OperatorActionCodes.ListExport, FiveDays, "list.guestRegister");

        await RecognizeAsync(workspace);

        Assert.Empty(await SuggestionsAsync(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Habit_AnActiveFlowAlreadyCovers_IsNotProposedAndNotShown()
    {
        var workspace = await SeedAsync();
        await WroteToLateGuestsAsync(workspace);
        await RecognizeAsync(workspace);
        var id = IdOf(Assert.Single(await ListAsync(workspace.OwnerId)));

        var flowId = await ActiveFlowAsync(workspace, "beforeCheckin");
        Assert.Empty(await ListAsync(workspace.OwnerId));
        using var client = Client(workspace.OwnerId);
        await ProblemAsync(await client.PostAsync($"{Url}/{id}/accept", null), HttpStatusCode.Conflict, "agent_suggestion_covered");

        await Factory.WithDbAsync(db => db.AgentFlows.IgnoreQueryFilters().Where(flow => flow.Id == flowId).ExecuteUpdateAsync(set => set.SetProperty(flow => flow.Status, AgentFlowStatus.Paused)));
        Assert.Single(await ListAsync(workspace.OwnerId));
    }

    [PostgresFact]
    public async Task Habit_AFlowDoesAtAnotherMomentOrInAnotherHouse_IsStillProposed()
    {
        var workspace = await SeedAsync();
        await WroteToLateGuestsAsync(workspace);
        await ActiveFlowAsync(workspace, "checkoutOccurred");
        await ActiveFlowAsync(workspace, "beforeCheckin", [(await SeedHouseAsync(workspace.OwnerId, "Casa Monti (TEST)")).Id]);

        await RecognizeAsync(workspace);

        Assert.Single(await ListAsync(workspace.OwnerId));
    }

    [PostgresFact]
    public async Task Notice_IsOneADayForEachPerson()
    {
        var workspace = await SeedAsync();
        await WroteToLateGuestsAsync(workspace);
        await DidAsync(workspace, OperatorActionCodes.SupplierRemind, FiveDays, "category.cleaning");

        await RecognizeAsync(workspace, OperatorActionCodes.MessageSend);
        await RecognizeAsync(workspace, OperatorActionCodes.SupplierRemind);
        Assert.Equal(2, (await ListAsync(workspace.OwnerId)).Count);
        Assert.Single(Factory.Inbox.Of(workspace.OwnerId));

        Factory.Clock.Advance(TimeSpan.FromDays(1));
        await RecognizeAsync(workspace, OperatorActionCodes.SupplierRemind);
        await RecognizeAsync(workspace, OperatorActionCodes.MessageSend);
        Assert.Equal(2, Factory.Inbox.Of(workspace.OwnerId).Distinct().Count());
        Assert.Equal(2, Factory.Inbox.Of(workspace.OwnerId).Count);
    }

    [PostgresFact]
    public async Task Notice_FromTwoActionsAtOnce_IsOne()
    {
        var workspace = await SeedAsync();
        await WroteToLateGuestsAsync(workspace);
        await DidAsync(workspace, OperatorActionCodes.SupplierRemind, FiveDays, "category.cleaning");

        await Task.WhenAll(Enumerable.Range(0, 6).Select(index => RecognizeAsync(workspace, index % 2 == 0 ? OperatorActionCodes.MessageSend : OperatorActionCodes.SupplierRemind)));

        Assert.Single(Factory.Inbox.Of(workspace.OwnerId));
        Assert.Equal(2, (await SuggestionsAsync(workspace.OrgId)).Count);
    }

    [PostgresFact]
    public async Task Snooze_ComesBackAfterThirtyDays()
    {
        var workspace = await SeedAsync();
        await WroteToLateGuestsAsync(workspace);
        await RecognizeAsync(workspace, OperatorActionCodes.MessageSend);
        using var client = Client(workspace.OwnerId);
        var id = IdOf(Assert.Single(await ListAsync(workspace.OwnerId)));

        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsync($"{Url}/{id}/snooze", null)).StatusCode);
        Assert.Equal("snoozed", Field(Assert.Single(await ListAsync(workspace.OwnerId)), "status"));
        Factory.Clock.Advance(TimeSpan.FromDays(29));
        await WroteToLateGuestsAsync(workspace);
        await RecognizeAsync(workspace, OperatorActionCodes.MessageSend);
        Assert.Single(Factory.Inbox.Of(workspace.OwnerId));

        Factory.Clock.Advance(TimeSpan.FromDays(1) + TimeSpan.FromMinutes(1));
        await RecognizeAsync(workspace, OperatorActionCodes.MessageSend);
        Assert.Equal("proposed", Field(Assert.Single(await ListAsync(workspace.OwnerId)), "status"));
        Assert.Equal(2, Factory.Inbox.Of(workspace.OwnerId).Count);
    }

    [PostgresFact]
    public async Task Dismiss_Forever_DoesNotComeBackALittleDifferent()
    {
        var workspace = await SeedAsync();
        await WroteToLateGuestsAsync(workspace);
        await RecognizeAsync(workspace);
        using var client = Client(workspace.OwnerId);
        var id = IdOf(Assert.Single(await ListAsync(workspace.OwnerId)));

        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync($"{Url}/{id}/dismiss", new { forever = true })).StatusCode);
        await DidAsync(workspace, OperatorActionCodes.MessageSend, FiveDays, Late, "arrival-2d");
        await RecognizeAsync(workspace, OperatorActionCodes.MessageSend);
        Assert.Equal("dismissed", Field(Assert.Single(await ListAsync(workspace.OwnerId)), "status"));
        Assert.Empty(Factory.Inbox.Of(workspace.OwnerId));

        Assert.Equal(HttpStatusCode.NoContent, (await client.PostAsJsonAsync($"{Url}/{id}/dismiss", new { forever = false })).StatusCode);
        Assert.Contains(await ListAsync(workspace.OwnerId), suggestion => IdOf(suggestion) == id && Field(suggestion, "status") == "proposed");
    }

    [PostgresFact]
    public async Task Accept_OpensOneRequestWithTheStartingText()
    {
        var workspace = await SeedAsync();
        await WroteToLateGuestsAsync(workspace);
        await RecognizeAsync(workspace);
        using var client = Client(workspace.OwnerId);
        var id = IdOf(Assert.Single(await ListAsync(workspace.OwnerId)));

        var request = await ReadAsync(await client.PostAsync($"{Url}/{id}/accept", null));

        Assert.Equal("asking", Field(request, "status"));
        var message = Assert.Single(request.GetProperty("messages").EnumerateArray());
        Assert.Equal("you", Field(message, "from"));
        Assert.StartsWith("Quando un ospite arriva dopo le 21", Field(message, "text"), StringComparison.Ordinal);
        Assert.All(new[] { "question", "proposal", "match", "gap", "test", "result" }, name => Assert.Equal(JsonValueKind.Null, request.GetProperty(name).ValueKind));
        await Factory.WithDbAsync(async db =>
        {
            var stored = await db.AgentRequests.IgnoreQueryFilters().AsNoTracking().SingleAsync(row => row.OrgId == workspace.OrgId);
            Assert.Equal((IdOf(request), workspace.OwnerId, AgentRequestStatus.Asking, Field(message, "text")), (stored.Id, stored.UserId, stored.Status, stored.Text));
            Assert.Equal(0, await db.AgentFlows.IgnoreQueryFilters().CountAsync(flow => flow.OrgId == workspace.OrgId));
        });
        Assert.Empty(await ListAsync(workspace.OwnerId));
        await ProblemAsync(await client.PostAsync($"{Url}/{id}/accept", null), HttpStatusCode.Conflict, "agent_suggestion_already_accepted");
    }

    [PostgresFact]
    public async Task Suggestions_OfWhoCannotCreateFlows_AreNotLookedFor()
    {
        var workspace = await SeedAsync();
        var viewer = await OrgTeamHttp.SeedMemberRowAsync(Factory, workspace.OrgId, OrgRole.Collaborator);
        await WroteToLateGuestsAsync(workspace, viewer);

        await RecognizeAsync(workspace, OperatorActionCodes.MessageSend, viewer);

        Assert.Empty(await SuggestionsAsync(workspace.OrgId));
    }

    [PostgresFact]
    public async Task Suggestions_TurnedOffByTheOrganization_AreEmpty()
    {
        var workspace = await SeedAsync();
        await WroteToLateGuestsAsync(workspace);
        await SettingsAsync(workspace.OrgId, suggestions: false);

        await RecognizeAsync(workspace, OperatorActionCodes.MessageSend);
        Assert.Empty(await SuggestionsAsync(workspace.OrgId));

        await SettingsAsync(workspace.OrgId);
        await RecognizeAsync(workspace);
        await SettingsAsync(workspace.OrgId, suggestions: false);
        Assert.Empty(await ListAsync(workspace.OwnerId));
    }
}
