using Casazen.Web.Platform.Telemetry;
using Xunit;

namespace Casazen.Tests.Unit.Platform.Telemetry;

public class TelemetryPeersTests
{
    [Theory]
    [InlineData("api.deepseek.com", "deepseek")]
    [InlineData("API.STRIPE.COM", "stripe")]
    [InlineData("stripe.com", "stripe")]
    [InlineData("browser.railway.internal", "railway-internal")]
    [InlineData("notstripe.com", TelemetryPeers.Other)]
    [InlineData("stripe.com.example.org", TelemetryPeers.Other)]
    [InlineData("portale-di-mario-rossi.it", TelemetryPeers.Other)]
    [InlineData("", TelemetryPeers.Other)]
    [InlineData(null, TelemetryPeers.Other)]
    public void Of_Host_GivesATechnicalName(string? host, string name) => Assert.Equal(name, TelemetryPeers.Of(host));
}
