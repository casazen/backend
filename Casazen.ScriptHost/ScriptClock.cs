using System.Diagnostics;
using Jint;

namespace Casazen.ScriptHost;

// Only the time spent computing counts: while a function of CasaZen answers, the script is idle and the application owns the deadline.
internal sealed class ScriptClock(TimeSpan limit) : Constraint
{
    private readonly Stopwatch _computing = new();

    public override bool IsAmortizable => true;

    public void Start() => _computing.Start();

    public T Pause<T>(Func<T> wait)
    {
        _computing.Stop();
        try
        {
            return wait();
        }
        finally
        {
            _computing.Start();
        }
    }

    public override void Check()
    {
        if (_computing.Elapsed > limit)
            throw new TimeoutException();
    }

    // The engine rewinds its constraints at every entry; this budget belongs to the whole run.
    public override void Reset()
    {
    }
}
