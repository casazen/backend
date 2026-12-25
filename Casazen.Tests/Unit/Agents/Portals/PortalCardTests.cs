using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Agents.Portals;
using Casazen.Infrastructure.Agents.Services.Portals;
using Casazen.Tests.Integration.Agents.Portals;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Portals;

public class PortalCardTests
{
    private static readonly PortalCard Good = new FakePortalCards().Cards.Single();

    [Fact]
    public void ShippedCards_AreValidAndNotOfferedUntilTried()
    {
        var catalog = Catalog(new PortalOptions(), new EmbeddedPortalCards());

        Assert.NotEmpty(catalog.Cards);
        Assert.NotEmpty(catalog.SpidProviders);
        Assert.All(catalog.Cards, card =>
        {
            // The first real card only reads, and nobody has tried it with a real account.
            Assert.Equal(PortalCardStatus.ToVerify, card.Status);
            Assert.All(card.Operations, operation => Assert.Equal(PortalOperationKind.Read, operation.Kind));
            Assert.False(catalog.IsUsable(card));
            Assert.DoesNotContain(card.Hosts, host => host.EndsWith(".test", StringComparison.Ordinal));
        });
        Assert.All(catalog.SpidProviders, provider => Assert.False(catalog.IsUsable(provider)));
        Assert.All(Catalog(new PortalOptions { AllowUnverified = true }, new EmbeddedPortalCards()).Cards, card => Assert.NotNull(card));
    }

    [Fact]
    public void Card_OfTheMadeUpSite_IsValid()
    {
        Assert.Empty(PortalCardValidator.Check(Good));
        Assert.Empty(PortalCardValidator.Check(new FakePortalCards().SpidProviders.Single()));
    }

    public static TheoryData<string, PortalCard> Broken => new()
    {
        { "a secret on another site", Good with { SecretHosts = ["altro.test"] } },
        { "a page outside the sites", Good with { Login = Good.Login with { Url = "https://altro.test/" } } },
        { "a real site without a certificate", Good with { Hosts = ["example.com"], SecretHosts = ["example.com"], Login = Good.Login with { Url = "http://example.com/" } } },
        { "an address instead of a name", Good with { Hosts = ["127.0.0.1", FakePortal.Host] } },
        { "no way to know who is in", Good with { Login = Good.Login with { SignedIn = [] } } },
        { "no way to see a refusal", Good with { Login = Good.Login with { Rejected = [] } } },
        { "a code without its page", Good with { Login = Good.Login with { Code = null } } },
        { "an automatic access with nothing to go back to", Good with { Access = [PortalAccessKind.SpidAutomatic] } },
        { "a filing without a proof", With(FakePortalCards.Submit, operation => operation with { Proof = null }) },
        { "a filing that sends twice", With(FakePortalCards.Submit, operation => operation with { Steps = [.. operation.Steps, operation.Steps[^1]] }) },
        { "a reading that sends", With(FakePortalCards.Read, operation => operation with { Steps = [.. operation.Steps, operation.Steps[0] with { Final = true }] }) },
        { "a reading that says yes to a box", With(FakePortalCards.Read, operation => operation with { Steps = [operation.Steps[0] with { AcceptDialog = true }, .. operation.Steps] }) },
        { "a secret outside the access", With(FakePortalCards.Read, operation => operation with { Steps = [new PortalStep { Do = PortalStepAction.Fill, About = "x", Target = operation.Steps[0].Target, Secret = PortalSecret.Password }, .. operation.Steps] }) },
        { "a value nobody gives", With(FakePortalCards.Submit, operation => operation with { Inputs = new Dictionary<string, PortalInput>() }) },
        { "a program to download", With(FakePortalCards.File, operation => operation with { Steps = [operation.Steps[0], operation.Steps[1] with { FileTypes = ["exe"] }] }) },
        { "the same operation twice", Good with { Operations = [.. Good.Operations, Good.Operations[0]] } },
    };

    [Theory]
    [MemberData(nameof(Broken), DisableDiscoveryEnumeration = true)]
    public void Card_WithAHole_IsRefusedAtTheStart(string what, PortalCard card)
    {
        Assert.True(PortalCardValidator.Check(card).Count > 0, what);
        Assert.Throws<InvalidOperationException>(() => new PortalCatalog([new One(card)], Mock.Of<IOptionsMonitor<PortalOptions>>()));
    }

    private static PortalCard With(string key, Func<PortalOperation, PortalOperation> change) =>
        Good with { Operations = [.. Good.Operations.Select(operation => operation.Key == key ? change(operation) : operation)] };

    private static PortalCatalog Catalog(PortalOptions options, EmbeddedPortalCards source) =>
        new([source], Mock.Of<IOptionsMonitor<PortalOptions>>(monitor => monitor.CurrentValue == options));

    private sealed class One(PortalCard card) : Core.Agents.Contracts.IPortalCardSource
    {
        public IEnumerable<PortalCard> Cards => [card];

        public IEnumerable<SpidProviderCard> SpidProviders => [];
    }
}
