using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Agents.Services.Memory;

/// <summary>What the settings already say: a memory about the same thing would be a second copy, that nobody updates when the setting changes.</summary>
public sealed class AgentMemorySettings(AppDbContext db)
{
    private const string DefaultsUrl = "/app/settings/properties/defaults";

    public async Task<AgentKnownSettings> LoadAsync(Guid orgId, IReadOnlyCollection<Guid> propertyIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(propertyIds);

        var houses = propertyIds.Count == 0
            ? []
            : await db.Properties.AsNoTracking()
                .Where(p => p.OrgId == orgId && propertyIds.Contains(p.Id))
                .Select(p => new { p.Id, Values = new AgentKnownValues(p.CheckInFrom, p.CheckOutBy, p.MinNights, p.CleaningFee, p.DamageDeposit) })
                .ToDictionaryAsync(p => p.Id, p => p.Values, ct);
        var defaults = await db.OrgPropertyDefaults.AsNoTracking()
            .Where(d => d.OrgId == orgId)
            .Select(d => new AgentKnownValues(d.CheckInFrom, d.CheckOutBy, d.MinNights, d.CleaningFee, d.DamageDeposit))
            .FirstOrDefaultAsync(ct);
        return new AgentKnownSettings(defaults ?? new AgentKnownValues(null, null, null, null, null), houses);
    }

    public static string UrlOf(Guid? propertyId) => propertyId is { } id ? string.Create(CultureInfo.InvariantCulture, $"/app/settings/properties/{id}/general") : DefaultsUrl;
}

public sealed record AgentKnownValues(TimeOnly? CheckInFrom, TimeOnly? CheckOutBy, int? MinNights, decimal? CleaningFee, decimal? DamageDeposit);

public sealed record AgentKnownSettings(AgentKnownValues Defaults, IReadOnlyDictionary<Guid, AgentKnownValues> Houses)
{
    /// <summary>The setting a memory speaks of. Only a plain rule counts: «la domenica il check-out è alle 12» has a condition the settings cannot hold.</summary>
    public AgentMemorySetting? Find(AgentMemoryScope scope, Guid? propertyId, AgentMemoryKey key, out bool same)
    {
        ArgumentNullException.ThrowIfNull(key);
        same = false;

        AgentKnownValues values;
        if (scope == AgentMemoryScope.Organization)
            values = Defaults;
        else if (scope != AgentMemoryScope.Property || propertyId is null || !Houses.TryGetValue(propertyId.Value, out values!))
            return null;

        if (key.Values.Contains(AgentMemoryKey.No))
            return null;

        (string Code, string? Current, string Wanted)? match = (key.Times, key.Numbers) switch
        {
            ([var time], []) when key.IsAbout(AgentMemoryVocabulary.CheckIn) => ("checkInFrom", Clock(values.CheckInFrom), time),
            ([var time], []) when key.IsAbout(AgentMemoryVocabulary.CheckOut) => ("checkOutBy", Clock(values.CheckOutBy), time),
            ([], [var number]) when key.IsAbout(AgentMemoryVocabulary.MinimumStay) => ("minNights", values.MinNights?.ToString(CultureInfo.InvariantCulture), number),
            ([], [var number]) when key.IsAbout(AgentMemoryVocabulary.Cleaning, AgentMemoryVocabulary.Price) => ("cleaningFee", Amount(values.CleaningFee), number),
            ([], [var number]) when key.IsAbout(AgentMemoryVocabulary.Deposit) => ("damageDeposit", Amount(values.DamageDeposit), number),
            _ => null,
        };
        if (match is not { } found)
            return null;

        same = string.Equals(found.Current, found.Wanted, StringComparison.Ordinal);
        return new AgentMemorySetting(found.Code, found.Current, AgentMemorySettings.UrlOf(scope == AgentMemoryScope.Property ? propertyId : null));
    }

    private static string? Clock(TimeOnly? time) => time?.ToString("HH:mm", CultureInfo.InvariantCulture);

    private static string? Amount(decimal? amount) => amount?.ToString("0.##", CultureInfo.InvariantCulture);
}
