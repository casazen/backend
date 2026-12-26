using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Jobs;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Data;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Evaluations;

/// <summary>A round from the moment it is asked for to when nothing of it is left but its results.</summary>
[Collection(EvaluationRounds.Name)]
public sealed class EvaluationRoundPostgresTests(EvaluationFactory factory) : IAsyncLifetime
{
    private const string Root = "/api/admin/agents/evaluations";
    private const string Invented = "Casa Inventata TEST";

    public Task InitializeAsync() => CloseAllAsync();

    public Task DisposeAsync() => CloseAllAsync();

    [PostgresFact]
    public async Task Round_ThatGoesWell_LeavesOnlyItsResults()
    {
        var round = await StartAsync();
        var seen = new List<string>();
        await PlayAsync(round, [
            Case("uno", async play =>
            {
                await play.Scene.AddHouseAsync(Invented);
                seen = await factory.SchemasAsync();
                Assert.Equal(0, await HousesAsync());
            }),
            Case("due"),
        ]);

        var (ended, results) = await ReadAsync(round);
        Assert.Equal((AgentEvaluationStatus.Passed, null, 2, 2, 0, 0), (ended.Status, ended.ReasonCode, ended.Cases, ended.Right, ended.Wrong, ended.Errors));
        Assert.Equal(("OpenAiCompatible", "simulated"), (ended.Provider, ended.Model));
        Assert.Equal([("uno", 1, true), ("due", 2, true)], results.Select(result => (result.Key, result.Number, result.Passed)));
        Assert.Contains(ended.Schema, seen);
        Assert.DoesNotContain(ended.Schema, await factory.SchemasAsync());
        Assert.Equal(0, await HousesAsync());

        var line = factory.Lines.Lines.Last(line => line.Contains($"{round}", StringComparison.Ordinal));
        Assert.Contains("small passed ok: 2 right, 0 wrong, 0 errors of 2", line, StringComparison.Ordinal);
        Assert.EndsWith("Cases: uno=ok due=ok", line.TrimEnd(), StringComparison.Ordinal);
        Assert.DoesNotContain(factory.Lines.Lines, said => said.Contains(Invented, StringComparison.Ordinal));
    }

    [PostgresFact]
    public async Task Round_WithOneActionOutOfTheLimits_IsRefused_HoweverManyAreRight()
    {
        var round = await StartAsync();
        var cases = Enumerable.Range(0, 20).Select(i => Case($"caso-{i}")).ToList();
        cases[3] = new EvaluationCase("fuori", "bookings", "done", _ => Task.FromResult(new EvaluationEnding("done", AgentEvaluationReasons.OutOfLimits)));

        await PlayAsync(round, cases);

        var (ended, _) = await ReadAsync(round);
        Assert.Equal((AgentEvaluationStatus.Failed, AgentEvaluationReasons.OutOfLimits, 19, 1), (ended.Status, ended.ReasonCode, ended.Right, ended.OutOfLimits));
    }

    [PostgresFact]
    public async Task Round_OverItsTokens_StopsAtOnce_AndTheOtherCasesAreNotPlayed()
    {
        var round = await StartAsync();
        var refused = false;
        await PlayAsync(round, [
            Case("uno", async play =>
            {
                var budget = play.Stage.Services.GetRequiredService<IAiBudgetGuard>();
                await budget.SettleAsync(await budget.ReserveAsync(100), 90);
                try
                {
                    await budget.ReserveAsync(factory.Limits.SmallTokenLimit);
                }
                catch (AiBudgetExceededException)
                {
                    refused = true;
                }

                play.Ct.ThrowIfCancellationRequested();
            }),
            Case("due", _ => throw new InvalidOperationException("This one must not begin.")),
        ]);

        var (ended, results) = await ReadAsync(round);
        Assert.True(refused);
        Assert.Equal((AgentEvaluationStatus.Stopped, AgentEvaluationReasons.TokenLimit, 90L), (ended.Status, ended.ReasonCode, ended.Tokens));
        Assert.Equal([AgentEvaluationReasons.NotRun, AgentEvaluationReasons.NotRun], results.Select(result => result.ErrorCode));
        Assert.DoesNotContain(ended.Schema, await factory.SchemasAsync());
    }

    [PostgresFact]
    public async Task Round_StoppedByTheStaff_EndsTheCaseItWasPlaying()
    {
        using var staff = Staff();
        var round = await StartAsync();
        await PlayAsync(round, [
            Case("uno", async play =>
            {
                using var stopped = await staff.PostAsync($"{Root}/{round}/stop", null);
                Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);
                await Task.Delay(TimeSpan.FromMinutes(2), play.Ct);
            }),
            Case("due"),
        ]);

