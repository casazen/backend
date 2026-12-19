using Casazen.Core.Fiscal;
using Xunit;

namespace Casazen.Tests.Unit.Fiscal;

public class PlatformInvoiceOriginsTests
{
    [Theory]
    [InlineData(PlatformInvoiceOrigins.AiCredit, null, false, PlatformInvoiceOrigins.AiCredit)]
    [InlineData(PlatformInvoiceOrigins.Concordato, null, false, PlatformInvoiceOrigins.Concordato)]
    [InlineData(null, PlatformInvoiceOrigins.SdiModule, true, PlatformInvoiceOrigins.SdiModule)]
    [InlineData(null, null, true, PlatformInvoiceOrigins.Subscription)]
    [InlineData(null, null, false, PlatformInvoiceOrigins.Charge)]
    [InlineData("unknown", "spoofed", true, PlatformInvoiceOrigins.Subscription)]
    [InlineData(PlatformInvoiceOrigins.Commission, null, false, PlatformInvoiceOrigins.Charge)]
    public void FromStripe_TrustsOnlyCheckoutTags(string? invoiceTag, string? subscriptionTag, bool hasSubscription, string expected) =>
        Assert.Equal(expected, PlatformInvoiceOrigins.FromStripe(invoiceTag, subscriptionTag, hasSubscription));

    [Theory]
    [InlineData(PlatformInvoiceOrigins.LeaseRegistration, "subscription", PlatformInvoiceOrigins.LeaseRegistration)]
    [InlineData(null, PlatformInvoiceOrigins.Commission, PlatformInvoiceOrigins.Commission)]
    [InlineData(null, null, PlatformInvoiceOrigins.Subscription)]
    public void Of_PrefersTheRecordedOriginOverTheAutomationKind(string? origin, string? kind, string expected) =>
        Assert.Equal(expected, PlatformInvoiceOrigins.Of(origin, kind));

    [Fact]
    public void InvoiceLine_NamesEveryStripeCharge()
    {
        Assert.Equal("Abbonamento CasaZen", PlatformInvoiceOrigins.InvoiceLine(null));
        Assert.Equal("Ricarica AI CasaZen", PlatformInvoiceOrigins.InvoiceLine(PlatformInvoiceOrigins.AiCredit));
        Assert.Equal("Servizio registrazione contratto di locazione CasaZen",
            PlatformInvoiceOrigins.InvoiceLine(PlatformInvoiceOrigins.LeaseRegistration));
        string[] charges = [PlatformInvoiceOrigins.AiCredit, PlatformInvoiceOrigins.SdiCredit, PlatformInvoiceOrigins.SdiModule,
            PlatformInvoiceOrigins.Concordato, PlatformInvoiceOrigins.LeaseRegistration, PlatformInvoiceOrigins.Charge];
        var lines = charges.Select(PlatformInvoiceOrigins.InvoiceLine).ToList();
        Assert.Equal(charges.Length, lines.Distinct().Count());
        Assert.DoesNotContain("Abbonamento CasaZen", lines);
    }

    [Fact]
    public void Tag_CarriesTheOriginAndTheOrg()
    {
        var org = Guid.NewGuid();
        var tag = PlatformInvoiceOrigins.Tag(PlatformInvoiceOrigins.SdiCredit, org);
        Assert.Equal(PlatformInvoiceOrigins.SdiCredit, tag[PlatformInvoiceOrigins.MetadataKey]);
        Assert.Equal(org.ToString(), tag["orgId"]);
    }
}
