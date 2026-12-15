using System.Security.Claims;
using System.Text.Json;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Tests.Unit.Services;
using Casazen.Web.Controllers;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Controllers;

public class SupplierCustomerBillingControllerTests
{
    [Fact]
    public async Task Correction_RequiresOwnRejectedInvoice_ChangesOnlyItsRecipient()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        await s.EnablePaymentsAsync();
        var supplier = await s.EnableBookingAsync();
        var (held, token) = await s.HoldAsync(supplier: supplier);
        var hold = Assert.Single(await s.HoldsAsync());
        await s.Kit.Booking.ApplyHoldAuthorizationAsync(s.CardBlocked(hold));
        await s.Kit.Booking.ConfirmEmailAsync(supplier, held.Id, token);
        var request = Assert.Single(await s.ShowcaseRequestsAsync());
        var payment = await s.Db.ServiceRequestPayments.SingleAsync();
        var document = new SellerDocument { Id = payment.Id, Status = "rejected", GrantedAt = s.Clock.GetUtcNow().UtcDateTime };
        var accepted = new SellerDocument { Id = Guid.NewGuid(), Status = "accepted" };
        payment.BillingJson = JsonSerializer.Serialize(new ServiceBilling { Documents = [document, accepted] });
        await s.Db.SaveChangesAsync();
        s.Db.ChangeTracker.Clear();

        var resolver = new Mock<ISupplierOrgContextResolver>();
        var delegation = new Mock<IFiscalDelegationService>();
        var grant = new FiscalDelegationState(false, true, document.GrantedAt, null);
        delegation.Setup(d => d.GetAsync(supplier.OrgId, default)).ReturnsAsync(() => grant);
        var controller = new SupplierCustomerBillingController(s.Db, resolver.Object, delegation.Object)
        {
            ControllerContext = new ControllerContext
            {
                HttpContext = new DefaultHttpContext
                {
                    User = new ClaimsPrincipal(new ClaimsIdentity(new[] { new Claim("sub", "supplier") }, "test")),
                },
            },
        };
        var correction = new SupplierCustomerBillingController.Correction(document.Id, "Anna Rossi", "anna@example.test",
            new("AB1234", "12 Pump Lane", "London", "SW1A 2AA", null, "GB"));

        resolver.Setup(x => x.GetLinkedSupplierOrgIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync(Guid.NewGuid());
        Assert.IsType<NotFoundResult>(await controller.Correct(request.Id, correction, default));
        resolver.Setup(x => x.GetLinkedSupplierOrgIdAsync(It.IsAny<CancellationToken>())).ReturnsAsync(supplier.OrgId);
        Assert.IsType<ConflictResult>(await controller.Correct(request.Id, correction with { DocumentId = accepted.Id }, default));
        Assert.IsType<UnprocessableEntityResult>(await controller.Correct(request.Id, correction with { Billing = null }, default));
        Assert.IsType<ForbidResult>(await controller.Correct(request.Id, correction, default));
        grant = grant with { AddonActive = true };
        Assert.IsType<NoContentResult>(await controller.Correct(request.Id, correction, default));
        Assert.Equal("AB1234", Assert.Single(await s.ShowcaseRequestsAsync()).CustomerBilling?.FiscalCode);
        Assert.Equal(ShowcaseScenario.CustomerEmail, Assert.Single(await s.CustomersAsync()).Email);
    }
}
