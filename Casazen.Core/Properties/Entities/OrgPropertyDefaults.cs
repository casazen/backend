using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Entities;
using Casazen.Core.Multitenancy;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Core.Properties.Entities;

// The late arrival of the agency is not here: it stays on Org.DefaultLateArrivalUntil, which the existing properties inherit too.
[Table("OrgPropertyDefaults")]
public class OrgPropertyDefaults : ITenantOwned
{
    public const int UserIdMaxLength = 255;

    [Key]
    public Guid OrgId { get; set; }
    public virtual Org Org { get; set; } = null!;

    public TimeOnly? CheckInFrom { get; set; }

    public TimeOnly? CheckOutBy { get; set; }

    [Precision(18, 2)]
    public decimal? DamageDeposit { get; set; }

    [Precision(18, 2)]
    public decimal? CleaningFee { get; set; }

    public Guid? CancellationPolicyId { get; set; }

    public int? MinNights { get; set; }

    [Precision(5, 2)]
    public decimal? WeekendSurchargePercent { get; set; }

    [Precision(5, 2)]
    public decimal? WeeklyDiscountPercent { get; set; }

    [Precision(5, 2)]
    public decimal? MonthlyDiscountPercent { get; set; }

    [Precision(18, 2)]
    public decimal? PetFee { get; set; }

    [Precision(18, 2)]
    public decimal? ExtraGuestFeePerNight { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    [MaxLength(UserIdMaxLength)]
    public string? UpdatedByUserId { get; set; }
}
