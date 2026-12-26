using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Agents.Services.Knowledge;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Fixtures;
using Casazen.Tests.Integration.Agents.Builder;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Evaluations;

/// <summary>
/// The same request once in a round and once by the app, over HTTP, with the same AI: what reaches the AI, what is kept, what is published and what the flow does have to be the same. When the two
/// ways part, the rounds no longer say how the Builder works for a person, and this test stops it.
/// </summary>
public sealed partial class EvaluationFidelityPostgresTests(FidelityFactory factory) : IClassFixture<FidelityFactory>, IDisposable
{
    private const string Root = "/api/agents/requests";

    public void Dispose() => factory.Models.Coordinator = new();

    public static TheoryData<string> Cases => ["recipe", "question", "agency", "giving up", "page"];

    [PostgresTheory]
    [MemberData(nameof(Cases))]
    public async Task Request_InARound_IsTheOneOfTheApp(string which)
    {
        var (known, answers) = which switch
        {
            "question" => (TrainingCases.Beds, TrainingCases.BedsAnswers),
            "agency" => (TrainingCases.Beds with { Business = KnowledgeBusinesses.Agency }, TrainingCases.BedsAnswers),
            "giving up" => (TrainingCases.Beds with { Confirm = "no", Then = null }, TrainingCases.BedsAnswers),
            "page" => (
                TrainingCases.Remind with { Place = new KnowledgePlace(On: KnowledgePlace.Booking), Outcome = AgentRequestOutcomes.NotPossible, Uses = [], Start = null, Then = null },
                [Simulated.Understood("unsupported", "Un drone", lacking: Simulated.Lack("CasaZen non comanda droni."))]),
            _ => (TrainingCases.Remind, TrainingCases.RemindAnswers),
        };

        var round = await InTheRoundAsync(known, answers);
        var app = await InTheAppAsync(known, answers, round.Day);

        Assert.NotEmpty(app.Asked);
        Assert.Equal(app.Asked.Count, round.Asked.Count);
        Assert.All(app.Asked.Zip(round.Asked), pair => Assert.Equal(pair.First, pair.Second));
        Assert.Equal(app.State, round.State);
        Assert.Equal(app.Flows, round.Flows);
        Assert.Equal(app.Steps, round.Steps);
        Assert.Equal(known.Then is null, app.Steps.Count == 0);
    }

    private async Task<Lived> InTheRoundAsync(KnowledgeCase known, JsonElement[] answers)
    {
        var stage = await factory.StageAsync(asInTheApp: true);
        stage.Clock.NotBefore = factory.Clock.GetUtcNow().UtcDateTime;
        Script(answers);
        var played = TrainingCases.Of(known);
        AgentScene? scene = null;
        var result = await factory.PlayAsync(played with
        {
            PlayAsync = play =>
            {
                scene = play.Scene;
                return played.PlayAsync(play);
            },
        });

        Assert.True(result.Passed, $"{result.ErrorCode} {result.Why}\n{result.Answer}");
        return await ReadAsync(scene!);
    }

    private async Task<Lived> InTheAppAsync(KnowledgeCase known, JsonElement[] answers, DateOnly day)
    {
        var begins = RomeCalendar.ToUtc(day, new TimeOnly(10, 0), RomeCalendar.TimeZone);
        MoveTo(begins);
        var business = EvaluationBusiness.Of(known.Business);
        var scene = await EvaluationWorkspace.OpenAsync(factory.Services, factory.Clock, MoveTo, day, business, CancellationToken.None);
        var furniture = await EvaluationBusiness.FurnishAsync(scene, business);
        Script(answers);

        using var person = factory.CreateAuthenticatedClient(scene.OwnerId, "PropertyOwner,PropertyManager");
        person.DefaultRequestHeaders.AcceptLanguage.ParseAdd(known.Lang);
        var context = known.Place is null ? null : new { propertyId = furniture.Houses[0], bookingId = furniture.Stays[0] };
        var shown = await SendAsync(person, Root, new { text = known.Text, context });
        foreach (var answer in known.Answers)
        {
            var question = shown.GetProperty("question");
            var option = question.GetProperty("options").EnumerateArray().Single(option => option.GetProperty("label").GetString() == answer.Says);
            shown = await SendAsync(person, $"{Root}/{IdOf(shown)}/answers", new { answer = option.GetProperty("key").GetString(), questionId = question.GetProperty("id").GetString() });
        }

        if (known.Outcome != AgentRequestOutcomes.Proposal)
            return await ReadAsync(scene);
        if (known.Confirm == "no")
        {
            await SendAsync(person, $"{Root}/{IdOf(shown)}/confirm", new { choice = "cancel" });
            return await ReadAsync(scene);
        }

        var tried = await SendAsync(person, $"{Root}/{IdOf(shown)}/confirm", new { choice = "create" });
        Assert.Equal("ready", tried.GetProperty("status").GetString());
        var done = await SendAsync(person, $"{Root}/{IdOf(shown)}/confirm", new { choice = "create", autonomy = "ask" });
        await LiveAsync(scene, furniture, done.GetProperty("result").GetProperty("flowId").GetGuid());
        return await ReadAsync(scene);
    }

