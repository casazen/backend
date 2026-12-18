using Casazen.Core.Multitenancy;

namespace Casazen.Core.Operations.Entities;

public class StayJourneySettings : ITenantOwned
{
    public const int DisabledStepsMaxLength = 200;

    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }

    public int BlockedThresholdHours { get; set; } = 48;

    public string DisabledSteps { get; set; } = string.Empty;

    public bool RemindSevenDaysBefore { get; set; } = true;

    public bool RemindTwoDaysBefore { get; set; } = true;

    public bool RemindArrivalDayAt10 { get; set; } = true;

    public string? UpdatedByUserId { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.UtcNow;

    public DateTime UpdatedAt { get; set; } = DateTime.UtcNow;
}
