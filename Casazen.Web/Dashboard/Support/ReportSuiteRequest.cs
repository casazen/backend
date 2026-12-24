using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Dashboard.Support;

/// <summary>The filters every view of Report takes: Europe/Rome days, both included; the properties may be repeated and none means all of them.</summary>
public sealed class ReportSuiteRequest
{
    [FromQuery(Name = "from")]
    public DateOnly? From { get; init; }

    [FromQuery(Name = "to")]
    public DateOnly? To { get; init; }

    [FromQuery(Name = "compare")]
    public string? Compare { get; init; }

    [FromQuery(Name = "propertyId")]
    public Guid[]? PropertyId { get; init; }

    [FromQuery(Name = "currency")]
    public string? Currency { get; init; }
}
