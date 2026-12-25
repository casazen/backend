using Casazen.Core.Agents.Options;
using Casazen.Infrastructure.Agents.Services.Portals;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Portals;

public class PortalCodeChannelsTests
{
    private const string Old = "la-chiave-di-prima";
    private const string New = "la-chiave-di-adesso";

    [Fact]
    public void Address_GivenBeforeTheKeyChanged_StillReachesItsConnection()
    {
        var id = Guid.NewGuid();
        var known = Channels(Old).AddressOf(id)!;
        var now = Channels(New, Old);

        Assert.NotEqual(known, now.AddressOf(id));
        Assert.Equal(id, now.ConnectionOf(known));
        Assert.Equal(id, now.ConnectionOf(now.AddressOf(id)));
        // Once the old key is forgotten, so are its addresses.
        Assert.Null(Channels(New).ConnectionOf(known));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData(Old)]
    public void Address_WithASealNobodyMade_ReachesNothing(string? previous)
    {
        var known = Channels("un-altra-chiave").AddressOf(Guid.NewGuid())!;

        Assert.Null(Channels(New, previous).ConnectionOf(known));
        Assert.Null(Channels(New, previous).ConnectionOf(known.Replace("@", "0@", StringComparison.Ordinal)));
    }

    private static PortalCodeChannels Channels(string key, string? previous = null)
    {
        var options = new PortalOptions
        {
            SecretKey = key,
            PreviousSecretKey = previous,
            Mailbox = new PortalMailboxOptions { Domain = "codici.example.com", WebhookSecret = "prova", ApiKey = "prova" },
        };
        return new PortalCodeChannels(Mock.Of<IOptionsMonitor<PortalOptions>>(monitor => monitor.CurrentValue == options));
    }
}
