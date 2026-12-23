using System.ComponentModel.DataAnnotations;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.OrgTeam;
using Casazen.Core.Services;
using Casazen.Core.Validation;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs;
using Casazen.Web.DTOs.Admin;
using Casazen.Web.DTOs.Orgs;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/[controller]")]
[Authorize(Policy = CasazenPolicies.AdminOnly)]
public class AdminController(
    IAdminService adminService,
    IOrgService orgService,
    IEntitlementService entitlementService,
    ILogger<AdminController> logger) : ControllerBase
{
    public const string PlanTierLegacyCode = "billing_plan_tier_legacy";

    [FeatureGate(FeatureFlags.StaffConsole)]
    [HttpGet("overview")]
    public async Task<ActionResult<AdminOverview>> GetOverview(CancellationToken cancellationToken) =>
        Ok(await adminService.GetOverviewAsync(cancellationToken));

    [FeatureGate(FeatureFlags.StaffConsole)]
    [HttpGet("workspaces")]
    [ProducesResponseType(typeof(PagedResultDto<AdminWorkspaceDto>), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    public async Task<ActionResult<PagedResultDto<AdminWorkspaceDto>>> GetWorkspaces(
        [FromQuery] string? search = null,
        [FromQuery] string? subscriptionStatus = null,
        [FromQuery] string? planTier = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20,
        CancellationToken cancellationToken = default,
        [FromServices] IFeatureFlags? flags = null,
        [FromQuery] bool? longRentInternal = null)
    {
        var longRent = flags?.IsEnabled(FeatureFlags.LongRentInternal) == true;
        search = search?.Trim();
        if (search?.Length > 255)
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "ValidationError");

        SubscriptionStatus? status = null;
        if (!string.IsNullOrWhiteSpace(subscriptionStatus))
        {
            if (!EnumNames.TryParseDefined<SubscriptionStatus>(subscriptionStatus, out var parsed))
                return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "ValidationError");
            status = parsed;
        }

        PlanTier? tier = null;
        if (!string.IsNullOrWhiteSpace(planTier))
        {
            if (!PlanCatalog.TryParseTier(planTier, out var parsed))
                return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "BillingPlanTierUnknown");
            tier = parsed;
        }

        page = Math.Max(1, page);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var (items, total) = await adminService.GetWorkspacesAsync(
            search, status, tier, page, pageSize, cancellationToken, longRent ? longRentInternal : null);
        return Ok(new PagedResultDto<AdminWorkspaceDto>
        {
            Items = items.Select(item => AdminWorkspaceDto.From(item, entitlementService, flags)).ToList(),
            TotalCount = total,
            Page = page,
            PageSize = pageSize,
        });
    }

    [HttpGet("stats")]
    public async Task<ActionResult<AdminStatsDto>> GetStats()
    {
        logger.LogInformation("Admin stats requested");

        var stats = await adminService.GetStatsAsync();
        return Ok(new AdminStatsDto
        {
            TotalProperties = stats.TotalProperties,
            ActiveProperties = stats.ActiveProperties,
            TotalBookings = stats.TotalBookings,
            BookingsThisMonth = stats.BookingsThisMonth,
            UpcomingCheckIns = stats.UpcomingCheckIns,
            TotalRevenue = stats.TotalRevenue,
            CinCompliance = new CinComplianceStats
            {
                Valid = stats.CinValid,
                Missing = stats.CinMissing,
                Invalid = stats.CinInvalid,
                Total = stats.CinTotal
            },
            OtaSyncHealth = new OtaSyncHealth
            {
                Synced = stats.OtaSynced,
                Failed = stats.OtaFailed,
                NeverSynced = stats.OtaNeverSynced
            }
        });
    }

    [HttpGet("cin-compliance")]
    public async Task<ActionResult<PagedResultDto<CinComplianceItemDto>>> GetCinCompliance(
        [FromQuery] string? cinStatus = null,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20)
    {
        if (!string.IsNullOrWhiteSpace(cinStatus) &&
            cinStatus != "valid" && cinStatus != "missing" && cinStatus != "invalid")
        {
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "CinStatusUnknown");
        }

        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);

        var (items, total) = await adminService.GetCinComplianceAsync(cinStatus, page, pageSize);
        return Ok(new PagedResultDto<CinComplianceItemDto>
        {
            Items = items.Select(i => new CinComplianceItemDto
            {
                PropertyId = i.PropertyId,
                PropertyName = i.PropertyName,
                OwnerId = i.OwnerId,
                OwnerEmail = i.OwnerEmail,
                CinCode = i.CinCode,
                CinStatus = i.CinStatus,
                City = i.City,
                OwnerName = i.OwnerName,
                OrgId = i.OrgId,
                OrgName = i.OrgName,
            }),
            TotalCount = total,
            Page = page,
            PageSize = pageSize
        });
    }

    [HttpGet("ota-sync")]
    public async Task<ActionResult<PagedResultDto<OtaSyncItem>>> GetOtaSync(
        [FromQuery, Required, RegularExpression("^(synced|failed|neverSynced)$")] string status,
        CancellationToken cancellationToken,
        [FromQuery] int page = 1,
        [FromQuery] int pageSize = 20)
    {
        page = Math.Max(page, 1);
        pageSize = Math.Clamp(pageSize, 1, 100);
        var (items, total) = await adminService.GetOtaSyncAsync(status, page, pageSize, cancellationToken);
        return Ok(new PagedResultDto<OtaSyncItem> { Items = items, TotalCount = total, Page = page, PageSize = pageSize });
    }

    [HttpGet("jobs")]
    public async Task<ActionResult<IEnumerable<JobStatusDto>>> GetJobs()
    {
        var jobs = await adminService.GetJobStatusesAsync();
        return Ok(jobs.Select(j => new JobStatusDto
        {
            JobName = j.JobName,
            CronExpression = j.CronExpression,
            LastRun = j.LastRun,
            LastStatus = j.LastStatus,
            NextRun = j.NextRun
        }));
    }

    /// <summary>
    /// Updates an org's plan tier. Admin only. A plan driven by a live Stripe subscription is never overwritten
    /// (409 <c>managed_by_stripe</c>: the next webhook would silently undo it, A1-41), and without a subscription a
    /// paid tier would not take effect (<see cref="IEntitlementService.ResolvePaidTier"/>), so an upgrade is
    /// refused with 409 <c>subscription_required</c> instead of reporting a change that does nothing (#274). The open access
    /// (<c>Entitlement:OpenAccess</c>, BL-01) changes none of this: the rules compare with the tier the org pays for.
    /// </summary>
    [HttpPatch("orgs/{orgId:guid}/plan")]
    [ProducesResponseType(typeof(EntitlementDto), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status400BadRequest)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<EntitlementDto>> UpdateOrgPlan(
        Guid orgId,
        [FromBody] UpdateOrgPlanDto dto,
        CancellationToken cancellationToken,
        [FromServices] IFeatureFlags? flags = null)
    {
        if (!PlanCatalog.TryParseTier(dto.PlanTier, out var planTier))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ProblemCodes.ValidationError, "BillingPlanTierUnknown");

        // Price list 3.8 sells only Host Base and Agency Base: staff cannot move an org onto a plan that is no longer sold.
        if (flags?.IsEnabled(FeatureFlags.PlanCatalogV38) == true && Casazen.Core.Billing.Services.PlanCatalogV38.IsLegacy(planTier))
            return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, PlanTierLegacyCode, "BillingPlanTierLegacy");

        logger.LogInformation("Admin plan change requested for org {OrgId} -> {PlanTier}", orgId, planTier);

        var org = await orgService.GetByIdAsync(orgId, cancellationToken);
        if (org is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "OrganizationNotFound");

        var outcome = PlanChangePolicy.EvaluateManualChange(org, entitlementService.ResolvePaidTier(org), planTier);
        if (outcome != ManualPlanChangeOutcome.Allowed)
        {
            logger.LogWarning(
                "Admin plan change for org {OrgId} -> {PlanTier} refused: {Outcome}", orgId, planTier, outcome);
            return outcome == ManualPlanChangeOutcome.ManagedByStripe
                ? this.ApiProblem(StatusCodes.Status409Conflict, PlanProblemCodes.ManagedByStripe, "ManagedByStripe")
                : this.ApiProblem(StatusCodes.Status409Conflict, PlanProblemCodes.SubscriptionRequired, "SubscriptionRequired");
        }

        var updated = await orgService.UpdatePlanTierAsync(
            orgId, planTier, User.GetUserId(), PlanChangeSource.Staff, cancellationToken);
        if (updated is null)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "OrganizationNotFound");

        var entitlement = await entitlementService.GetEntitlementAsync(orgId, cancellationToken);
        return Ok(new EntitlementDto
        {
            OrgId = entitlement.OrgId,
            PlanTier = entitlement.PlanTier,
            OpenAccess = entitlement.OpenAccess,
            Limits = new EntitlementLimitsDto { MaxProperties = entitlement.MaxProperties },
            Usage = new EntitlementUsageDto { Properties = entitlement.PropertyCount },
            CanAddProperty = entitlement.CanAddProperty
        });
    }
}
