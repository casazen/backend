using System.Globalization;
using Casazen.Core.Entities;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Core.Utilities;

namespace Casazen.Core.Properties.Services;

public static class PropertyExportCsv
{
    public const string ContentType = "text/csv";

    public static IReadOnlyList<string> Columns { get; } =
    [
        "id", "name", "short_code", "planner_name", "group", "accommodation_type", "status", "address", "postal_code", "city", "country",
        "cin", "cin_status", "regional_code", "max_guests", "standard_occupancy", "minimum_occupancy", "bedrooms", "bathrooms",
        "check_in_from", "check_in_to", "check_out_by", "late_arrival_until", "late_arrival_source", "currency", "timezone",
    ];

    public static string FileName(DateOnly today) => $"immobili-{today.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.csv";

    public static byte[] Write(IEnumerable<Property> properties, TimeOnly? agencyLateArrival)
    {
        ArgumentNullException.ThrowIfNull(properties);
        var rows = new List<IReadOnlyList<object?>> { Columns.Cast<object?>().ToList() };
        rows.AddRange(properties.Select(p => Row(p, agencyLateArrival)));
        return CsvWriter.Write(rows);
    }

    private static IReadOnlyList<object?> Row(Property property, TimeOnly? agencyLateArrival)
    {
        var lateArrival = PropertyGeneralDetails.EffectiveLateArrival(property.LateArrivalUntil, agencyLateArrival, property.CheckInTo);
        return
        [
            property.Id.ToString("D"),
            property.Name,
            property.ShortCode,
            property.PlannerName,
            property.PropertyGroup?.Name,
            property.AccommodationType?.ToString(),
            Status(property),
            property.Address,
            property.PostalCode,
            property.City,
            property.Country,
            CinFormat.Normalize(property.CinCode),
            CinFormat.GetStatus(property.CinCode).ToString().ToLowerInvariant(),
            property.RegionalCode,
            property.MaxGuests,
            property.StandardOccupancy,
            property.MinimumOccupancy,
            property.Bedrooms,
            property.Bathrooms,
            Time(property.CheckInFrom),
            Time(property.CheckInTo),
            Time(property.CheckOutBy),
            Time(lateArrival.Value),
            lateArrival.Value is null ? null : lateArrival.Source.ToString().ToLowerInvariant(),
            StayCurrency.ForProperty(property),
            property.Timezone,
        ];
    }

    private static string Status(Property property) =>
        property.ArchivedAt is not null ? "archived" : property.IsActive ? "active" : "inactive";

    private static string? Time(TimeOnly? time) => time?.ToString("HH:mm", CultureInfo.InvariantCulture);
}
