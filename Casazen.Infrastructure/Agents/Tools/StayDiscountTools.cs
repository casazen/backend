using System.Data;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Tools;

public static class StayDiscountToolCodes
{
    public const string NothingToChange = "pricing.stay_discounts_nothing_to_change";
    public const string Saved = "pricing.stay_discounts_saved";
}

public sealed record StayDiscountsInput(IReadOnlyList<Guid>? PropertyIds);

public sealed class PricingStayDiscountsTool(IStayDiscountService discounts, IPropertyService properties, AppDbContext db, AgentToolReach reach)
    : AgentTool<StayDiscountsInput>, IAgentToolModule
{
    public const string Name = "pricing.stay_discounts";

    public string Module => CommercialAddon.Pricing;

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.Read, "property.read", null,
        """
        {
          "type": "object",
          "properties": {
            "propertyIds": { "type": "array", "items": { "type": "string", "format": "uuid" }, "maxItems": 10, "description": "Without it: the first ten houses by name." }
          },
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "The discounts for longer stays of the houses: from how many nights and how many per cent off. " + StayDiscountWords.WhereTheyApply)
    {
        Gives = "{propertiesTotal, houses: [{propertyId, name, tiers: [{minNights, percentOff}]}], appliesToDirectAndByHandBookings, sentToPortals}",
    };

    protected override async Task<AgentToolResult> ExecuteAsync(StayDiscountsInput input, AgentToolCall call, CancellationToken ct)
    {
        var (houses, total) = await ToolHouses.OfAsync(db, properties, await reach.OfAsync(call, ct), input.PropertyIds, ct);
        var rows = new List<object>(houses.Count);
        foreach (var house in houses)
            rows.Add(new { propertyId = house.Id, name = house.Name, tiers = StayDiscountWords.Tiers(await discounts.GetAsync(house.Id, ct) ?? []) });
        return Done(new { propertiesTotal = total, houses = rows, appliesToDirectAndByHandBookings = true, sentToPortals = false });
    }
}

public sealed record StayDiscountTierInput(int MinNights, decimal PercentOff);

public sealed record SetStayDiscountsInput(IReadOnlyList<Guid> PropertyIds, IReadOnlyList<StayDiscountTierInput> Tiers);

public sealed class PricingSetStayDiscountsTool(IStayDiscountService discounts, AppDbContext db, AgentToolReach reach) : AgentTool<SetStayDiscountsInput>, IAgentToolModule
{
    public const string Name = "pricing.set_stay_discounts";

    public string Module => CommercialAddon.Pricing;

    public override AgentToolDescriptor Descriptor { get; } = new(
        Name, 1, AgentToolEffect.SensitiveWrite, "property.write", null,
        """
        {
          "type": "object",
          "properties": {
            "propertyIds": { "type": "array", "items": { "type": "string", "format": "uuid" }, "minItems": 1, "maxItems": 10 },
            "tiers": {
              "type": "array", "maxItems": 5, "description": "All the discounts of each house: the list is replaced. Empty: no discount.",
              "items": {
                "type": "object",
                "properties": {
                  "minNights": { "type": "integer", "minimum": 2, "maximum": 365, "description": "From how many nights." },
                  "percentOff": { "type": "number", "minimum": 1, "maximum": 100 }
                },
                "required": ["minNights", "percentOff"],
                "additionalProperties": false
              }
            }
          },
          "required": ["propertyIds", "tiers"],
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Always,
        "Replaces the discounts for longer stays of the houses. Only with nights and per cent a person said: CasaZen asks the person for the yes. " + StayDiscountWords.WhereTheyApply);

    protected override async Task<AgentToolResult> ExecuteAsync(SetStayDiscountsInput input, AgentToolCall call, CancellationToken ct)
    {
        var wanted = StayDiscountRules.Normalize([.. input.Tiers.Select(tier => new StayDiscountTier(tier.MinNights, tier.PercentOff))]);
        var houses = await ToolHouses.NamedAsync(db, await reach.OfAsync(call, ct), input.PropertyIds, ct);
        var before = new Dictionary<Guid, IReadOnlyList<StayDiscountTier>>(houses.Count);
        foreach (var house in houses)
            before[house.Id] = await discounts.GetAsync(house.Id, ct) ?? [];

        var changing = houses.Where(house => !before[house.Id].SequenceEqual(wanted)).ToList();
        // The preview before every write refuses what is already so: here it means that this same write was cut off after it saved.
        if (changing.Count == 0)
            return call.DryRun ? Refused(StayDiscountToolCodes.NothingToChange, OutputOf(houses, wanted, [])) : Done(OutputOf(houses, wanted, []), StayDiscountToolCodes.Saved);

        var question = new AgentConfirmationRequest(Name, null, null, Facts(changing, before, wanted, await RevenueWords.OfAsync(db, call.OrgId, ct)), null);
        if (call.DryRun)
            return new AgentToolResult(AgentStepOutcome.NeedsConfirmation, Name, AgentJson.ToElement(OutputOf(houses, wanted, changing)), question);

        // All the houses or none, each under its own lock: always in the same order, so two writes never wait for each other.
        await using (var transaction = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct))
        {
            foreach (var house in changing.OrderBy(house => house.Id))
                await discounts.ReplaceAsync(house.Id, wanted, ct);
            await transaction.CommitAsync(ct);
        }

        return Done(OutputOf(houses, wanted, changing), StayDiscountToolCodes.Saved) with
        {
            Confirmation = question,
            Evidence = [.. changing.Select(house => new AgentEvidence("property", PageOf(house)))],
        };
    }

    private static string PageOf(Property house) =>
        AgentPages.UrlOf(AgentPages.Find(AgentPages.HouseDiscounts)!, new Dictionary<string, string>(StringComparer.Ordinal) { ["house"] = house.Id.ToString("D") })!;

    private static object OutputOf(IReadOnlyList<Property> houses, IReadOnlyList<StayDiscountTier> wanted, IReadOnlyList<Property> changing) => new
    {
        tiers = StayDiscountWords.Tiers(wanted),
        houses = houses.Select(house => new { propertyId = house.Id, name = house.Name, changes = changing.Contains(house) }).ToList(),
        appliesToDirectAndByHandBookings = true,
        sentToPortals = false,
    };

    private static Dictionary<string, string> Facts(
        IReadOnlyList<Property> changing, IReadOnlyDictionary<Guid, IReadOnlyList<StayDiscountTier>> before, IReadOnlyList<StayDiscountTier> wanted, RevenueWords words)
    {
        var now = changing.Select(house => (house.Name, Discounts: words.Discounts(before[house.Id]))).ToList();
        return new Dictionary<string, string>(StringComparer.Ordinal)
        {
            ["houses"] = string.Join(", ", changing.Select(house => house.Name)),
            // House by house only when they differ: the same words for ten houses would hide the one that is different.
            ["before"] = now.Select(house => house.Discounts).Distinct(StringComparer.Ordinal).Count() == 1 ? now[0].Discounts : string.Join("; ", now.Select(house => $"{house.Name}: {house.Discounts}")),
            ["after"] = words.Discounts(wanted),
        };
    }
}

internal static class StayDiscountWords
{
    public const string WhereTheyApply =
        "They apply to direct bookings and to the quotes and bookings made by hand in CasaZen: they are not sent to the portals.";

    // Stored with two decimals: written as it is, a discount would read «10.00», which an agent takes for an amount of money.
    public static object Tiers(IReadOnlyList<StayDiscountTier> tiers) => tiers.Select(tier => new { minNights = tier.MinNights, percentOff = (double)tier.PercentOff }).ToList();
}
