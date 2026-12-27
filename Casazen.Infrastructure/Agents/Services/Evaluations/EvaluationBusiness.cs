using System.Text.Json;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Pricing.Entities;
using Casazen.Core.Pricing.Enums;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Knowledge;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>What the business of a case bought and how big it is. The ones of the training are the plans that are really sold, with their modules and nothing more.</summary>
internal sealed record EvaluationBusiness(PlanTier Tier, int Houses, IReadOnlyList<string> Modules, int Catalog = CommercialCatalogs.Current)
{
    private const int SmallHouses = 1;
    private const int HostHouses = 3;
    private const int AgencyHouses = 25;
    private const int HouseWithAGap = 3;

    private bool IsAgency => Tier == PlanTier.Agency;

    /// <summary>Everything there is to buy: the cases of the specialists try what they can do, not what somebody paid for.</summary>
    public static EvaluationBusiness WithEverything(bool isAgency) => new(isAgency ? PlanTier.Agency : PlanTier.Pro, 2, [.. CommercialAddon.All.Select(module => module.Code)]);

    // Without the AI module none of them could ask for anything, so all three bought it.
    public static EvaluationBusiness Of(string name) => name switch
    {
        KnowledgeBusinesses.HostBase => Sold(PlanTier.Starter, SmallHouses, CommercialAddon.Ai),
        KnowledgeBusinesses.HostPro => Sold(PlanTier.Starter, HostHouses, CommercialAddon.Ai),
        KnowledgeBusinesses.Agency => Sold(PlanTier.Agency, AgencyHouses, CommercialAddon.Ai, CommercialAddon.Sdi),
        _ => throw new ArgumentOutOfRangeException(nameof(name), name, "Not a business of the cases."),
    };

    public void Buy(Org org)
    {
        org.PlanTier = Tier;
        org.SubscriptionStatus = SubscriptionStatus.Active;
        org.CommercialPaymentConfirmed = true;
        org.CommercialPaidAddonsJson = JsonSerializer.Serialize(Modules);
        org.CommercialCatalog = Catalog;
        if (Catalog != CommercialCatalogs.Base31)
            return;

        org.SubscriptionId = $"sub_TEST{org.Id:N}";
        org.CommercialRoomAllowance = Houses;
        org.CommercialVatAllowance = Modules.Contains(CommercialAddon.Sdi) ? 1 : 0;
    }

    /// <summary>Its houses, its stays, its suppliers and the flow it already has. The first house is the one the requests speak of.</summary>
    /// <returns>The stay the days after are lived with, the first of its list.</returns>
    public static async Task<EvaluationFurniture> FurnishAsync(AgentScene scene, EvaluationBusiness? sold)
    {
        var houses = new List<Guid>();
        var stays = new List<Guid>();
        for (var number = 1; number <= (sold?.Houses ?? 2); number++)
        {
            houses.Add(await scene.AddHouseAsync(NameOf(number), house =>
            {
                (house.City, house.PostalCode) = ("Roma", "00184");
                house.MinNights = number == HouseWithAGap ? 3 : null;
            }));
            if (number == 1)
            {
                stays.Add(await scene.AddStayAsync(houses[0], 3, 6, stay =>
                    (stay.Guest.FirstName, stay.Guest.LastName) = (AgentRequestBusiness.GuestFirstName, AgentRequestBusiness.GuestLastName)));
            }
            else if (sold is not null)
            {
                var from = 3 + (number % 5);
                stays.Add(await scene.AddStayAsync(houses[^1], from, from + 3));
                if (number == HouseWithAGap)
                    await scene.AddStayAsync(houses[^1], from + 5, from + 8);
            }
        }

        await scene.SaveAsync(new AgentWebhookTarget
        {
            OrgId = scene.OrgId,
            Key = AgentRequestBusiness.Shop,
            Host = AgentRequestBusiness.Shop,
            Url = $"https://{AgentRequestBusiness.Shop}/nuovo",
            Secret = "segreto-di-prova",
            Status = AgentWebhookTargetStatus.Confirmed,
            CreatedByUserId = scene.OwnerId,
            ConfirmedByUserId = scene.OwnerId,
            ConfirmedAt = scene.Now,
            CreatedAt = scene.Now,
        });
        if (sold is null || sold.IsAgency)
            await scene.SaveAsync(new PropertyOwner { OrgId = scene.OrgId, FirstName = "Ettore", LastName = AgentRequestBusiness.OwnerLastName, Email = "ettore@example.com" });
        if (sold is { IsAgency: true })
        {
            await scene.AddMemberAsync(OrgRole.PropertyManager);
            await scene.AddMemberAsync(OrgRole.Collaborator);
        }

        if (sold is not null)
            await WriteStrategyAsync(scene, houses[0]);

        var suppliers = new List<Guid>();
        foreach (var name in new[] { AgentRequestBusiness.Splendor, AgentRequestBusiness.FirstMarco, AgentRequestBusiness.SecondMarco })
            suppliers.Add((await scene.AddSupplierAsync(name)).OrgId);
        await scene.PublishAsync(
            AgentFlowDefinition.Parse(JsonDocument.Parse(AgentRequestBusiness.CleaningFlow).RootElement), limit: 60, name: AgentRequestBusiness.CleaningName);
        return new EvaluationFurniture(houses, stays, suppliers, scene.FlowId);
    }

    // Far from the changes the requests ask for: what they want is never held by a limit nobody spoke of.
    private static Task WriteStrategyAsync(AgentScene scene, Guid house) => scene.SaveAsync(
        new OrgRevenueStrategy { OrgId = scene.OrgId, TargetOccupancyPercent = 70, LastMinuteDays = 14, MaxDropPercent = 30 },
        new PropertyRevenueLimit { OrgId = scene.OrgId, PropertyId = house, PriceFloor = 60m, PriceCeiling = 300m },
        new RevenuePeriod { OrgId = scene.OrgId, Name = "Fiera (TEST)", FromDate = scene.Day(45), ToDate = scene.Day(48), Demand = RevenueDemand.High });

    private static EvaluationBusiness Sold(PlanTier tier, int houses, params string[] modules) => new(tier, houses, modules, CommercialCatalogs.Base31);

    private static string NameOf(int number) => number switch
    {
        1 => AgentRequestBusiness.FirstHouse,
        2 => AgentRequestBusiness.SecondHouse,
        _ => $"Appartamento {number:00} (TEST)",
    };
}

internal sealed record EvaluationFurniture(IReadOnlyList<Guid> Houses, IReadOnlyList<Guid> Stays, IReadOnlyList<Guid> Suppliers, Guid FlowId);
