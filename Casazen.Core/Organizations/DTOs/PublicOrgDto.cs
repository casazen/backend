using Casazen.Core.Branding;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;

namespace Casazen.Core.DTOs;

public class PublicOrgDto
{
    public string Slug { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;
    public string? LogoUrl { get; set; }

    public string? PrimaryColor { get; set; }

    public string? ThemeColor { get; set; }

    /// <summary>
    /// The org's contact email, only when it opted in to publish it (<c>Org.ContactEmailPublic</c>, A1-22/A1-23);
    /// <c>null</c> otherwise — this endpoint is anonymous, so an unset opt-in must never leak the address (GDPR).
    /// </summary>
    public string? ContactEmail { get; set; }

    public bool CanContactHost { get; set; }

    public bool StorefrontChatEnabled { get; set; }

    public string? HeroImageUrl { get; set; }
    public string? Tagline { get; set; }

    public string? Subtitle { get; set; }

    public string? HostName { get; set; }

    /// <summary>
    /// The phone number the host chose to publish (DB-03, <c>Org.PublicPhone</c>: <c>+</c> or digits only), or null. It is
    /// entered on purpose for this use and exists for no other, so a value here is the host's own choice to publish it, like
    /// <see cref="ContactEmail"/> behind <c>ContactEmailPublic</c>; an org that never entered one exposes nothing.
    /// </summary>
    public string? PublicPhone { get; set; }

    /// <summary>
    /// Who runs the site (DB-03b-a): legal name, registered office and VAT number for the footer, or null while the org has
    /// entered none of them (<see cref="PublicOperatorDto"/>).
    /// </summary>
    public PublicOperatorDto? Operator { get; set; }

    /// <summary>
    /// A guest can book on this site now (DB-03): the org can take a payment (<c>Org.CanTakeDirectPayments</c>, a connected
    /// Stripe account that is allowed to charge). It is the rule of the checkout itself: without it every booking, "pay at the
    /// property" requests included, is refused with 409 <c>direct_booking_payments_not_ready</c>, so a site that says
    /// <c>false</c> shows the gentle "not bookable online yet" page instead of a form that cannot succeed.
    /// </summary>
    public bool AcceptsBookings { get; set; }

    public bool DemoCheckout { get; set; }

    /// <summary>
    /// Version of the text of the optional "send me offers" consent (<c>Gdpr:MarketingConsentVersion</c>, CO-15), or null: the
    /// text has no version yet, so the checkout does not show the box and the API refuses a <c>marketingConsent: true</c>
    /// (422 <c>direct_booking_marketing_consent_unavailable</c>). The same rule as the check-in portal. Set by the endpoint.
    /// </summary>
    public string? MarketingConsentVersion { get; set; }

    /// <summary>
    /// Version of the soft opt-in notice the checkout shows to the customer (<c>Gdpr:SoftOptInNoticeVersion</c>, art. 130 c. 4 Codice privacy,
    /// PO-07, E07/F04/US01/T02), or null while the product owner has not set it: the checkout then shows no notice and the booking refuses a
    /// <c>softOptInNoticeVersion</c> (409 <c>direct_booking_soft_opt_in_notice_outdated</c>). The booking sends back the version it showed, so the
    /// notice recorded is the one the customer read. Set by the endpoint.
    /// </summary>
    public string? SoftOptInNoticeVersion { get; set; }

    public string PublicThemeId { get; set; } = PublicSiteThemes.Default;

    public string? PublicFontId { get; set; }

    public string PublicColorScheme { get; set; } = PublicSiteColorSchemes.Default;

    public bool ShowPoweredBy { get; set; }

    /// <summary>
    /// Absolute URL of the landing page on the public domain (<c>App:PublicSiteBaseUrl</c>), for the <c>canonical</c> and
    /// <c>og:url</c> of the page (BK-15); <c>null</c> only when that is not configured (Development/Testing). Set by the
    /// endpoint, never built in the browser.
    /// </summary>
    public string? CanonicalUrl { get; set; }

    public bool EmbedEnabled { get; set; }

    /// <param name="org">The public org.</param>
    /// <param name="effectiveTier">
    /// The org's effective tier (<c>IEntitlementService.ResolveEffectiveTier</c>), never the stored one: a canceled
    /// or unpaid plan must show "Powered by" again (A3-37).
    /// </param>
    public static PublicOrgDto FromOrg(Org org, PlanTier effectiveTier) => new()
    {
        Slug = org.Slug,
        DisplayName = org.DisplayName,
        LogoUrl = org.LogoUrl,
        PrimaryColor = org.ThemeColor,
        ThemeColor = org.ThemeColor,
        ContactEmail = PublishedContactEmail(org),
        StorefrontChatEnabled = true,
        CanContactHost = !string.IsNullOrWhiteSpace(org.ContactEmail),
        HeroImageUrl = org.HeroImageUrl,
        Tagline = org.Tagline,
        Subtitle = org.Subtitle,
        HostName = org.HostName,
        PublicPhone = org.PublicPhone,
        Operator = PublicOperatorDto.FromOrg(org),
        AcceptsBookings = org.CanTakeDirectPayments,
        PublicThemeId = PublicSiteThemes.Resolve(org.PublicThemeId),
        PublicFontId = PublicSiteFonts.Resolve(org.PublicFontId),
        PublicColorScheme = PublicSiteColorSchemes.Resolve(org.PublicColorScheme),
        ShowPoweredBy = effectiveTier == PlanTier.Starter,
    };

    public static string? PublishedContactEmail(Org org) =>
        org.ContactEmailPublic && !string.IsNullOrWhiteSpace(org.ContactEmail) ? org.ContactEmail : null;
}
