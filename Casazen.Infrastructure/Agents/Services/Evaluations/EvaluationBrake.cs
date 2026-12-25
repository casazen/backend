namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>Stops a round, once: whoever pulls it first says why.</summary>
internal sealed class EvaluationBrake : IDisposable
{
    private readonly CancellationTokenSource _stopped = new();
    private string? _reason;

    public CancellationToken Token => _stopped.Token;

    public string? Reason => Volatile.Read(ref _reason);

    public void Pull(string reason)
    {
        if (Interlocked.CompareExchange(ref _reason, reason, null) is null)
            _stopped.Cancel();
    }

    public void Dispose() => _stopped.Dispose();
}
