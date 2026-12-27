using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Services;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Tests.Integration.Agents.Management;

public abstract class PricesTestBase(ManagementWorld world) : ManagementTestBase(world)
{
    private protected Task<WorkDone> AskPricesAsync(
        Host host, string request, PersonPlan? person, ModelFault fault = ModelFault.None, IReadOnlyList<Guid>? houses = null, Func<string, Task>? beforeAnswer = null) =>
        AskAsync(host, AgentSpecialistKeys.Prices, request, person, fault, houses, beforeAnswer: beforeAnswer);

    private protected Task<WorkDone> AskRevenueAsync(
        Host host, string request, PersonPlan? person, ModelFault fault = ModelFault.None, IReadOnlyList<Guid>? houses = null, Func<string, Task>? beforeAnswer = null) =>
        AskAsync(host, AgentSpecialistKeys.Revenue, request, person, fault, houses, beforeAnswer: beforeAnswer);

    private protected async Task<Guid> HouseAsync(Host host, string name, decimal price = 100m, int? minNights = null)
    {
        var house = new Property
        {
            OrgId = host.OrgId,
            OwnerId = host.UserId,
            Name = name,
            Address = $"Via di Prova {Guid.NewGuid():N}",
            City = "Roma",
            PostalCode = "00184",
            Bedrooms = 1,
            Bathrooms = 1,
            MaxGuests = 4,
            NightlyRate = price,
            MinNights = minNights,
            IsActive = true,
            CreatedAt = Now,
            UpdatedAt = Now,
        };
        await InDbAsync(async db =>
        {
            db.Properties.Add(house);
            await db.SaveChangesAsync();
        });
        return house.Id;
    }

    private protected Task RuleAsync(Host host, Guid house, DateOnly night, DayRuleValues rule) => InDbAsync(async db =>
    {
        var row = new PropertyDayRule { OrgId = host.OrgId, PropertyId = house, StayDate = night };
        rule.WriteTo(row);
        db.PropertyDayRules.Add(row);
        await db.SaveChangesAsync();
    });

    private protected Task WriteAsync(Host host, Guid house, DateOnly night, decimal price) => RuleAsync(host, house, night, new DayRuleValues(Price: price));

    private protected Task DiscountsAsync(Host host, Guid house, params (int Nights, decimal Percent)[] tiers) => InDbAsync(async db =>
    {
        db.PropertyStayDiscounts.AddRange(tiers.Select(tier => new PropertyStayDiscount { OrgId = host.OrgId, PropertyId = house, MinNights = tier.Nights, PercentOff = tier.Percent }));
        await db.SaveChangesAsync();
    });

    private protected Task OnICalAsync(Host host, Guid house, ICalFeedChannel channel) => InDbAsync(async db =>
    {
        db.PropertyICalFeeds.Add(new PropertyICalFeed { OrgId = host.OrgId, PropertyId = house, Channel = channel });
        await db.SaveChangesAsync();
    });

    private protected Task StayAsync(Host host, Guid house, DateOnly arrival, int nights) => World.SeedBookingAsync(
        new Property { Id = house, OrgId = host.OrgId }, arrival.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc), booking => booking.CheckOutDate = booking.CheckInDate.AddDays(nights));

    private protected Task<string> MemberAsync(Host host, OrgRole role) => OrgTeamHttp.AddMemberAsync(World, host.OrgId, role, ["short-rent"]);

    // Only a collaborator can be limited to some houses, and a collaborator never writes on a house: nobody who can write reaches only some of them.
    private protected async Task<string> CollaboratorOfAsync(Host host, Guid house)
    {
        var member = await MemberAsync(host, OrgRole.Collaborator);
        await InDbAsync(async db =>
        {
            (await db.OrgMembers.IgnoreQueryFilters().SingleAsync(row => row.UserId == member)).PropertyScope = PropertyScope.Selected;
            db.PropertyMemberAccesses.Add(new PropertyMemberAccess { OrgId = host.OrgId, UserId = member, PropertyId = house });
            await db.SaveChangesAsync();
        });
        return member;
    }

    private protected AgentToolDescriptor DescriptorOf(string tool) => World.Services.GetRequiredService<IAgentToolCatalog>().Find(tool)!.Descriptor;

    private protected async Task<List<decimal?>> WrittenAsync(Guid house, DateOnly from, int nights)
    {
        var to = from.AddDays(nights);
        var rules = await FromDbAsync(db => db.PropertyDayRules.IgnoreQueryFilters().AsNoTracking()
            .Where(rule => rule.PropertyId == house && rule.StayDate >= from && rule.StayDate < to).ToDictionaryAsync(rule => rule.StayDate, rule => rule.Price));
        return [.. Enumerable.Range(0, nights).Select(day => rules.GetValueOrDefault(from.AddDays(day)))];
    }

    private protected Task WithoutModuleAsync(Host host, string module) => InDbAsync(async db =>
    {
        var org = await db.Orgs.SingleAsync(row => row.Id == host.OrgId);
        org.CommercialPaidAddonsJson = JsonSerializer.Serialize(
            JsonSerializer.Deserialize<string[]>(org.CommercialPaidAddonsJson!)!.Where(code => !string.Equals(code, module, StringComparison.Ordinal)));
        await db.SaveChangesAsync();
    });
}
