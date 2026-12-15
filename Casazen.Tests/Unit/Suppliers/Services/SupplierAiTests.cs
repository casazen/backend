using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Services;
using Casazen.Web.Controllers;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class SupplierAiTests
{
    [Fact]
    public async Task Draft_IsScopedToLinkedSupplier_AndNeverChangesTheRequest()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>()
            .UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var supplier = new OrgEntity
        {
            Name = "Supplier",
            OrgType = OrgType.Supplier,
            IsActive = true,
            CommercialPaymentConfirmed = true,
            CommercialPaidAddonsJson = """["supplier_smart","supplier_ai"]""",
            SubscriptionStatus = SubscriptionStatus.Active,
            StripeCustomerId = "cus_supplier"
        };
        var job = new ServiceRequest { SupplierOrgId = supplier.Id, Category = "transfer", Notes = "secret" };
        var foreign = new ServiceRequest { SupplierOrgId = Guid.NewGuid(), Category = "foreign" };
        var listing = new SupplierServiceListing { OrgId = foreign.SupplierOrgId, Name = "foreign" };
        db.Orgs.Add(supplier);
        db.ServiceRequests.AddRange(job, foreign);
        db.SupplierServiceListings.Add(listing);
        await db.SaveChangesAsync();
        var suppliers = new Mock<ISupplierOrgContextResolver>();
        suppliers.Setup(s => s.GetLinkedSupplierOrgIdAsync(default)).ReturnsAsync(supplier.Id);
        var ai = new Mock<IAiProvider>(MockBehavior.Strict);
        var billing = new Mock<IStripeBillingService>(MockBehavior.Strict);
        var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Billing:AiCredit:TopUpPriceId"] = "price_credit"
        }).Build();
        var catalog = new SupplierServiceCatalogService(db, Mock.Of<IFileStorage>(), Mock.Of<IImageStorageService>(),
            Microsoft.Extensions.Logging.Abstractions.NullLogger<SupplierServiceCatalogService>.Instance);
        var links = new PublicSiteLinks(Options.Create(new PublicSiteOptions { PublicSiteBaseUrl = "https://example.com" }));
        var controller = new SupplierAiController(suppliers.Object, catalog, db, Mock.Of<IOrgAiCredit>(), ai.Object,
            billing.Object, links, config);
        var input = new SupplierAiController.DraftInput("quote", "100 EUR", "it");
        Assert.IsType<NotFoundResult>(await controller.Draft(input with { RequestId = foreign.Id }, default));
        Assert.IsType<NotFoundResult>(await controller.Draft(input with { ServiceId = listing.Id }, default));
        Assert.IsType<BadRequestResult>(await controller.Draft(input with { Task = "send" }, default));
        var setup = ai.Setup(a => a.GenerateAsync(It.Is<AiRequest>(q => q.Prompt.Contains("transfer") && !q.Prompt.Contains("secret")),
            AiModelTier.Standard, It.IsAny<string>(), default));
        setup.ReturnsAsync(() =>
        {
            Assert.Equal(supplier.Id, AiCreditScope.Current);
            return new AiGenerationResult("Bozza", 10, 5, AiModelTier.Standard, false);
        });
        input = input with { RequestId = job.Id };
        Assert.IsType<OkObjectResult>(await controller.Draft(input, default));
        Assert.Null(AiCreditScope.Current);
        setup.ThrowsAsync(new AiCreditExhaustedException());
        Assert.IsType<UnprocessableEntityObjectResult>(await controller.Draft(input, default));
        setup.ThrowsAsync(new HttpRequestException());
        Assert.Equal(503, Assert.IsType<ObjectResult>(await controller.Draft(input, default)).StatusCode);
        Assert.False(db.ChangeTracker.HasChanges());

        billing.Setup(b => b.CreateAiCreditTopUpCheckoutAsync(It.Is<OrgEntity>(o => o.Id == supplier.Id),
            "price_credit", 1_000_000, "https://example.com/app/supplier/ai?checkout=success",
            "https://example.com/app/supplier/ai?checkout=cancel", default)).ReturnsAsync("https://checkout.stripe.com/example");
        Assert.IsType<OkObjectResult>(await controller.TopUp(default));
        supplier.CommercialPaidAddonsJson = """["supplier_smart"]""";
        await db.SaveChangesAsync();
        Assert.IsType<NotFoundResult>(await controller.Draft(input, default));
        Assert.IsType<NotFoundResult>(await controller.Balance(default));
        Assert.IsType<NotFoundResult>(await controller.TopUp(default));

        // The pre-existing showcase editor cannot generate AI text after cancellation either.
        var plans = new SupplierPlanService(db, config, billing.Object, Mock.Of<IBillingEntryGate>(), links);
        var showcase = new SupplierShowcaseContentController(Mock.Of<ISupplierShowcaseContentService>(),
            Mock.Of<ISupplierService>(), suppliers.Object, Mock.Of<ISupplierKpiService>(),
            new Mock<IShowcaseTextSuggestionService>(MockBehavior.Strict).Object, links);
        var flags = Mock.Of<IFeatureFlags>(f => f.IsEnabled(FeatureFlags.AiTokenCredit));
        var blocked = await showcase.SuggestTexts(new(), plans, flags, Mock.Of<IOrgAiCredit>(), default);
        Assert.IsType<NotFoundResult>(blocked.Result);
    }

    [Fact]
    public void CheckoutChecksOneTimePriceAndPackSize()
    {
        var price = new Stripe.Price { Active = true, BillingScheme = "per_unit", Currency = "eur", TaxBehavior = "exclusive", Type = "one_time", UnitAmount = 300 };
        Assert.True(StripeBillingService.IsSupplierAiTopUp(price, 1_000_000));
        Assert.False(StripeBillingService.IsSupplierAiTopUp(price, 2_000_000));
        price.UnitAmount = 350;
        Assert.False(StripeBillingService.IsSupplierAiTopUp(price, 1_000_000));
    }
}
