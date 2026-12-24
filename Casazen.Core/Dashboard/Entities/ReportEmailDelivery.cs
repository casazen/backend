using System.ComponentModel.DataAnnotations;
using Casazen.Core.Multitenancy;

namespace Casazen.Core.Dashboard.Entities;

public enum ReportEmailDeliveryStatus
{
    Pending = 0,
    Sent = 1,
    Skipped = 2,
    Failed = 3,
}

public sealed class ReportEmailDelivery : ITenantOwned
{
    public const string PeriodIndexName = "UIX_ReportEmailDeliveries_SubscriptionId_PeriodStart_PeriodEnd";

    public const int ReasonMaxLength = 200;

    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }

    public Guid SubscriptionId { get; set; }

    public DateOnly PeriodStart { get; set; }

    public DateOnly PeriodEnd { get; set; }

    public ReportEmailDeliveryStatus Status { get; set; }

    [MaxLength(ReasonMaxLength)]
    public string? Reason { get; set; }

    public DateTime CreatedAt { get; set; }

    public DateTime? ClosedAt { get; set; }
}
