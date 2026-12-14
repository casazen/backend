using Casazen.Core.Branding;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Entities;

namespace Casazen.Core.DTOs;

/// <summary>
/// Who runs the booking site, as its footer shows it (DB-03b-a): the legal name, the registered office and the VAT number of the
/// org (the transparency duty of the provider of an information-society service, to be confirmed by the lawyer before the
/// production release). Only what the host entered is here: a member is <c>null</c> when it is empty, never an empty string, and
/// <see cref="PublicOrgDto.Operator"/> itself is <c>null</c> when none of the three is there. This endpoint is anonymous, so
/// nothing else of the org's fiscal profile (the codice fiscale, the retention date) is ever read into it.
/// </summary>
public class PublicOperatorDto
{
    public string? LegalName { get; set; }

    /// <summary>
    /// The VAT number (partita IVA, 11 digits) of the fiscal profile of the org, only while the org declares it has one
    /// (<c>Org.HasPartitaIva</c>); otherwise null.
    /// </summary>
    public string? VatNumber { get; set; }

    public string? RegisteredOffice { get; set; }

    public static PublicOperatorDto? FromOrg(Org org)
    {
        var legalName = NullIfBlank(org.LegalName);
        var vatNumber = org.HasPartitaIva ? NullIfBlank(org.PartitaIvaNumber) : null;
        var registeredOffice = NullIfBlank(org.RegisteredOffice);
        if (legalName is null && vatNumber is null && registeredOffice is null)
            return null;

        return new PublicOperatorDto { LegalName = legalName, VatNumber = vatNumber, RegisteredOffice = registeredOffice };
    }

    private static string? NullIfBlank(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim();
}

/// <summary>
/// Slim public branding projection for <c>GET /api/public/resolve-host</c> (#298). Deliberately
/// excludes <c>ContactEmail</c> and any other PII that <see cref="PublicOrgDto"/> exposes on the
/// authenticated public org endpoints — resolve-host is anonymous edge-middleware traffic.
/// </summary>
public class ResolveHostBrandingDto
{
    public string? LogoUrl { get; set; }
    public string? PrimaryColor { get; set; }
    public string PublicThemeId { get; set; } = PublicSiteThemes.Default;

    public string? PublicFontId { get; set; }

    public string? HeroImageUrl { get; set; }
    public string? Tagline { get; set; }
    public string DisplayName { get; set; } = string.Empty;
    public string Slug { get; set; } = string.Empty;
    public bool ShowPoweredBy { get; set; }

    public static ResolveHostBrandingDto FromOrg(Org org, PlanTier effectiveTier) => new()
    {
        LogoUrl = org.LogoUrl,
        PrimaryColor = org.ThemeColor,
        PublicThemeId = PublicSiteThemes.Resolve(org.PublicThemeId),
        PublicFontId = PublicSiteFonts.Resolve(org.PublicFontId),
        HeroImageUrl = org.HeroImageUrl,
        Tagline = org.Tagline,
        DisplayName = org.DisplayName,
        Slug = org.Slug,
        ShowPoweredBy = effectiveTier == PlanTier.Starter,
    };
}

/// <summary>
/// Tenant resolution from Host header for edge middleware. F0 (#288) shipped subdomain-only
/// resolution; #298 (US-024) adds custom-domain resolution, <see cref="PlanTier"/>, and the
/// slim <see cref="ResolveHostBrandingDto"/> branding projection (no PII beyond public branding).
/// E40/F01/US01 adds, only as new members, what the host serves besides the booking site (<c>HostSurfaceRules</c>).
/// </summary>
public class ResolveHostResponseDto
{
    public Guid OrgId { get; set; }
    public string Slug { get; set; } = string.Empty;
    public PublicHostMode PublicHostMode { get; set; }

    public string PlanTier { get; set; } = string.Empty;

    public ResolveHostBrandingDto Branding { get; set; } = new();

    public ResolveHostSurfacesDto Surfaces { get; set; } = new();

    public bool OwnerLoginReady { get; set; }

    public bool EmbedEnabled { get; set; }

    public ResolveHostTrackingDto Tracking { get; set; } = new();
}

public class ResolveHostTrackingDto
{
    public string? GtmContainerId { get; set; }
}

public class ResolveHostSurfacesDto
{
    public bool GuestArea { get; set; }

    public bool OwnerPortal { get; set; }
}
