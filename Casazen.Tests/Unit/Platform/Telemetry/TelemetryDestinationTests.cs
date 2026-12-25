using Casazen.Web.Platform.Telemetry;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using OpenTelemetry.Logs;
using OpenTelemetry.Metrics;
using OpenTelemetry.Trace;
using Xunit;

namespace Casazen.Tests.Unit.Platform.Telemetry;

public class TelemetryDestinationTests
{
    private const string Address = "https://otlp.example/otlp";

    [Fact]
    public void From_NothingConfigured_SendsNothing() => Assert.False(Of().Any);

    [Fact]
    public void From_OneAddress_SendsTheThreeSignals() => Assert.Equal(new TelemetryDestination(true, true, true), Of(("OTEL_EXPORTER_OTLP_ENDPOINT", Address)));

    [Fact]
    public void From_AddressOfOneSignal_SendsOnlyThat() => Assert.Equal(new TelemetryDestination(true, false, false), Of(("OTEL_EXPORTER_OTLP_TRACES_ENDPOINT", Address)));

    [Fact]
    public void From_SignalTurnedOff_LeavesTheOthers() =>
        Assert.Equal(new TelemetryDestination(true, false, true), Of(("OTEL_EXPORTER_OTLP_ENDPOINT", Address), ("OTEL_METRICS_EXPORTER", "none")));

    [Theory]
    [InlineData("true")]
    [InlineData("TRUE")]
    public void From_GeneralSwitch_TurnsEverythingOff(string off) => Assert.False(Of(("OTEL_EXPORTER_OTLP_ENDPOINT", Address), ("OTEL_SDK_DISABLED", off)).Any);

    [Theory]
    [InlineData("")]
    [InlineData("otlp.example")]
    [InlineData("file:///tmp/x")]
    public void From_WrongAddress_SendsNothing(string address) => Assert.False(Of(("OTEL_EXPORTER_OTLP_ENDPOINT", address)).Any);

    [Fact]
    public async Task AddCasazenTelemetry_NoDestination_RegistersNoProvider()
    {
        var builder = WebApplication.CreateSlimBuilder();

        builder.AddCasazenTelemetry();

        await using var app = builder.Build();
        Assert.Null(app.Services.GetService<TracerProvider>());
        Assert.Null(app.Services.GetService<MeterProvider>());
        Assert.Null(app.Services.GetService<LoggerProvider>());
        Assert.DoesNotContain(builder.Services, service => service.ServiceType.FullName!.StartsWith("OpenTelemetry", StringComparison.Ordinal));
    }

    private static TelemetryDestination Of(params (string Key, string Value)[] settings) =>
        TelemetryDestination.From(new ConfigurationBuilder().AddInMemoryCollection(settings.ToDictionary(setting => setting.Key, setting => (string?)setting.Value)).Build());
}
