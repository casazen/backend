using Casazen.Core.Entities.Enums;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Stripe;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public class SupplierPlanTests
{
    [Theory]
    [InlineData("Smart", false, 690, 0)]
    [InlineData("Smart", true, 1590, 0)]
    [InlineData("Business", false, 1290, 20)]
    [InlineData("Business", true, 2190, 20)]
    [InlineData("Pro", false, 1890, 50)]
    [InlineData("Pro", true, 2790, 50)]
    public void ConfirmedPriceControlsFeaturesAndQuota(string plan, bool ai, int cents, int limit)
    {
        var org = new OrgEntity
        {
            IsActive = true,
            OrgType = OrgType.Supplier,
            SubscriptionStatus = SubscriptionStatus.Active,
            StripeCustomerId = "cus_a",
            SubscriptionId = "sub_a"
        };
        var settings = new ConfigurationBuilder().AddInMemoryCollection().Build();
        settings["Billing:SupplierPlans:" + plan + (ai ? "Ai" : "")] = "price_plan";
        var item = new SubscriptionItem
        {
            Quantity = 1,
            Price = new Price
            {
                Id = "price_plan",
                Active = true,
                Currency = "eur",
                BillingScheme = "per_unit",
                TaxBehavior = "exclusive",
                UnitAmountDecimal = cents,
                Recurring = new() { Interval = "month", IntervalCount = 1, UsageType = "licensed" }
            }
        };
        var sub = new Subscription
        {
            Id = "sub_a",
            CustomerId = "cus_a",
            Metadata = new() { ["orgId"] = org.Id.ToString(), ["supplierOffer"] = "supplier-v1" },
            Items = new() { Data = [item] }
        };
        Assert.Equal(SupplierPlans.Free, SupplierPlans.For(org));
        Assert.True(SupplierPlanService.Apply(org, sub, settings));
        var rights = SupplierPlans.For(org);
        Assert.Equal(plan, rights.Plan);
        Assert.True(rights.Smart);
        Assert.Equal(ai, rights.Ai);
        Assert.Equal(limit, rights.SdiLimit);
        Assert.Equal(cents, rights.MonthlyCents);
        org.SubscriptionStatus = SubscriptionStatus.Canceled;
        Assert.Equal(SupplierPlans.Free, SupplierPlans.For(org));
        org.SubscriptionStatus = SubscriptionStatus.Active;
        sub.CustomerId = "cus_b";
        Assert.False(SupplierPlanService.Apply(org, sub, settings));
        sub.CustomerId = "cus_a";
        item.Price.UnitAmountDecimal = 1;
        Assert.False(SupplierPlanService.Apply(org, sub, settings));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("[\"supplier_ai\"]")]
    [InlineData("[\"supplier_business\",\"supplier_pro\"]")]
    [InlineData("malformed")]
    public void InvalidCombinationsStayFree(string snapshot)
    {
        Assert.Equal(SupplierPlans.Free, SupplierPlans.For(new OrgEntity
        {
            OrgType = OrgType.Supplier,
            IsActive = true,
            CommercialPaymentConfirmed = true,
            SubscriptionStatus = SubscriptionStatus.Active,
            CommercialPaidAddonsJson = snapshot
        }));
    }
}
