namespace Casazen.Infrastructure.Identity;

internal sealed class DocumentLeaningSides(DocumentEdgeMaps edges)
{
    private readonly Dictionary<(bool Horizontal, int Position, int From, int To), bool> _seen = [];

    public bool IsSide(bool horizontal, int position, int from, int to)
    {
        var key = (horizontal, position, from, to);
        if (!_seen.TryGetValue(key, out var side))
        {
            side = Measure(horizontal, position, from, to);
            _seen[key] = side;
        }

        return side;
    }

    private bool Measure(bool horizontal, int position, int from, int to)
    {
        var length = to - from + 1;
        if (length < 2)
            return false;

        var allowedMisses = length - (int)Math.Ceiling(DocumentGeometryRules.SideSupportMin * length);
        var maxDrift = Math.Max(DocumentGeometryRules.BandRadius, (int)Math.Ceiling(DocumentGeometryRules.MaxSideDriftShare * length));
        for (var offset = -DocumentGeometryRules.BandRadius; offset <= DocumentGeometryRules.BandRadius; offset++)
        {
            for (var drift = -maxDrift; drift <= maxDrift; drift++)
            {
                if (Follows(horizontal, position + offset, drift, from, length, allowedMisses))
                    return true;
            }
        }

        return false;
    }

    // One straight line from end to end, not the best row of every stretch: pieces of edge at different heights (a line of text and the top of the portrait) are still
    // not a side together.
    private bool Follows(bool horizontal, int middle, int drift, int from, int length, int allowedMisses)
    {
        var misses = 0;
        for (var step = 0; step < length; step++)
        {
            var line = middle + (int)Math.Round(drift * (((double)step / (length - 1)) - 0.5));
            if (!EdgeNear(horizontal, line, from + step) && ++misses > allowedMisses)
                return false;
        }

        return true;
    }

    private bool EdgeNear(bool horizontal, int line, int along)
    {
        var width = edges.Width;
        var across = horizontal ? edges.Height : width;
        var map = horizontal ? edges.Horizontal : edges.Vertical;
        var first = Math.Max(0, line - DocumentGeometryRules.SideLineTolerance);
        var last = Math.Min(across - 1, line + DocumentGeometryRules.SideLineTolerance);
        for (var near = first; near <= last; near++)
        {
            var at = horizontal ? (near * width) + along : (along * width) + near;
            if (map[at] != 0)
                return true;
        }

        return false;
    }
}
