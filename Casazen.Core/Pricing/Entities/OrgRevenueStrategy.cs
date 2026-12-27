using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Entities;
using Casazen.Core.Multitenancy;
using Casazen.Core.Pricing.Enums;

namespace Casazen.Core.Pricing.Entities;

// What the agents and the flows keep to when they prepare prices and minimum stays. A change made by hand is never limited, and an empty value limits nothing.
[Table("OrgRevenueStrategies")]
public class OrgRevenueStrategy : ITenantOwned
{
    public const int UserIdMaxLength = 255;

    public const int TargetOccupancyLowest = 10;

    public const int TargetOccupancyHighest = 100;

    public const int LastMinuteDaysLowest = 1;

    public const int LastMinuteDaysHighest = 60;

    public const int MaxDropLowest = 1;

    public const int MaxDropHighest = 90;

    public const int MaxRaiseLowest = 1;

    public const int MaxRaiseHighest = 200;

    public const int MinNightsLowest = 1;

    public const int MinNightsHighest = 30;

    [Key]
    public Guid OrgId { get; set; }
    public virtual Org Org { get; set; } = null!;

    public RevenuePriority Priority { get; set; } = RevenuePriority.Balanced;

    public int? TargetOccupancyPercent { get; set; }

    public int? LastMinuteDays { get; set; }

    public int? MaxDropPercent { get; set; }

    public int? MaxRaisePercent { get; set; }

    public int? MinNightsAtLeast { get; set; }

    public int? MinNightsAtMost { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    [MaxLength(UserIdMaxLength)]
    public string? UpdatedByUserId { get; set; }
}
