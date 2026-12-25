namespace Casazen.Core.Regulatory;

/// <summary>How the ISTAT report of a month can leave, why it cannot, and how it went. Each has its words in both languages.</summary>
public static class IstatMonthCodes
{
    public const string Proven = "istat.month_proven";

    /// <summary>The channel manager sends for this house: a second report would be a double.</summary>
    public const string SentByOthers = "istat.sent_by_others";

    /// <summary>A send of this month is under way right now.</summary>
    public const string Sending = "istat.sending";

    public const string Direct = "istat.direct";

    public const string Site = "istat.site";

    public const string NoRoute = "istat.no_route";

    public const string DataIncomplete = "istat.data_incomplete";

    /// <summary>Something already left for the region and does not add up: nobody sends it again before a person looked.</summary>
    public const string SentToCheck = "istat.sent_to_check";

    public const string Sent = "istat.sent";

    public const string ReceiptDiffers = "istat.receipt_differs";

    public const string ReceiptMissing = "istat.receipt_missing";

    public const string ReceiptNotFound = "istat.receipt_not_found";

    public const string Refused = "istat.refused";

    public const string PartlyAccepted = "istat.partly_accepted";

    public const string NoAnswer = "istat.no_answer";

    public const string CredentialsRefused = "istat.credentials_refused";

    /// <summary>The stays changed after the question: what the person said yes to is no longer what would be sent.</summary>
    public const string Changed = "istat.changed";

    /// <summary>Another month ended before the answer: CasaZen sends only the last one, and nobody proved this one.</summary>
    public const string MonthOver = "istat.month_over";

    public const string Declined = "istat.declined";

    /// <summary>The site stopped before anything was sent.</summary>
    public const string SiteStopped = "istat.site_stopped";

    public const string Left = "istat.left_to_person";

    public const string AskDirect = "istat.send_direct";

    public const string AskSite = "istat.send_site";

    public const string Unfollowed = "istat.unfollowed";

    public static IReadOnlyList<string> All { get; } =
    [
        Proven, SentByOthers, Sending, Direct, Site, NoRoute, DataIncomplete, SentToCheck, Sent, ReceiptDiffers, ReceiptMissing, ReceiptNotFound, Refused, PartlyAccepted, NoAnswer,
        CredentialsRefused, Changed, MonthOver, Declined, SiteStopped, Left, Unfollowed, AskDirect, AskSite,
    ];
}

/// <summary>Why CasaZen does not send a month by itself, one sentence each: first the direct link, then the site of the region.</summary>
public static class IstatBlockCodes
{
    public const string DirectNone = "direct_none";

    public const string DirectToVerify = "direct_to_verify";

    public const string DirectOff = "direct_off";

    public const string DirectNoCredentials = "direct_no_credentials";

    public const string DirectNotActive = "direct_not_active";

    /// <summary>The direct link began after the month did: its first days are not there.</summary>
    public const string DirectStartedLater = "direct_started_later";

    public const string DirectCredentialsRefused = "direct_credentials_refused";

    public const string DirectDataMissing = "direct_data_missing";

    public const string SiteUnknown = "site_unknown";

    public const string SiteToVerify = "site_to_verify";

    /// <summary>Nobody tried the site with a real account, and what CasaZen knows of it only reads.</summary>
    public const string SiteToVerifyReadOnly = "site_to_verify_read_only";

    public const string SiteReadOnly = "site_read_only";

    public const string SiteOff = "site_off";

    public const string SiteNotConnected = "site_not_connected";

    public const string SiteNotAllowed = "site_not_allowed";

    public const string SiteDataMissing = "site_data_missing";

    /// <summary>Some days already arrived by the direct link: the whole month on the site would send them twice.</summary>
    public const string SiteDaysSent = "site_days_sent";

    public static IReadOnlyList<string> All { get; } =
    [
        DirectNone, DirectToVerify, DirectOff, DirectNoCredentials, DirectNotActive, DirectStartedLater, DirectCredentialsRefused, DirectDataMissing, SiteUnknown, SiteToVerify,
        SiteToVerifyReadOnly, SiteReadOnly, SiteOff, SiteNotConnected, SiteNotAllowed, SiteDataMissing, SiteDaysSent,
    ];
}
