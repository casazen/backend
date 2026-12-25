using System.Diagnostics;
using Casazen.Infrastructure.Agents.Services.Observability;
using Casazen.Web.Platform.Telemetry;
using OpenTelemetry.Trace;
using Xunit;

namespace Casazen.Tests.Unit.Platform.Telemetry;

public class TelemetrySamplerTests
{
    private const int Many = 4_000;

    [Fact]
    public void ShouldSample_RunOfAnAgent_IsAlwaysKept() => Assert.All(Decide(0, AgentTelemetry.Run, ActivityKind.Internal), Assert.True);

    [Fact]
    public void ShouldSample_OtherWork_IsKeptInPart()
    {
        var kept = Decide(0.05, "GET external", ActivityKind.Client).Count(keep => keep);

        Assert.InRange(kept, Many * 0.02, Many * 0.08);
    }

    [Theory]
    [InlineData(ActivityTraceFlags.Recorded, true)]
    [InlineData(ActivityTraceFlags.None, false)]
    public void ShouldSample_InsideSomething_FollowsIt(ActivityTraceFlags parent, bool kept) =>
        Assert.Equal(kept, IsKept(new TelemetrySampler(0.05), "GET external", ActivityKind.Client, new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), parent)));

    [Fact]
    public void ShouldSample_CallerFromOutsideThatDoesNotWantIt_IsNotFollowed() =>
        Assert.True(IsKept(
            new TelemetrySampler(0), AgentTelemetry.Turn, ActivityKind.Internal, new ActivityContext(ActivityTraceId.CreateRandom(), ActivitySpanId.CreateRandom(), ActivityTraceFlags.None, isRemote: true)));

    [Theory]
    [InlineData("/api/health/live", 1, false)]
    [InlineData("/hubs/notifications", 1, false)]
    [InlineData("/api/agents/requests", 0, true)]
    [InlineData("/api/admin/agents/health", 0, true)]
    [InlineData("/api/properties", 0, false)]
    [InlineData("/api/properties", 1, true)]
    public void Keeps_ByAddress(string path, double ratio, bool kept) => Assert.Equal(kept, TelemetrySampler.Keeps(path, ratio));

    private static IEnumerable<bool> Decide(double ratio, string name, ActivityKind kind)
    {
        var sampler = new TelemetrySampler(ratio);
        return Enumerable.Range(0, Many).Select(_ => IsKept(sampler, name, kind, default));
    }

    private static bool IsKept(TelemetrySampler sampler, string name, ActivityKind kind, ActivityContext parent) =>
        sampler.ShouldSample(new SamplingParameters(parent, ActivityTraceId.CreateRandom(), name, kind)).Decision == SamplingDecision.RecordAndSample;
}
