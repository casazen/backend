using Casazen.Core.Features;
using Casazen.Core.Pricing.Contracts;
using Casazen.Core.Services;
using Casazen.Core.Users.Contracts;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Casazen.Web.Pricing.DTOs;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Pricing.Controllers;

[ApiController]
[Route("api/orgs/me/revenue-strategy")]
[Authorize(Policy = CasazenPolicies.OrgBillingAdmin)]
[FeatureGate(FeatureFlags.RevenueStrategy)]
[PrivateAnswer]
public sealed class RevenueStrategyController(
    IOrgContextResolver orgs,
    IRevenueStrategyService strategies,
    IUserReferenceLookup users) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(RevenueStrategyDto), StatusCodes.Status200OK)]
    public Task<IActionResult> Get(CancellationToken ct) => AnswerAsync(orgId => strategies.GetAsync(orgId, ct), ct);

    [HttpPut]
    [ProducesResponseType(typeof(RevenueStrategyDto), StatusCodes.Status200OK)]
    public Task<IActionResult> Put([FromBody] RevenueStrategyRequest request, CancellationToken ct) =>
        AnswerAsync(orgId => strategies.SaveAsync(orgId, request.ToValues(), request.ToHouses(), User.GetUserId(), ct), ct);

    [HttpPost("periods")]
    [ProducesResponseType(typeof(RevenueStrategyDto), StatusCodes.Status200OK)]
    public Task<IActionResult> AddPeriod([FromBody] RevenuePeriodRequest request, CancellationToken ct) =>
        AnswerAsync(orgId => strategies.AddPeriodAsync(orgId, request.ToInput(), User.GetUserId(), ct), ct);

    [HttpPut("periods/{id:guid}")]
    [ProducesResponseType(typeof(RevenueStrategyDto), StatusCodes.Status200OK)]
    public Task<IActionResult> ChangePeriod(Guid id, [FromBody] RevenuePeriodRequest request, CancellationToken ct) =>
        AnswerAsync(orgId => strategies.ChangePeriodAsync(orgId, id, request.ToInput(), User.GetUserId(), ct), ct);

    [HttpDelete("periods/{id:guid}")]
    [ProducesResponseType(typeof(RevenueStrategyDto), StatusCodes.Status200OK)]
    public Task<IActionResult> RemovePeriod(Guid id, CancellationToken ct) =>
        AnswerAsync(orgId => strategies.RemovePeriodAsync(orgId, id, User.GetUserId(), ct), ct);

    private async Task<IActionResult> AnswerAsync(Func<Guid, Task<RevenueStrategyView>> act, CancellationToken ct)
    {
        if (await orgs.GetOrProvisionOrgIdAsync(ct) is not { } orgId)
            return this.ApiProblem(StatusCodes.Status404NotFound, ProblemCodes.NotFound, "NoOrganizationAssigned");
        var strategy = await act(orgId);
        return Ok(RevenueStrategyDto.From(strategy, await users.FindAsync(strategy.UpdatedByUserId, ct)));
    }
}
