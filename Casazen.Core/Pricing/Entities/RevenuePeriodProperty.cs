using System.ComponentModel.DataAnnotations.Schema;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Pricing.Entities;

[Table("RevenuePeriodProperties")]
public class RevenuePeriodProperty : ITenantOwned
{
    public Guid PeriodId { get; set; }

    public Guid PropertyId { get; set; }

    public Guid OrgId { get; set; }
}
