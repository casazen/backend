using Casazen.Core.Agents.Portals;
using Casazen.Core.Exceptions;

namespace Casazen.Infrastructure.Agents.Services.Portals;

internal static class PortalErrors
{
    public static NotFoundException NotFound() => new("The connection was not found or is not within reach") { Code = "portal_connection_not_found", MessageKey = "PortalConnectionNotFound" };

    public static DomainRuleException Invalid(string code, string messageKey) => new(code, messageKey);

    public static DomainForbiddenException NotTheHolder() => new("portal_not_holder", "PortalNotHolder");

    /// <summary>What stops an action a person asked for, with the same code the flows use.</summary>
    public static DomainConflictException Stopped(string reasonCode) => new(reasonCode, reasonCode switch
    {
        PortalReasons.PasswordRejected => "PortalPasswordRejected",
        PortalReasons.AccountLocked => "PortalAccountLocked",
        PortalReasons.CodeRejected => "PortalCodeRejected",
        PortalReasons.CodeExpired => "PortalCodeExpired",
        PortalReasons.Captcha => "PortalCaptcha",
        PortalReasons.SiteRefused => "PortalSiteRefused",
        PortalReasons.SiteDown => "PortalSiteDown",
        PortalReasons.PageChanged => "PortalPageChanged",
        PortalReasons.BrowserUnavailable => "PortalBrowserUnavailable",
        PortalReasons.BrowserBusy or PortalReasons.Busy => "PortalBusy",
        PortalReasons.Revoked => "PortalConnectionClosed",
        _ => "PortalAccessFailed",
    });
}
