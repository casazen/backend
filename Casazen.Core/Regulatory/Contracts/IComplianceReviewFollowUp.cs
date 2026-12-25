namespace Casazen.Core.Regulatory.Contracts;

/// <summary>What the evening check does about what it read. It sends nothing to any authority.</summary>
public interface IComplianceReviewFollowUp
{
    /// <summary>The receipts a proven stay does not have in its archive yet: one for all the houses and stays of a police account with the same arrival.</summary>
    Task<IReadOnlyList<ReceiptToFile>> ToFileAsync(Guid orgId, ComplianceReview review, CancellationToken ct);

    /// <summary>Files them; one already there is never filed twice.</summary>
    Task<int> FileAsync(Guid orgId, string userId, IReadOnlyList<ReceiptToFile> receipts, CancellationToken ct);

    /// <summary>Every problem gets one open activity with a person on it, and the ones that are solved are closed.</summary>
    /// <param name="review">Of the whole organization, or of some of its houses: the activities of the others are not touched by what it says.</param>
    Task<ReviewFollowUp> RaiseAsync(Guid orgId, string responsibleUserId, ComplianceReview review, CancellationToken ct);

    /// <summary>The problems nobody has an open activity for.</summary>
    Task<int> CountUnassignedAsync(Guid orgId, ComplianceReview review, CancellationToken ct);
}

/// <param name="ReceiptDays">The day of the receipt; the two it can be in when the numbers do not say which.</param>
public sealed record ReceiptToFile(
    Guid AccountKey, DateOnly Arrival, IReadOnlyList<DateOnly> ReceiptDays, IReadOnlyList<Guid> PropertyIds, IReadOnlyList<Guid> BookingIds);

public sealed record ReviewFollowUp(int Problems, int Raised, int Assigned, int Closed);
