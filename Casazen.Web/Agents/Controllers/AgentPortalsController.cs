using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Validation;
using Casazen.Web.Agents.DTOs;
using Casazen.Web.Agents.Mapping;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Agents.Controllers;

[ApiController]
[Route("api/agents/portals")]
[FeatureGate(FeatureFlags.AgentBrowser)]
[FeatureGate(FeatureFlags.AgentEngine)]
[Authorize(Policy = CasazenPolicies.AgentsRead)]
[PrivateAnswer]
public sealed class AgentPortalsController(IPortalConnectionService portals, IPortalAssistedAccess assisted, AgentPortalDtoMapper mapper, ITenantContext tenant) : AgentControllerBase(tenant)
{
    private const int MaxBody = 32_768;

    [HttpGet]
    public async Task<ActionResult<IReadOnlyList<AgentPortalDto>>> List(CancellationToken ct) => Ok((await portals.ListAsync(OrgId, UserId, ct)).Select(mapper.Portal).ToList());

    [HttpGet("sites")]
    public ActionResult<AgentPortalSitesDto> Sites() => Ok(mapper.Sites());

    [HttpGet("{id:guid}")]
    public async Task<ActionResult<AgentPortalDto>> Get(Guid id, CancellationToken ct) => Ok(mapper.Portal(await portals.GetAsync(OrgId, UserId, id, ct)));

    [HttpGet("{id:guid}/accesses")]
    public async Task<ActionResult<IReadOnlyList<AgentPortalAccessDto>>> Accesses(Guid id, CancellationToken ct) =>
        Ok((await portals.HistoryAsync(OrgId, UserId, id, ct)).Select(mapper.Access).ToList());

    [HttpGet("{id:guid}/receipts/{fileName}")]
    public async Task<IActionResult> Receipt(Guid id, string fileName, CancellationToken ct) =>
        await portals.OpenReceiptAsync(OrgId, UserId, id, fileName, ct) is { } file ? File(file.Content, file.ContentType, file.FileName) : NotFound();

    [HttpPost]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [RequestSizeLimit(MaxBody)]
    public async Task<ActionResult<AgentPortalDto>> Create([FromBody] AgentPortalInputDto dto, CancellationToken ct)
    {
        if (!TryDraft(dto, out var draft))
            return AccessInvalid();
        var view = await portals.CreateAsync(OrgId, UserId, draft, ct);
        return CreatedAtAction(nameof(Get), new { id = view.Connection.Id }, mapper.Portal(view));
    }

