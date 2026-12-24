using Casazen.Core.Features;
using Casazen.Core.Platform.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Casazen.Web.Platform.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Platform.Controllers;

[ApiController]
[Route("api/admin")]
[Authorize(Policy = CasazenPolicies.AdminOnly)]
[FeatureGate(FeatureFlags.StaffConsole)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AdminConsoleController(
    IStaffConsoleSummaryService summary,
    IAdminService adminService,
    IFeatureFlags flags) : ControllerBase
{
    public const int NewWorkspaceCount = 5;
    private const string FailedJobState = "Failed";

    [HttpGet("nav-counts")]
    [ProducesResponseType(typeof(StaffNavCountsDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<StaffNavCountsDto>> GetNavCounts(CancellationToken cancellationToken)
    {
        var counts = await summary.GetNavCountsAsync(flags.IsEnabled(FeatureFlags.OctorateOnboarding), cancellationToken);
        var jobs = await adminService.GetJobStatusesAsync();
        return Ok(new StaffNavCountsDto(
            counts.InvoicesToCheck, counts.SupplierDisputes, counts.AssistRequests,
            jobs.Count(j => j.LastStatus == FailedJobState), counts.WorkspacesAttention));
    }

    [HttpGet("dashboard")]
    [ProducesResponseType(typeof(StaffDashboardDto), StatusCodes.Status200OK)]
    public async Task<ActionResult<StaffDashboardDto>> GetDashboard(
        CancellationToken cancellationToken, [FromServices] PlatformBillingSettingsService? platformSettings = null)
    {
        var workspaces = await summary.GetNewWorkspacesAsync(NewWorkspaceCount, cancellationToken);
        StaffPlatformInvoicingDto? invoicing = null;
        if (platformSettings is not null && flags.IsEnabled(FeatureFlags.PlatformFiscalAutomation))
        {
            var setup = await platformSettings.GetAsync(cancellationToken);
            var sent = await summary.GetPlatformInvoicingAsync(cancellationToken);
            invoicing = new StaffPlatformInvoicingDto(
                setup.Sandbox, setup.ChannelReady, setup.Settings.Enabled, sent.ToCheck, sent.Rejected, sent.LastSentAt);
        }

        return Ok(new StaffDashboardDto(
            [.. workspaces.Select(w => new StaffNewWorkspaceDto(w.OrgId, w.Name, w.ContactEmail, w.CreatedAt, w.OrgType.ToString(), w.Properties, w.ActivationState))],
            invoicing));
    }
}
