using System.Diagnostics.Metrics;
using System.Reflection;
using Casazen.Infrastructure.Agents.Services.Observability;
using Casazen.Web.Platform.Telemetry;
using OpenTelemetry.Metrics;
using Xunit;

namespace Casazen.Tests.Unit.Platform.Telemetry;

public class TelemetryMetricViewsTests
{
    // The free plan of the destination keeps 10,000 series for test and production together, two instances included during a release.
    private const int SeriesOfThePlan = 10_000;

    [Fact]
    public void MaxSeries_AllMeasuresAtTheirCeiling_StayInThePlan() => Assert.InRange(TelemetryMetricViews.MaxSeries, 1, SeriesOfThePlan / 2);

    [Fact]
    public void Labels_SayNothingOfWhoOrWhich()
    {
        string[] never = [AgentTelemetryNames.Org, AgentTelemetryNames.Run, AgentTelemetryNames.Flow, AgentTelemetryNames.FlowVersion, AgentTelemetryNames.StepNumber];

        Assert.Empty(TelemetryMetricViews.Labels.Intersect(never));
        Assert.DoesNotContain(TelemetryMetricViews.Labels, label => label.EndsWith(".id", StringComparison.Ordinal));
    }

    [Fact]
    public void Of_EveryMeasureOfTheEngine_HasACeiling()
    {
        using var meter = new Meter("test");
        var names = typeof(AgentMetrics).GetFields(BindingFlags.Public | BindingFlags.Static).Where(field => field.IsLiteral).Select(field => (string)field.GetRawConstantValue()!).ToList();

        Assert.NotEmpty(names);
        Assert.All(names, name => Assert.InRange(TelemetryMetricViews.Of(meter.CreateCounter<long>(name)).CardinalityLimit ?? 0, 1, 1_000));
    }

    [Fact]
    public void Of_MeasureNobodyListed_IsDropped()
    {
        using var meter = new Meter("test");

        Assert.Same(MetricStreamConfiguration.Drop, TelemetryMetricViews.Of(meter.CreateCounter<long>("casazen.agents.by_customer")));
    }
}
