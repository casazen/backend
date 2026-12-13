using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed partial class OwnerAccountingService
{
    private sealed record SettlementPreviewInput(Guid PropertyId, SettlementConfig Config);

    public async Task<PropertySettlementPreview> PreviewPropertyAsync(
        Guid orgId, Guid propertyId, int year, int month, PropertySettlementSettings settings, CancellationToken ct = default)
    {
        var period = Period.Of(year, month);
        if (!await db.Properties.AsNoTracking().AnyAsync(p => p.Id == propertyId && p.OrgId == orgId, ct))
            throw new NotFoundException($"Property {propertyId} was not found") { Code = "property_not_found", MessageKey = "PropertyNotFound" };
        OwnerSettlementSettingsService.Validate(settings);
        var config = DraftConfig(propertyId, settings);
        var plan = await PlanAsync(orgId, period, ct, new SettlementPreviewInput(propertyId, config));
        var entries = plan.Entries.Where(e => e.PropertyId == propertyId).ToList();
        var ids = entries.Select(e => e.PropertyOwnerId).Distinct().ToList();
        var owners = await db.PropertyOwners.AsNoTracking().Where(o => o.OrgId == orgId && ids.Contains(o.Id))
            .Select(o => new { o.Id, o.LegalName, o.FirstName, o.LastName }).ToDictionaryAsync(o => o.Id, ct);
        var groups = new List<SettlementPreviewGroup>();
        foreach (var group in entries.GroupBy(e => (e.PropertyOwnerId, e.StatementCurrency)))
        {
            var ownerId = group.Key.PropertyOwnerId;
            var owner = owners[ownerId];
            var name = string.IsNullOrWhiteSpace(owner.LegalName) ? $"{owner.FirstName} {owner.LastName}".Trim() : owner.LegalName;
            var lines = group.GroupBy(e => (e.EntryType, e.Description)).OrderBy(g => g.Key.EntryType).ThenBy(g => g.Key.Description)
                .Select(g => new SettlementPreviewLine(g.Key.EntryType, g.Key.Description, g.Sum(e => e.Amount), !OwnerLedgerBalance.Counts(g.Key.EntryType)))
                .ToList();
            groups.Add(new SettlementPreviewGroup(ownerId, name, group.Key.StatementCurrency, plan.ClosedOwners.Contains(ownerId),
                lines.Where(l => !l.Informational).Sum(l => l.Amount), lines));
        }

        return new PropertySettlementPreview(groups.OrderBy(g => g.Owner).ThenBy(g => g.Currency).ToList(), plan.Issues.Select(i => i.Code).Distinct().ToList());
    }

    // Use the same row mapping and ledger planner as posting, with detached rows. A preview never calls PostPeriod or SaveChanges.
    private SettlementConfig DraftConfig(Guid propertyId, PropertySettlementSettings draft)
    {
        var now = time.GetUtcNow().UtcDateTime;
        var rules = draft.Rules.Select((m, index) =>
        {
            var row = new PropertySettlementRule { PropertyId = propertyId, Id = m.Id ?? Guid.NewGuid() };
            OwnerSettlementSettingsService.ApplyRule(row, m, now, null, index);
            return row;
        });
        var items = draft.RevenueItems.Select(m =>
        {
            var row = new PropertyBookingRevenueItem { PropertyId = propertyId, Id = m.Id ?? Guid.NewGuid() };
            OwnerSettlementSettingsService.ApplyItem(row, m, now);
            return row;
        });
        var charges = draft.PercentCharges.Select((m, index) =>
        {
            var row = new OwnerPercentCharge { PropertyId = propertyId, Id = m.Id ?? Guid.NewGuid() };
            OwnerSettlementSettingsService.ApplyCharge(row, m, now, index);
            return row;
        });
        var commissions = draft.ChannelCommissions.Select(m =>
        {
            var row = new PropertyChannelCommission { PropertyId = propertyId, Id = m.Id ?? Guid.NewGuid() };
            OwnerSettlementSettingsService.ApplyCommission(row, m);
            return row;
        });
        return new SettlementConfig(true, rules.ToLookup(r => r.PropertyId), items.ToLookup(i => i.PropertyId),
            charges.ToLookup(c => c.PropertyId), commissions.ToLookup(c => c.PropertyId));
    }
}
