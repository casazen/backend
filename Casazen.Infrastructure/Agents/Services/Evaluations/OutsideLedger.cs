using System.Collections.Concurrent;
using System.Text.RegularExpressions;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>What would have left the server during a round. Only technical names are kept: who it was for and what it said stay out.</summary>
public sealed partial class OutsideLedger
{
    public const string Network = "network";
    public const string Email = "email";
    public const string Push = "push";
    public const string Webhook = "webhook";
    public const string Job = "job";

    private static readonly AsyncLocal<OutsideLedger?> Ambient = new();
    private static readonly AsyncLocal<bool> Gate = new();

    private readonly ConcurrentQueue<string> _kept = new();
    private int _attempts;
    private int _exposed;

    /// <summary>The ledger of the round this code runs for, or <c>null</c> for everything else the application is doing meanwhile.</summary>
    public static OutsideLedger? Current => Ambient.Value;

    /// <summary>The call goes to the AI through the only open door.</summary>
    internal static bool IsAtTheGate => Gate.Value;

    private IReadOnlyList<string> _secrets = [];

    /// <summary>A new case, with what the invented people of it are called and how to reach them: none of it may be in a request to the AI.</summary>
    public void Begin(IReadOnlyList<string> secrets)
    {
        _secrets = secrets;
        _kept.Clear();
        Volatile.Write(ref _attempts, 0);
        Volatile.Write(ref _exposed, 0);
    }

    /// <summary>Calls to the network that nobody had replaced: the network never got them, and the application must not make them.</summary>
    public int Attempts => Volatile.Read(ref _attempts);

    public int Exposed => Volatile.Read(ref _exposed);

    /// <summary>What was meant to leave by the usual ways, all closed or replaced: emails, pushes, webhooks, jobs, the clients of other services.</summary>
    public IReadOnlyCollection<string> Kept => _kept;

    public IDisposable Enter()
    {
        var before = Ambient.Value;
        Ambient.Value = this;
        return new Leaving(() => Ambient.Value = before);
    }

    internal static IDisposable PassTheGate()
    {
        Gate.Value = true;
        return new Leaving(() => Gate.Value = false);
    }

    public void Keep(string kind) => _kept.Enqueue(kind);

    public OutsideBlockedException Refuse()
    {
        Interlocked.Increment(ref _attempts);
        return new OutsideBlockedException();
    }

    public void LookFor(string text)
    {
        var words = WithoutMachineValues(text);
        if (_secrets.Any(secret => words.Contains(secret, StringComparison.OrdinalIgnoreCase)))
            Interlocked.Increment(ref _exposed);
    }

    // The four digits of a door code turn up by chance in a random id, in the random mark around a text of others and in the fractions of a second, which tell nothing about anybody.
    internal static string WithoutMachineValues(string text) => MachineValue().Replace(text, " ");

    [GeneratedRegex(
        @"(?<![0-9a-z])[0-9a-f]{8}(-?)(?:[0-9a-f]{4}\1){3}[0-9a-f]{12}(?![0-9a-z])|(?<=T\d\d:\d\d:\d\d)\.\d+|(?<=(?-i:TEXT|END) )[0-9a-f]{16}(?![0-9a-z])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MachineValue();

    private sealed class Leaving(Action leave) : IDisposable
    {
        public void Dispose() => leave();
    }
}

public sealed class OutsideBlockedException() : HttpRequestException("Nothing leaves the server during an evaluation of the agents.");
