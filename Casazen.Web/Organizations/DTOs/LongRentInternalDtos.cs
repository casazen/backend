using System.ComponentModel.DataAnnotations;

namespace Casazen.Web.Organizations.DTOs;

public sealed class LongRentInternalRequest
{
    [Required]
    public bool? Enabled { get; set; }
}

public sealed record LongRentInternalResponse(Guid OrgId, bool LongRentInternal);
