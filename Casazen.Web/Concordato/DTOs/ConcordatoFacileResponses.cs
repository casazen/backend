using Casazen.Core.Entities.Enums;

namespace Casazen.Web.Dtos.ConcordatoFacile;

public class AccessResponse
{
    public bool HasAccess { get; set; }

    public string? Source { get; set; }

    public bool GiftAvailable { get; set; }

    public bool GiftConsumed { get; set; }

    public DateTime? PurchasedAt { get; set; }

    public DateTime? GiftAssignedAt { get; set; }

    public bool PrivacyAccepted { get; set; }

    public DateTime? PrivacyAcceptedAt { get; set; }

    public DateTime? LinkOpenedAt { get; set; }

    /// <summary>
    /// The price of the guided contract read from its configured Stripe price; <c>null</c> when it is not configured or cannot be read,
    /// and the client shows it as still to be confirmed.
    /// </summary>
    public OfferPriceResponse? OfferPrice { get; set; }
}

public class OfferPriceResponse
{
    public long AmountCents { get; set; }

    public string Currency { get; set; } = string.Empty;

    public string? TaxBehavior { get; set; }
}

public class CheckoutResponse
{
    public string SessionId { get; set; } = string.Empty;

    public string SessionUrl { get; set; } = string.Empty;
}

public class LinkResponse
{
    public required string Url { get; init; }
}

public class PracticeLookupResponse
{
    public string? LeaseId { get; set; }

    public required string PracticeId { get; set; }

    public CfPracticeStatus? Status { get; set; }

    public required bool ManualSelectionRequired { get; set; }
}

public class StatusResponse
{
    public required IReadOnlyList<PracticeResponse> Practices { get; set; }

    public required DateTime? LastCheckedAt { get; set; }

    public required DateTime NextUpdateAt { get; set; }

    public required bool Stale { get; set; }

    /// <summary>
    /// Whether the practices come from ConcordatoFacile: true with a successful read or a valid snapshot (stale or not); false when the
    /// status API cannot be read and there is no snapshot, with the key missing or with ConcordatoFacile failing. The answer is still a
    /// 200, with no practices, <c>stale: true</c> and <c>lastCheckedAt: null</c>: an unreadable status is never "no practice" (CF-BE).
    /// </summary>
    public required bool Available { get; set; }
}

public class PracticeResponse
{
    public required string PracticeId { get; set; }

    public required CfPracticeStatus Status { get; set; }

    public required DateTime StatusChangedAt { get; set; }

    public DateTime? SubmittedAt { get; set; }

    public string? Comune { get; set; }

    public bool ComuneDiffersFromLink { get; set; }

    public string? CloseReason { get; set; }
}

public class SyncResponse
{
    public required string State { get; init; }

    public required string LeaseStatus { get; init; }
}
