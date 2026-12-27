using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Entities;
using Casazen.Core.Multitenancy;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Core.Pricing.Entities;

[Table("PropertyRevenueLimits")]
public class PropertyRevenueLimit : ITenantOwned
{
    public const decimal PriceLowest = PropertyDayRule.MinPrice;

    public const decimal PriceHighest = PropertyDayRule.MaxPrice;

    public const string PropertyIndexName = "UIX_PropertyRevenueLimits_PropertyId";

    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }

    public Guid PropertyId { get; set; }

    [Precision(18, 2)]
    public decimal? PriceFloor { get; set; }

    [Precision(18, 2)]
    public decimal? PriceCeiling { get; set; }
}
