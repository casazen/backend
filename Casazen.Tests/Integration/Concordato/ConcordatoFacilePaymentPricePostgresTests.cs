using Casazen.Core.Concordato.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.External;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Stripe;
using Xunit;

namespace Casazen.Tests.Integration;

public class ConcordatoFacilePaymentPricePostgresTests
{
    [PostgresTheory]
    [InlineData(11900, 11900L, "eur", ConcordatoFacilePurchaseStatus.Completed)]
    [InlineData(12900, 12900L, "eur", ConcordatoFacilePurchaseStatus.Completed)]
    [InlineData(12900, 11900L, "eur", ConcordatoFacilePurchaseStatus.Pending)]
    [InlineData(11900, 11900L, "chf", ConcordatoFacilePurchaseStatus.Pending)]
    public async Task PaymentIntentSucceeded_GrantsAccessOnlyForThePriceRecordedAtCheckout(
        int recordedCents, long paidCents, string paidCurrency, ConcordatoFacilePurchaseStatus expected)
    {
        await using var database = PostgresTestDatabase.CreateMigrated("cfprice");
        var purchase = await SeedPurchaseAsync(database, recordedCents);

        await using (var db = database.CreateContext())
        {
            var offerPrice = new Mock<IConcordatoFacileOfferPrice>();
            offerPrice.Setup(p => p.GetAsync(It.IsAny<CancellationToken>()))
                .ReturnsAsync(new ConcordatoFacileOfferPrice(paidCents, paidCurrency, "inclusive"));
            var handler = new ConcordatoFacilePaymentHandler(
                db, NullLogger<ConcordatoFacilePaymentHandler>.Instance, offerPrice: offerPrice.Object);

            await handler.HandlePaymentIntentSucceededAsync(new PaymentIntent
            {
                Id = $"pi_cf_price_{Guid.NewGuid():N}",
                Amount = paidCents,
                Currency = paidCurrency,
                Created = DateTime.UtcNow,
                Metadata = new Dictionary<string, string>
                {
                    ["orgId"] = purchase.OrgId.ToString(),
                    ["leaseId"] = purchase.LeaseContractId.ToString(),
                },
            });
        }

        await using var check = database.CreateContext();
        var saved = await check.ConcordatoFacilePurchases.AsNoTracking().SingleAsync();
        Assert.Equal(expected, saved.Status);
        Assert.Equal(recordedCents, saved.AmountCents);
    }

    private static async Task<ConcordatoFacilePurchase> SeedPurchaseAsync(PostgresTestDatabase database, int amountCents)
    {
        var orgId = Guid.NewGuid();
        var propertyId = Guid.NewGuid();
        var leaseId = Guid.NewGuid();
        var purchase = new ConcordatoFacilePurchase
        {
            Id = Guid.NewGuid(),
            OrgId = orgId,
            LeaseContractId = leaseId,
            StripeCheckoutSessionId = $"cs_test_{Guid.NewGuid():N}",
            AmountCents = amountCents,
            Currency = "eur",
            Status = ConcordatoFacilePurchaseStatus.Pending,
            CreatedAt = DateTime.UtcNow,
        };

        await using var db = database.CreateContext();
        db.Orgs.Add(new OrgEntity { Id = orgId, Name = "CfPriceOrg", Slug = $"cf-price-{orgId:N}", CreatedAt = DateTime.UtcNow });
        db.Properties.Add(new Property
        {
            Id = propertyId,
            OrgId = orgId,
            Name = "CfPriceProperty",
            City = "Monza",
            Address = "Via Roma 1",
            OwnerId = "auth0|owner_cf_price",
        });
        db.LeaseContracts.Add(new LeaseContract { Id = leaseId, OrgId = orgId, PropertyId = propertyId, CreatedAt = DateTime.UtcNow });
        db.ConcordatoFacilePurchases.Add(purchase);
        await db.SaveChangesAsync();
        return purchase;
    }
}
