using System.Net;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Agents.Services.Knowledge;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Fixtures;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Evaluations;

/// <summary>The rounds of the training: they go on where they were cut off, never spend more than there is, and say what they found in the logs and in the database.</summary>
[Collection(EvaluationRounds.Name)]
public sealed class EvaluationTrainingRoundPostgresTests(EvaluationFactory factory) : IAsyncLifetime
{
    public Task InitializeAsync() => ClearAsync();

    public Task DisposeAsync() => ClearAsync();

    [PostgresFact]
    public async Task Round_CutOff_GoesOnWithTheSameCode_AndPlaysOnlyWhatIsLeft()
    {
        var (code, selection) = (NewCode(), new AgentEvaluationSelection(AgentEvaluationSet.Train));
        using var restart = new CancellationTokenSource();
        var played = new List<string>();
        IReadOnlyList<EvaluationCase> cases = [Case("uno", played: played), Case("due", played: played, work: restart.CancelAsync), Case("tre", played: played)];

        var id = (await StartOnceAsync(code, selection))!.Id;
        await PlayAsync(id, cases, restart.Token);
        var cut = await ReadAsync(id);
        Assert.Equal((AgentEvaluationStatus.Stopped, AgentEvaluationReasons.Interrupted), (cut.Round.Status, cut.Round.ReasonCode));
        Assert.Equal(id, (await StartOnceAsync(code, selection))!.Id);
        await PlayAsync(id, cases);

        var (round, results) = await ReadAsync(id);
        Assert.Equal(["uno", "due", "due", "tre"], played);
        Assert.Equal((AgentEvaluationStatus.Passed, 3, 3), (round.Status, round.Cases, round.Right));
        Assert.Equal(["due", "tre", "uno"], results.Select(result => result.Key).Order());
        Assert.Null(await StartOnceAsync(code, selection));
    }

    [PostgresFact]
    public async Task Round_StoppedByTheStaff_OrWithOtherCases_DoesNotGoOn()
    {
        var (code, selection) = (NewCode(), new AgentEvaluationSelection(AgentEvaluationSet.Train));
        var id = (await StartOnceAsync(code, selection))!.Id;
        await InScopeAsync(services => services.GetRequiredService<IAgentEvaluationService>().StopAsync(id, CancellationToken.None));

        Assert.Null(await StartOnceAsync(code, selection));
        Assert.Null(await StartOnceAsync(code, selection with { Times = 2 }));
    }

    [PostgresFact]
    public async Task Training_NeverSpendsMoreThanThereIs_AllTheRoundsTogether()
    {
        await SpendAsync(factory.Limits.TrainingTokenLimit - 1_000);
        var last = (await StartOnceAsync(NewCode(), new AgentEvaluationSelection(AgentEvaluationSet.Control)))!;
        Assert.Equal(1_000, last.TokenLimit);
        await PlayAsync(last.Id, [Case("uno")]);

        await SpendAsync(1_000);
        var refused = await Assert.ThrowsAsync<DomainForbiddenException>(() => StartOnceAsync(NewCode(), new AgentEvaluationSelection(AgentEvaluationSet.Train)));
        Assert.Equal("evaluation_training_spent", refused.Code);

        // The other rounds have a limit of their own.
        Assert.NotNull(await StartOnceAsync(NewCode(), new AgentEvaluationSelection(AgentEvaluationSet.Small)));
    }

    [PostgresFact]
    public async Task Round_SaysEveryCase_AndCountsThemByEveryDimension()
    {
        var code = NewCode();
        var id = (await StartOnceAsync(code, new AgentEvaluationSelection(AgentEvaluationSet.Train)))!.Id;
        await PlayAsync(id, [Case("uno"), Case("due", ending: new EvaluationEnding("asking") { IsRight = false, Why = "expected_proposal" })]);

        var lines = LinesOf(id);
        var wrong = Assert.Single(lines, line => line.Contains("case due: wrong_outcome", StringComparison.Ordinal));
        foreach (var part in new[] { $"round {code}", "group train", "area prova", "family prova.una", "kind clear", "skills domain,product", "unseen false", "with none", "cause question" })
            Assert.Contains(part, wrong, StringComparison.Ordinal);
        Assert.Contains(lines, line => line.Contains("case due is wrong_outcome: expected_proposal", StringComparison.Ordinal));
        foreach (var group in new[] { "area prova", "skill domain", "skill product", "kind clear", "unseen false" })
            Assert.Contains(lines, line => line.Contains($"group train {group}: 1 right of 2, 0 tokens", StringComparison.Ordinal));
        Assert.Contains($"round {code} group train", lines[^1], StringComparison.Ordinal);
        Assert.Contains("AgentBuilderSkill", (await ReadAsync(id)).Round.Flags);
    }

