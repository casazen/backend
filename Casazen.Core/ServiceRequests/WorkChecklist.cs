using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;

namespace Casazen.Core.ServiceRequests;

public enum WorkPhotoPhase
{
    After = 0,

    Before = 1,
}

// Label is the host's own words for an extra point; the template items have none and are translated from their id.
public sealed record WorkChecklistEntry(string Id, DateTime? DoneAt, string? Label = null);

/// <summary>
/// The to-do list a supplier ticks to show a job was done. The ids are stable and translated by the clients
/// (<c>workProof.items.&lt;id&gt;</c>): never rename one, only add. A request keeps the list it was given when the supplier took it or
/// started it, so changing a template never changes a job already under way.
/// </summary>
public static class WorkChecklist
{
    public static IReadOnlyList<string> TemplateFor(string? category) => WorkProofProfile.For(category)?.Items ?? [];

    public const int MaxExtras = 8;

    public const int MaxExtraLength = 120;

    public const string ExtraIdPrefix = "host.";

    public static string? FixedFor(string? category, IReadOnlyList<string>? extras = null)
    {
        var entries = TemplateFor(category)
            .Select(id => new WorkChecklistEntry(id, null))
            .Concat((extras ?? []).Select((text, index) => new WorkChecklistEntry($"{ExtraIdPrefix}{index + 1}", null, text)))
            .ToList();
        return entries.Count == 0 ? null : ServiceRequestJson.Serialize(entries);
    }

    public static IReadOnlyList<string> NormalizeExtras(IEnumerable<string?>? extras)
    {
        var points = (extras ?? [])
            .Select(text => string.Join(' ', (text ?? string.Empty).Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)))
            .Where(text => text.Length > 0)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (points.Count > MaxExtras || points.Any(text => text.Length > MaxExtraLength))
        {
            throw new DomainRuleException(
                ServiceRequestErrorCodes.ChecklistExtrasInvalid,
                ServiceRequestErrorCodes.ChecklistExtrasInvalidMessageKey,
                MaxExtras,
                MaxExtraLength);
        }

        return points;
    }

    public static string Mark(string? json, string itemId, bool done, DateTime nowUtc)
    {
        var entries = ServiceRequestJson.ReadChecklist(json).ToList();
        var index = entries.FindIndex(entry => entry.Id == itemId);
        if (index < 0)
            throw new DomainRuleException(ServiceRequestErrorCodes.ChecklistItemUnknown, ServiceRequestErrorCodes.ChecklistItemUnknownMessageKey);

        var current = entries[index];
        entries[index] = current with { DoneAt = done ? current.DoneAt ?? nowUtc : null };
        return ServiceRequestJson.Serialize(entries);
    }

    public static int OpenCount(IReadOnlyList<WorkChecklistEntry> entries) => entries.Count(entry => entry.DoneAt is null);
}
