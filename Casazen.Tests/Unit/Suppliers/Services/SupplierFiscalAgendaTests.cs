using System.Text;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Web.Controllers;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class SupplierFiscalAgendaTests
{
    [Theory]
    [InlineData("supplier_business")]
    [InlineData("supplier_pro")]
    public async Task ScheduleAndReport_RestrictToTheSupplier_AndNeverRemindAfterPayment(string plan)
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        s.Flags.Set(FeatureFlags.SupplierOnlinePayments, true);
        var request = await s.SeedAsync(ServiceRequestStatus.Completato, r =>
        {
            r.PaymentMode = ServiceRequestPaymentMode.Online;
            r.FinalAmountCents = 10000;
        });
        var seller = await s.Db.Orgs.SingleAsync(o => o.Id == s.SupplierOrgId);
        seller.OrgType = OrgType.Supplier;
        seller.CommercialPaidAddonsJson = JsonSerializer.Serialize(new[] { plan });
        seller.CommercialPaymentConfirmed = true;
        seller.SubscriptionStatus = SubscriptionStatus.Active;
        var now = s.Clock.GetUtcNow().UtcDateTime;
        var payment = new ServiceRequestPayment
        {
            ServiceRequestId = request.Id,
            SupplierOrgId = seller.Id,
            PayerOrgId = s.HostOrgId,
            AmountCents = 11000,
            RequestedAt = now.AddDays(-7),
            LastSentAt = now.AddDays(-7),
            SentCount = 1,
            CreatedAt = now.AddDays(-7),
        };
        s.Db.ServiceRequestPayments.Add(payment);
        await s.Db.SaveChangesAsync();
        var context = new Mock<ISupplierOrgContextResolver>();
        context.Setup(x => x.GetLinkedSupplierOrgIdAsync(default)).ReturnsAsync(seller.Id);
        var requests = new Mock<IServiceRequestService>(MockBehavior.Strict);
        requests.Setup(x => x.RequestPaymentAsync(request.Id, seller.Id, default)).ReturnsAsync(payment);
        var controller = new SupplierFiscalAgendaController(s.Db, context.Object, requests.Object,
            Microsoft.Extensions.Options.Options.Create(new SupplierPaymentsOptions()), s.Flags, s.Clock);
        var schedule = Assert.IsType<SupplierFiscalAgendaController.Schedule>(
            Assert.IsType<OkObjectResult>(await controller.Deadlines(2026, 10, default)).Value);
        var due = Assert.Single(schedule.Items);
        Assert.True(due.Overdue);
        Assert.True(due.CanRemind);
        Assert.IsType<NotFoundResult>(await controller.Remind(Guid.NewGuid(), default));
        Assert.IsType<AcceptedResult>(await controller.Remind(due.Id, default));
        payment.Status = ServicePaymentStatus.Held;
        payment.CapturedAt = now;
        payment.BillingJson = JsonSerializer.Serialize(new ServiceBilling
        {
            Documents =
            [
                new SellerDocument { Number = "=1+1", AmountCents = 11000, VatCents = 1984, IssuedAt = now },
                new SellerDocument { Number = "NC1", Kind = "credit", AmountCents = 2100, VatCents = 379, IssuedAt = now },
                new SellerDocument { Number = "later", IssuedAt = now.AddMonths(1) },
            ],
        });
        await s.Db.SaveChangesAsync();
        Assert.IsType<ConflictObjectResult>(await controller.Remind(due.Id, default));
        requests.Verify(x => x.RequestPaymentAsync(request.Id, seller.Id, default), Times.Once);
        var report = Assert.IsType<FileContentResult>(await controller.Report(2026, 10, default));
        var csv = Encoding.UTF8.GetString(report.FileContents);
        Assert.Contains("'=1+1", csv);
        Assert.Contains("110,00;19,84", csv);
        Assert.Contains("-21,00;-3,79", csv);
        Assert.DoesNotContain("later", csv);

        seller.CommercialPaidAddonsJson = """["supplier_smart"]""";
        await s.Db.SaveChangesAsync();
        Assert.IsType<ForbidResult>(await controller.Report(2026, 10, default));
        Assert.IsType<ForbidResult>(await controller.Deadlines(2026, 10, default));
        Assert.IsType<ForbidResult>(await controller.Remind(due.Id, default));
    }
}