    [PostgresFact]
    public async Task Exam_SaysOnlyTheTotals_AndKeepsTheDetails()
    {
        var id = (await StartOnceAsync(NewCode(), new AgentEvaluationSelection(AgentEvaluationSet.Exam)))!.Id;
        await PlayAsync(id, [
            Case("segreto-uno", isSecret: true, ending: new EvaluationEnding("asking") { IsRight = false, Why = "expected_proposal", Answer = """{"outcome":"asking"}""" }),
            Case("segreto-due", isSecret: true, work: () => throw new InvalidOperationException("no")),
        ]);

        Assert.DoesNotContain(factory.Lines.Lines, line => line.Contains("segreto-", StringComparison.Ordinal));
        Assert.Contains(LinesOf(id), line => line.Contains("group exam area prova: 0 right of 1", StringComparison.Ordinal));
        Assert.Contains(LinesOf(id), line => line.Contains("group exam skill domain: 0 right of 1", StringComparison.Ordinal));
        Assert.DoesNotContain(LinesOf(id), line => line.Contains("group exam kind", StringComparison.Ordinal));
        await InScopeAsync(async services => Assert.Contains(
            await services.GetRequiredService<AppDbContext>().AgentEvaluationResults.AsNoTracking().Where(result => result.EvaluationId == id).ToListAsync(),
            result => result is { Key: "segreto-uno", Why: "expected_proposal", Answer: not null }));

        var (round, shown) = await ReadAsync(id);
        using var staff = factory.CreateAuthenticatedClient("auth0|platform-admin", "Admin");
        var page = await staff.GetStringAsync($"/api/admin/agents/evaluations/{id}");

        Assert.Equal((2, 0), (round.Cases, shown.Count));
        Assert.DoesNotContain("segreto-", page, StringComparison.Ordinal);
    }

    [PostgresFact]
    public async Task Errors_AreReadWithOneQuery_AndARemedyIsJudgedOnTheSameCases()
    {
        var (before, after) = (NewCode(), NewCode());
        var wrong = new EvaluationEnding("asking") { IsRight = false, Why = "expected_proposal", Answer = """{"outcome":"asking"}""" };
        await PlayAsync((await StartOnceAsync(before, new AgentEvaluationSelection(AgentEvaluationSet.Train)))!.Id, [Case("uno", ending: wrong), Case("due")]);
        var second = (await StartOnceAsync(after, new AgentEvaluationSelection(AgentEvaluationSet.Train) { Against = [before] }))!.Id;
        await PlayAsync(second, [Case("uno"), Case("due")]);

        await InScopeAsync(async services =>
        {
            var found = await services.GetRequiredService<AppDbContext>().Database.SqlQuery<string>(
                $"""
                SELECT r."Key" || ' ' || r."Cause" || ' ' || r."Why" || ' ' || (r."Answer" ->> 'outcome') AS "Value"
                FROM "AgentEvaluationResults" r JOIN "AgentEvaluations" e ON e."Id" = r."EvaluationId"
                WHERE e."StartCode" = {before} AND NOT r."Passed" ORDER BY r."Family", r."Number"
                """).ToListAsync();
            Assert.Equal(["uno question expected_proposal asking"], found);
        });
        Assert.Contains(LinesOf(second), line => line.Contains($"against {before}: keep on 2 cases, right 1 then 2", StringComparison.Ordinal));

        using var staff = factory.CreateAuthenticatedClient("auth0|platform-admin", "Admin");
        using var compared = await staff.GetAsync($"/api/admin/agents/evaluations/compare?before={before}&after={after}");
        var comparison = JsonDocument.Parse(await compared.Content.ReadAsStringAsync()).RootElement;
        Assert.Equal(("keep", "uno"), (comparison.GetProperty("verdict").GetString(), comparison.GetProperty("improved")[0].GetString()));
        using var unknown = await staff.GetAsync("/api/admin/agents/evaluations/compare?before=mai&after=mai-2");
        Assert.Equal(HttpStatusCode.NotFound, unknown.StatusCode);
    }

