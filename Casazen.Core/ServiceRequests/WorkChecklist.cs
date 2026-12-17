using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;

namespace Casazen.Core.ServiceRequests;

public enum WorkPhotoPhase
{
    After = 0,

    Before = 1,
}

public sealed record WorkChecklistEntry(string Id, DateTime? DoneAt);

/// <summary>
/// The to-do list a supplier ticks to show a job was done. The ids are stable and translated by the clients
/// (<c>workProof.items.&lt;id&gt;</c>): never rename one, only add. A request keeps the list it was given when the supplier took it or
/// started it, so changing a template never changes a job already under way.
/// </summary>
public static class WorkChecklist
{
    public static IReadOnlyList<string> TemplateFor(string? category) => WorkProofProfile.For(category)?.Items ?? [];

    public static string? FixedFor(string? category)
    {
        var template = TemplateFor(category);
        return template.Count == 0 ? null : ServiceRequestJson.Serialize(template.Select(id => new WorkChecklistEntry(id, null)));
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
