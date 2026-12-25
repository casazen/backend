using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>
/// The tokens of a round. A call that could take it over its limit is not sent and ends the round. The tokens are real, so they are taken from the monthly budget of the platform too, in
/// the database of the application: the one of the round is empty and would let everything through.
/// </summary>
public sealed class EvaluationBudget(IServiceScopeFactory application, long limit, Action overLimit) : IAiBudgetGuard
{
    private readonly object _gate = new();
    private long _reserved;
    private long _used;

    public long Used => Interlocked.Read(ref _used);

    public async Task<AiBudgetReservation> ReserveAsync(long estimatedTokens, CancellationToken cancellationToken = default)
    {
        ArgumentOutOfRangeException.ThrowIfNegative(estimatedTokens);
        if (!TryReserve(estimatedTokens))
        {
            overLimit();
            throw new AiBudgetExceededException();
        }

        try
        {
            return await OnPlatformAsync(platform => platform.ReserveAsync(estimatedTokens, cancellationToken));
        }
        catch (Exception failure)
        {
            lock (_gate)
                _reserved -= estimatedTokens;
            if (failure is AiBudgetExceededException)
                overLimit();
            throw;
        }
    }

    private bool TryReserve(long tokens)
    {
        lock (_gate)
        {
            if (_used + _reserved + tokens > limit)
                return false;

            _reserved += tokens;
            return true;
        }
    }

    public Task SettleAsync(AiBudgetReservation reservation, long usedTokens, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        lock (_gate)
        {
            _reserved -= reservation.ReservedTokens;
            _used += Math.Max(usedTokens, 0);
        }

        return OnPlatformAsync(async platform =>
        {
            await platform.SettleAsync(reservation, usedTokens, cancellationToken);
            return true;
        });
    }

    private async Task<T> OnPlatformAsync<T>(Func<PlatformAiBudgetGuard, Task<T>> work)
    {
        await using var scope = application.CreateAsyncScope();
        return await work(ActivatorUtilities.CreateInstance<PlatformAiBudgetGuard>(scope.ServiceProvider));
    }
}
