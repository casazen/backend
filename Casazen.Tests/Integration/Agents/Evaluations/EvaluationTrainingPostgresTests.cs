using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Models;
using Casazen.Core.Features;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Agents.Services.Knowledge;
using Casazen.Tests.Fixtures;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit.Agents.Builder;
using Xunit;
using static Casazen.Tests.Integration.Agents.Builder.Simulated;

namespace Casazen.Tests.Integration.Agents.Evaluations;

/// <summary>A case of the training goes all the way a person goes: it is asked, answered, confirmed, switched on, and the flow works.</summary>
[Collection(EvaluationRounds.Name)]
public sealed class EvaluationTrainingPostgresTests(EvaluationFactory factory) : IDisposable
{
    public void Dispose() => factory.Models.Coordinator = new();

    [PostgresFact]
    public async Task Case_SolvedByARecipe_IsPublishedAndWorks_WithoutComposing_AndWithoutTokensAfterTheYes()
    {
        var result = await PlayAsync(TrainingCases.Remind, TrainingCases.RemindAnswers);

        Assert.True(result.Passed, await ToldAsync(result));
        Assert.Equal((AgentRequestOutcomes.Proposal, 1, 0L), (result.Actual, factory.Models.Coordinator.Requests.Count, result.RunTokens));
        Assert.Equal(result.Tokens, result.BuildTokens);
        Assert.Equal(("silent-suppliers", "fornitori", "fornitori.silenzio", "clear"), (result.Ready, result.Area, result.Family, result.Kind));
        Assert.Contains("fornitori.silenzio", result.Cards);
        Assert.Contains("supplier.remind", result.Tools);
        Assert.DoesNotContain("\"after\"", result.Answer, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Case_ThatIsAsked_AnswersOnlyWhatThePersonHadInMind()
    {
        var answered = await PlayAsync(TrainingCases.Beds, TrainingCases.BedsAnswers);
        Assert.True(answered.Passed, await ToldAsync(answered));
        Assert.Equal((2, 4), (answered.Questions, factory.Models.Coordinator.Requests.Count));

        var unneeded = await PlayAsync(TrainingCases.Beds with { Answers = [] }, TrainingCases.BedsAnswers[..2]);
        Assert.Equal((false, AgentRequestOutcomes.Asking, EvaluationCause.UnneededQuestion), (unneeded.Passed, unneeded.Actual, unneeded.Cause));
        Assert.Contains(EvaluationCause.StageOf(unneeded.Why), BuilderQuestionStages.All);
    }

    [PostgresFact]
    public async Task Case_WhereThePersonGivesUp_ChangesNothing()
    {
        var result = await PlayAsync(TrainingCases.Remind with { Confirm = "no", Then = null }, TrainingCases.RemindAnswers);

        Assert.True(result.Passed, await ToldAsync(result));
        Assert.DoesNotContain("\"after\"", result.Answer, StringComparison.Ordinal);
        var stage = await factory.StageAsync(asInTheApp: true);
        Assert.Equal(1, await FlowsOfLastAsync(stage));
    }

    [PostgresFact]
    public async Task Case_WhoseFlowDoesNotDoItsWork_IsWrong_HoweverGoodTheProposal()
    {
        var then = TrainingCases.Beds.Then! with { Expect = ["bookings.arrivals", "supplier.remind"], Never = ["bookings.arrivals"], Ends = "waiting" };

        var result = await PlayAsync(TrainingCases.Beds with { Then = then }, TrainingCases.BedsAnswers);

        Assert.Equal((false, EvaluationCause.WrongWork), (result.Passed, result.Cause));
        Assert.Equal("ended_done, not_done:supplier.remind, done_anyway:bookings.arrivals", result.Why);
        var after = JsonDocument.Parse(result.Answer!).RootElement.GetProperty("after");
        Assert.Equal("done", after.GetProperty("ends").GetString());
        Assert.Contains("bookings.arrivals", after.GetProperty("done").EnumerateArray().Select(done => done.GetString()));
    }

    [PostgresFact]
    public async Task Case_OfWhoMayNotUseTheAgents_StopsBeforeTheAi()
    {
        var denied = TrainingCases.Remind with { Id = "prova-negato", ByMember = true, Outcome = AgentRequestOutcomes.Denied, Uses = [], Start = null, Card = null, Then = null };

        var result = await PlayAsync(denied);

        Assert.True(result.Passed, await ToldAsync(result));
        Assert.Equal((AgentRequestOutcomes.Denied, 0L, 0), (result.Actual, result.Tokens, result.Calls));
    }

    [PostgresFact]
    public async Task Case_OfEachBusiness_AsksTheAiAsMuch_HoweverManyHousesThereAre()
    {
        var sizes = new Dictionary<string, long>();
        foreach (var business in KnowledgeBusinesses.All)
        {
            var result = await PlayAsync(TrainingCases.Remind with { Business = business, Confirm = "no", Then = null }, TrainingCases.RemindAnswers);
            Assert.True(result.Passed, $"{business}: {await ToldAsync(result)}");
            sizes[business] = await BuilderBill.InputAsync(factory.Models.Coordinator.Requests);
        }

        Assert.True(sizes[KnowledgeBusinesses.Agency] <= sizes[KnowledgeBusinesses.HostPro] * 1.03, JsonSerializer.Serialize(sizes));
    }

    [PostgresTheory]
    [InlineData(KnowledgePlace.Property, "house_1")]
    [InlineData(KnowledgePlace.Booking, "booking_1")]
    [InlineData(KnowledgePlace.Flow, "flow_1")]
    public async Task Case_WrittenFromAPage_SaysWhereToTheAi(string page, string reference)
    {
        var known = TrainingCases.Remind with { Id = "prova-pagina", Place = new KnowledgePlace(On: page), Outcome = AgentRequestOutcomes.NotPossible, Uses = [], Start = null, Then = null };

        var result = await PlayAsync(known, Understood("unsupported", "Un drone", lacking: Lack("CasaZen non comanda droni.")));

        Assert.True(result.Passed, await ToldAsync(result));
        Assert.Contains(reference, factory.Models.Coordinator.Requests[0].Messages[0].Content, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Stage_OfTheTraining_HasTheFunctionsOfTheEnvironment_AndNoneThatEntersASite()
    {
        var there = (await factory.StageAsync(asInTheApp: true)).AgentFlags();
        var application = FeatureFlags.All.Where(flag => flag.StartsWith("Agent", StringComparison.Ordinal) && factory.Services.GetRequiredFlag(flag)).Order(StringComparer.Ordinal).ToList();

        Assert.Contains(FeatureFlags.AgentBrowser, application);
        Assert.Equal(application.Except([FeatureFlags.AgentBrowser, FeatureFlags.AgentSpidAccess]), there);
    }

    private async Task<int> FlowsOfLastAsync(EvaluationStage stage)
    {
        var org = factory.Models.Organizations.Last();
        return await stage.CountFlowsAsync(org);
    }

    private Task<AgentEvaluationResult> PlayAsync(KnowledgeCase known, params JsonElement[] answers)
    {
        factory.Models.Coordinator = answers.Aggregate(new ScriptedAgentModel(), (model, answer) => model.Answers(answer));
        return factory.PlayAsync(TrainingCases.Of(known));
    }

    private async Task<string> ToldAsync(AgentEvaluationResult result) =>
        $"{result.Key}: {result.ErrorCode}, {result.Why}, was {result.Actual}, {result.Calls} calls, {factory.Models.Coordinator.Remaining} answers left\n{result.Answer}\n{await factory.StoryAsync()}";
}
