using Casazen.Web.DTOs.Supplier;

namespace Casazen.Web.Suppliers.Mapping;

/// <summary>
/// What an agency admin working for a trusted supplier sees of the supplier's agenda: the busy times, never who the other customers
/// are or the supplier's own notes.
/// </summary>
public static class SupplierDelegatedViews
{
    public static void Redact(SupplierCalendarDto calendar, IReadOnlySet<Guid> agencyRequestIds)
    {
        foreach (var request in calendar.Requests.Where(request => !agencyRequestIds.Contains(request.Id)))
        {
            request.ClientLabel = null;
            request.Comune = null;
        }

        HideLabels(calendar.TimeOff);
        HideLabels(calendar.Blocks);
    }

    public static void HideLabels(IEnumerable<SupplierTimeOffDto> entries)
    {
        foreach (var entry in entries)
            entry.Label = null;
    }

    public static void HideLabels(IEnumerable<SupplierBlockDto> blocks)
    {
        foreach (var block in blocks)
            block.Label = null;
    }
}
