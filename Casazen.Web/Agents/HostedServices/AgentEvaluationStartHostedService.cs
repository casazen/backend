using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Options;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Microsoft.Extensions.Options;

namespace Casazen.Web.Agents.HostedServices;

/// <summary>Starts the round written in the configuration, <c>code:set</c>. Every code starts one round, however many times and in how many instances the application starts.</summary>
public sealed class AgentEvaluationStartHostedService(
    IServiceScopeFactory scopes, IOptions<AgentEvaluationOptions> options, TimeProvider clock, ILogger<AgentEvaluationStartHostedService> logger) : BackgroundService
{
    // During a release the instance that leaves still holds its connections to the database: a round begun then finds none left.
    private static readonly TimeSpan Settling = TimeSpan.FromMinutes(3);

    private static readonly TimeSpan Pause = TimeSpan.FromMinutes(1);

    private const int MostTries = 120;

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        await Task.Yield();
        await SweepAsync(stoppingToken);
        if (options.Value.RunOnStart is not { Length: > 0 } wanted)
            return;

        if (AgentEvaluationOptions.ReadStart(wanted) is not var (code, set))
        {
            logger.LogError("The agent evaluation to run on start is not written as code:set");
            return;
        }

        try
        {
            await Task.Delay(Settling, clock, stoppingToken);
            await StartAsync(code, set, stoppingToken);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            logger.LogError(failure, "The agent evaluation to run on start did not start");
        }
    }

    // Also where evaluations are off: a round cut by a restart leaves its data behind, and turning the setting off must not keep them.
    private async Task SweepAsync(CancellationToken ct)
    {
        try
        {
            await using var scope = scopes.CreateAsyncScope();
            await scope.ServiceProvider.GetRequiredService<AgentEvaluationJanitor>().SweepAsync(ct);
        }
        catch (Exception failure) when (failure is not OperationCanceledException)
        {
            logger.LogError(failure, "The agent evaluations left behind could not be looked at");
        }
    }

    private async Task StartAsync(string code, AgentEvaluationSet set, CancellationToken ct)
    {
        for (var turn = 0; turn < MostTries; turn++)
        {
            await using (var scope = scopes.CreateAsyncScope())
            {
                await scope.ServiceProvider.GetRequiredService<AgentEvaluationJanitor>().SweepAsync(ct);
                try
                {
                    var round = await scope.ServiceProvider.GetRequiredService<IAgentEvaluationService>().StartOnceAsync(code, set, ct);
                    logger.LogInformation("Agent evaluation of the configuration, set {Set}: {Outcome}", set, round is null ? "already_run" : "queued");
                    return;
                }
                catch (DomainForbiddenException)
                {
                    var reason = await scope.ServiceProvider.GetRequiredService<AgentEvaluationPermission>().DeniedAsync(ct);
                    logger.LogWarning("The agent evaluation of the configuration is not allowed here: {Reason}", reason);
                    return;
                }
                catch (DomainConflictException)
                {
                    logger.LogInformation("Another agent evaluation is running: the one of the configuration waits");
                }
            }

            await Task.Delay(Pause, clock, ct);
        }
    }
}
