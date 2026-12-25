using System.Globalization;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Ross1000;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

/// <summary>The ROSS1000 month of a property day by day, its file to upload and the rooms of a day. It sends nothing: a day is sent by <see cref="Ross1000Controller"/>.</summary>
[ApiController]
[PrivateAnswer]
[FeatureGate(FeatureFlags.ComplianceWorkbench)]
[Route("api/properties/{propertyId:guid}/ross1000")]
[Authorize(Policy = CasazenPolicies.PropertyWrite)]
[Authorize(Policy = CasazenPolicies.GuestRead)]
public sealed class Ross1000MonthController(IHostResourceLookup hosts, IAuthorizationService auth, Ross1000DayService service) : ControllerBase
{
    [HttpGet("months/{month}")]
    public Task<IActionResult> Get(Guid propertyId, string month, CancellationToken ct) =>
        Run(propertyId, month, async (org, first) => Ok(await service.MonthAsync(org, propertyId, first, ct)), ct);

    [HttpGet("months/{month}/file")]
    public Task<IActionResult> Download(Guid propertyId, string month, CancellationToken ct) =>
        Run(propertyId, month, async (org, first) =>
        {
            var file = await service.FileAsync(org, propertyId, first, ct);
            return File(file.Content, "application/xml", file.FileName);
        }, ct);

    [HttpPut("{day}/capacity")]
    public Task<IActionResult> SaveCapacity(Guid propertyId, DateOnly day, Ross1000Capacity capacity, CancellationToken ct) =>
        Run(propertyId, day.ToString("yyyy-MM", CultureInfo.InvariantCulture), async (org, _) =>
        {
            await service.SaveCapacityAsync(org, propertyId, day, capacity, ct);
            return NoContent();
        }, ct);

    private async Task<IActionResult> Run(Guid propertyId, string month, Func<Guid, DateOnly, Task<IActionResult>> action, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(month + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var first))
            return this.ApiProblem(StatusCodes.Status400BadRequest, ReportRequestChecks.InvalidPeriodCode, "ReportInvalidPeriod");
        var resource = await hosts.ForPropertyAsync(propertyId, ct);
        if (resource == null) return NotFound();
        if (!await auth.IsAuthorizedAsync(User, resource, PropertyOperations.Write)) return Forbid();
        try
        {
            return await action(resource.OrgId, first);
        }
        catch (Ross1000Problem problem)
        {
            return Conflict(new { code = problem.Message, area = problem.Area });
        }
    }
}
