using System.ComponentModel.DataAnnotations;
using Casazen.Core.Properties.Contracts;
using Casazen.Core.Properties.Entities;
using Casazen.Core.Properties.Services;

namespace Casazen.Web.Properties.DTOs;

public sealed record PropertyGroupRequest(
    [MaxLength(PropertyGroup.NameMaxLength)] string? Name,
    [MaxLength(PropertyGroup.ColorLength)] string? Color,
    [Range(0, 10_000)] int? SortOrder)
{
    public PropertyGroupCommand ToCommand() => new(Name, Color, SortOrder);
}

public sealed record PropertyPlannerIdentityRequest(
    [MaxLength(16)] string? ShortCode,
    [MaxLength(64)] string? PlannerName,
    Guid? GroupId)
{
    public PropertyPlannerIdentityCommand ToCommand() => new(ShortCode, PlannerName, GroupId);
}

public sealed record PropertyTimeDto(string? Value, PropertyTimeSource Source)
{
    public static PropertyTimeDto From(PropertyTimeValue time) => new(time.Value?.ToString("HH:mm"), time.Source);
}

public sealed record PropertySectionDto(string Key, PropertySectionStatus Status, int? Count, IReadOnlyList<string> Missing);

public sealed record PropertyCompletenessDto(
    Guid PropertyId,
    int Complete,
    int Total,
    IReadOnlyList<PropertySectionDto> Sections,
    PropertyCompletenessTimesDto Times)
{
    public static PropertyCompletenessDto From(PropertyCompletenessReport report) => new(
        report.PropertyId,
        report.Complete,
        report.Total,
        report.Sections.Select(s => new PropertySectionDto(s.Key, s.Status, s.Count, s.Missing)).ToList(),
        new PropertyCompletenessTimesDto(
            PropertyTimeDto.From(report.Times.CheckInFrom),
            PropertyTimeDto.From(report.Times.CheckInTo),
            PropertyTimeDto.From(report.Times.CheckOutBy)));
}

public sealed record PropertyCompletenessTimesDto(PropertyTimeDto CheckInFrom, PropertyTimeDto CheckInTo, PropertyTimeDto CheckOutBy);
