using System.ComponentModel.DataAnnotations;
using Casazen.Web.DTOs.Onboarding;

namespace Casazen.Web.DTOs.Users;

public class OnboardingRequestDto
{
    [Required]
    public string RentalType { get; set; } = string.Empty;

    /// <summary>
    /// Plan chosen in the wizard. Validated (unknown values → 400) but never applied: the org always starts on
    /// Starter and a paid tier is granted only by a Stripe subscription (#274). The client keeps the choice to open
    /// the checkout; the value is accepted only so existing clients keep working.
    /// </summary>
    public string? PlanTier { get; set; }
    public Casazen.Core.Services.CommercialSignup? CommercialSignup { get; set; }

    public OnboardingConsentsDto? Consents { get; set; }
}

public class OnboardingResponseDto
{
    public string[] RolesAssigned { get; set; } = [];
    public string RentalType { get; set; } = string.Empty;
    public Guid? OrgId { get; set; }
    public bool OrgProvisioned { get; set; }
    public bool ConsentsRecorded { get; set; }

    /// <summary>
    /// True when the Auth0 roles were updated. When false the DB (and therefore backend
    /// authorization) is already updated but the JWT will not carry the new roles until the sync
    /// succeeds: the client should warn the user and retry (PUT /api/users/onboarding).
    /// </summary>
    public bool RolesSynced { get; set; }

    public string? RolesSyncError { get; set; }
}

/// <summary>
/// Outcome of <c>DELETE /api/users/{id}</c> (deactivation) and <c>POST /api/users/{id}/reactivate</c> (PL-03). The DB
/// change is always applied; <see cref="Auth0Synced"/> says whether Auth0 followed it (account blocked and roles removed,
/// or roles given back and account unblocked). When it did not, repeating the same call retries only the Auth0 part.
/// </summary>
public sealed class UserActivationResponseDto
{
    public string Id { get; set; } = string.Empty;

    public bool IsActive { get; set; }

    public bool Changed { get; set; }

    public bool Auth0Synced { get; set; }

    public string? Auth0SyncError { get; set; }

    public string Message { get; set; } = string.Empty;

    /// <summary>Reactivation: the Auth0 roles given back (removed by the deactivation). Empty otherwise.</summary>
    public IReadOnlyList<string> RolesRestored { get; set; } = [];
}
