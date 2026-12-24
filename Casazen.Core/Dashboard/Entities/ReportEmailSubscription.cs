using Casazen.Core.Multitenancy;

namespace Casazen.Core.Dashboard.Entities;

public enum ReportEmailFrequency
{
    Monthly = 0,
    Weekly = 1,
}

[Flags]
public enum ReportEmailParts
{
    None = 0,
    Overview = 1,
    Margins = 2,
    Collections = 4,
}

public sealed class ReportEmailSubscription : ITenantOwned
{
    public const string PersonIndexName = "UIX_ReportEmailSubscriptions_OrgId_UserId";

    public Guid Id { get; set; } = Guid.NewGuid();

    public Guid OrgId { get; set; }

    public string UserId { get; set; } = string.Empty;

    // A person, not an address: whoever leaves the organization or loses the permission stops receiving the report.
    public string RecipientUserId { get; set; } = string.Empty;

    public ReportEmailFrequency Frequency { get; set; }

    public ReportEmailParts Parts { get; set; }

    public bool Enabled { get; set; }

    public DateTime? EnabledAt { get; set; }

    public DateTime UpdatedAt { get; set; }
}
