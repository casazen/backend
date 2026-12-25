using System.Globalization;
using Jint.Runtime;

namespace Casazen.ScriptHost;

// A script that waited for a yes starts again from the top: an hour that moved would make it ask for other things than the ones already done.
internal sealed class FrozenTime(DateTimeOffset now, TimeZoneInfo timeZone) : ITimeSystem
{
    private readonly DefaultTimeSystem _dates = new(timeZone, CultureInfo.InvariantCulture);

    public TimeZoneInfo DefaultTimeZone => _dates.DefaultTimeZone;

    public DateTimeOffset GetUtcNow() => now;

    public TimeSpan GetUtcOffset(long epochMilliseconds) => _dates.GetUtcOffset(epochMilliseconds);

    public bool TryParse(string date, out long epochMilliseconds) => _dates.TryParse(date, out epochMilliseconds);
}
