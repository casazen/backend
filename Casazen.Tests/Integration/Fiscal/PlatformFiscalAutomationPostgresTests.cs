using Casazen.Core.Entities;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Features;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration;

public class PlatformFiscalAutomationPostgresTests
{
    [PostgresFact]
    public async Task PaidInvoice_RetriedAndCorrected_OnlyTheIssuedRevisionIsVisibleToItsCustomer()
    {
        await using var database = PostgresTestDatabase.CreateMigrated("czfiscal");
        await using var db = new AppDbContext(database.CreateOptions(), tenantContext: null, TestDataProtection.Shared);
        var seller = AddOrg(db, "seller");
        var buyer = AddOrg(db, "buyer");
        var bill = new PlatformInvoice
        {
            OrgId = buyer.Id,
            AutomationKind = "subscription",
            StripeInvoiceId = "in_test_demo",
            AmountExVat = 100m,
            TotalAmount = 122m,
            VatAmount = 22m,
            VatRatePercent = 22m,
            Currency = "EUR",
            VatTreatment = PlatformInvoiceVatTreatments.Taxed,
            SdiStatus = PlatformInvoiceSdiStatuses.Queued,
        };
        db.PlatformInvoices.Add(bill);
        await db.SaveChangesAsync();
        var config = Config(seller.Id);
        var provider = new Mock<ISdiEInvoiceProvider>();
        var keys = new List<Guid>();
        provider.SetupGet(p => p.IsConfigured).Returns(true);
        provider.Setup(p => p.SubmitDocumentAsync(It.IsAny<SdiDocumentSubmission>(), It.IsAny<CancellationToken>()))
            .Returns((SdiDocumentSubmission file, CancellationToken _) =>
            {
                keys.Add(file.DocumentId);
                return Task.FromResult(keys.Count == 1 ? SdiSubmissionResult.Failure(SdiSubmissionErrors.ProviderError)
                    : SdiSubmissionResult.Success(keys.Count == 2 ? "tx-1" : "tx-2"));
            });
        var flow = new PlatformFiscalAutomation(db, config, new FatturaPaXmlBuilder(new(), NullLogger<FatturaPaXmlBuilder>.Instance),
            provider.Object, new ConfigurationFeatureFlags(config), TimeProvider.System);
        var register = new PlatformFiscalRegister(db);
        await flow.ProcessAsync(bill.Id, default);
        Assert.Equal(PlatformInvoiceSdiStatuses.Ready, bill.SdiStatus);
        var number = bill.FiscalNumber;
        await flow.DispatchAsync(bill.Id, default);
        Assert.Equal(PlatformInvoiceSdiStatuses.Ready, bill.SdiStatus);
        await flow.DispatchAsync(bill.Id, default);
        Assert.Equal(keys[0], keys[1]);
        Assert.Equal(PlatformInvoiceSdiStatuses.Submitted, bill.SdiStatus);
        Assert.True(await flow.NotifyAsync(new("tx-1", new(SdiOutcomeKind.Rejected, "00311")), default));
        Assert.Empty((await register.ListAsync(buyer.Id, null, null, 1, default)).Items);
        Assert.True(await flow.StaffActionAsync(bill.Id, "staff-one", "claim", null, default));
        Assert.False(await flow.StaffActionAsync(bill.Id, "staff-two", "correct", "ABC1234", default));
        Assert.True(await flow.StaffActionAsync(bill.Id, "staff-one", "correct", "ABC1234", default));
        Assert.True(await flow.NotifyAsync(new("tx-1", new(SdiOutcomeKind.Delivered)), default));
        Assert.Equal(PlatformInvoiceSdiStatuses.Ready, bill.SdiStatus);
        await flow.DispatchAsync(bill.Id, default);
        Assert.NotEqual(keys[1], keys[2]);
        Assert.True(await flow.NotifyAsync(new("tx-2", new(SdiOutcomeKind.Delivered)), default));
        provider.SetupGet(p => p.IsPreservationConfigured).Returns(true);
        provider.Setup(p => p.PreserveAsync(It.Is<SdiDocumentSubmission>(s => s.DocumentId == keys[2]), "tx-2", It.IsAny<CancellationToken>()))
            .ReturnsAsync("verified-receipt");
        Assert.True(await flow.PreserveAsync(bill.Id, default));
        Assert.False(await flow.PreserveAsync(bill.Id, default));
        Assert.Equal("verified-receipt", bill.SdiPreservationReceipt);
        Assert.NotNull(bill.SdiPreservedAt);
        provider.Verify(p => p.PreserveAsync(It.IsAny<SdiDocumentSubmission>(), "tx-2", It.IsAny<CancellationToken>()), Times.Once);
        Assert.Equal(number, bill.FiscalNumber);
        Assert.Equal(number, Assert.Single((await register.ListAsync(buyer.Id, null, null, 1, default)).Items).Number);
        Assert.Null(await register.XmlAsync(bill.Id, seller.Id, null, default));
        Assert.Null(await register.XmlAsync(bill.Id, buyer.Id, 1, default));
        Assert.Contains("ABC1234", (await register.XmlAsync(bill.Id, buyer.Id, null, default))!.Content);
        Assert.Equal(new[] { "rejected", "delivered" }, (await register.DetailAsync(bill.Id, "staff-one", default))!.Attempts.Select(a => a.Status));
    }

