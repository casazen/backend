namespace Casazen.ScriptHost;

// SplitMix64. Written here because the numbers have to stay the same also when a new version of .NET changes the ones of Random.
internal sealed class RepeatableRandom(ulong seed)
{
    private ulong _state = seed;

    public double Next()
    {
        var mixed = _state += 0x9E3779B97F4A7C15;
        mixed = (mixed ^ (mixed >> 30)) * 0xBF58476D1CE4E5B9;
        mixed = (mixed ^ (mixed >> 27)) * 0x94D049BB133111EB;
        return ((mixed ^ (mixed >> 31)) >> 11) * (1.0 / (1UL << 53));
    }
}
