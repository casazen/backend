using System.ComponentModel.DataAnnotations;
using Casazen.Core.Billing.Models;

namespace Casazen.Web.Billing.DTOs;

public sealed class DesignPartnerCheckRequest
{
    [Required]
    [StringLength(64)]
    public string Code { get; init; } = string.Empty;
}

public sealed record DesignPartnerCodeDto(string Code, decimal PercentOff, int DurationMonths)
{
    public static DesignPartnerCodeDto From(DesignPartnerCode code) => new(code.Code, code.PercentOff, code.DurationMonths);
}
