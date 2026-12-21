using System.ComponentModel.DataAnnotations;

namespace Casazen.Web.DTOs.Users;

public class UpdateProfileDto
{
    [MaxLength(100)]
    public string? FirstName { get; set; }

    [MaxLength(100)]
    public string? LastName { get; set; }

    [MaxLength(20)]
    public string? PhoneNumber { get; set; }
}

public class UserDetailDto : UserSummaryDto
{
    public string? PhoneNumber { get; set; }
    public DateTime UpdatedAt { get; set; }

    public DateTime? OnboardingCompletedAt { get; set; }

    public OrgSummaryDto? Org { get; set; }

    /// <summary>
    /// The supplier org the user is linked to (invite, registration or claim), or <c>null</c>. For a supplier-only user
    /// it is also <see cref="UserSummaryDto.OrgId"/>. The web app sends a linked supplier to the supplier console, never
    /// to the host onboarding, even before the Auth0 <c>Supplier</c> role reaches the token (SU-02, A4-02).
    /// </summary>
    public Guid? SupplierOrgId { get; set; }

    public bool? OnboardingRequired { get; set; }

    public bool? ConsentsAccepted { get; set; }

    /// <summary>
    /// Own profile only, <c>null</c> elsewhere (and for a user without a host org): the user's org has at least one
    /// property. False means the host still has to create the first one; the web app takes a host with a completed
    /// onboarding to the first-property creation, not back to the wizard. Independent of
    /// <see cref="OnboardingRequired"/>: it never gates an endpoint.
    /// </summary>
    public bool? HasProperties { get; set; }
    public bool PreviousOfferEligible { get; set; }
    public bool SeparateSdi { get; set; }
    public string[] Base31Purchasable { get; set; } = [];
    public int CommercialCatalog { get; set; }
    public bool WorkspaceSubscriptionActive { get; set; }
    public bool CommercialSetupRequired { get; set; }
    public string[] CommercialEnabledAddons { get; set; } = [];
    public Casazen.Core.Services.CommercialSignup? CommercialSignup { get; set; }

    /// <summary>
    /// Own profile only (<c>GET/PUT /api/users/me</c>), <c>null</c> elsewhere: Auth0 says the account's email address was
    /// verified (the Action claim <c>https://casazen.app/email_verified</c>, else the Management API, see
    /// <c>AccountEmailResolver</c>). The guest area of the app (<c>api/guest/*</c>) shows the bookings of the address only
    /// when this is true; it is read from the access token, so after the person verifies the address the app needs a new
    /// token (refresh) before the value changes.
    /// </summary>
    public bool? EmailVerified { get; set; }

    // Own profile only, null elsewhere: the app opens the tenant area only for an account that api/tenant-area would answer.
    public bool? HasTenantAccess { get; set; }
}

public class UserSummaryDto
{
    public string Id { get; set; } = string.Empty;
    public string Email { get; set; } = string.Empty;
    public string FirstName { get; set; } = string.Empty;
    public string LastName { get; set; } = string.Empty;
    public string[] DirectoryRoles { get; set; } = [];
    public string Role { get; set; } = string.Empty;
    public string? RentalType { get; set; }
    public bool IsActive { get; set; }
    public DateTime CreatedAt { get; set; }
    public Guid? OrgId { get; set; }
    public string? OrgName { get; set; }

    /// <summary>
    /// Effective plan tier of the user's org: Starter unless a subscription pays for it, or the open access raises it
    /// (<c>Entitlement:OpenAccess</c>, BL-01, <c>docs/documentazione-tecnica.md#1-architettura-e-responsabilità</c>).
    /// </summary>
    public string? PlanTier { get; set; }
}