    [PostgresFact]
    public async Task CloseMonth_Twice_NetsRefundsAndKeepsOneInvoicePerSupplierAndCurrency()
    {
        await using var database = PostgresTestDatabase.CreateMigrated("czcomm");
        await using var db = new AppDbContext(database.CreateOptions(), tenantContext: null, TestDataProtection.Shared);
        var supplier = AddOrg(db, "supplier");
        supplier.OrgType = Core.Entities.Enums.OrgType.Supplier;
        db.SupplierProfiles.Add(new SupplierProfile
        {
            OrgId = supplier.Id,
            Email = "supplier@example.com",
            LegalName = "TEST Supplier",
            VatNumber = "01234567897",
        });
        await db.SaveChangesAsync();
        var month = new DateOnly(2025, 10, 1);
        CommissionExportRow Row(string kind, long fee) => new(kind, month, Guid.NewGuid(), Guid.NewGuid(), supplier.Id, "TEST", null,
            null, null, "eur", fee * 10, 10m, fee, fee * 9);
        var host = AddOrg(db, "host");
        var guarantee = Row(CommissionExportRowType.Retained, 2000) with { Guaranteed = true, PayerOrgId = host.Id };
        var payments = new Mock<ISupplierPaymentAdminService>();
        payments.Setup(p => p.ExportCommissionsAsync(2025, 10, It.IsAny<CancellationToken>()))
            .ReturnsAsync(new CommissionExport(2025, 10, null, [Row("payment", 1500), Row("refund", -400), guarantee]));
        var seller = AddOrg(db, "seller");
        await db.SaveChangesAsync();
        var config = Config(seller.Id);
        var close = new PlatformCommissionClosing(db, payments.Object, TimeProvider.System, config, new ConfigurationFeatureFlags(config));
        Assert.Equal(2, await close.CloseAsync(month, default));
        Assert.Equal(0, await close.CloseAsync(month, default));
        var hostInvoice = await db.PlatformInvoices.SingleAsync(i => i.OrgId == host.Id);
        Assert.Equal(20m, hostInvoice.CommissionAmount);
        var bill = await db.PlatformInvoices.SingleAsync(i => i.OrgId == supplier.Id);
        Assert.Null(bill.StripeInvoiceId);
        Assert.Equal(11m, bill.CommissionAmount);
        var detail = await new PlatformFiscalRegister(db).DetailAsync(bill.Id, null, default);
        Assert.Equal(2, detail!.Movements.Count);
        var flow = new PlatformFiscalAutomation(db, config, Mock.Of<IFatturaPaXmlBuilder>(), Mock.Of<ISdiEInvoiceProvider>(), new ConfigurationFeatureFlags(config), TimeProvider.System);
        await flow.ProcessAsync(bill.Id, default);
        await flow.ProcessAsync(hostInvoice.Id, default);
        Assert.Equal("commission_tax_review", hostInvoice.SdiError);
        Assert.Equal("commission_tax_review", bill.SdiError);
        Assert.Null(bill.FiscalNumber);
    }

    private static IConfiguration Config(Guid seller) => new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
    {
        ["PlatformBilling:IssuerOrgId"] = seller.ToString(),
        [$"Features:{FeatureFlags.PlatformFiscalAutomation}"] = "true",
    }).Build();

    private static OrgEntity AddOrg(AppDbContext db, string key)
    {
        var org = new OrgEntity { Name = "TEST " + key, DisplayName = "TEST " + key, Slug = "test-" + key, BillingCountry = "IT", PartitaIvaNumber = "01234567890" };
        db.Orgs.Add(org);
        db.OrgFiscalIssuerProfiles.Add(new OrgFiscalIssuerProfile
        {
            OrgId = org.Id,
            LegalName = org.Name,
            AddressStreet = "Via Test",
            AddressCivic = "1",
            City = "Roma",
            PostalCode = "00100",
            Province = "RM",
            CountryCode = "IT",
            FatturaPaRegimeCode = "RF01",
        });
        return org;
    }
}
