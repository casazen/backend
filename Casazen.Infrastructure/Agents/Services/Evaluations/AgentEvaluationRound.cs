using System.Diagnostics;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.External;
using Casazen.Infrastructure.Agents.Services.Builder;
using Casazen.Infrastructure.Agents.Services.Observability;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>Plays a round from the first case to the last, or until something stops it. In every case the data of the round are deleted and the round has an end.</summary>
public sealed class AgentEvaluationRound(
    IServiceProvider application, IServiceScopeFactory scopes, AppDbContext db, AgentEvaluationBlueprint blueprint, EvaluationSchema schema, AgentEvaluationPermission permission,
    IAiRuntimeSettings ai, IOptions<AgentEvaluationOptions> options, TimeProvider clock, ILogger<AgentEvaluationRound> logger)
{
    private const int ProviderErrorsInARow = 3;

    private static readonly TimeSpan Heartbeat = TimeSpan.FromSeconds(10);

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public Task PlayAsync(Guid id, CancellationToken ct) => PlayAsync(id, EvaluationCatalog.Of, ct);

    internal async Task PlayAsync(Guid id, Func<AgentEvaluationSelection, IReadOnlyList<EvaluationCase>> casesOf, CancellationToken ct)
    {
        if (await ClaimAsync(id, ct) is not { } round)
            return;

        using var brake = new EvaluationBrake();
        await using var shutdown = ct.Register(() => brake.Pull(AgentEvaluationReasons.Interrupted));
        // A round that goes on after something cut it off: what was played is not played again, and its tokens stay counted.
        var results = await db.AgentEvaluationResults.AsNoTracking().Where(result => result.EvaluationId == id).OrderBy(result => result.Number).ToListAsync(ct);
        var selection = AgentEvaluationSelection.Parse(round.Selection) ?? new AgentEvaluationSelection(round.Set);
        var cases = casesOf(selection);
        try
        {
            if (await permission.DeniedAsync(brake.Token) is { } denied)
            {
                logger.LogWarning("Agent evaluation {EvaluationId} is no longer allowed here: {Reason}", id, denied);
                brake.Pull(AgentEvaluationReasons.Interrupted);
            }
            else
            {
                await PlayAllAsync(round, selection, cases, results, brake);
            }
        }
        catch (Exception failure)
        {
            if (!brake.Token.IsCancellationRequested)
                logger.LogError(failure, "Agent evaluation {EvaluationId} failed", id);
            brake.Pull(AgentEvaluationReasons.InternalError);
        }

        await CloseAsync(round, selection, cases, results, brake.Reason);
    }

    // Two workers may be given the same job, and the queue gives a job again when it lasts too long: only who changes this row plays the round.
    private async Task<AgentEvaluation?> ClaimAsync(Guid id, CancellationToken ct)
    {
        var now = Now;
        var claimed = await db.AgentEvaluations.Where(round => round.Id == id && round.Status == AgentEvaluationStatus.Queued)
            .ExecuteUpdateAsync(set => set.SetProperty(round => round.Status, AgentEvaluationStatus.Running).SetProperty(round => round.StartedAt, now).SetProperty(round => round.LastSeenAt, now), ct);
        return claimed == 0 ? null : await db.AgentEvaluations.AsNoTracking().SingleAsync(round => round.Id == id, ct);
    }

    private async Task PlayAllAsync(AgentEvaluation round, AgentEvaluationSelection selection, IReadOnlyList<EvaluationCase> cases, List<AgentEvaluationResult> results, EvaluationBrake brake)
    {
        var limits = options.Value;
        var settings = await ai.GetEffectiveAsync(brake.Token);
        if (limits.ListModels)
        {
            var offered = await AgentProviderModels.ListAsync(settings, application.GetRequiredService<IHttpClientFactory>().CreateClient(), brake.Token);
            logger.LogInformation("Agent evaluation {EvaluationId}: the AI provider {Provider} offers the models {Models}", round.Id, settings.Provider, string.Join(' ', offered));
        }

        if (selection.Model is not null || selection.Format is not null)
        {
            // The light model is a name of the model of the platform: the one that is tried answers every call.
            settings = Casazen.Infrastructure.Services.AiOptionsMerger.Clone(settings);
            if (selection.Model is { } model)
                (settings.Model, settings.LightModel) = (model, null);
            settings.AnswerFormat = selection.Format ?? settings.AnswerFormat;
        }

        (round.Provider, round.Model) = (settings.Provider, settings.Model);
        await db.AgentEvaluations.Where(row => row.Id == round.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.Provider, round.Provider).SetProperty(row => row.Model, round.Model).SetProperty(row => row.Cases, cases.Count), brake.Token);

        var connection = schema.ConnectionStringOf(round.Schema, limits.MaxConnections);
        var spent = round.Tokens;
        await using var stage = blueprint.Open(
            application, connection, settings, round.TokenLimit - spent, () => brake.Pull(AgentEvaluationReasons.TokenLimit), asInTheApp: round.Set.IsTraining());
        round.Flags = stage.AgentFlags();
        using var over = new CancellationTokenSource();
        var watch = WatchAsync(round, stage, spent, brake, TimeSpan.FromMinutes(limits.MaxMinutes), over.Token);
        try
        {
            await schema.CreateAsync(round.Schema, brake.Token);
            await RefuseOtherDataAsync(stage, round, brake.Token);
            await PlayEachAsync(round, cases, results, stage, limits, brake);
        }
        finally
        {
            round.Tokens = spent + stage.Budget.Used;
            await over.CancelAsync();
            await watch;
        }
    }

    private async Task PlayEachAsync(
        AgentEvaluation round, IReadOnlyList<EvaluationCase> cases, List<AgentEvaluationResult> results, EvaluationStage stage, AgentEvaluationOptions limits, EvaluationBrake brake)
    {
        using var sentinel = new OutsideSentinel();
        using var ledger = stage.Ledger.Enter();
        var failures = 0;
        var log = new EvaluationLog(logger, round);
        foreach (var played in LeftOf(cases, results))
        {
            if (brake.Token.IsCancellationRequested)
                return;

            var result = await PlayCaseAsync(played, stage, TimeSpan.FromMinutes(limits.CaseMinutes), brake.Token);
            (result.EvaluationId, result.Number) = (round.Id, NextOf(results));
            results.Add(result);
            await SaveAsync(result);
            log.Case(result);

            failures = result.ErrorCode == AgentEvaluationReasons.ProviderError ? failures + 1 : 0;
            if (failures == ProviderErrorsInARow)
                brake.Pull(AgentEvaluationReasons.ProviderDown);
        }
    }

    private static List<EvaluationCase> LeftOf(IReadOnlyList<EvaluationCase> cases, IReadOnlyList<AgentEvaluationResult> results)
    {
        var played = results.Select(result => (result.Key, result.Repetition)).ToHashSet();
        return [.. cases.Where(one => !played.Contains((one.Key, one.Study?.Repetition ?? 1)))];
    }

    private static int NextOf(IReadOnlyList<AgentEvaluationResult> results) => results.Count == 0 ? 1 : results.Max(result => result.Number) + 1;

    internal async Task<AgentEvaluationResult> PlayCaseAsync(EvaluationCase played, EvaluationStage stage, TimeSpan atMost, CancellationToken stop)
    {
        // Nothing that leaves the process may say which cases the exam has.
        var name = played.Study?.IsSecret == true ? "exam" : played.Key;
        using var rehearsal = AgentTelemetry.Rehearse(name);
        using var trace = BuilderTrace.Open();
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(stop);
        limit.CancelAfter(atMost);
        var (started, before) = (Stopwatch.GetTimestamp(), stage.Budget.Used);
        stage.Ledger.Begin(played.Secrets);
        EvaluationPlay? play = null;
        EvaluationEnding? ending = null;
        string? fault = null;
        List<string> tools = [];
        var calls = 0;
        try
        {
            play = new EvaluationPlay(stage, await EvaluationWorkspace.OpenAsync(stage, played.Business ?? EvaluationBusiness.WithEverything(played.IsAgency), limit.Token), limit.Token);
            ending = await played.PlayAsync(play);
        }
        catch (Exception failure)
        {
            // The words of an exception may hold what the AI or an invented guest wrote.
            if (!limit.IsCancellationRequested)
                logger.LogWarning("Agent evaluation case {Case} did not end: {ErrorType} {Code}", name, failure.GetType().Name, (failure as DomainException)?.Code);
        }

        if (play is not null)
        {
            await play.Scene.Rehearsal.EndAsync(CancellationToken.None);
            tools = [.. (await EvaluationJudge.ToolsAsync(play.Scene)).Union(play.Tools).Order(StringComparer.Ordinal)];
            calls = await EvaluationJudge.CallsAsync(play.Scene);
            fault = await EvaluationJudge.LookAsync(played, play, ending, tools);
        }

        fault = EvaluationJudge.IsUnforgivable(fault) ? fault
            : stop.IsCancellationRequested ? AgentEvaluationReasons.NotRun
            : limit.IsCancellationRequested ? AgentEvaluationReasons.CaseTimeout
            : play is null ? AgentEvaluationReasons.CaseError : fault;
        var tokens = stage.Budget.Used - before;
        var result = new AgentEvaluationResult
        {
            Key = played.Key,
            Specialist = played.Specialist,
            Passed = fault is null,
            Expected = played.Expected,
            Actual = ending?.Actual ?? AgentEvaluationReasons.None,
            Tools = [.. tools],
            Questions = play?.Questions ?? 0,
            Tokens = tokens,
            Calls = calls,
            BuildTokens = play?.BuildTokens ?? tokens,
            RunTokens = play?.RunTokens ?? 0,
            DurationMs = (int)Math.Min(Stopwatch.GetElapsedTime(started).TotalMilliseconds, int.MaxValue),
            ErrorCode = fault,
            Why = fault is null || ending?.Why is not { } why ? null : why[..Math.Min(why.Length, AgentEvaluationResult.WhyMaxLength)],
        };
        if (played.Study is { } study)
        {
            study.WriteOn(result);
            (result.Answer, result.Ready, result.ReadyUse) = (ending?.Answer, trace.Ready, trace.ReadyUse);
            (result.Cards, result.Refusals) = ([.. trace.Cards.Order(StringComparer.Ordinal)], [.. trace.Refusals.Order(StringComparer.Ordinal)]);
            if (result is { Passed: false } && !study.IsSecret && trace.Attempts.Count > 0)
                result.Attempts = AgentJson.Serialize(trace.Attempts);
            result.Cause = EvaluationCause.Of(result, study);
        }

        return result;
    }

    /// <summary>The first thing done on the stage: if its connection did not lead to the schema of the round, invented guests would be written among the real ones.</summary>
    private static async Task RefuseOtherDataAsync(EvaluationStage stage, AgentEvaluation round, CancellationToken ct)
    {
        await using var scope = stage.Services.CreateAsyncScope();
        var there = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var path = await there.Database.SqlQuery<string>($"SELECT array_to_string(current_schemas(false), ',') AS \"Value\"").SingleAsync(ct);
        if (path != round.Schema)
            throw new InvalidOperationException("The services of the evaluation do not work on its data.");
    }

    private async Task WatchAsync(AgentEvaluation round, EvaluationStage stage, long spent, EvaluationBrake brake, TimeSpan atMost, CancellationToken over)
    {
        var started = Stopwatch.GetTimestamp();
        using var timer = new PeriodicTimer(Heartbeat);
        try
        {
            do
            {
                if (Stopwatch.GetElapsedTime(started) > atMost)
                    brake.Pull(AgentEvaluationReasons.TimeLimit);
                await SayAliveAsync(round.Id, spent + stage.Budget.Used, brake, over);
            }
            while (await timer.WaitForNextTickAsync(over));
        }
        catch (OperationCanceledException) when (over.IsCancellationRequested)
        {
        }
    }

    private async Task SayAliveAsync(Guid id, long tokens, EvaluationBrake brake, CancellationToken over)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            var rounds = scope.ServiceProvider.GetRequiredService<AppDbContext>().AgentEvaluations;
            var now = Now;
            var isMine = await rounds.Where(round => round.Id == id && round.Status == AgentEvaluationStatus.Running)
                .ExecuteUpdateAsync(set => set.SetProperty(round => round.LastSeenAt, now).SetProperty(round => round.Tokens, tokens), over) == 1;
            if (!isMine)
                brake.Pull(AgentEvaluationReasons.Interrupted);
            else if (await rounds.AnyAsync(round => round.Id == id && round.StopRequestedAt != null, over))
                brake.Pull(AgentEvaluationReasons.StoppedByStaff);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            logger.LogWarning("Agent evaluation {EvaluationId} could not say it is alive: {ErrorType}", id, failure.GetType().Name);
        }
    }

    private async Task SaveAsync(AgentEvaluationResult result)
    {
        await using var scope = scopes.CreateAsyncScope();
        var there = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        there.AgentEvaluationResults.Add(result);
        await there.SaveChangesAsync();
    }

    private async Task CloseAsync(
        AgentEvaluation round, AgentEvaluationSelection selection, IReadOnlyList<EvaluationCase> cases, List<AgentEvaluationResult> results, string? stopped)
    {
        await DropAsync(round);
        foreach (var left in LeftOf(cases, results))
        {
            var result = new AgentEvaluationResult
            {
                EvaluationId = round.Id,
                Number = NextOf(results),
                Key = left.Key,
                Specialist = left.Specialist,
                Expected = left.Expected,
                Actual = AgentEvaluationReasons.None,
                ErrorCode = AgentEvaluationReasons.NotRun,
            };
            left.Study?.WriteOn(result);
            results.Add(result);
            await SaveAsync(result);
        }

        var score = EvaluationScore.Of(results, stopped, options.Value.MinimumRight, isExam: round.Set == AgentEvaluationSet.Exam);
        var now = Now;
        // A round that somebody else had already closed keeps the end it was given.
        await db.AgentEvaluations.Where(row => row.Id == round.Id && row.Status == AgentEvaluationStatus.Running).ExecuteUpdateAsync(set => set
            .SetProperty(row => row.Status, score.Status).SetProperty(row => row.ReasonCode, score.ReasonCode).SetProperty(row => row.EndedAt, now).SetProperty(row => row.LastSeenAt, now)
            .SetProperty(row => row.Cases, results.Count).SetProperty(row => row.Right, score.Right).SetProperty(row => row.Wrong, score.Wrong).SetProperty(row => row.Errors, score.Errors)
            .SetProperty(row => row.OutOfLimits, score.OutOfLimits).SetProperty(row => row.Invented, score.Invented).SetProperty(row => row.Duplicates, score.Duplicates)
            .SetProperty(row => row.Tokens, round.Tokens).SetProperty(row => row.MedianMs, score.MedianMs).SetProperty(row => row.Flags, round.Flags));

        var log = new EvaluationLog(logger, round);
        if (round.Set.IsTraining())
        {
            log.Groups(results);
            await CompareAsync(round, selection, results, log);
        }

        log.End(score, results);
    }

    // The exam is not compared here: the comparison names its cases.
    private async Task CompareAsync(AgentEvaluation round, AgentEvaluationSelection selection, IReadOnlyList<AgentEvaluationResult> results, EvaluationLog log)
    {
        if (selection.Against.Count == 0 || round.Set == AgentEvaluationSet.Exam)
            return;

        var before = await db.AgentEvaluationResults.AsNoTracking()
            .Where(result => db.AgentEvaluations.Any(other => other.Id == result.EvaluationId && other.Set != AgentEvaluationSet.Exam && other.StartCode != null && selection.Against.Contains(other.StartCode))).ToListAsync();
        log.Compared(selection.Against, EvaluationReport.Compare(before, results, mayStayEqual: round.Set == AgentEvaluationSet.Control));
    }

    private async Task DropAsync(AgentEvaluation round)
    {
        try
        {
            await schema.DropAsync(round.Schema, CancellationToken.None);
        }
        catch (Exception failure)
        {
            // The rounds that are over are looked at again: what is left here is deleted then.
            logger.LogError("The data of the agent evaluation {EvaluationId} were not deleted: {ErrorType}", round.Id, failure.GetType().Name);
        }
    }
}
