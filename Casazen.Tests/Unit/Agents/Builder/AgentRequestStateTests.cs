using System.Text.Json;
using System.Text.Json.Nodes;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Routines.Models;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Infrastructure.Routines.Services;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public class AgentRequestStateTests
{
    [Fact]
    public void Key_OfAWrite_SaysWhichRequestAskedIt()
    {
        var id = Guid.NewGuid();

        Assert.Equal(id, AgentRequestAction.RequestOf(AgentRequestAction.KeyOf(id, 3)));
        Assert.NotEqual(AgentRequestAction.KeyOf(id, 3), AgentRequestAction.KeyOf(id, 4));
        Assert.All(new[] { string.Empty, "request:", $"run:{id:N}:1", $"request:{id:N}", "request:non-un-codice-ma-lungo-abbastanza:1" }, key => Assert.Null(AgentRequestAction.RequestOf(key)));
    }

    [Fact]
    public void State_IsTheSameAfterItWasKept()
    {
        var state = AgentRequestState.StartingFrom("Ogni venerdì ordina la biancheria") with
        {
            Names = [BuilderSamples.MarcoRiva],
            Asked = 2,
            Question = new AgentRequestQuestion("Chi?", AgentRequestQuestionKind.Person, AgentRequestQuestionPurpose.Name) { Options = [new AgentRequestOption("a", "Marco", "Roma")], About = BuilderSamples.MarcoSala },
            Proposal = new AgentRequestProposal("Biancheria", AgentFlowSamples.Parse(AgentFlowSamples.Cleaning)) { Why = new Dictionary<string, string> { ["pulizie"] = "Serve qualcuno che scelga" }, PropertyIds = [Guid.NewGuid()] },
        };

        var kept = AgentRequestState.FromStored(state.ToJson());

        Assert.Equal(state.ToJson(), kept.ToJson());
        Assert.Equal(BuilderSamples.MarcoSala, kept.Question!.About);
        Assert.Equal("Serve qualcuno che scelga", kept.Proposal!.Why["pulizie"]);
    }

    [Fact]
    public void Routine_IsDescribedAndReadWithTheSameRules()
    {
        var few = new RoutineProposalAbilities(new HashSet<RoutineActionType> { RoutineActionType.CreateActivity, RoutineActionType.MessageToGuest }, new HashSet<string> { "guest_name" });
        static JsonElement Written(string action) => JsonDocument.Parse($$"""{ "name": "Prova", "summary": "Prova", "event": "BookingNew", "actions": [{{action}}] }""").RootElement;

        var described = RoutineProposalPrompt.Describe(few);

        Assert.Contains("CreateActivity", described);
        Assert.Contains("{{guest_name}}", described);
        Assert.DoesNotContain("SendAccessCode", described);
        Assert.Equal("Compra il latte", Assert.Single(RoutineProposalPrompt.Read(Written("""{ "type": "CreateActivity", "text": "Compra il latte" }"""), few)!.Actions).Text);
        Assert.Null(RoutineProposalPrompt.Read(Written("""{ "type": "SendAccessCode" }"""), few));
        Assert.Null(RoutineProposalPrompt.Read(Written("""{ "type": "MessageToGuest", "body": "Il codice è {{access_code}}", "language": "it" }"""), few));
    }

    [Fact]
    public void Routine_ShownToTheModel_IsInTheShapeItsAnswerIsReadIn()
    {
        var abilities = BuilderWholeCatalog.Abilities;
        var routines = BuilderRecipes.Of(abilities, "it").SelectMany(recipe => recipe.Routines).Select(draft => draft.Routine).ToList();

        Assert.Contains(routines, routine => routine.Actions.Any(action => action.Message is not null));
        Assert.All(routines, routine =>
        {
            var shown = JsonNode.Parse(BuilderFlowText.Compact(RoutineProposalPrompt.AsWritten(routine)))!.AsObject();
            shown["name"] = routine.Name;
            shown["summary"] = routine.Summary;

            var read = RoutineProposalPrompt.Read(AgentJson.ToElement(shown), abilities.Routine!);

            Assert.Equal((routine.Event, routine.Days, routine.Hours), (read!.Event, read.Days, read.Hours));
            Assert.Equal(routine.Actions, read.Actions);
        });
    }

    [Theory]
    [InlineData("""{ "name": "a", "summary": "b", "event": "Tomorrow", "actions": [{ "type": "NotifyTeam" }] }""", "event")]
    [InlineData("""{ "name": "a", "summary": "b", "event": "BeforeCheckin", "actions": [{ "type": "NotifyTeam" }] }""", "days")]
    [InlineData("""{ "name": "a", "summary": "b", "event": "BookingNew", "actions": [{ "type": "MessageToGuest", "message": { "body": "Ciao" } }] }""", "body")]
    [InlineData("""{ "name": "a", "summary": "b", "event": "BookingNew", "minNights": 0, "actions": [{ "type": "NotifyTeam" }] }""", "minNights")]
    public void Routine_ThatCannotBeRead_SaysWhichPart(string written, string part)
    {
        var abilities = new RoutineProposalAbilities(new HashSet<RoutineActionType> { RoutineActionType.NotifyTeam, RoutineActionType.MessageToGuest }, new HashSet<string>());
        var routine = JsonDocument.Parse(written).RootElement;

        Assert.Null(RoutineProposalPrompt.Read(routine, abilities));
        Assert.Contains(part, RoutineProposalPrompt.WhyNot(routine, abilities));
    }
}
