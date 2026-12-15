using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;
using static Casazen.Core.Services.PlatformInvoiceSdiStatuses;

namespace Casazen.Tests.Unit.Services;

public sealed class PlatformInvoiceDraftTests
{
    private static readonly PlatformRecipient Buyer = new("TEST Buyer", "IT09876543217", "", "Via Test", "1",
        "00100", "Roma", "RM", "IT", "ABC1234", "");
    private static readonly PlatformDraftLine Subscription = new("Servizio CasaZen", 1, 100, 22, "");
    private static readonly DateOnly Day = new(2026, 12, 15);

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(2026, 12, 14, 23, 30, 0, TimeSpan.Zero);
    }

    private static AppDbContext Database() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase($"platform-drafts-{Guid.NewGuid()}").Options);

    private static PlatformInvoiceDraftService Service(AppDbContext db, IPlatformStripeHistory? history = null)
    {
        var config = new ConfigurationBuilder().Build();
        var clock = new Clock();
        var settings = new PlatformBillingSettingsService(db, Mock.Of<IHostEnvironment>(e => e.EnvironmentName == "Staging"),
            config, clock, null!, new TestFeatureFlags(FeatureFlags.StaffConsole, FeatureFlags.PlatformFiscalAutomation,
                FeatureFlags.SdiSubmission));
        return new(db, settings, new FatturaPaXmlBuilder(new(), NullLogger<FatturaPaXmlBuilder>.Instance),
            clock, history);
    }

    private static async Task<OrgEntity> SeedAsync(AppDbContext db, bool enabled = true, bool commission = false)
    {
        var org = new OrgEntity
        {
            Name = "TEST Buyer",
            Slug = "test-drafts",
            DisplayName = "TEST Buyer",
            BillingCountry = "IT",
            StripeCustomerId = "cus_test",
            OrgType = commission ? OrgType.Supplier : OrgType.Host,
        };
        db.Orgs.Add(org);
        var settings = new PlatformSettings(Guid.NewGuid(), "TEST CasaZen", "01234567897", "", "RF01",
            "Via Roma", "2", "00100", "Roma", "RM", "CZ", 50, 22, true, enabled, "external");
        db.PlatformBillingConfigurations.Add(new PlatformBillingConfiguration
        {
            Data = JsonSerializer.Serialize(settings),
            Version = settings.Version,
            Sandbox = true,
            UpdatedBy = "tester",
            LastCheck = "ok",
            OpenapiToken = "mock",
            UpdatedAt = DateTime.UtcNow,
            CheckedAt = DateTime.UtcNow,
        });
        await db.SaveChangesAsync();
        return org;
    }

    private static PlatformIssue Confirm(PlatformDraftView view) =>
        new(view.Draft.Id, view.Draft.Version, view.PreviewHash!, true);

    private static PlatformDraft Manual(Guid orgId) =>
        new(Guid.NewGuid(), Guid.Empty, orgId, null, Day, Buyer, [Subscription], 0, "", false);

    private static PlatformInvoice Paid(Guid orgId) => new()
    {
        OrgId = orgId,
        StripeInvoiceId = "in_test",
        StripeInvoiceNumber = "STRIPE-1",
        Currency = "eur",
        AmountExVat = 100,
        VatAmount = 22,
        TotalAmount = 122,
        VatRatePercent = 22,
        CustomerCountry = "IT",
        VatTreatment = PlatformInvoiceVatTreatments.Taxed,
        SdiStatus = ManualRequired,
    };

    [Fact]
    public async Task SaveAsync_LegacyPayment_KeepsStripeAmountsAndRequiresReconciliation()
    {
        await using var db = Database();
        var org = await SeedAsync(db);
        var bill = Paid(org.Id);
        db.PlatformInvoices.Add(bill);
        await db.SaveChangesAsync();
        var history = new Mock<IPlatformStripeHistory>();
        history.Setup(h => h.GetAsync(It.Is<PlatformInvoice>(b => b.Org.StripeCustomerId == "cus_test"), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new PlatformBuyer(Buyer.Name, Buyer.Vat, null, Buyer.Street, Buyer.Civic, Buyer.Postal,
                Buyer.City, Buyer.Province, Buyer.Country, Buyer.Code, null));
        var service = Service(db, history.Object);
        var initial = await service.GetAsync(bill.Id, null, null, default);
        Assert.Equal(Day, initial.Draft.Date);
        Assert.Equal(Buyer, initial.Draft.Recipient);
        Assert.True(initial.RequiresReconciliation);
        Assert.Contains("duplicate_check", initial.Errors);
        await Assert.ThrowsAsync<DomainRuleException>(() => service.SaveAsync(initial.Draft, "test", default));
        var draft = initial.Draft with { Reconciled = true };
        await Assert.ThrowsAsync<DomainConflictException>(() => service.SaveAsync(draft with { OrgId = Guid.NewGuid() }, "test", default));
        var mismatch = await service.SaveAsync(draft with { Lines = [Subscription with { UnitPrice = 120 }] }, "test", default);
        Assert.Contains("totals_mismatch", mismatch.Errors);
        Assert.Equal(122, (await db.PlatformInvoices.AsNoTracking().SingleAsync()).TotalAmount);
        await Assert.ThrowsAsync<DomainConflictException>(() => service.SaveAsync(draft, "test", default));
        var saved = await service.SaveAsync(mismatch.Draft with { Lines = draft.Lines }, "test", default);
        Assert.True(saved.CanIssue);
        Assert.Equal("STRIPE-1", saved.Origin);
        Assert.Null(saved.FiscalNumber);
        Assert.Equal(saved.PreviewHash, (await service.GetAsync(bill.Id, null, null, default)).PreviewHash);
        history.Verify(h => h.GetAsync(It.IsAny<PlatformInvoice>(), It.IsAny<CancellationToken>()), Times.Once);
        await service.IssueAsync(Confirm(saved), "test", default);
        var stored = await db.PlatformInvoices.SingleAsync();
        Assert.Equal("subscription", stored.AutomationKind);
        Assert.Equal("CZ/2026/000051", stored.FiscalNumber);
        Assert.Equal("STRIPE-1", stored.StripeInvoiceNumber);
        Assert.Equal(122m, stored.TotalAmount);
    }

    [Fact]
    public async Task SaveAsync_ManualIssuanceRecordedDuringReview_CannotConvertAnotherTime()
    {
        await using var db = Database();
        var org = await SeedAsync(db);
        var source = Paid(org.Id);
        db.PlatformInvoices.Add(source);
        await db.SaveChangesAsync();
        var service = Service(db);
        var before = await service.GetAsync(source.Id, null, null, default);
        var external = await db.PlatformInvoices.SingleAsync();
        external.SdiStatus = ManualIssued;
        external.SdiTransmissionId = "EXTERNAL-52";
        await db.SaveChangesAsync();
        var draft = before.Draft with { Recipient = Buyer, Reconciled = true };
        await Assert.ThrowsAsync<DomainConflictException>(() => service.SaveAsync(draft, "test", default));
        Assert.Null((await db.PlatformInvoices.SingleAsync()).DraftJson);
        Assert.Empty(db.PlatformInvoiceAttempts);
    }

    [Fact]
    public async Task PreviewAsync_InvalidFiscalFieldsAndExtremeQuantity_ReturnsProblemsWithoutAWrite()
    {
        await using var db = Database();
        var org = await SeedAsync(db);
        var service = Service(db);
        var malformed = Manual(org.Id) with
        {
            Date = Day.AddDays(1),
            Recipient = Buyer with { Vat = "IT00000000000", FiscalCode = "xx", Code = "bad", Pec = "bad", Postal = "x" },
            Lines = [Subscription with { Quantity = decimal.MaxValue, UnitPrice = decimal.MaxValue }],
            Stamp = 1,
        };
        var preview = await service.PreviewAsync(malformed, default);
        foreach (var code in new[] { "date_invalid", "buyer_vat", "buyer_fiscal_code", "recipient_code", "recipient_pec", "buyer_address", "lines_invalid", "stamp_invalid" })
            Assert.Contains(code, preview.Errors);
        var invalidXml = await service.PreviewAsync(Manual(org.Id) with { Lines = [Subscription with { Description = "Servizio €" }] }, default);
        Assert.Contains("xml_invalid", invalidXml.Errors);
        Assert.Null(invalidXml.PreviewHash);
        Assert.Empty(db.PlatformInvoices);
    }

    [Fact]
    public async Task IssueAsync_MultiRateDraft_FreezesNumberAndApprovedRevisionExactlyOnce()
    {
        await using var db = Database();
        var org = await SeedAsync(db);
        var service = Service(db);
        var draft = Manual(org.Id) with
        {
            Lines = [Subscription, new("Supporto", 2, 10.505m, 22, ""), new("Servizio", 1, 80, 0, "N4")],
            Stamp = 2,
        };
        var preview = await service.PreviewAsync(draft, default);
        Assert.False(preview.CanIssue);
        Assert.Empty(db.PlatformInvoices);
        var saved = await service.SaveAsync(draft, "staff", default);
        Assert.True(saved.CanIssue);
        Assert.True(saved.Sandbox);
        Assert.Equal(201.01m, saved.Net);
        Assert.Equal(26.62m, saved.Vat);
        Assert.Equal(229.63m, saved.Total);
        Assert.Contains("<Numero>BOZZA</Numero>", saved.PreviewXml);
        Assert.Empty(db.PlatformInvoiceAttempts);
        await Assert.ThrowsAsync<DomainRuleException>(() => service.IssueAsync(Confirm(saved) with { Confirm = false }, "test", default));
        await Assert.ThrowsAsync<DomainConflictException>(() => service.IssueAsync(Confirm(saved) with { PreviewHash = "changed" }, "test", default));
        var settings = await db.PlatformBillingConfigurations.SingleAsync();
        settings.Version = Guid.NewGuid();
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<DomainConflictException>(() => service.IssueAsync(Confirm(saved), "test", default));
        var verified = await service.GetAsync(saved.Draft.Id, null, null, default);
        await service.IssueAsync(Confirm(verified), "approver", default);
        await Assert.ThrowsAsync<DomainConflictException>(() => service.IssueAsync(Confirm(verified), "double", default));
        await Assert.ThrowsAsync<DomainConflictException>(() => service.SaveAsync(verified.Draft, "double", default));
        var bill = await db.PlatformInvoices.SingleAsync();
        Assert.Equal("approved", bill.DispatchState);
        Assert.Equal(Ready, bill.SdiStatus);
        Assert.True(bill.ApprovedSandbox);
        Assert.Equal("approver", bill.ApprovedBy);
        Assert.Equal(new[] { "saved", "approved" }, PlatformInvoiceHistory.Read(bill).Select(e => e.Action));
        var attempt = await db.PlatformInvoiceAttempts.SingleAsync();
        Assert.Equal(Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(attempt.Xml))), attempt.XmlHash);
        var xml = XDocument.Parse(attempt.Xml);
        Assert.Equal(2, xml.Descendants("DatiRiepilogo").Count());
        Assert.Equal(3, xml.Descendants("DettaglioLinee").Count());
        Assert.Equal("CZ/2026/000051", xml.Descendants("Numero").Single().Value);
        Assert.Equal("2.00", xml.Descendants("ImportoBollo").Single().Value);
    }

    [Fact]
    public async Task SaveAsync_ChannelDisabled_PreservesIncompleteWorkAndBlocksDispatch()
    {
        await using var db = Database();
        var org = await SeedAsync(db, enabled: false);
        var service = Service(db);
        var saved = await service.SaveAsync(Manual(org.Id) with { Lines = [], Recipient = Buyer with { Vat = "" } }, "test", default);
        Assert.Contains("buyer_incomplete", saved.Errors);
        Assert.Contains("lines_invalid", saved.Errors);
        var corrected = await service.SaveAsync(saved.Draft with { Lines = [Subscription], Recipient = Buyer }, "test", default);
        Assert.NotNull(corrected.PreviewXml);
        Assert.Contains("channel_unavailable", corrected.Errors);
        Assert.False(corrected.CanIssue);
        await Assert.ThrowsAsync<DomainConflictException>(() => service.IssueAsync(Confirm(corrected), "test", default));
        Assert.Null((await db.PlatformInvoices.SingleAsync()).FiscalNumber);
        Assert.Empty(db.PlatformInvoiceAttempts);
    }

    [Fact]
    public async Task SaveAsync_ZeroTaxStripe_RequiresNatureAndReviewWithoutChangingCollectedTotal()
    {
        await using var db = Database();
        var org = await SeedAsync(db);
        var bill = Paid(org.Id);
        bill.AutomationKind = "subscription";
        bill.SdiStatus = Queued;
        bill.RecipientSnapshot = JsonSerializer.Serialize(new PlatformBuyer(Buyer.Name, Buyer.Vat, null, Buyer.Street,
            Buyer.Civic, Buyer.Postal, Buyer.City, Buyer.Province, Buyer.Country, Buyer.Code, null));
        bill.VatRatePercent = 0;
        bill.VatAmount = 0;
        bill.TotalAmount = bill.AmountExVat;
        bill.VatTreatment = PlatformInvoiceVatTreatments.NotCollecting;
        bill.TaxReviewReason = PlatformInvoiceTaxReviewReasons.NotCollecting;
        db.PlatformInvoices.Add(bill);
        await db.SaveChangesAsync();
        var service = Service(db);
        var initial = await service.GetAsync(bill.Id, null, null, default);
        Assert.Contains("vat_nature", initial.Errors);
        Assert.Contains("tax_review", initial.Errors);
        Assert.False(initial.RequiresReconciliation);
        var saved = await service.SaveAsync(initial.Draft with
        {
            Stamp = 2,
            Lines = [new("Servizio", 1, 100, 0, "N2.2")],
            TaxReviewNote = "TEST reviewed by the accountant",
        }, "test", default);
        Assert.True(saved.CanIssue);
        Assert.Equal(100m, saved.Total);
        await service.IssueAsync(Confirm(saved), "test", default);
        var approved = await db.PlatformInvoices.SingleAsync();
        Assert.Null(approved.TaxReviewReason);
        Assert.Contains("TEST reviewed", approved.DraftJson);
    }

    [Theory]
    [InlineData(122, 100)]
    [InlineData(3, 2)]
    public async Task PreviewAsync_Commission_KeepsInclusiveVatAndBlocksChangedAmounts(int grossCents, int netCents)
    {
        await using var db = Database();
        var org = await SeedAsync(db, commission: true);
        var bill = new PlatformInvoice
        {
            OrgId = org.Id,
            Currency = "EUR",
            AutomationKind = "commission",
            CommissionAmount = grossCents / 100m,
            CommissionKey = "2026-10/test/EUR",
            SdiStatus = Queued,
        };
        db.PlatformInvoices.Add(bill);
        await db.SaveChangesAsync();
        var service = Service(db);
        var draft = (await service.GetAsync(bill.Id, null, null, default)).Draft;
        Assert.Equal(netCents / 100m, Assert.Single(draft.Lines).UnitPrice);
        var invalid = await service.PreviewAsync(draft with { Lines = [Subscription with { Quantity = 2 }] }, default);
        Assert.Contains("totals_mismatch", invalid.Errors);
        var saved = await service.SaveAsync(draft with { Recipient = Buyer }, "test", default);
        Assert.True(saved.CanIssue);
        await service.IssueAsync(Confirm(saved), "test", default);
        Assert.Equal(grossCents / 100m, (await db.PlatformInvoices.SingleAsync()).TotalAmount);
    }

    [Fact]
    public async Task IssueAsync_RejectedRevision_RequiresChangesAndPreservesNumber()
    {
        await using var db = Database();
        var org = await SeedAsync(db);
        var service = Service(db);
        var saved = await service.SaveAsync(Manual(org.Id), "test", default);
        await service.IssueAsync(Confirm(saved), "test", default);
        var bill = await db.PlatformInvoices.SingleAsync();
        var first = await db.PlatformInvoiceAttempts.SingleAsync();
        bill.SdiStatus = first.Status = Rejected;
        bill.SdiTransmissionId = first.TransmissionId = "rejected-1";
        bill.DispatchState = "rejected";
        bill.SdiError = "00311";
        await db.SaveChangesAsync();
        var initial = await service.GetAsync(bill.Id, null, null, default);
        Assert.Contains("unchanged_correction", initial.Errors);
        var corrected = await service.SaveAsync(initial.Draft with { Recipient = Buyer with { Code = "XYZ4321" } }, "staff-two", default);
        Assert.True(corrected.CanIssue);
        await service.IssueAsync(Confirm(corrected), "staff-two", default);
        var attempts = await db.PlatformInvoiceAttempts.OrderBy(a => a.Revision).ToListAsync();
        Assert.Equal(2, attempts.Count);
        Assert.Equal(Rejected, attempts[0].Status);
        Assert.Equal("staff-two", attempts[1].CorrectedBy);
        Assert.Contains("XYZ4321", attempts[1].Xml);
        Assert.DoesNotContain("XYZ4321", attempts[0].Xml);
        Assert.Contains("CZ/2026/000051", attempts[1].Xml);
        Assert.Null((await db.PlatformInvoices.SingleAsync()).SdiTransmissionId);
    }

    [Fact]
    public async Task SaveAsync_FailedXml_CorrectableOnlyAfterDefinitiveValidationError()
    {
        await using var db = Database();
        var org = await SeedAsync(db);
        var service = Service(db);
        var saved = await service.SaveAsync(Manual(org.Id), "test", default);
        await service.IssueAsync(Confirm(saved), "test", default);
        var bill = await db.PlatformInvoices.SingleAsync();
        var first = await db.PlatformInvoiceAttempts.SingleAsync();
        bill.SdiStatus = first.Status = Failed;
        bill.DispatchState = "uncertain";
        bill.SdiError = first.ErrorCode = "openapi_invalid_xml";
        await db.SaveChangesAsync();
        await Assert.ThrowsAsync<DomainConflictException>(() => service.GetAsync(bill.Id, null, null, default));
        bill = await db.PlatformInvoices.SingleAsync();
        bill.DispatchState = "failed";
        await db.SaveChangesAsync();
        var open = await service.GetAsync(bill.Id, null, null, default);
        Assert.Contains("unchanged_correction", open.Errors);
        var revision = await service.SaveAsync(open.Draft with { Recipient = Buyer with { Postal = "00101" } }, "staff", default);
        await service.IssueAsync(Confirm(revision), "staff", default);
        var second = await db.PlatformInvoiceAttempts.SingleAsync(attempt => attempt.Revision == 2);
        Assert.Equal(Ready, second.Status);
        Assert.Contains("00101", second.Xml);
        Assert.Contains("CZ/2026/000051", second.Xml);
    }

    [Fact]
    public async Task IssueAsync_Credit_RejectsRecipientChangeAndSecondOverCreditAtConfirmation()
    {
        await using var db = Database();
        var org = await SeedAsync(db);
        var service = Service(db);
        var invoice = await service.SaveAsync(Manual(org.Id), "test", default);
        await service.IssueAsync(Confirm(invoice), "test", default);
        var bill = await db.PlatformInvoices.SingleAsync();
        var first = await db.PlatformInvoiceAttempts.SingleAsync();
        bill.SdiStatus = first.Status = Delivered;
        bill.SdiTransmissionId = first.TransmissionId = "delivered-1";
        bill.DispatchState = "live";
        await db.SaveChangesAsync();
        var initial = (await service.GetAsync(null, bill.Id, null, default)).Draft;
        var invalid = await service.PreviewAsync(initial with { Recipient = Buyer with { Name = "Other" } }, default);
        Assert.Contains("credit_invalid", invalid.Errors);
        var credit1 = await service.SaveAsync(initial with { Lines = [Subscription with { UnitPrice = 80m }] }, "staff", default);
        var credit2 = await service.SaveAsync(initial with { Id = Guid.NewGuid() }, "staff", default);
        Assert.True(credit1.CanIssue);
        Assert.True(credit2.CanIssue);
        await service.IssueAsync(Confirm(credit1), "staff", default);
        await Assert.ThrowsAsync<DomainConflictException>(() => service.IssueAsync(Confirm(credit2), "staff", default));
        var file = await db.PlatformInvoiceAttempts.SingleAsync(a => a.InvoiceId == initial.Id);
        Assert.Contains("<TipoDocumento>TD04</TipoDocumento>", file.Xml);
        Assert.Contains("<IdDocumento>CZ/2026/000051</IdDocumento>", file.Xml);
        Assert.Contains("<Numero>CZ/2026/000052</Numero>", file.Xml);
        Assert.Contains("credit_invalid", (await service.GetAsync(credit2.Draft.Id, null, null, default)).Errors);
    }

    [PostgresFact]
    public async Task IssueAsync_TwoOperators_OnlyOneNumberAndAttempt()
    {
        await using var database = PostgresTestDatabase.CreateMigrated("czdraft");
        AppDbContext NewContext() => new(database.CreateOptions(), null, TestDataProtection.Shared);
        await using var setup = NewContext();
        var org = await SeedAsync(setup);
        var draft = await Service(setup).SaveAsync(Manual(org.Id), "staff", default);
        async Task<bool> IssueAsync(string actor)
        {
            await using var scoped = NewContext();
            try
            {
                await Service(scoped).IssueAsync(Confirm(draft), actor, default);
                return true;
            }
            catch (DomainConflictException)
            {
                return false;
            }
        }
        Assert.Single(await Task.WhenAll(IssueAsync("first"), IssueAsync("second")), ok => ok);
        Assert.Equal(1, await setup.PlatformInvoiceAttempts.CountAsync());
        Assert.Equal(51, await setup.PlatformInvoices.AsNoTracking().Select(i => i.FiscalSequence).SingleAsync());
    }
}