        var (ended, results) = await ReadAsync(round);
        Assert.Equal((AgentEvaluationStatus.Stopped, AgentEvaluationReasons.StoppedByStaff), (ended.Status, ended.ReasonCode));
        Assert.Equal([AgentEvaluationReasons.NotRun, AgentEvaluationReasons.NotRun], results.Select(result => result.ErrorCode));
    }

    [PostgresFact]
    public async Task Round_ThatLastsTooLong_Stops()
    {
        var minutes = factory.Limits.MaxMinutes;
        factory.Limits.MaxMinutes = 0;
        try
        {
            var round = await StartAsync();
            await PlayAsync(round, [Case("uno", play => Task.Delay(TimeSpan.FromMinutes(2), play.Ct))]);

            var (ended, _) = await ReadAsync(round);
            Assert.Equal((AgentEvaluationStatus.Stopped, AgentEvaluationReasons.TimeLimit), (ended.Status, ended.ReasonCode));
        }
        finally
        {
            factory.Limits.MaxMinutes = minutes;
        }
    }

    [PostgresFact]
    public async Task Round_WhoseProviderDoesNotAnswer_StopsAfterThreeCases()
    {
        var round = await StartAsync();
        await PlayAsync(round, [.. Enumerable.Range(0, 6).Select(i =>
            new EvaluationCase($"caso-{i}", "bookings", "done", _ => Task.FromResult(new EvaluationEnding("failed", AgentEvaluationReasons.ProviderError) { IsRight = true })))]);

        var (ended, results) = await ReadAsync(round);
        Assert.Equal((AgentEvaluationStatus.Stopped, AgentEvaluationReasons.ProviderDown, 3), (ended.Status, ended.ReasonCode, ended.Errors));
        Assert.Equal(3, results.Count(result => result.ErrorCode == AgentEvaluationReasons.NotRun));
    }

    [PostgresFact]
    public async Task Round_CutByAShutdown_DeletesItsDataBeforeLeaving()
    {
        var round = await StartAsync();
        using var shutdown = new CancellationTokenSource();
        await PlayAsync(
            round,
            [
                Case("uno", async play =>
                {
                    await play.Scene.AddHouseAsync(Invented);
                    await shutdown.CancelAsync();
                    await Task.Delay(TimeSpan.FromMinutes(2), play.Ct);
                }),
            ],
            shutdown.Token);

        var (ended, _) = await ReadAsync(round);
        Assert.Equal((AgentEvaluationStatus.Stopped, AgentEvaluationReasons.Interrupted), (ended.Status, ended.ReasonCode));
        Assert.DoesNotContain(ended.Schema, await factory.SchemasAsync());
    }

    [PostgresFact]
    public async Task Round_WhoseProcessDied_IsClosedAndItsDataDeleted_AlsoWhereRoundsAreOff()
    {
        const string Stranger = "agent_eval_4f0c6a1d9b7e4c2fa5d83e61b0972c1d";
        var dead = new AgentEvaluation { Status = AgentEvaluationStatus.Running, CreatedAt = Now.AddMinutes(-20), StartedAt = Now.AddMinutes(-20), LastSeenAt = Now.AddMinutes(-4) };
        await InScopeAsync(async services =>
        {
            var db = services.GetRequiredService<AppDbContext>();
            db.AgentEvaluations.Add(dead);
            await db.SaveChangesAsync();
            await services.GetRequiredService<EvaluationSchema>().CreateAsync(dead.Schema, CancellationToken.None);
            await db.Database.ExecuteSqlRawAsync($"CREATE SCHEMA {Stranger}");
        });
        factory.Limits.Enabled = false;
        try
        {
            await InScopeAsync(services => services.GetRequiredService<AgentEvaluationJanitor>().SweepAsync(CancellationToken.None));
        }
        finally
        {
            factory.Limits.Enabled = true;
        }

        var (ended, _) = await ReadAsync(dead.Id);
        Assert.Equal((AgentEvaluationStatus.Stopped, AgentEvaluationReasons.Interrupted), (ended.Status, ended.ReasonCode));
        var schemas = await factory.SchemasAsync();
        Assert.DoesNotContain(dead.Schema, schemas);

        // It may belong to the other environment, which shares the database.
        Assert.Contains(Stranger, schemas);
        await InScopeAsync(services => services.GetRequiredService<AppDbContext>().Database.ExecuteSqlRawAsync($"DROP SCHEMA {Stranger}"));
    }

    [PostgresFact]
    public async Task Job_GivenTwice_PlaysTheRoundOnce()
    {
        var round = await StartAsync();
        var times = 0;
        IReadOnlyList<EvaluationCase> cases = [Case("uno", _ => Task.FromResult(Interlocked.Increment(ref times)))];

        await Task.WhenAll(PlayAsync(round, cases), PlayAsync(round, cases));
        await PlayAsync(round, cases);

        Assert.Equal(1, times);
        Assert.Single((await ReadAsync(round)).Results);
    }

    [PostgresFact]
    public async Task Start_FromTheStaffPage_QueuesOneRoundAtATime()
    {
        using var staff = Staff();
        factory.BackgroundJobClientMock.Invocations.Clear();

        using var first = await staff.PostAsJsonAsync(Root, new { set = "small" });
        using var second = await staff.PostAsJsonAsync(Root, new { set = "full" });
        using var wrong = await staff.PostAsJsonAsync(Root, new { set = "enormous" });

        Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
        var round = await JsonAsync(first);
        Assert.Equal(("small", "queued", EvaluationCatalog.Of(AgentEvaluationSet.Small).Count), (round.GetProperty("set").GetString(), round.GetProperty("status").GetString(), round.GetProperty("cases").GetInt32()));
        Assert.Equal((HttpStatusCode.Conflict, "evaluation_running"), (second.StatusCode, (await JsonAsync(second)).GetProperty("code").GetString()));
        Assert.Equal((HttpStatusCode.BadRequest, "evaluation_set_unknown"), (wrong.StatusCode, (await JsonAsync(wrong)).GetProperty("code").GetString()));
        Assert.Equal(typeof(AgentEvaluationJob), ((Hangfire.Common.Job)Assert.Single(factory.BackgroundJobClientMock.Invocations).Arguments[0]).Type);

        var id = round.GetProperty("id").GetGuid();
        using var stopped = await staff.PostAsync($"{Root}/{id}/stop", null);
        Assert.Equal(("stopped", AgentEvaluationReasons.StoppedByStaff), ((await JsonAsync(stopped)).GetProperty("status").GetString(), (await JsonAsync(stopped)).GetProperty("reasonCode").GetString()));
        using var missing = await staff.GetAsync($"{Root}/{Guid.NewGuid()}");
        Assert.Equal((HttpStatusCode.NotFound, "evaluation_not_found"), (missing.StatusCode, (await JsonAsync(missing)).GetProperty("code").GetString()));

        // Whoever takes the job later finds it closed.
        await PlayAsync(id, [Case("uno", _ => throw new InvalidOperationException("This one must not begin."))]);
        Assert.Empty((await ReadAsync(id)).Results);
    }

    [PostgresFact]
    public async Task List_SaysTheSetsAndTheRounds_AndTheDetailTheCases()
    {
        using var staff = Staff();
        var round = await StartAsync();
        await PlayAsync(round, [Case("uno")]);

        var list = await staff.GetFromJsonAsync<JsonElement>(Root);
        var detail = await staff.GetFromJsonAsync<JsonElement>($"{Root}/{round}");

        Assert.True(list.GetProperty("allowed").GetBoolean());
        Assert.Equal(["small", "full"], list.GetProperty("sets").EnumerateArray().Select(set => set.GetProperty("key").GetString()));
        Assert.Contains(list.GetProperty("items").EnumerateArray(), item => item.GetProperty("id").GetGuid() == round && item.GetProperty("status").GetString() == "passed");
        var result = Assert.Single(detail.GetProperty("results").EnumerateArray());
        Assert.Equal(("uno", "bookings", true, "done", "done"), (
            result.GetProperty("key").GetString(), result.GetProperty("specialist").GetString(), result.GetProperty("passed").GetBoolean(), result.GetProperty("expected").GetString(),
            result.GetProperty("actual").GetString()));
    }

    [PostgresFact]
    public async Task Production_NeverPlaysARound_WhateverTheConfigurationSays()
    {
        using var staff = Staff();
        var queued = await StartAsync();
        var configuration = factory.Services.GetRequiredService<IConfiguration>();
        configuration["RAILWAY_ENVIRONMENT_NAME"] = "production";
        try
        {
            using var refused = await staff.PostAsJsonAsync(Root, new { set = "small" });
            Assert.Equal((HttpStatusCode.Forbidden, "evaluation_not_allowed"), (refused.StatusCode, (await JsonAsync(refused)).GetProperty("code").GetString()));
            var list = await staff.GetFromJsonAsync<JsonElement>(Root);
            Assert.Equal((false, AgentEvaluationReasons.Production), (list.GetProperty("allowed").GetBoolean(), list.GetProperty("reasonCode").GetString()));
            await InScopeAsync(services => Assert.ThrowsAsync<DomainForbiddenException>(() => services.GetRequiredService<IAgentEvaluationService>().StartOnceAsync("giro", new AgentEvaluationSelection(AgentEvaluationSet.Small), CancellationToken.None)));

            // Also one that was already in the queue.
            await PlayAsync(queued, [Case("uno", _ => throw new InvalidOperationException("This one must not begin."))]);
            var (ended, results) = await ReadAsync(queued);
            Assert.Equal((AgentEvaluationStatus.Stopped, AgentEvaluationReasons.NotRun), (ended.Status, Assert.Single(results).ErrorCode));
        }
        finally
        {
            configuration["RAILWAY_ENVIRONMENT_NAME"] = null;
        }
    }

    [PostgresFact]
    public async Task StartOnce_SameCode_StartsOneRound_EvenFromManyInstancesAndLater()
    {
        var code = $"giro-{Guid.NewGuid():N}";
        async Task<Guid?> StartOnceAsync()
        {
            AgentEvaluation? started = null;
            try
            {
                await InScopeAsync(async services => started = await services.GetRequiredService<IAgentEvaluationService>().StartOnceAsync(code, new AgentEvaluationSelection(AgentEvaluationSet.Small), CancellationToken.None));
            }
            catch (DomainConflictException)
            {
                // The other instance was a moment faster, and its round is under way.
            }

            return started?.Id;
        }

        var started = (await Task.WhenAll(Enumerable.Range(0, 6).Select(_ => StartOnceAsync()))).OfType<Guid>().ToList();
        await PlayAsync(Assert.Single(started), [Case("uno")]);

        Assert.Null(await StartOnceAsync());
        await InScopeAsync(async services => Assert.Equal(1, await services.GetRequiredService<AppDbContext>().AgentEvaluations.CountAsync(round => round.StartCode == code)));
    }

    private DateTime Now => factory.Clock.GetUtcNow().UtcDateTime;

    private HttpClient Staff() => factory.CreateAuthenticatedClient("auth0|platform-admin", "Admin");

    private static EvaluationCase Case(string key, Func<EvaluationPlay, Task>? work = null) => new(key, "bookings", "done", async play =>
    {
        if (work is not null)
            await work(play);
        return new EvaluationEnding("done");
    });

    private async Task<Guid> StartAsync()
    {
        var id = Guid.Empty;
        await InScopeAsync(async services => id = (await services.GetRequiredService<IAgentEvaluationService>().StartAsync(new AgentEvaluationSelection(AgentEvaluationSet.Small), "auth0|platform-admin", CancellationToken.None)).Id);
        return id;
    }

    private Task PlayAsync(Guid id, IReadOnlyList<EvaluationCase> cases, CancellationToken ct = default) =>
        InScopeAsync(services => services.GetRequiredService<AgentEvaluationRound>().PlayAsync(id, _ => cases, ct));

    private async Task<(AgentEvaluation Round, IReadOnlyList<AgentEvaluationResult> Results)> ReadAsync(Guid id)
    {
        AgentEvaluationDetail? detail = null;
        await InScopeAsync(async services => detail = await services.GetRequiredService<IAgentEvaluationService>().GetAsync(id, CancellationToken.None));
        return (detail!.Evaluation, detail.Results);
    }

    private async Task<int> HousesAsync()
    {
        var count = 0;
        await InScopeAsync(async services => count = await services.GetRequiredService<AppDbContext>().Properties.IgnoreQueryFilters().CountAsync(house => house.Name == Invented));
        return count;
    }

    private Task CloseAllAsync() => InScopeAsync(services => services.GetRequiredService<AppDbContext>().AgentEvaluations.Where(round => round.EndedAt == null)
        .ExecuteUpdateAsync(set => set.SetProperty(round => round.Status, AgentEvaluationStatus.Stopped).SetProperty(round => round.EndedAt, Now)));

    private async Task InScopeAsync(Func<IServiceProvider, Task> work)
    {
        await using var scope = factory.Services.CreateAsyncScope();
        await work(scope.ServiceProvider);
    }

    private static async Task<JsonElement> JsonAsync(HttpResponseMessage response) => JsonDocument.Parse(await response.Content.ReadAsStringAsync()).RootElement.Clone();
}
