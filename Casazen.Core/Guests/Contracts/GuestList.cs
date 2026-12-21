using Casazen.Core.Entities;

namespace Casazen.Core.Guests.Contracts;

public enum GuestListStatus
{
    All,

    InHouse,

    ArrivingSoon,

    Returning,

    MarketingConsent,
}

public enum GuestListSort
{
    Recent,

    Name,

    NextArrival,

    LastStay,

    TotalSpent,

    Stays,
}

public enum GuestMarketingConsentState
{
    Granted,

    Refused,

    ToAsk,
}

/// <param name="SearchContacts">
/// Whether the text is also matched against the e-mail and the phone. Off for a caller that may not read them: a match would tell it the
/// contact of the guest.
/// </param>
public sealed record GuestListQuery(
    string? Search,
    GuestListStatus Status,
    string? Country,
    string? Language,
    Guid? PropertyId,
    GuestListSort Sort,
    int Page,
    int PageSize,
    bool SearchContacts,
    Guid? SegmentId = null);

public sealed record GuestStayReference(Guid BookingId, Guid PropertyId, string PropertyName, string? PropertyCode, DateTime CheckInDate, DateTime CheckOutDate);

/// <param name="TotalSpentCurrency">The currency of <paramref name="TotalSpent"/>; <c>null</c> when the stays are in more than one currency, and then the total is <c>null</c> too.</param>
public sealed record GuestListRow(
    Guest Guest,
    string? Language,
    int StaysCount,
    bool IsInHouse,
    GuestStayReference? NextStay,
    GuestStayReference? LastStay,
    decimal? TotalSpent,
    string? TotalSpentCurrency,
    GuestMarketingConsentState MarketingConsent,
    IReadOnlyList<string> MarketingConsentChannels);

public sealed record GuestListCounts(int All, int InHouse, int ArrivingSoon, int Returning, int MarketingConsent);

public sealed record GuestListPage(IReadOnlyList<GuestListRow> Items, int TotalCount, GuestListCounts Counts);

/// <summary>
/// The rules of the guest list. A stay is a booking that is not a pending request nor cancelled, at a property the caller reaches, of the
/// guest or of another guest record of the same CRM profile: a guest record is made for each booking, so the profile is what tells a
/// returning guest.
/// </summary>
public static class GuestListRules
{
    public const int ArrivingSoonDays = 7;

    public const int ReturningMinStays = 2;

    public const string GroupNotFoundCode = "segment_not_found";

    public const string EmailChannel = "email";

    public const string WhatsAppChannel = "whatsapp";

    public static readonly BookingStatus[] StayStatuses = [BookingStatus.Confirmed, BookingStatus.CheckedIn, BookingStatus.CheckedOut];

    public static DateTime ArrivingSoonEnd(DateTime today) => today.AddDays(ArrivingSoonDays);

    /// <param name="asked">The guest went through a consent form (privacy or marketing): without a tick that is a «No», not a «Da chiedere».</param>
    public static (GuestMarketingConsentState State, IReadOnlyList<string> Channels) ConsentOf(
        bool guestConsent, bool profileEmailConsent, bool profileWhatsAppConsent, bool asked)
    {
        var channels = new List<string>(2);
        if (guestConsent || profileEmailConsent)
            channels.Add(EmailChannel);
        if (profileWhatsAppConsent)
            channels.Add(WhatsAppChannel);

        if (channels.Count > 0)
            return (GuestMarketingConsentState.Granted, channels);
        return (asked ? GuestMarketingConsentState.Refused : GuestMarketingConsentState.ToAsk, channels);
    }

    public static string? NormalizeCountry(string? country) =>
        string.IsNullOrWhiteSpace(country) ? null : country.Trim().ToUpperInvariant();

    public static string? NormalizeLanguage(string? language) =>
        string.IsNullOrWhiteSpace(language) ? null : language.Trim().ToLowerInvariant();
}
