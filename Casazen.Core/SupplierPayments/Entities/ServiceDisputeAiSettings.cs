using System.ComponentModel.DataAnnotations;
using System.ComponentModel.DataAnnotations.Schema;

namespace Casazen.Core.SupplierPayments.Entities;

[Table("ServiceDisputeAiSettings")]
public class ServiceDisputeAiSettings
{
    [Key]
    public Guid Id { get; set; } = Guid.NewGuid();

    public bool AutoDecide { get; set; }

    public int ConfidenceThresholdPercent { get; set; } = ServiceDisputeAiRules.DefaultThresholdPercent;

    public int? MaxAutoRefundCents { get; set; }

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;

    [MaxLength(255)]
    public string? UpdatedBy { get; set; }
}
