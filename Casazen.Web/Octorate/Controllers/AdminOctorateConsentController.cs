using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Octorate;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs;
using Casazen.Web.Infrastructure;
using Hangfire;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/admin/octorate-preparation/organizations/{orgId:guid}/consent")]
[FeatureGate(FeatureFlags.OctorateConnector)]
[Authorize(Policy = CasazenPolicies.AdminOnly)]
public sealed class AdminOctorateConsentController(IServiceScopeFactory scopes, IBackgroundJobClient jobs) : ControllerBase
{
    [HttpPost("start")]
    public async Task<ActionResult<OctorateConnectStartResponse>> Start(Guid orgId, CancellationToken ct)
    {
        if (User.GetUserId() is not { Length: > 0 } staff)
            return Forbid();
        if (orgId == Guid.Empty)
            return this.ApiProblem(400, "octorate_managed_consent_unavailable", "OctorateManagedConsentUnavailable");

        Response.Headers.CacheControl = "no-store";
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        var consent = scope.ServiceProvider.GetRequiredService<OctorateManagedConsentService>();
        return Ok(new OctorateConnectStartResponse(await consent.StartAsync(orgId, staff, ct)));
    }

    [HttpPost("complete")]
    public async Task<ActionResult<StaffConsentVerification>> Complete(Guid orgId, OctorateConnectCompleteRequest input, CancellationToken ct)
    {
        if (User.GetUserId() is not { Length: > 0 } staff)
            return Forbid();
        if (orgId == Guid.Empty)
            return this.ApiProblem(400, "octorate_managed_consent_unavailable", "OctorateManagedConsentUnavailable");

        Response.Headers.CacheControl = "no-store";
        await using var scope = scopes.CreateAsyncScope();
        scope.ServiceProvider.GetRequiredService<IBackgroundTenantScope>().EnterOrg(orgId);
        var consent = scope.ServiceProvider.GetRequiredService<OctorateManagedConsentService>();
        try
        {
            var outcome = await consent.CompleteAsync(orgId, staff, input.Code, input.State, ct);
            foreach (var batch in outcome.Pending.GroupBy(row => row.BatchId))
            {
                var batchId = batch.Key;
                var rowIds = batch.Select(row => row.RowId).ToArray();
                jobs.Enqueue<OctoratePreparationService>(svc => svc.VerifySelectionsAsync(batchId, rowIds, CancellationToken.None));
            }
            return Ok(new StaffConsentVerification(outcome.VerifiedCount));
        }
        catch (OctorateManagedConsentRefusedException ex)
        {
            var problem = ApiProblemDetails.Create(HttpContext, ex.ResponseStatusCode, ex.Code, ex.MessageKey);
            problem.Extensions["upstreamStatus"] = ex.OctorateStatusCode;
            if (ex.UpstreamType is not null)
                problem.Extensions["upstreamType"] = ex.UpstreamType;
            if (ex.AccommodationId is not null)
                problem.Extensions["accommodationId"] = ex.AccommodationId;
            return new ObjectResult(problem) { StatusCode = ex.ResponseStatusCode, ContentTypes = { ApiProblemDetails.ContentType } };
        }
    }
}

public sealed record StaffConsentVerification(int VerifiedCount);
