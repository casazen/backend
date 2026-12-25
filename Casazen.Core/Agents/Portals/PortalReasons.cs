namespace Casazen.Core.Agents.Portals;

/// <summary>Why the work on a site stopped or how it went. Stored, returned by the API and translated by it, never shown as they are.</summary>
public static class PortalReasons
{
    public const string SignedIn = "portal.signed_in";
    public const string SignedInByPerson = "portal.signed_in_by_person";
    public const string SessionReused = "portal.session_reused";
    public const string ReadDone = "portal.read";
    public const string Submitted = "portal.submitted";
    public const string AlreadyDone = "portal.already_done";
    public const string Simulated = "portal.simulated";
    public const string PageRepaired = "portal.page_repaired";
    public const string CodeAccepted = "portal.code_accepted";

    /// <summary>Only the person can go in: their identity, an approval on their phone, a check that they are a person.</summary>
    public const string AccessNeeded = "portal.access_needed";

    public const string CodeNeeded = "portal.code_needed";

    /// <summary>The code is on its way to a box or a number of CasaZen.</summary>
    public const string CodeAwaited = "portal.code_awaited";

    /// <summary>Another flow already asked for the same access.</summary>
    public const string AccessShared = "portal.access_shared";

    public const string AccessPostponed = "portal.access_postponed";
    public const string PasswordRejected = "portal.password_rejected";
    public const string CodeRejected = "portal.code_rejected";

    /// <summary>The page that waited for the code is closed: only a new code helps.</summary>
    public const string CodeExpired = "portal.code_expired";

    public const string AccountLocked = "portal.account_locked";
    public const string Captcha = "portal.captcha";
    public const string SiteRefused = "portal.site_refused";
    public const string SiteDown = "portal.site_down";
    public const string PageChanged = "portal.page_changed";
    public const string AddressNotApproved = "portal.address_not_approved";
    public const string FileRejected = "portal.file_rejected";
    public const string SubmitRejected = "portal.submit_rejected";
    public const string SubmitUncertain = "portal.submit_uncertain";

    public const string BrowserUnavailable = "portal.browser_unavailable";
    public const string BrowserBusy = "portal.browser_busy";
    public const string BrowserFailed = "portal.browser_failed";
    public const string NotConnected = "portal.not_connected";
    public const string NotVerified = "portal.not_verified";
    public const string PortalUnknown = "portal.unknown";
    public const string OperationUnknown = "portal.operation_unknown";
    public const string OperationNotAllowed = "portal.operation_not_allowed";
    public const string InputMissing = "portal.input_missing";
    public const string SecretsUnavailable = "portal.secrets_unavailable";
    public const string ConsentMissing = "portal.consent_missing";
    public const string Busy = "portal.busy";
    public const string CredentialsRequested = "portal.credentials_requested";
    public const string Consented = "portal.consented";
    public const string Revoked = "portal.revoked";
    public const string AutomaticStopped = "portal.automatic_stopped";

    /// <summary>The work goes on after a person, or a code, let it in.</summary>
    public static bool IsAccess(string? code) => code is AccessNeeded or CodeNeeded or Captcha;

    /// <summary>The site said no, or could say no again: the connection stays closed until a person writes something new.</summary>
    public static bool IsRefusal(string? code) => code is PasswordRejected or CodeRejected or AccountLocked;

    /// <summary>Worth one more try as it is. Nothing here follows an answer of the site to who signs in.</summary>
    public static bool IsTransient(string? code) => code is SiteDown or BrowserBusy or BrowserFailed or Busy;
}