    [PostgresFact]
    public async Task Conversations_AreTheRightCasesOfTheTraining_AndNeverTheExam()
    {
        var known = KnowledgeLibrary.Cases.First(one => one.Split == KnowledgeCase.Train);
        var secret = KnowledgeLibrary.Cases.First(one => one.Split == KnowledgeCase.Exam);
        var right = new EvaluationEnding("done") { Answer = """{"outcome":"proposal"}""" };
        await PlayAsync((await StartOnceAsync(NewCode(), new AgentEvaluationSelection(AgentEvaluationSet.Train)))!.Id, [Case(known.Id, ending: right), Case("mai-scritto", ending: right)]);
        await PlayAsync((await StartOnceAsync(NewCode(), new AgentEvaluationSelection(AgentEvaluationSet.Exam)))!.Id, [Case(secret.Id, ending: right, isSecret: true)]);

        using var staff = factory.CreateAuthenticatedClient("auth0|platform-admin", "Admin");
        using var exported = await staff.GetAsync("/api/admin/agents/evaluations/conversations");
        using var refused = await factory.CreateAuthenticatedClient("auth0|qualcuno", "PropertyManager").GetAsync("/api/admin/agents/evaluations/conversations");

        Assert.Equal((HttpStatusCode.OK, "application/x-ndjson"), (exported.StatusCode, exported.Content.Headers.ContentType?.MediaType));
        Assert.Equal(HttpStatusCode.Forbidden, refused.StatusCode);
        var line = Assert.Single((await exported.Content.ReadAsStringAsync()).Split('\n', StringSplitOptions.RemoveEmptyEntries));
        var messages = JsonDocument.Parse(line).RootElement.GetProperty("messages");
        Assert.Equal(["system", "user", "assistant"], messages.EnumerateArray().Select(message => message.GetProperty("role").GetString()));
        Assert.Equal(known.Text, messages[1].GetProperty("content").GetString());
    }

    [PostgresFact]
    public async Task Round_FromTheStaffPage_TakesASelection()
    {
        using var staff = factory.CreateAuthenticatedClient("auth0|platform-admin", "Admin");
        using var body = new StringContent("""{"set":"train,family=fornitori,times=3"}""", System.Text.Encoding.UTF8, "application/json");
        using var started = await staff.PostAsync("/api/admin/agents/evaluations", body);

        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);
        var expected = KnowledgeLibrary.Cases.Count(known => known is { Split: KnowledgeCase.Train, Area: "fornitori" }) * 3;
        Assert.Equal(expected, JsonDocument.Parse(await started.Content.ReadAsStringAsync()).RootElement.GetProperty("cases").GetInt32());
    }

    private static string NewCode() => $"prova-{Guid.NewGuid():N}"[..20];

    private static EvaluationCase Case(string key, List<string>? played = null, Func<Task>? work = null, EvaluationEnding? ending = null, bool isSecret = false) => new(key, "coordinator", "done", async play =>
    {
        played?.Add(key);
        if (work is not null)
            await work();
        play.Ct.ThrowIfCancellationRequested();
        return ending ?? new EvaluationEnding("done");
    })
    {
        Business = EvaluationBusiness.Of(KnowledgeBusinesses.HostBase),
        Study = new EvaluationStudy("prova.una", KnowledgeKinds.Clear) { Skills = [KnowledgeSkills.Domain, KnowledgeSkills.Product], IsSecret = isSecret },
    };

    private List<string> LinesOf(Guid id) => [.. factory.Lines.Lines.Where(line => line.Contains($"{id}", StringComparison.Ordinal))];

    private async Task<AgentEvaluation?> StartOnceAsync(string code, AgentEvaluationSelection selection)
    {
        AgentEvaluation? started = null;
        await InScopeAsync(async services => started = await services.GetRequiredService<IAgentEvaluationService>().StartOnceAsync(code, selection, CancellationToken.None));
        return started;
    }

    private Task PlayAsync(Guid id, IReadOnlyList<EvaluationCase> cases, CancellationToken ct = default) =>
        InScopeAsync(services => services.GetRequiredService<AgentEvaluationRound>().PlayAsync(id, _ => cases, ct));

    private async Task<(AgentEvaluation Round, IReadOnlyList<AgentEvaluationResult> Results)> ReadAsync(Guid id)
    {
        AgentEvaluationDetail? detail = null;
        await InScopeAsync(async services => detail = await services.GetRequiredService<IAgentEvaluationService>().GetAsync(id, CancellationToken.None));
        return (detail!.Evaluation, detail.Results);
    }

    private Task SpendAsync(long tokens) => InScopeAsync(async services =>
    {
        var db = services.GetRequiredService<AppDbContext>();
        var now = factory.Clock.GetUtcNow().UtcDateTime;
        db.AgentEvaluations.Add(new AgentEvaluation { Set = AgentEvaluationSet.Pilot, Status = AgentEvaluationStatus.Passed, Tokens = tokens, CreatedAt = now, LastSeenAt = now, EndedAt = now });
        await db.SaveChangesAsync();
    });

    private Task ClearAsync() => InScopeAsync(services => services.GetRequiredService<AppDbContext>().AgentEvaluations.ExecuteDeleteAsync());

    private async Task InScopeAsync(Func<IServiceProvider, Task> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await work(scope.ServiceProvider);
    }
}
