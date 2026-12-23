using System.Globalization;
using System.Text;
using Casazen.Core.Features;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/admin/platform-fiscal")]
[Authorize(Policy = CasazenPolicies.AdminOnly)]
[FeatureGate(FeatureFlags.PlatformFiscalAutomation)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class PlatformFiscalController(PlatformFiscalRegister register, PlatformFiscalAutomation automation, PlatformCommissionClosing closing, TimeProvider clock) : ControllerBase
{
    [HttpGet]
    public Task<PlatformFiscalPage> List([FromQuery] string? kind, [FromQuery] string? status, [FromQuery] int page = 1,
        [FromQuery] string? origin = null, [FromQuery] string? state = null, CancellationToken ct = default) =>
        register.ListAsync(null, kind, status, page, ct, origin: origin, state: state);

    [HttpGet("{id:guid}")]
    public async Task<IActionResult> Detail(Guid id, CancellationToken ct) =>
        await register.DetailAsync(id, User.GetUserId(), ct) is { } detail ? Ok(detail) : NotFound();

    [HttpGet("{id:guid}/xml")]
    public async Task<IActionResult> Xml(Guid id, [FromQuery] int? revision, CancellationToken ct) =>
        await register.XmlAsync(id, null, revision, ct) is { } file ? File(Encoding.UTF8.GetBytes(file.Content), "application/xml", file.FileName) : NotFound();

    public sealed record ActionRequest(string? RecipientCode, string? VatNumber, string? FiscalCode);

    private static string? Normalize(string? value) => string.IsNullOrWhiteSpace(value) ? null : value.Trim().ToUpperInvariant();

    [HttpPost("{id:guid}/actions/{operation}")]
    public async Task<IActionResult> Update(Guid id, string operation, [FromBody] ActionRequest request, CancellationToken ct)
    {
        if (User.GetUserId() is not { } actor) return Forbid();
        if (operation is not ("claim" or "correct" or "retry")) return BadRequest();
        return await automation.StaffActionAsync(id, actor, operation, Normalize(request.RecipientCode), ct, Normalize(request.VatNumber), Normalize(request.FiscalCode)) ? NoContent() : Conflict();
    }

    [HttpPost("months/{period}/close")]
    public async Task<IActionResult> Close(string period, CancellationToken ct)
    {
        if (!DateOnly.TryParseExact(period + "-01", "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var month)
            || month.Year is < 2000 or > 9998 || month.AddMonths(1) > RomeCalendar.DateInRome(clock.GetUtcNow().UtcDateTime)) return BadRequest();
        return Ok(new { created = await closing.CloseAsync(month, ct) });
    }
}
