namespace Casazen.Core.Regulatory.Contracts;

/// <summary>
/// What was sent to the police and to the region against what they answered, by rules alone: a stay is proven only when a receipt accounts for its guests or a person filed one for it.
/// </summary>
public interface IComplianceReview
{
    /// <summary>The whole organization: a receipt is one for a police account, whose houses may be more than the ones a person sees.</summary>
    Task<ComplianceReview> ReadAsync(Guid orgId, CancellationToken ct);
}

public enum ComplianceReviewState
{
    Proven = 0,

    Waiting = 1,

    ToCheck = 2,
}

/// <param name="ReceiptDay">The day of the receipt that has its guests, when the numbers say which.</param>
/// <param name="KeepUntil">The last day the portal still gives the receipt of the arrival.</param>
/// <param name="ProofFiled">Its receipt is already in the archive of the booking.</param>
public sealed record ReviewedArrival(
    Guid BookingId,
    Guid PropertyId,
    Guid? AccountKey,
    DateOnly Arrival,
    int Guests,
    ComplianceReviewState State,
    string Code,
    DateOnly? ReceiptDay,
    DateOnly KeepUntil,
    DateTime? DueAt,
    bool ProofFiled);

public enum IstatLink
{
    /// <summary>The region has no direct link with CasaZen.</summary>
    None = 0,

    /// <summary>The address is known but was never tried with a real account: CasaZen sends nothing there.</summary>
    ToVerify = 1,

    Direct = 2,
}

/// <param name="Days">The days of the month the region did not take, or did not answer for.</param>
public sealed record ReviewedIstatMonth(
    Guid PropertyId, DateOnly Month, ComplianceReviewState State, string Code, DateTime? DueAt, IstatLink Link, IReadOnlyList<DateOnly> Days);

/// <summary>One thing a person has to look at, said once for all the stays it touches.</summary>
/// <param name="Expected">The guests CasaZen expected in the receipt.</param>
/// <param name="Found">The records the receipt declares; null when there is none, or it cannot be read.</param>
/// <param name="LastDay">The last day the portal still gives the oldest receipt it speaks of; null for the region.</param>
/// <param name="IstatDays">How many days of the month the region did not take.</param>
public sealed record ReviewProblem(
    string Code, Guid PropertyId, DateOnly Day, int? Expected, int? Found, IReadOnlyList<Guid> BookingIds, DateOnly? LastDay, DateTime? DueAt, int IstatDays = 0)
{
    /// <summary>With fewer days than these left on the portal, a receipt nobody has yet is urgent.</summary>
    public const int LastDays = 7;

    public bool IsIstat => BookingIds.Count == 0;

    public bool IsExpiring(DateOnly today) => LastDay is { } last && last <= today.AddDays(LastDays);
}

/// <param name="Wanted">The days whose receipt is not in the archive and could settle a stay.</param>
public sealed record ReviewedAccount(Guid AccountKey, bool Refused, IReadOnlyList<DateOnly> Wanted);

public sealed record ComplianceReview(
    DateTime ReadAt,
    DateOnly Today,
    IReadOnlyList<ReviewedArrival> Arrivals,
    IReadOnlyList<ReviewedIstatMonth> IstatMonths,
    IReadOnlyList<ReviewProblem> Problems,
    IReadOnlyList<ReviewedAccount> Accounts)
{
    /// <summary>Only what concerns these houses. A problem stays whole when it touches at least one of them: its numbers are about the whole receipt.</summary>
    public ComplianceReview Of(IReadOnlyCollection<Guid>? propertyIds)
    {
        if (propertyIds is null)
            return this;

        var arrivals = Arrivals.Where(a => propertyIds.Contains(a.PropertyId)).ToList();
        var houseOf = arrivals.ToDictionary(a => a.BookingId, a => a.PropertyId);
        var accounts = arrivals.Select(a => a.AccountKey).ToHashSet();
        return this with
        {
            Arrivals = arrivals,
            IstatMonths = IstatMonths.Where(m => propertyIds.Contains(m.PropertyId)).ToList(),
            Problems = Problems
                .Where(p => p.IsIstat ? propertyIds.Contains(p.PropertyId) : p.BookingIds.Any(houseOf.ContainsKey))
                .Select(p => p.IsIstat ? p : p with { PropertyId = houseOf[p.BookingIds.First(houseOf.ContainsKey)], BookingIds = p.BookingIds.Where(houseOf.ContainsKey).ToList() })
                .ToList(),
            Accounts = Accounts.Where(a => accounts.Contains(a.AccountKey)).ToList(),
        };
    }
}

public static class ComplianceReviewCodes
{
    public const string Matched = "matched";

    public const string FiledByPerson = "filed_by_person";

    public const string ReceiptTomorrow = "receipt_tomorrow";

    public const string NotDueYet = "not_due_yet";

    public const string Sending = "sending";

    public const string NotSent = "not_sent";

    public const string Refused = "refused";

    public const string PartlyAccepted = "partly_accepted";

    public const string NoAnswer = "no_answer";

    public const string GuestsIncomplete = "guests_incomplete";

    /// <summary>CasaZen cannot download the receipts of this house: it has no police account.</summary>
    public const string ReceiptByHand = "receipt_by_hand";

    public const string CredentialsRefused = "credentials_refused";

    public const string IstatAccepted = "istat_accepted";

    public const string IstatOpen = "istat_open";

    /// <summary>The channel manager sends and does not tell CasaZen the outcome.</summary>
    public const string IstatElsewhere = "istat_elsewhere";

    public const string IstatMissing = "istat_missing";

    /// <summary>The month is closed and nobody has its proof, and CasaZen does not know by when the region wants it.</summary>
    public const string IstatDeadlineUnknown = "istat_deadline_unknown";

    public const string IstatRefused = "istat_refused";

    public const string IstatPartial = "istat_partial";

    public const string IstatNoAnswer = "istat_no_answer";

    public const string IstatCredentialsRefused = "istat_credentials_refused";

    /// <summary>The site of the region shows the month with other numbers than the stays.</summary>
    public const string IstatReceiptDiffers = "istat_receipt_differs";

    /// <summary>The month was sent on the site of the region, and its receipt is not there or cannot be read.</summary>
    public const string IstatReceiptMissing = "istat_receipt_missing";

    /// <summary>Everything a person has to look at: each has its sentence.</summary>
    public static IReadOnlyList<string> ToCheck { get; } =
    [
        NotSent, Refused, PartlyAccepted, NoAnswer, Sending, GuestsIncomplete, ReceiptByHand, CredentialsRefused,
        LedgerCodes.CountDiffers, LedgerCodes.CountOpen, LedgerCodes.ReceiptMissing, LedgerCodes.ReceiptUnreadable,
        IstatMissing, IstatDeadlineUnknown, IstatRefused, IstatPartial, IstatNoAnswer, IstatCredentialsRefused,
        IstatReceiptDiffers, IstatReceiptMissing,
    ];
}