    [HttpPatch("{id:guid}")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [RequestSizeLimit(MaxBody)]
    public async Task<ActionResult<AgentPortalDto>> Update(Guid id, [FromBody] AgentPortalInputDto dto, CancellationToken ct) =>
        TryDraft(dto, out var draft) ? Ok(mapper.Portal(await portals.UpdateAsync(OrgId, UserId, id, draft, ct))) : AccessInvalid();

    [HttpDelete("{id:guid}")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<IActionResult> Delete(Guid id, CancellationToken ct)
    {
        await portals.DeleteAsync(OrgId, UserId, id, ct);
        return NoContent();
    }

    [HttpPost("{id:guid}/test")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<ActionResult<AgentPortalDto>> Test(Guid id, CancellationToken ct) => Ok(mapper.Portal(await portals.TestAsync(OrgId, UserId, id, ct)));

    [HttpPost("{id:guid}/code")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [RequestSizeLimit(MaxBody)]
    public async Task<ActionResult<AgentPortalDto>> Code(Guid id, [FromBody] AgentPortalCodeDto dto, CancellationToken ct) =>
        Ok(mapper.Portal(await portals.EnterCodeAsync(OrgId, UserId, id, dto.Code, ct)));

    [HttpPost("{id:guid}/revoke")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<ActionResult<AgentPortalDto>> Revoke(Guid id, CancellationToken ct) => Ok(mapper.Portal(await portals.RevokeAsync(OrgId, UserId, id, ct)));

    [HttpPost("{id:guid}/spid-consent")]
    [FeatureGate(FeatureFlags.AgentSpidAccess)]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [RequestSizeLimit(MaxBody)]
    public async Task<ActionResult<AgentPortalDto>> ConsentToSpid(Guid id, [FromBody] AgentSpidConsentDto dto, CancellationToken ct) =>
        Ok(mapper.Portal(await portals.ConsentToSpidAsync(OrgId, UserId, id, new SpidConsentDraft(dto.ConsentTextVersion, dto.IsMine, dto.Provider, dto.Username, dto.Password), ct)));

    // Without the gate of SPID: taking back an identity must work also after the function was turned off.
    [HttpDelete("{id:guid}/spid-consent")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<ActionResult<AgentPortalDto>> StopSpid(Guid id, CancellationToken ct) => Ok(mapper.Portal(await portals.StopSpidAsync(OrgId, UserId, id, ct)));

    [HttpPost("credential-request")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [RequestSizeLimit(MaxBody)]
    public async Task<ActionResult<AgentPortalRequestDto>> RequestCredentials([FromBody] AgentPortalRequestInputDto dto, CancellationToken ct) =>
        Ok(AgentPortalDtoMapper.Request(await portals.RequestCredentialsAsync(OrgId, UserId, dto.PortalKey ?? string.Empty, dto.PropertyIds, dto.Send, ct)));

    [HttpPost("{id:guid}/assisted-session")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<ActionResult<AgentAssistedSessionDto>> StartAssisted(Guid id, [FromBody] AgentAssistedSizeDto? size, CancellationToken ct) =>
        Ok(Assisted(id, await assisted.StartAsync(OrgId, UserId, id, size?.Width, size?.Height, ct)));

    [HttpGet("{id:guid}/assisted-session")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<ActionResult<AgentAssistedSessionDto>> AssistedState(Guid id, CancellationToken ct) => Ok(Assisted(id, await assisted.StateAsync(OrgId, UserId, id, ct)));

    [HttpGet("{id:guid}/assisted-session/frame")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> AssistedFrame(Guid id, CancellationToken ct) =>
        await assisted.FrameAsync(OrgId, UserId, id, ct) is { Image: { } image } ? File(image, "image/jpeg") : NotFound();

    [HttpPost("{id:guid}/assisted-session/input")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    [RequestSizeLimit(4_096)]
    public async Task<IActionResult> AssistedInput(Guid id, [FromBody] AgentAssistedInputDto dto, CancellationToken ct)
    {
        await assisted.InputAsync(OrgId, UserId, id, new PortalBrowserAction(dto.Kind ?? string.Empty) { X = dto.X, Y = dto.Y, Value = dto.Value }, ct);
        return NoContent();
    }

    [HttpDelete("{id:guid}/assisted-session")]
    [Authorize(Policy = CasazenPolicies.AgentsWrite)]
    public async Task<IActionResult> StopAssisted(Guid id, CancellationToken ct)
    {
        await assisted.StopAsync(OrgId, UserId, id, ct);
        return NoContent();
    }

    private static AgentAssistedSessionDto Assisted(Guid id, PortalAssistedView view) =>
        new(AgentDtoMapper.NameOf(view.State), view.ExpiresAt, view.Host, view.State == PortalAssistedState.Open ? $"/api/agents/portals/{id:D}/assisted-session/frame" : null);

    private static bool TryDraft(AgentPortalInputDto dto, out PortalConnectionDraft draft)
    {
        draft = new PortalConnectionDraft();
        PortalAccessKind? kind = null;
        if (dto.AccessKind is not null)
        {
            if (!EnumNames.TryParseDefined<PortalAccessKind>(dto.AccessKind, out var known))
                return false;
            kind = known;
        }

        draft = new PortalConnectionDraft
        {
            PortalKey = dto.PortalKey,
            Label = dto.Label,
            PropertyIds = dto.PropertyIds,
            AccessKind = kind,
            UserName = dto.Username,
            Password = dto.Password,
            TotpKey = dto.OtpSecret,
            AllowedOperations = dto.AllowedOperations,
            DelegateUserId = dto.DelegateUserId,
            ConsentTextVersion = dto.ConsentTextVersion,
        };
        return true;
    }

    private ObjectResult AccessInvalid() => this.ApiProblem(StatusCodes.Status400BadRequest, "portal_access_invalid", "PortalAccessInvalid");
}
