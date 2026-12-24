using System.Security.Claims;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Suppliers.Contracts;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs;
using Casazen.Web.DTOs.Supplier;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/suppliers")]
public class SuppliersController(
    ISupplierService supplierService,
    IUserService userService,
    IAuth0ManagementService auth0Management,
    IUserAuthorizationCache authorizationCache,
    ISupplierPilotComuni pilotComuni,
    IComuneDirectory comuneDirectory,
    AppDbContext db,
    IOrgContextResolver orgContextResolver,
    IAuthorizationService authorizationService,
    IFeatureFlags features,
    ILogger<SuppliersController> logger) : ControllerBase
{
    /// <summary>
    /// Supplier registration (SU-01). Without <c>inviteToken</c> it is self-serve: anonymous or signed in, only for a
    /// configured pilot comune (<c>Suppliers:PilotComuni</c>; none configured = self-serve off). With
    /// <c>inviteToken</c> the caller must be signed in (web app Auth0 login) with the invited email, and the comune is
    /// the invited one; the invite is then used up. A signed-in caller is linked to the new org and gets the Auth0
    /// <c>Supplier</c> role (additive). Errors: 422 with the codes of <see cref="ISupplierService.RegisterAsync"/>,
    /// 409 <c>supplier_email_taken</c> (a supplier profile already has the email, SU-14: its owner links it with
    /// <c>POST /api/suppliers/claim</c>), 429 <c>rate_limited</c>.
    /// </summary>
    [HttpPost("register")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.PublicRegistration)]
    [ProducesResponseType(typeof(SupplierRegisterResponse), StatusCodes.Status201Created)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<SupplierRegisterResponse>> Register(
        [FromBody] SupplierRegisterRequest request,
        CancellationToken cancellationToken)
    {
        var userId = User.GetUserId();
        string? accountEmail = null;
        if (userId is not null)
        {
            (accountEmail, _) = await ResolveAccountEmailAsync(userId, needVerified: false);

            // The registration page is outside the app shell, so /api/users/me may not have run yet: create the
            // caller's User row now, otherwise the new org could not be linked to it.
            if (accountEmail is not null)
                await userService.GetCurrentUserAsync(userId, accountEmail, string.Empty, string.Empty);
        }

        var registration = await supplierService.RegisterAsync(
            new SupplierRegistration(
                request.Email,
                request.LegalName,
                request.Phone,
                request.ComuneCode,
                request.InviteToken,
                userId,
                accountEmail),
            cancellationToken);
        var org = registration.Org;

        logger.LogInformation(
            "Supplier registered: {OrgId} for {MaskedEmail}", org.Id, LogRedaction.MaskEmail(request.Email));

        // Registration is the moment the supplier link is created: assign the Supplier role in
        // Auth0 once, here (additive — host/admin roles are preserved). The outcome is returned
        // instead of being swallowed; backend supplier access already works through the DB link.
        Auth0SyncResult? roleSync = null;
        if (userId is not null)
        {
            authorizationCache.Invalidate(userId);
            roleSync = await auth0Management.AssignRoleAsync(userId, UserRole.Supplier, cancellationToken);
        }

        return CreatedAtAction(nameof(Register), new SupplierRegisterResponse
        {
            OrgId = org.Id,
            AuthRedirectUrl = "/supplier/activation",
            RolesSynced = roleSync?.Succeeded == true,
            RolesSyncError = roleSync is { Succeeded: false } ? roleSync.ErrorCode : null,
            ClaimToken = registration.Claim?.Token,
            ClaimExpiresAt = registration.Claim?.ExpiresAt,
        });
    }

    /// <summary>
    /// Links the signed-in account to a supplier profile registered anonymously (SU-02, A4-02), then assigns the Auth0
    /// <c>Supplier</c> role (additive, FD-14). With <c>claimToken</c> (from the anonymous registration) the account email
    /// must be the registered one; without it the account email must be verified by Auth0 and match exactly one
    /// unclaimed profile. Never a link by an unverified email (A4-23, A1-13). Idempotent: a caller already linked gets
    /// the same org and a new role-sync attempt. Errors: 422 and 409 with the codes of
    /// <see cref="ISupplierService.ClaimAsync"/>.
    /// </summary>
    [HttpPost("claim")]
    [Authorize(Policy = CasazenPolicies.Authenticated)]
    [ProducesResponseType(typeof(SupplierClaimResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status409Conflict)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SupplierClaimResponse>> Claim(
        [FromBody] SupplierClaimRequest request,
        CancellationToken cancellationToken)
    {
        var userId = User.GetUserId();
        if (userId is null)
            return Unauthorized();

        var hasToken = !string.IsNullOrWhiteSpace(request.ClaimToken);
        var (accountEmail, emailVerified) = await ResolveAccountEmailAsync(userId, needVerified: !hasToken);

        if (accountEmail is not null)
            await userService.GetCurrentUserAsync(userId, accountEmail, string.Empty, string.Empty);

        var result = await supplierService.ClaimAsync(
            new SupplierClaim(userId, accountEmail, emailVerified, request.ClaimToken),
            cancellationToken);

        // Every call retries the role (additive, FD-14): the client repeats the claim when the sync failed.
        authorizationCache.Invalidate(userId);
        var roleSync = await auth0Management.AssignRoleAsync(userId, UserRole.Supplier, cancellationToken);
        if (!roleSync.Succeeded)
        {
            logger.LogWarning(
                "Supplier org {OrgId} claimed by {UserId} but the Auth0 Supplier role was not assigned ({ErrorCode})",
                result.OrgId, userId, roleSync.ErrorCode);
        }

        return Ok(new SupplierClaimResponse
        {
            OrgId = result.OrgId,
            RedirectUrl = SupplierActivationPath,
            RolesSynced = roleSync.Succeeded,
            RolesSyncError = roleSync.Succeeded ? null : roleSync.ErrorCode,
        });
    }

    private const string SupplierActivationPath = "/app/supplier/activation";

    /// <summary>
    /// The invite of a link token (email, comune, categories, expiry), to pre-fill and lock the registration page.
    /// The token is in the body so it never appears in URLs or request logs. 422 <c>supplier_invite_invalid</c>
    /// (malformed or unknown), <c>supplier_invite_expired</c>, <c>supplier_invite_used</c>.
    /// </summary>
    [HttpPost("invites/lookup")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.PublicRead)]
    [ProducesResponseType(typeof(SupplierInviteLookupResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status400BadRequest)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<SupplierInviteLookupResponse>> LookupInvite(
        [FromBody] SupplierInviteLookupRequest request,
        CancellationToken cancellationToken)
    {
        var invite = await supplierService.GetInviteAsync(request.Token, cancellationToken);

        return Ok(new SupplierInviteLookupResponse
        {
            Email = invite.Email,
            ComuneCode = invite.ComuneCode,
            ComuneName = invite.ComuneName,
            Categories = invite.Categories,
            ExpiresAt = invite.ExpiresAt,
        });
    }

    [HttpGet("registration-options")]
    [AllowAnonymous]
    [EnableRateLimiting(RateLimitPolicies.PublicRead)]
    [ProducesResponseType(typeof(SupplierRegistrationOptionsResponse), StatusCodes.Status200OK)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status429TooManyRequests)]
    public async Task<ActionResult<SupplierRegistrationOptionsResponse>> GetRegistrationOptions(
        CancellationToken cancellationToken)
    {
        // The pilots as the official ISTAT list knows them (code and name), SU-04.
        var pilots = await pilotComuni.GetAsync(cancellationToken);
        return Ok(new SupplierRegistrationOptionsResponse
        {
            SelfServeEnabled = await pilotComuni.IsSelfServeEnabledAsync(cancellationToken),
            PilotComuni = pilots.Select(c => new SupplierPilotComuneDto { Code = c.Code, Name = c.Name }).ToList(),
        });
    }

    /// <summary>
    /// Email of the signed-in account and whether Auth0 verified it. Access token claims first (Auth0 Action); what they lack (Action not deployed yet) comes from Auth0 itself through the Management API, never
    /// from a stored copy, because these values bind invites and claims to the account. A verified flag read from Auth0
    /// counts only when Auth0 reports the same email as the token.
    /// </summary>
    private async Task<(string? Email, bool EmailVerified)> ResolveAccountEmailAsync(string userId, bool needVerified)
    {
        var email = GetAccountEmail(User);
        var verified = needVerified ? GetAccountEmailVerified(User) : null;
        if (email is not null && (!needVerified || verified is not null))
            return (email, verified == true);

        var profile = await auth0Management.GetUserProfileAsync(userId);
        var auth0Email = string.IsNullOrWhiteSpace(profile?.Email) ? null : profile.Email.Trim();
        if (email is null)
            email = auth0Email;
        if (verified is null && auth0Email is not null && string.Equals(auth0Email, email, StringComparison.OrdinalIgnoreCase))
            verified = profile!.EmailVerified;

        return (email, verified == true);
    }

    private static string? GetAccountEmail(ClaimsPrincipal user) =>
        new[] { AccountEmailClaim, "email", ClaimTypes.Email }
            .Select(user.FindFirstValue)
            .FirstOrDefault(value => !string.IsNullOrWhiteSpace(value))
            ?.Trim();

    private static bool? GetAccountEmailVerified(ClaimsPrincipal user)
    {
        var value = new[] { AccountEmailVerifiedClaim, "email_verified" }
            .Select(user.FindFirstValue)
            .FirstOrDefault(v => !string.IsNullOrWhiteSpace(v));
        return bool.TryParse(value?.Trim(), out var verified) ? verified : null;
    }

    private const string AccountEmailClaim = "https://casazen.app/email";
    private const string AccountEmailVerifiedClaim = "https://casazen.app/email_verified";

    /// <summary>
    /// Returns <c>Active</c> suppliers for a comune, property, or all accessible short-rental municipalities. Hosts only (<c>property.read</c>, TN-3); with
    /// <c>propertyId</c> the property is authorized as a <see cref="HostResource"/>. <c>category</c> is a code of
    /// <c>GET /api/service-categories</c>: only suppliers that declared it are returned, an unknown code is a 422
    /// <c>invalid_service_category</c> (SU-03). Since SR-09a each supplier also carries what a host weighs: up to three published
    /// <c>services</c>, the lowest <c>priceFromCents</c>, the measured <c>medianResponseMinutes</c>, the <c>verified</c> badge (an
    /// active profile with a VAT number, never the number itself) and the <c>showcaseSlug</c>; <c>q</c> keeps the suppliers whose
    /// name, category (code, Italian or English name) or service name matches, whatever the case and the accents, and <c>sort</c>
    /// (<c>recommended</c> by default, <c>name</c>, <c>price</c>, <c>response</c>) orders them: <c>recommended</c> is the ranking of
    /// SP-REL (load, bio, reliability), with the first supplier marked <c>recommended</c> when it is strictly ahead of the next. The
    /// enrichment is two reads for the whole list, whatever its size, and does not depend on the showcase flag.
    /// </summary>
    [HttpGet]
    [Authorize(Policy = CasazenPolicies.PropertyRead)]
    [ProducesResponseType(typeof(PagedResultDto<SupplierPickerDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PagedResultDto<SupplierPickerDto>>> GetSuppliers(
        [FromQuery] GetSuppliersQuery query,
        [FromServices] ISupplierServiceCatalogService catalog,
        [FromServices] ISupplierKpiService kpis,
        [FromServices] ISupplierMatchService matcher,
        [FromServices] IHostScopeResolver hostScopeResolver,
        CancellationToken cancellationToken)
    {
        if (!SupplierPickerSearch.TryParseSort(query.Sort, out var sort))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "SupplierSortInvalid");

        var (targets, failure) = await ResolveSearchTargetsAsync(
            query.PropertyId, query.Comune, query.AccountScope, hostScopeResolver, cancellationToken);
        if (failure is not null)
            return failure;

        var (suppliers, hostOriginIds, distances) = await PickerSuppliersAsync(
            query.IncludeTrusted, query.PropertyId, query.AccountScope, hostScopeResolver, targets, query.Category, cancellationToken);

        var listed = await comuneDirectory.GetByIstatCodesAsync(
            suppliers.SelectMany(SupplierComuniView.LookupCodes), cancellationToken);

        var orgIds = suppliers.Select(sp => sp.OrgId).ToList();
        var services = await catalog.ListPickerServicesAsync(orgIds, cancellationToken);
        var medians = await kpis.GetMedianResponseMinutesBatchAsync(orgIds, cancellationToken);
        var jobsDone = await kpis.CountJobsDoneBatchAsync(orgIds, cancellationToken);
        var ratings = await RatingsAsync(kpis, orgIds, cancellationToken);

        var scores = sort == SupplierPickerSort.Recommended
            ? await matcher.ScoresAsync(suppliers, ServiceRequestUrgency.Normal, cancellationToken)
            : null;

        var items = SupplierPickerSearch.Apply(
            suppliers.Select(sp => SupplierPickerDto.From(
                sp,
                listed,
                services.TryGetValue(sp.OrgId, out var published) ? published : [],
                medians.GetValueOrDefault(sp.OrgId), hostOrigin: hostOriginIds?.Contains(sp.OrgId),
                completedJobs: jobsDone.GetValueOrDefault(sp.OrgId), rating: ratings.GetValueOrDefault(sp.OrgId))),
            query.Q,
            sort,
            services,
            scores, distances);

        return Ok(new PagedResultDto<SupplierPickerDto>
        {
            Items = items,
            TotalCount = items.Count,
            Page = 1,
            PageSize = items.Count,
        });
    }

    [HttpGet("{orgId:guid}")]
    [Authorize(Policy = CasazenPolicies.PropertyRead)]
    [ProducesResponseType(typeof(SupplierPickerDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SupplierPickerDto>> GetSupplier(
        Guid orgId,
        [FromQuery] Guid? propertyId,
        [FromQuery] string? comune,
        [FromQuery] bool accountScope,
        [FromServices] IHostScopeResolver hostScopeResolver,
        [FromServices] ISupplierServiceCatalogService catalog,
        [FromServices] ISupplierKpiService kpis,
        CancellationToken cancellationToken, [FromQuery] bool includeTrusted = false)
    {
        var (targets, failure) = await ResolveSearchTargetsAsync(propertyId, comune, accountScope, hostScopeResolver, cancellationToken);
        if (failure is not null)
            return failure;

        var choices = await PickerSuppliersAsync(includeTrusted, propertyId, accountScope, hostScopeResolver, targets, null, cancellationToken);
        var supplier = choices.Suppliers.FirstOrDefault(sp => sp.OrgId == orgId);
        if (supplier is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ServiceRequestErrorCodes.SupplierNotFound, ServiceRequestErrorCodes.SupplierNotFoundMessageKey);

        var listed = await comuneDirectory.GetByIstatCodesAsync(SupplierComuniView.LookupCodes(supplier), cancellationToken);
        var services = await catalog.ListPickerServicesAsync([orgId], cancellationToken);
        var medians = await kpis.GetMedianResponseMinutesBatchAsync([orgId], cancellationToken);
        var ratings = await RatingsAsync(kpis, [orgId], cancellationToken);

        return Ok(SupplierPickerDto.From(
            supplier,
            listed,
            services.TryGetValue(orgId, out var published) ? published : [],
            medians.GetValueOrDefault(orgId),
            maxServices: int.MaxValue, hostOrigin: choices.HostOriginIds?.Contains(orgId),
            completedJobs: await kpis.CountJobsDoneAsync(orgId, cancellationToken), rating: ratings.GetValueOrDefault(orgId)));
    }

    /// <summary>
    /// Which suppliers of the same search as <c>GET /api/suppliers</c> have a free slot from today to six days from now (Rome). Read on its own
    /// because it plans the calendar of every supplier: the list does not wait for it.
    /// </summary>
    [HttpGet("availability")]
    [Authorize(Policy = CasazenPolicies.PropertyRead)]
    [ProducesResponseType(typeof(SupplierWeekAvailabilityDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status401Unauthorized)]
    [ProducesResponseType(StatusCodes.Status403Forbidden)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(typeof(ProblemDetails), StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SupplierWeekAvailabilityDto>> GetWeekAvailability(
        [FromQuery] GetSuppliersQuery query,
        [FromServices] ISupplierWeekAvailabilityService availability,
        [FromServices] IHostScopeResolver hostScopeResolver,
        CancellationToken cancellationToken)
    {
        var (targets, failure) = await ResolveSearchTargetsAsync(
            query.PropertyId, query.Comune, query.AccountScope, hostScopeResolver, cancellationToken);
        if (failure is not null)
            return failure;

        var choices = await PickerSuppliersAsync(
            query.IncludeTrusted, query.PropertyId, query.AccountScope, hostScopeResolver, targets, query.Category, cancellationToken);
        var week = await availability.FindAsync(choices.Suppliers.Select(sp => sp.OrgId).ToList(), query.Category, cancellationToken);

        return Ok(new SupplierWeekAvailabilityDto(week.From, week.To, week.SupplierOrgIds));
    }

    private async Task<IReadOnlyDictionary<Guid, SupplierRating>> RatingsAsync(
        ISupplierKpiService kpis, IReadOnlyCollection<Guid> orgIds, CancellationToken cancellationToken) =>
        features.IsEnabled(FeatureFlags.SupplierRatings)
            ? await kpis.GetRatingsBatchAsync(orgIds, cancellationToken)
            : new Dictionary<Guid, SupplierRating>();

    private async Task<PropertySupplierChoices> PickerSuppliersAsync(bool includeTrusted, Guid? propertyId, bool accountScope,
        IHostScopeResolver hostScopeResolver, IReadOnlyCollection<ComuneTarget> targets, string? category, CancellationToken ct)
    {
        if (includeTrusted && propertyId is { } property && await orgContextResolver.GetOrProvisionOrgIdAsync(ct) is { } org)
        {
            Response.Headers.CacheControl = "private, no-store";
            return await supplierService.GetActiveForPropertyAsync(org, property, targets, category, ct);
        }

        // The host's own suppliers for a request made for no property: only for who may make one, a member that reaches the whole org.
        if (includeTrusted && propertyId is null && accountScope && features.IsEnabled(FeatureFlags.ServiceRequestWithoutProperty)
            && await orgContextResolver.GetOrProvisionOrgIdAsync(ct) is { } orgId
            && await hostScopeResolver.ResolveHostScopeAsync(User, orgId, ct) is { IsOrgWide: true })
        {
            Response.Headers.CacheControl = "private, no-store";
            return await supplierService.GetActiveForOrgAsync(orgId, targets, category, ct);
        }

        return await supplierService.GetActiveByComuniAsync(targets, category, ct);
    }

    private async Task<(IReadOnlyCollection<ComuneTarget> Targets, ActionResult? Failure)> ResolveSearchTargetsAsync(
        Guid? propertyId,
        string? comune,
        bool accountScope,
        IHostScopeResolver hostScopeResolver,
        CancellationToken cancellationToken)
    {
        if (propertyId is null && string.IsNullOrWhiteSpace(comune) && accountScope)
        {
            if (await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken) is not { } orgId
                || await hostScopeResolver.ResolveHostScopeAsync(User, orgId, cancellationToken) is not { } scope)
                return ([], Forbid());

            Response.Headers.CacheControl = "private, no-store";
            var locations = await db.Properties.AsNoTracking()
                .Where(p => p.OrgId == orgId && p.RentalMode == RentalMode.Short && (p.IsActive ||
                    db.OctorateListingMappings.Any(m => m.OrgId == p.OrgId && m.PropertyId == p.Id &&
                        m.Status == OctorateMappingStatus.Confirmed)))
                .InScope(scope)
                .Select(p => new { p.ComuneIstatCode, p.City, p.Latitude, p.Longitude, p.RegionCode, p.Country })
                .Distinct()
                .ToListAsync(cancellationToken);
            return (locations.Select(p => ComuneTarget.ForLocation(p.ComuneIstatCode, p.City, p.Latitude, p.Longitude, p.RegionCode, p.Country)).ToList(), null);
        }

        var target = ComuneTarget.FromInput(comune);
        if (propertyId is Guid pid)
        {
            var orgId = await orgContextResolver.GetOrProvisionOrgIdAsync(cancellationToken);
            if (orgId is null)
                return ([], Unauthorized());

            var property = await db.Properties
                .AsNoTracking()
                .FirstOrDefaultAsync(p => p.Id == pid && p.OrgId == orgId.Value, cancellationToken);

            if (property is null)
                return ([], this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "PropertyNotFound"));

            if (!await authorizationService.IsAuthorizedAsync(User, HostResource.ForProperty(property), PropertyOperations.Read))
                return ([], Forbid());

            target = ComuneTarget.ForProperty(property);
        }

        return target.IsEmpty
            ? ([], this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "SupplierSearchTargetRequired"))
            : ([target], null);
    }
}
