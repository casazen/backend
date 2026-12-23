using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Stripe;
using Xunit;

namespace Casazen.Tests.Unit.Services;

/// <summary>
/// PL-13 (A1-08, SB-AC8): a paid SaaS invoice is recorded with the tax Stripe Tax computed, and its Italian e-invoice is
/// never reported as sent without a provider's answer or an admin's declaration.
/// </summary>
public class PlatformInvoiceServiceTests
{
    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase($"platform-invoices-{Guid.NewGuid()}")
        .Options);

    private readonly FakeStripeBillingService _stripe = new(new ConfigurationBuilder().Build());

    [Fact]
    public async Task Pilot_RecordsZeroPreviewWithoutIssuingOrGrantingPayment()
    {
        var org = await SeedOrgAsync();
        org.CommercialCatalog = CommercialCatalogs.Base31;
        org.SubscriptionId = "sub_pilot";
        var invoice = new Invoice
        {
            Id = "in_pilot",
            Currency = "eur",
            Status = "paid",
            CustomerId = org.StripeCustomerId,
            Subtotal = 4200,
            TotalDiscountAmounts = [new() { Amount = 4200 }],
            Parent = new InvoiceParent
            {
                SubscriptionDetails = new InvoiceParentSubscriptionDetails
                {
                    SubscriptionId = org.SubscriptionId,
                    Metadata = new() { ["orgId"] = org.Id.ToString(), [AgencyPilot.Marker] = AgencyPilot.CouponId },
                },
            },
        };
        Assert.True(AgencyPilot.Matches(invoice, org));
        var service = TestPlatformInvoices.Create(_db, _stripe);
        var bill = await service.RecordPaidInvoiceAsync(invoice, org);
        await _db.SaveChangesAsync();
        Assert.Equal(AgencyPilot.Preview, bill.SdiStatus);
        Assert.Equal(0m, bill.TotalAmount);
        Assert.NotNull(bill.RecipientSnapshot);
        Assert.NotNull(bill.SourceSnapshot);
        Assert.Null(bill.FiscalNumber);
        var register = new PlatformFiscalRegister(_db);
        var detail = await register.DetailAsync(bill.Id, null, default);
        Assert.Equal(42m, detail!.Invoice.PilotListAmount);
        Assert.Empty(detail.Movements);
        Assert.Null(await register.XmlAsync(bill.Id, org.Id, null, default));
        await service.SubmitToSdiAsync(bill.Id);
        Assert.Null(bill.SdiTransmissionId);
        invoice.CustomerId = "cus_other";
        Assert.False(AgencyPilot.Matches(invoice, org));
        invoice.Total = 4200;
        Assert.False(AgencyPilot.IsPreview(invoice));
        invoice.Total = 0;
        invoice.Parent.SubscriptionDetails.Metadata.Clear();
        Assert.False(AgencyPilot.IsPreview(invoice));
    }

    [Fact]
    public async Task RecordPaidInvoiceAsync_NoSdiProvider_MarksManualRequiredWithStripeTax()
    {
        var org = await SeedOrgAsync();
        _stripe.WithTaxRate(new StripeTaxRateSummary("txr_it", "IT", 22m, "Italy"));
        var service = TestPlatformInvoices.Create(_db, _stripe);

        var recorded = await service.RecordPaidInvoiceAsync(TaxedInvoice(org, "txr_it"), org);
        await _db.SaveChangesAsync();

        var stored = await _db.PlatformInvoices.AsNoTracking().SingleAsync(i => i.Id == recorded.Id);
        Assert.Equal(PlatformInvoiceSdiStatuses.ManualRequired, stored.SdiStatus);
        Assert.Null(stored.SdiTransmissionId);
        Assert.Equal(PlatformInvoiceVatTreatments.Taxed, stored.VatTreatment);
        Assert.Equal(17.38m, stored.VatAmount);
        Assert.Equal(96.38m, stored.TotalAmount);
        Assert.Equal(22m, stored.VatRatePercent);
        Assert.Equal("IT", stored.TaxCountry);
    }

    [Fact]
    public async Task RecordPaidInvoiceAsync_AutomationEnabled_QueuesThePaidSubscriptionWithItsBuyerSnapshot()
    {
        var org = await SeedOrgAsync();
        _stripe.WithTaxRate(new StripeTaxRateSummary("txr_it", "IT", 22m, "Italy"));
        var features = new Mock<Casazen.Core.Features.IFeatureFlags>();
        features.Setup(f => f.IsEnabled(Casazen.Core.Features.FeatureFlags.PlatformFiscalAutomation)).Returns(true);
        var provider = ConfiguredProvider(SdiSubmissionResult.Success("unexpected"));
        var service = new PlatformInvoiceService(_db, _stripe, provider.Object, Microsoft.Extensions.Logging.Abstractions.NullLogger<PlatformInvoiceService>.Instance, features.Object);
        var stripe = TaxedInvoice(org, "txr_it");
        var bill = await service.RecordPaidInvoiceAsync(stripe, org);
        await _db.SaveChangesAsync();
        await service.SubmitToSdiAsync(bill.Id);
        Assert.Equal("subscription", bill.AutomationKind);
        Assert.Equal(PlatformInvoiceSdiStatuses.Queued, bill.SdiStatus);
        Assert.Equal(stripe.Id, bill.StripeInvoiceId);
        Assert.Equal(96.38m, bill.TotalAmount);
        Assert.NotNull(bill.RecipientSnapshot);
        provider.Verify(p => p.SubmitAsync(It.IsAny<PlatformInvoice>(), It.IsAny<OrgEntity>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task RecordPaidInvoiceAsync_TaggedCheckoutInvoice_KeepsItsOrigin()
    {
        var org = await SeedOrgAsync();
        _stripe.WithTaxRate(new StripeTaxRateSummary("txr_it", "IT", 22m, "Italy"));
        var service = TestPlatformInvoices.Create(_db, _stripe);
        var topUp = TaxedInvoice(org, "txr_it");
        topUp.Metadata = Casazen.Core.Fiscal.PlatformInvoiceOrigins.Tag(Casazen.Core.Fiscal.PlatformInvoiceOrigins.AiCredit, org.Id);

        var recorded = await service.RecordPaidInvoiceAsync(topUp, org);
        var renewalInvoice = TaxedInvoice(org, "txr_it");
        renewalInvoice.Parent = new InvoiceParent { SubscriptionDetails = new InvoiceParentSubscriptionDetails { SubscriptionId = "sub_test" } };
        var renewal = await service.RecordPaidInvoiceAsync(renewalInvoice, org);
        var oneOff = await service.RecordPaidInvoiceAsync(TaxedInvoice(org, "txr_it"), org);

        Assert.Equal(Casazen.Core.Fiscal.PlatformInvoiceOrigins.AiCredit, recorded.Origin);
        Assert.Equal(Casazen.Core.Fiscal.PlatformInvoiceOrigins.Subscription, renewal.Origin);
        Assert.Equal(Casazen.Core.Fiscal.PlatformInvoiceOrigins.Charge, oneOff.Origin);
    }

    [Fact]
    public async Task ListAsync_Origin_MatchesRecordedOriginsAndOlderRowsByTheirKind()
    {
        var org = await SeedOrgAsync();
        PlatformInvoice Row(string? origin, string? kind) => new()
        {
            OrgId = org.Id,
            StripeInvoiceId = $"in_test_{Guid.NewGuid():N}",
            VatTreatment = PlatformInvoiceVatTreatments.Taxed,
            Origin = origin,
            AutomationKind = kind,
        };
        var topUp = Row(Casazen.Core.Fiscal.PlatformInvoiceOrigins.AiCredit, "subscription");
        var renewal = Row(Casazen.Core.Fiscal.PlatformInvoiceOrigins.Subscription, "subscription");
        var older = Row(null, null);
        var commission = Row(null, "commission");
        _db.PlatformInvoices.AddRange(topUp, renewal, older, commission);
        await _db.SaveChangesAsync();
        var service = TestPlatformInvoices.Create(_db, _stripe);

        async Task<Guid[]> IdsAsync(string origin) =>
            (await service.ListAsync(null, null, 1, 25, org.Id, null, default, origin)).Items.Select(i => i.Id).Order().ToArray();

        Assert.Equal(new[] { topUp.Id }, await IdsAsync(Casazen.Core.Fiscal.PlatformInvoiceOrigins.AiCredit));
        Assert.Equal(new[] { renewal.Id, older.Id }.Order().ToArray(), await IdsAsync(Casazen.Core.Fiscal.PlatformInvoiceOrigins.Subscription));
        Assert.Equal(new[] { commission.Id }, await IdsAsync(Casazen.Core.Fiscal.PlatformInvoiceOrigins.Commission));
    }

    [Fact]
    public async Task RecordPaidInvoiceAsync_ReverseCharge_ReadsVatIdVerificationFromStripe()
    {
        var org = await SeedOrgAsync();
        _stripe.WithCustomerTaxIds(org.StripeCustomerId!, new StripeCustomerTaxId("eu_vat", "DE123456789", "pending"));
        var service = TestPlatformInvoices.Create(_db, _stripe);
        var invoice = TaxedInvoice(org, taxRateId: null, taxAmount: 0, reason: "reverse_charge", country: "DE");

        var recorded = await service.RecordPaidInvoiceAsync(invoice, org);

        Assert.Equal(PlatformInvoiceVatTreatments.ReverseCharge, recorded.VatTreatment);
        Assert.Equal("pending", recorded.CustomerVatIdVerification);
        Assert.Equal(PlatformInvoiceTaxReviewReasons.ReverseChargeVatIdNotVerified, recorded.TaxReviewReason);
    }

    [Fact]
    public async Task RecordPaidInvoiceAsync_TaxRateUnknownOnStripe_Throws()
    {
        // A Stripe error must roll the webhook event back (Hangfire retries it), never record a guessed tax.
        var org = await SeedOrgAsync();
        var service = TestPlatformInvoices.Create(_db, _stripe);

        await Assert.ThrowsAsync<StripeException>(() => service.RecordPaidInvoiceAsync(TaxedInvoice(org, "txr_missing"), org));
    }

    [Fact]
    public async Task SubmitToSdiAsync_ConfiguredProviderAccepts_MarksSubmitted()
    {
        var org = await SeedOrgAsync();
        _stripe.WithTaxRate(new StripeTaxRateSummary("txr_it", "IT", 22m, "Italy"));
        var provider = ConfiguredProvider(SdiSubmissionResult.Success("SDI-0001"));
        var service = TestPlatformInvoices.Create(_db, _stripe, provider.Object);
        var recorded = await service.RecordPaidInvoiceAsync(TaxedInvoice(org, "txr_it"), org);
        await _db.SaveChangesAsync();
        Assert.Equal(PlatformInvoiceSdiStatuses.Pending, recorded.SdiStatus);

        await service.SubmitToSdiAsync(recorded.Id);

        var stored = await _db.PlatformInvoices.AsNoTracking().SingleAsync(i => i.Id == recorded.Id);
        Assert.Equal(PlatformInvoiceSdiStatuses.Submitted, stored.SdiStatus);
        Assert.Equal("SDI-0001", stored.SdiTransmissionId);
        provider.Verify(p => p.SubmitAsync(It.IsAny<PlatformInvoice>(), It.IsAny<OrgEntity>(), It.IsAny<CancellationToken>()), Times.Once);
    }

    [Fact]
    public async Task SubmitToSdiAsync_ProviderThrows_MarksFailedWithoutThrowing()
    {
        var org = await SeedOrgAsync();
        _stripe.WithTaxRate(new StripeTaxRateSummary("txr_it", "IT", 22m, "Italy"));
        var provider = new Mock<ISdiEInvoiceProvider>();
        provider.SetupGet(p => p.IsConfigured).Returns(true);
        provider.SetupGet(p => p.Name).Returns("fake");
        provider
            .Setup(p => p.SubmitAsync(It.IsAny<PlatformInvoice>(), It.IsAny<OrgEntity>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new HttpRequestException("timeout"));
        var service = TestPlatformInvoices.Create(_db, _stripe, provider.Object);
        var recorded = await service.RecordPaidInvoiceAsync(TaxedInvoice(org, "txr_it"), org);
        await _db.SaveChangesAsync();

        await service.SubmitToSdiAsync(recorded.Id);

        var stored = await _db.PlatformInvoices.AsNoTracking().SingleAsync(i => i.Id == recorded.Id);
        Assert.Equal(PlatformInvoiceSdiStatuses.Failed, stored.SdiStatus);
        Assert.Null(stored.SdiTransmissionId);
        Assert.Contains("HttpRequestException", stored.SdiError);
    }

    [Fact]
    public async Task MarkSdiIssuedManuallyAsync_ManualRequired_StoresReference()
    {
        var invoice = await SeedInvoiceAsync(PlatformInvoiceSdiStatuses.ManualRequired);
        var service = TestPlatformInvoices.Create(_db, _stripe);

        var updated = await service.MarkSdiIssuedManuallyAsync(invoice.Id, "  IT01234567890_00001.xml ");

        Assert.Equal(PlatformInvoiceSdiStatuses.ManualIssued, updated.SdiStatus);
        Assert.Equal("IT01234567890_00001.xml", updated.SdiTransmissionId);
        Assert.NotNull(updated.SdiStatusUpdatedAt);
    }

    [Theory]
    [InlineData(PlatformInvoiceSdiStatuses.Submitted)]
    [InlineData(PlatformInvoiceSdiStatuses.ManualIssued)]
    public async Task MarkSdiIssuedManuallyAsync_AlreadyIssued_ThrowsConflict(string status)
    {
        var invoice = await SeedInvoiceAsync(status);
        var service = TestPlatformInvoices.Create(_db, _stripe);

        var ex = await Assert.ThrowsAsync<DomainConflictException>(() => service.MarkSdiIssuedManuallyAsync(invoice.Id, "ref"));

        Assert.Equal(PlatformInvoiceService.SdiAlreadyIssuedCode, ex.Code);
    }

    [Theory]
    [InlineData("subscription")]
    [InlineData("commission")]
    public async Task StaffXml_AutomationOwnsFailedInvoice_NeverSentOrDeclaredManually(string kind)
    {
        var (invoice, service, provider) = await XmlInvoiceAsync();
        invoice.AutomationKind = kind;
        invoice.FiscalNumber = "CZ/2026/000100";
        invoice.SdiStatus = PlatformInvoiceSdiStatuses.Failed;
        if (kind == "commission")
            invoice.StripeInvoiceId = invoice.StripeInvoiceNumber = null;
        await _db.SaveChangesAsync();

        var page = await service.ListAsync(PlatformInvoiceSdiStatuses.Failed, null, 1, 25, invoice.OrgId, "cz/2026");
        Assert.Equal(invoice.Id, Assert.Single(page.Items).Id);
        await Assert.ThrowsAsync<DomainConflictException>(() => service.SubmitXmlAsync(invoice.Id, InvoiceXml()));
        await Assert.ThrowsAsync<DomainConflictException>(() => service.MarkSdiIssuedManuallyAsync(invoice.Id, "reference"));
        provider.Verify(p => p.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
        Assert.Equal(PlatformInvoiceSdiStatuses.Failed, (await _db.PlatformInvoices.AsNoTracking().SingleAsync()).SdiStatus);
    }

    [Fact]
    public async Task StaffXml_RetryReusesId_AndSuccessfulSubmissionClosesBothActions()
    {
        var (invoice, service, provider) = await XmlInvoiceAsync();
        Assert.Equal(PlatformInvoiceSdiStatuses.ManualRequired, invoice.SdiStatus);
        Assert.Equal("fake", service.SdiProviderName);
        await service.SubmitToSdiAsync(invoice.Id);
        provider.Verify(p => p.SubmitAsync(It.IsAny<PlatformInvoice>(), It.IsAny<OrgEntity>(), It.IsAny<CancellationToken>()), Times.Never);

        var xml = InvoiceXml();
        provider.SetupSequence(p => p.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(SdiSubmissionResult.Failure(SdiSubmissionErrors.ProviderError))
            .ReturnsAsync(SdiSubmissionResult.Success("12345"));
        var failure = await service.SubmitXmlAsync(invoice.Id, xml);
        Assert.Equal(PlatformInvoiceSdiStatuses.Failed, failure.SdiStatus);
        Assert.Equal(SdiSubmissionErrors.ProviderError, failure.SdiError);
        Assert.Null(failure.SdiTransmissionId);

        var accepted = await service.SubmitXmlAsync(invoice.Id, xml);
        Assert.Equal(PlatformInvoiceSdiStatuses.Submitted, accepted.SdiStatus);
        Assert.Equal("12345", accepted.SdiTransmissionId);
        Assert.Null(accepted.SdiError);
        await Assert.ThrowsAsync<DomainConflictException>(() => service.SubmitXmlAsync(invoice.Id, xml));
        await Assert.ThrowsAsync<DomainConflictException>(() => service.MarkSdiIssuedManuallyAsync(invoice.Id, "reference"));
        provider.Verify(p => p.SubmitDocumentAsync(It.Is<SdiDocumentSubmission>(d =>
            d.DocumentId == invoice.Id && d.OrgId == invoice.OrgId && d.IssuerFiscalId == "01234567897" && d.Xml == xml),
            It.IsAny<CancellationToken>()), Times.Exactly(2));
    }

    [Theory]
    [InlineData(SdiOutcomeKind.Rejected, "00404", "00404")]
    [InlineData(SdiOutcomeKind.Rejected, "private data", null)]
    [InlineData(SdiOutcomeKind.Delivered, "00404", null)]
    [InlineData(SdiOutcomeKind.Submitted, null, null)]
    public async Task StaffSdiStatus_UsesStoredReferenceWithoutChangingInvoiceOrExposingProviderText(
        SdiOutcomeKind outcome, string? incomingCode, string? publicCode)
    {
        var (invoice, service, provider) = await XmlInvoiceAsync();
        var conflict = await Assert.ThrowsAsync<DomainConflictException>(() => service.GetSdiStatusAsync(invoice.Id));
        Assert.Equal("platform_invoice_sdi_not_submitted", conflict.Code);
        provider.Verify(p => p.GetStatusAsync(It.IsAny<string>(), It.IsAny<CancellationToken>()), Times.Never);

        invoice.SdiStatus = PlatformInvoiceSdiStatuses.Submitted;
        invoice.SdiTransmissionId = "provider-123";
        await _db.SaveChangesAsync();
        provider.SetupSequence(p => p.GetStatusAsync("provider-123", It.IsAny<CancellationToken>()))
            .ReturnsAsync(new SdiStatusResult(outcome, incomingCode, "Never return provider text"))
            .ThrowsAsync(new HttpRequestException("timeout"));

        Assert.Equal(new SdiStatusResult(outcome, publicCode), await service.GetSdiStatusAsync(invoice.Id));
        Assert.Null(await service.GetSdiStatusAsync(invoice.Id));
        var stored = await _db.PlatformInvoices.AsNoTracking().SingleAsync();
        Assert.Equal(PlatformInvoiceSdiStatuses.Submitted, stored.SdiStatus);
        Assert.Equal("provider-123", stored.SdiTransmissionId);
        Assert.Null(stored.SdiError);
    }

    [Fact]
    public async Task StaffXml_RejectsTaxReviewManualIssueAndDisabledChannelBeforeCallingProvider()
    {
        var (invoice, service, provider) = await XmlInvoiceAsync();
        var disabled = TestPlatformInvoices.Create(_db, _stripe, provider.Object);
        Assert.Null(disabled.SdiProviderName);
        var unavailable = await Assert.ThrowsAsync<DomainConflictException>(() => disabled.SubmitXmlAsync(invoice.Id, InvoiceXml()));
        Assert.Equal("platform_invoice_sdi_unavailable", unavailable.Code);

        invoice.TaxReviewReason = PlatformInvoiceTaxReviewReasons.MultipleTaxRates;
        await _db.SaveChangesAsync();
        var review = await Assert.ThrowsAsync<DomainConflictException>(() => service.SubmitXmlAsync(invoice.Id, InvoiceXml()));
        Assert.Equal("platform_invoice_sdi_tax_review", review.Code);
        await service.MarkSdiIssuedManuallyAsync(invoice.Id, "issued");
        var issued = await Assert.ThrowsAsync<DomainConflictException>(() => service.SubmitXmlAsync(invoice.Id, InvoiceXml()));
        Assert.Equal(PlatformInvoiceService.SdiAlreadyIssuedCode, issued.Code);
        provider.Verify(p => p.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData("01234567897", "12345678901")]
    [InlineData("09876543217", "12345678901")]
    [InlineData("ABC1234", "XYZ1234")]
    [InlineData("CZ-0001", "CZ-0002")]
    [InlineData("EUR", "USD")]
    [InlineData("TD01", "TD04")]
    [InlineData("17.38", "17.39")]
    [InlineData("96.38", "96.39")]
    public async Task StaffXml_WrongInvoiceOrParty_NeverSent(string original, string replacement)
    {
        var (invoice, service, provider) = await XmlInvoiceAsync();
        var xml = InvoiceXml().Replace(original, replacement, StringComparison.Ordinal);
        var error = await Assert.ThrowsAsync<DomainRuleException>(() => service.SubmitXmlAsync(invoice.Id, xml));
        Assert.Equal("platform_invoice_sdi_xml_mismatch", error.Code);
        provider.Verify(p => p.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task StaffXml_RejectsMalformedSchemaInvalidBatchOversizeOrDtd()
    {
        var (invoice, service, provider) = await XmlInvoiceAsync();
        var xml = InvoiceXml();
        var body = xml[xml.IndexOf("<FatturaElettronicaBody>", StringComparison.Ordinal)..xml.IndexOf("</p:FatturaElettronica>", StringComparison.Ordinal)];
        string[] invalid =
        [
            "<broken", "<other/>", "<!DOCTYPE a><a/>", new string('A', 1_048_577),
            xml.Replace("TD01", "TD99", StringComparison.Ordinal),
            xml.Replace("</p:FatturaElettronica>", body + "</p:FatturaElettronica>", StringComparison.Ordinal),
        ];
        foreach (var text in invalid)
        {
            var error = await Assert.ThrowsAsync<DomainRuleException>(() => service.SubmitXmlAsync(invoice.Id, text));
            Assert.Equal("platform_invoice_sdi_xml_invalid", error.Code);
        }
        provider.Verify(p => p.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    private async Task<(PlatformInvoice Invoice, PlatformInvoiceService Service, Mock<ISdiEInvoiceProvider> Provider)> XmlInvoiceAsync()
    {
        var org = await SeedOrgAsync();
        org.VatId = "IT09876543217";
        org.BillingSdiRecipientCode = "ABC1234";
        _stripe.WithTaxRate(new StripeTaxRateSummary("txr_it", "IT", 22m, "Italy"));
        var provider = ConfiguredProvider(SdiSubmissionResult.Failure(SdiSubmissionErrors.NotSupported));
        provider.SetupGet(p => p.RequiresPlatformInvoiceXml).Returns(true);
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Billing:VatNumber"] = "IT01234567897",
            ["Features:SdiSubmission"] = "true",
        }).Build();
        var service = TestPlatformInvoices.Create(_db, _stripe, provider.Object, configuration);
        var invoice = await service.RecordPaidInvoiceAsync(TaxedInvoice(org, "txr_it"), org);
        await _db.SaveChangesAsync();
        return (invoice, service, provider);
    }

    private static string InvoiceXml()
    {
        var builder = new FatturaPaXmlBuilder(new FatturaPaSchemaProvider(), NullLogger<FatturaPaXmlBuilder>.Instance);
        var address = new FatturaPaAddress("Via Test", "1", "22100", "Como", "CO", "IT");
        var issuer = new FatturaPaId("IT", "01234567897");
        return builder.Build(new FatturaPaInput(
            issuer, "TEST1",
            new FatturaPaParty(issuer, null, "TEST CasaZen", null, null, address, "RF01"),
            new FatturaPaParty(new FatturaPaId("IT", "09876543217"), null, "TEST Customer", null, null, address),
            "ABC1234", null, "TD01", "CZ-0001", new DateOnly(2026, 11, 1), "EUR",
            [new FiscalDocumentLineAmounts(1, "CasaZen", 1, 79, 79, 22, null)],
            [new FiscalDocumentVatSummary(22, null, 79, 17.38m)],
            0, 96.38m, null));
    }

    private static Mock<ISdiEInvoiceProvider> ConfiguredProvider(SdiSubmissionResult result)
    {
        var provider = new Mock<ISdiEInvoiceProvider>();
        provider.SetupGet(p => p.IsConfigured).Returns(true);
        provider.SetupGet(p => p.Name).Returns("fake");
        provider
            .Setup(p => p.SubmitAsync(It.IsAny<PlatformInvoice>(), It.IsAny<OrgEntity>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(result);
        return provider;
    }

    private static Invoice TaxedInvoice(
        OrgEntity org,
        string? taxRateId,
        long taxAmount = 1738,
        string reason = "standard_rated",
        string country = "IT") => new()
        {
            Id = $"in_test_{Guid.NewGuid():N}",
            CustomerId = org.StripeCustomerId,
            CustomerAddress = new Address { Country = country },
            Currency = "eur",
            Number = "CZ-0001",
            TotalExcludingTax = 7900,
            Total = 7900 + taxAmount,
            AutomaticTax = new InvoiceAutomaticTax { Enabled = true, Status = "complete" },
            TotalTaxes =
        [
            new InvoiceTotalTax
            {
                Amount = taxAmount,
                TaxabilityReason = reason,
                TaxBehavior = "exclusive",
                Type = "tax_rate_details",
                TaxRateDetails = taxRateId is null ? null : new InvoiceTotalTaxTaxRateDetails { TaxRate = taxRateId },
            },
        ],
        };

    private async Task<OrgEntity> SeedOrgAsync()
    {
        var org = new OrgEntity
        {
            Name = "Tax Org",
            Slug = $"tax-{Guid.NewGuid():N}",
            DisplayName = "Tax Org",
            ContactEmail = "billing@example.com",
            StripeCustomerId = $"cus_test_{Guid.NewGuid():N}",
        };
        _db.Orgs.Add(org);
        await _db.SaveChangesAsync();
        return org;
    }

    private async Task<PlatformInvoice> SeedInvoiceAsync(string sdiStatus)
    {
        var org = await SeedOrgAsync();
        var invoice = new PlatformInvoice
        {
            OrgId = org.Id,
            StripeInvoiceId = $"in_test_{Guid.NewGuid():N}",
            VatTreatment = PlatformInvoiceVatTreatments.Taxed,
            SdiStatus = sdiStatus,
            SdiTransmissionId = sdiStatus == PlatformInvoiceSdiStatuses.ManualRequired ? null : "existing",
        };
        _db.PlatformInvoices.Add(invoice);
        await _db.SaveChangesAsync();
        _db.ChangeTracker.Clear();
        return invoice;
    }
}
