using System.Diagnostics;
using Casazen.Infrastructure.Agents.Services.Observability;
using OpenTelemetry.Trace;

namespace Casazen.Web.Platform.Telemetry;

/// <summary>
/// Everything the agents do is kept, and a part of the rest. A request is always started here and judged by <see cref="Keeps"/>, the first moment its address is known; what happens inside
/// it follows. The choice of a caller from outside is not followed: anybody could ask to be traced.
/// </summary>
public sealed class TelemetrySampler(double ratio) : Sampler
{
    private static readonly string[] Never = ["/api/health", "/hubs", "/hangfire", "/swagger"];
    private static readonly string[] Always = ["/api/agents", "/api/admin/agents"];

    private readonly TraceIdRatioBasedSampler _some = new(Math.Clamp(ratio, 0, 1));

    public override SamplingResult ShouldSample(in SamplingParameters samplingParameters)
    {
        var parent = samplingParameters.ParentContext;
        if (parent.TraceId != default && !parent.IsRemote)
            return Decide((parent.TraceFlags & ActivityTraceFlags.Recorded) != 0);
        if (samplingParameters.Name.StartsWith(AgentTelemetry.Prefix, StringComparison.Ordinal) || samplingParameters.Kind == ActivityKind.Server)
            return Decide(true);
        return _some.ShouldSample(samplingParameters);
    }

    public static bool Keeps(PathString path, double ratio)
    {
        if (Never.Any(start => path.StartsWithSegments(start)))
            return false;
        return Always.Any(start => path.StartsWithSegments(start)) || Random.Shared.NextDouble() < ratio;
    }

    private static SamplingResult Decide(bool keep) => new(keep ? SamplingDecision.RecordAndSample : SamplingDecision.Drop);
}
