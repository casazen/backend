using System.ComponentModel.DataAnnotations;
using Casazen.Core.Entities;
using Casazen.Core.Properties.Services;

namespace Casazen.Web.DTOs;

public sealed class DuplicatePropertyRequest
{
    [MaxLength(PropertyCopy.NameMaxLength, ErrorMessage = "PropertyNameTooLong")]
    public string? Name { get; set; }

    // Another apartment of the same building differs by the unit: the same address and unit as the original is 409 duplicate_property_address.
    [MaxLength(PropertyAddress.UnitMaxLength, ErrorMessage = "PropertyUnitTooLong")]
    public string? Unit { get; set; }
}

public sealed record PropertyArchiveStatusResponse(bool IsArchived, DateTime? ArchivedAt);
