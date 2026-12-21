using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Fiscal;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Features;
using Casazen.Infrastructure.Services;
using Casazen.Web.Controllers;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class PlatformSupplierInvoiceTests
{
    [Fact]
    public async Task DualRole_OnlyLinkedSupplierCanReadItsFinalCommissionXml_AndChangeItsAddress()
    {
        var host = new OrgEntity { Name = "Host" };
        var supplier = new OrgEntity { Name = "Supplier", OrgType = OrgType.Supplier };
        var other = new OrgEntity { Name = "Other", OrgType = OrgType.Supplier };
        var tenant = Mock.Of<ITenantContext>(t => t.FilterEnabled && t.OrgId == host.Id);
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options, tenant);
        db.Orgs.AddRange(host, supplier, other);
        PlatformInvoice Bill(Guid org, string kind, string status = "delivered")
        {
            var bill = new PlatformInvoice
            {
                OrgId = org,
                SdiStatus = status,
                AutomationKind = kind,
                CommissionKey = kind == "commission" ? $"2026-10/{org:N}/EUR" : null,
                SdiError = "internal",
            };
            db.PlatformInvoices.Add(bill);
            db.PlatformInvoiceAttempts.Add(new PlatformInvoiceAttempt
            {
                OrgId = org,
                InvoiceId = bill.Id,
                Revision = 1,
                Status = status,
                InputJson = "{}",
                Xml = "<invoice />",
            });
            return bill;
        }

        var subscription = Bill(host.Id, "subscription");
        var own = Bill(supplier.Id, "commission");
        var foreign = Bill(other.Id, "commission");
        var rejected = Bill(supplier.Id, "commission", "rejected");
        await db.SaveChangesAsync();
        var resolver = new Mock<ISupplierOrgContextResolver>();
        resolver.Setup(x => x.GetLinkedSupplierOrgIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync(supplier.Id);
        var register = new PlatformFiscalRegister(db);
        var controller = new SupplierCommissionInvoicesController(resolver.Object, register, db);
        var response = Assert.IsType<OkObjectResult>(await controller.List());
        var row = Assert.Single(Assert.IsType<PlatformFiscalPage>(response.Value).Items);
        Assert.Equal(own.Id, row.Id);
        Assert.Equal("2026-10", row.Origin);
        Assert.Null(row.Problem);
        Assert.IsType<FileContentResult>(await controller.Xml(own.Id, default));
        foreach (var id in new[] { subscription.Id, foreign.Id, rejected.Id })
            Assert.IsType<NotFoundResult>(await controller.Xml(id, default));
        Assert.Null(await register.XmlAsync(own.Id, host.Id, null, default));
        Assert.Equal(subscription.Id, Assert.Single((await register.ListAsync(host.Id, null, null, 1, default)).Items).Id);
        Assert.IsType<NoContentResult>(await controller.SaveAddress(new("Via Test", "5", "00100", "Roma", "RM", "IT", "ABC1234", null, null), default));
        Assert.Equal("ABC1234", supplier.BillingSdiRecipientCode);
        Assert.Null(host.BillingSdiRecipientCode);
        Assert.Null(other.BillingSdiRecipientCode);
        resolver.Setup(x => x.GetLinkedSupplierOrgIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync((Guid?)null);
        Assert.IsType<NotFoundResult>(await controller.List());
        Assert.IsType<NotFoundResult>(await controller.Xml(own.Id, default));
        resolver.Verify(x => x.GetOrProvisionSupplierOrgIdAsync(It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Closing_OnlyReleasedPlatformShare_AfterRefund_WithoutTheHostShareOrOpenDisputes(bool sandboxMode)
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var supplier = Guid.NewGuid();
        var month = new DateOnly(2025, 11, 1);
        var released = new DateTime(2025, 11, 15, 12, 0, 0, DateTimeKind.Utc);
        GuestSupplierOrder Order() => new()
        {
            SupplierOrgId = supplier,
            ServiceName = "Test",
            SupplierName = "Test",
            StripeReleasedAt = released,
            StripeLive = !sandboxMode,
            StripeSandbox = sandboxMode,
            StripePaymentIntentId = "pi_" + Guid.NewGuid(),
            SupplierPriceCents = 9000,
            CommissionCents = 1000,
            State = GuestSupplierOrderState.Released,
        };
        var market = Order();
        market.RefundCents = 2000;
        var host = Order();
        host.HostOrigin = true;
        var blocked = Order();
        blocked.SupplierOrgId = Guid.NewGuid();
        blocked.BankDisputeStatus = "open";
        var opposite = Order();
        opposite.StripeLive = sandboxMode;
        opposite.StripeSandbox = !sandboxMode;
        var simulated = Order();
        simulated.StripeLive = simulated.StripeSandbox = false;
        var inconsistent = Order();
        inconsistent.StripeLive = inconsistent.StripeSandbox = true;
        var held = Order();
        held.StripeReleasedAt = null;
        db.GuestSupplierOrders.AddRange(market, host, blocked, opposite, held, simulated, inconsistent);
        await db.SaveChangesAsync();
        var payments = new Mock<ISupplierPaymentAdminService>();
        payments.Setup(p => p.ExportCommissionsAsync(2025, 11, It.IsAny<CancellationToken>())).ReturnsAsync(new CommissionExport(2025, 11, null, []));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Features:{FeatureFlags.PlatformFiscalAutomation}"] = "true",
        }).Build();
        var environment = new Mock<Microsoft.Extensions.Hosting.IHostEnvironment>();
        environment.SetupGet(e => e.EnvironmentName).Returns(sandboxMode ? "Development" : "Production");
        var close = new PlatformCommissionClosing(db, payments.Object, TimeProvider.System, config, new ConfigurationFeatureFlags(config), environment.Object);
        Assert.Equal(1, await close.CloseAsync(month, default));
        var invoice = await db.PlatformInvoices.SingleAsync();
        Assert.Equal(supplier, invoice.OrgId);
        Assert.Equal(8m, invoice.CommissionAmount);
        Assert.Contains(market.Id.ToString(), invoice.SourceSnapshot);
        Assert.DoesNotContain(host.Id.ToString(), invoice.SourceSnapshot);
        Assert.DoesNotContain(opposite.Id.ToString(), invoice.SourceSnapshot);
        Assert.DoesNotContain(simulated.Id.ToString(), invoice.SourceSnapshot);
        Assert.DoesNotContain(inconsistent.Id.ToString(), invoice.SourceSnapshot);
        Assert.Equal(0, await close.CloseAsync(month, default));
    }

    [Fact]
    public async Task Closing_InvoicesTheGuaranteeToThePayer_AndTheOtherCommissionsToTheSupplier()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var supplier = Guid.NewGuid();
        var host = Guid.NewGuid();
        var month = new DateOnly(2025, 11, 1);
        var guaranteed = new ServiceRequestPayment { SupplierOrgId = supplier, PayerOrgId = host, Guaranteed = true, CommissionAddedToPrice = true };
        var older = new ServiceRequestPayment { SupplierOrgId = supplier, PayerOrgId = host };
        db.ServiceRequestPayments.AddRange(guaranteed, older);
        await db.SaveChangesAsync();
        CommissionExportRow Row(string type, ServiceRequestPayment payment, long commission) => new(type, month.AddDays(9), payment.Id, Guid.NewGuid(),
            supplier, "Test", null, host, "Test", "eur", commission * 10, 10m, commission, commission * 9);
        var payments = new Mock<ISupplierPaymentAdminService>();
        payments.Setup(p => p.ExportCommissionsAsync(2025, 11, It.IsAny<CancellationToken>())).ReturnsAsync(new CommissionExport(2025, 11, null,
        [
            Row(CommissionExportRowType.Retained, guaranteed, 2000),
            Row(CommissionExportRowType.Refund, guaranteed, -500),
            Row(CommissionExportRowType.Payment, older, 700),
        ]));
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Features:{FeatureFlags.PlatformFiscalAutomation}"] = "true",
        }).Build();
        var close = new PlatformCommissionClosing(db, payments.Object, TimeProvider.System, config, new ConfigurationFeatureFlags(config));

        Assert.Equal(2, await close.CloseAsync(month, default));

        var invoices = await db.PlatformInvoices.ToListAsync();
        var guarantee = Assert.Single(invoices, x => x.OrgId == host);
        Assert.Equal(15m, guarantee.CommissionAmount);
        Assert.Equal(PlatformCommissionKeys.For(month, host, "EUR", true), guarantee.CommissionKey);
        Assert.Equal("Garanzia CasaZen 2025-11", PlatformCommissionKeys.InvoiceLine(guarantee.CommissionKey));
        var commission = Assert.Single(invoices, x => x.OrgId == supplier);
        Assert.Equal(7m, commission.CommissionAmount);
        Assert.Equal($"2025-11/{supplier:N}/EUR", commission.CommissionKey);
        Assert.Equal("Commissioni CasaZen 2025-11", PlatformCommissionKeys.InvoiceLine(commission.CommissionKey));
        Assert.Equal(0, await close.CloseAsync(month, default));
    }
}
