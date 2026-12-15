using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;

namespace Casazen.Core.Suppliers;

public sealed record SupplierPlan(string Plan, bool Ai)
{
    public bool Smart => Plan is "Smart" or "Business" or "Pro";
    public bool Business => Plan is "Business" or "Pro";
    public int SdiLimit => Plan switch { "Business" => 20, "Pro" => 50, _ => 0 };
    public int MonthlyCents => (Plan switch { "Smart" => 690, "Business" => 1290, "Pro" => 1890, _ => 0 }) + (Ai && Smart ? 900 : 0);
    public string Code => "supplier_" + Plan.ToLowerInvariant();
}

public static class SupplierPlans
{
    public const string StripeCurrency = "eur";
    public static readonly SupplierPlan Free = new("Free", false);
    public static IReadOnlyList<SupplierPlan> Offers { get; } =
        (from plan in new[] { "Smart", "Business", "Pro" }
         from ai in new[] { false, true }
         select new SupplierPlan(plan, ai)).ToList().AsReadOnly();

    public static SupplierPlan For(Org? org)
    {
        if (org is not
            {
                IsActive: true, OrgType: OrgType.Supplier, CommercialPaymentConfirmed: true,
                SubscriptionStatus: SubscriptionStatus.Active or SubscriptionStatus.Trialing, CommercialPaidAddonsJson: { } json
            })
            return Free;
        try
        {
            var codes = JsonSerializer.Deserialize<string[]>(json);
            if (codes is not { Length: 1 or 2 }) return Free;
            var ai = codes.Contains("supplier_ai");
            if (codes.Length != (ai ? 2 : 1)) return Free;
            return Offers.SingleOrDefault(p => p.Ai == ai && codes.Contains(p.Code)) ?? Free;
        }
        catch (JsonException) { return Free; }
    }
}