    /// <summary>The days after, with the services of the application: a supplier does not answer and the hour of the flow comes.</summary>
    private async Task LiveAsync(AgentScene scene, EvaluationFurniture furniture, Guid flowId)
    {
        await scene.ReadAsync(db => db.AgentFlows.Where(flow => flow.OrgId == scene.OrgId && flow.Id != flowId).ExecuteUpdateAsync(set => set.SetProperty(flow => flow.Status, AgentFlowStatus.Paused)));
        await scene.Rehearsal.InOrgAsync(services => services.GetRequiredService<IServiceRequestService>().CreateAsync(
            new CreateServiceRequestCommand(
                scene.OrgId, scene.OwnerId, furniture.Houses[0], furniture.Stays[0], furniture.Suppliers[0], ServiceCategories.Cleaning, ServiceRequestUrgency.Normal, Notes: null, ChargeToGuest: false),
            CancellationToken.None));
        var hour = await scene.ReadAsync(db => db.AgentTriggers.AsNoTracking().Where(trigger => trigger.FlowId == flowId && trigger.NextFireAt != null).Select(trigger => trigger.NextFireAt).SingleAsync());
        await EvaluationAfterwards.SomebodyArrivesAfterAsync(scene, (await scene.StaysAsync()).Single(stay => stay.Id == furniture.Stays[0]), hour!.Value);
        MoveTo(hour.Value);
        await scene.Rehearsal.InScopeAsync(services => services.GetRequiredService<AgentSweepJob>().ExecuteAsync(CancellationToken.None));
        scene.Rehearsal.Person = _ => Task.FromResult<RehearsalReply?>(RehearsalReply.Yes);
        await scene.Rehearsal.LiveAsync(scene.Now.AddDays(3));
        await scene.Rehearsal.EndAsync();
    }

    private async Task<Lived> ReadAsync(AgentScene scene)
    {
        var asked = factory.Models.Coordinator.Requests.Select(request => Plain(JsonSerializer.Serialize(request with { OrgId = Guid.Empty }))).ToList();
        Assert.Equal(0, factory.Models.Coordinator.Remaining);
        var request = await scene.ReadAsync(db => db.AgentRequests.AsNoTracking().SingleAsync(row => row.OrgId == scene.OrgId));
        var flows = await scene.ReadAsync(db => db.AgentFlowVersions.AsNoTracking()
            .Join(db.AgentFlows.Where(flow => flow.OrgId == scene.OrgId), version => version.FlowId, flow => flow.Id, (version, flow) => new { flow.Name, flow.Autonomy, Houses = flow.PropertyIds, version.Number, version.DefinitionJson })
            .OrderBy(flow => flow.Name).ToListAsync());
        var steps = await scene.StepsAsync();
        return new Lived(
            scene.Today, asked, Plain($"{request.Status} {request.StateJson}"), [.. flows.Select(flow => Plain(JsonSerializer.Serialize(flow)))],
            [.. steps.Select(step => $"{step.StepKey} {step.Kind} {step.Tool} {step.Outcome} {step.ReasonCode}")]);
    }

    private void Script(JsonElement[] answers) => factory.Models.Coordinator = answers.Aggregate(new ScriptedAgentModel(), (model, answer) => model.Answers(answer));

    private void MoveTo(DateTime utc)
    {
        if (utc > factory.Clock.GetUtcNow().UtcDateTime)
            factory.Clock.SetUtcNow(new DateTimeOffset(utc, TimeSpan.Zero));
    }

    private static async Task<JsonElement> SendAsync(HttpClient person, string url, object body)
    {
        using var response = await person.PostAsJsonAsync(url, body);
        var text = await response.Content.ReadAsStringAsync();
        Assert.True(response.IsSuccessStatusCode, text);
        return JsonDocument.Parse(text).RootElement.Clone();
    }

    private static string IdOf(JsonElement shown) => shown.GetProperty("id").GetString()!;

    /// <summary>Two businesses never have the same ids, and two moments the same second: each id becomes the number of its first appearance.</summary>
    private static string Plain(string text)
    {
        var ids = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var known = Id().Replace(text, id => ids.TryGetValue(id.Value, out var number) ? number : ids[id.Value] = $"id{ids.Count + 1}");
        return Moment().Replace(known, "moment");
    }

    [GeneratedRegex("[0-9a-fA-F]{8}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{4}-?[0-9a-fA-F]{12}")]
    private static partial Regex Id();

    [GeneratedRegex(@"\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}[0-9.]*Z?")]
    private static partial Regex Moment();

    private sealed record Lived(DateOnly Day, IReadOnlyList<string> Asked, string State, IReadOnlyList<string> Flows, IReadOnlyList<string> Steps);
}
