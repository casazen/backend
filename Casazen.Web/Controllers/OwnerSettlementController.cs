using Casazen.Core.Authorization;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Documents;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.Controllers;

/// <summary>
/// The settlement setup of the owners as the agencies had it in their previous software: the rules of each property, the companies that issue the payment slips
/// and the owner invoices, the company of each owner and the starting numbers, and the payment slip of a payout. Behind <c>Features:OwnerSettlementRules</c>
/// (404 while it is off); reading needs <c>agency.statement.view</c>, writing <c>agency.owner.financial.manage</c>, both with an org-wide reach.
/// </summary>
[ApiController]
[Route("api/owner-accounting")]
[Authorize(Policy = CasazenPolicies.AgencyStatementView)]
public class OwnerSettlementController(
    IOwnerSettlementSettingsService settings,
    IOwnerPayoutSlipService slips,
    IFeatureFlags featureFlags,
    IOrgContextResolver orgContextResolver,
    IHostScopeResolver hostScopeResolver) : ControllerBase
{
    [HttpGet("settlement/properties/{propertyId:guid}")]
    [ProducesResponseType(typeof(PropertySettlementSettings), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<PropertySettlementSettings>> GetProperty(Guid propertyId)
    {
        if (!Enabled)
            return NotFound();
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        return Ok(await settings.GetAsync(orgId, propertyId, HttpContext.RequestAborted));
    }

    [HttpPost("settlement/properties/{propertyId:guid}/preview")]
    [Authorize(Policy = CasazenPolicies.AgencyOwnerFinancialManage)]
    public async Task<ActionResult<PropertySettlementPreview>> PreviewProperty(
        Guid propertyId, [FromQuery] int year, [FromQuery] int month, [FromBody] PropertySettlementSettings body,
        [FromServices] IOwnerAccountingService accounting)
    {
        if (!Enabled)
            return NotFound();
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        return Ok(await accounting.PreviewPropertyAsync(orgId, propertyId, year, month, body, HttpContext.RequestAborted));
    }

    [HttpPut("settlement/properties/{propertyId:guid}")]
    [Authorize(Policy = CasazenPolicies.AgencyOwnerFinancialManage)]
    [ProducesResponseType(typeof(PropertySettlementSettings), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<PropertySettlementSettings>> SaveProperty(Guid propertyId, [FromBody] PropertySettlementSettings body)
    {
        if (!Enabled)
            return NotFound();
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        return Ok(await settings.SaveAsync(orgId, propertyId, body, User.GetUserId(), HttpContext.RequestAborted));
    }

    [HttpGet("companies")]
    [ProducesResponseType(typeof(IReadOnlyList<SettlementCompany>), StatusCodes.Status200OK)]
    public async Task<ActionResult<IReadOnlyList<SettlementCompany>>> Companies()
    {
        if (!Enabled)
            return NotFound();
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        return Ok(await settings.ListCompaniesAsync(orgId, HttpContext.RequestAborted));
    }

    [HttpPost("companies")]
    [Authorize(Policy = CasazenPolicies.AgencyOwnerFinancialManage)]
    [ProducesResponseType(typeof(SettlementCompany), StatusCodes.Status201Created)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SettlementCompany>> CreateCompany([FromBody] SettlementCompanyCommand command)
    {
        if (!Enabled)
            return NotFound();
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        var company = await settings.SaveCompanyAsync(orgId, null, command, User.GetUserId(), HttpContext.RequestAborted);
        return CreatedAtAction(nameof(Companies), null, company);
    }

    [HttpPut("companies/{companyId:guid}")]
    [Authorize(Policy = CasazenPolicies.AgencyOwnerFinancialManage)]
    [ProducesResponseType(typeof(SettlementCompany), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SettlementCompany>> UpdateCompany(Guid companyId, [FromBody] SettlementCompanyCommand command)
    {
        if (!Enabled)
            return NotFound();
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        return Ok(await settings.SaveCompanyAsync(orgId, companyId, command, User.GetUserId(), HttpContext.RequestAborted));
    }

    [HttpDelete("companies/{companyId:guid}")]
    [Authorize(Policy = CasazenPolicies.AgencyOwnerFinancialManage)]
    [ProducesResponseType(StatusCodes.Status204NoContent)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<IActionResult> DeleteCompany(Guid companyId)
    {
        if (!Enabled)
            return NotFound();
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        await settings.DeleteCompanyAsync(orgId, companyId, HttpContext.RequestAborted);
        return NoContent();
    }

    [HttpPost("companies/{companyId:guid}/logo")]
    [Authorize(Policy = CasazenPolicies.AgencyOwnerFinancialManage)]
    [RequestSizeLimit(DocumentLogoReader.MaxBytes + 65536)]
    [RequestFormLimits(MultipartBodyLengthLimit = DocumentLogoReader.MaxBytes + 65536)]
    [ProducesResponseType(typeof(SettlementCompany), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status422UnprocessableEntity)]
    public async Task<ActionResult<SettlementCompany>> UploadLogo(Guid companyId, IFormFile? file)
    {
        if (!Enabled)
            return NotFound();
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        if (file is null || file.Length is 0 or > DocumentLogoReader.MaxBytes)
            return BadRequest();

        using var buffer = new MemoryStream();
        await file.CopyToAsync(buffer, HttpContext.RequestAborted);
        return Ok(await settings.SetLogoAsync(orgId, companyId, buffer.ToArray(), User.GetUserId(), HttpContext.RequestAborted));
    }

    [HttpGet("companies/{companyId:guid}/counters")]
    [ProducesResponseType(typeof(SettlementCounters), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<SettlementCounters>> Counters(Guid companyId, [FromQuery] int year)
    {
        if (!Enabled)
            return NotFound();
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        return Ok(await settings.GetCountersAsync(orgId, companyId, year, HttpContext.RequestAborted));
    }

    [HttpPut("companies/{companyId:guid}/counters")]
    [Authorize(Policy = CasazenPolicies.AgencyOwnerFinancialManage)]
    [ProducesResponseType(typeof(SettlementCounters), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    [ProducesResponseType(StatusCodes.Status409Conflict)]
    public async Task<ActionResult<SettlementCounters>> SetCounters(Guid companyId, [FromBody] SettlementCountersCommand command)
    {
        if (!Enabled)
            return NotFound();
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        return Ok(await settings.SetCountersAsync(orgId, companyId, command, HttpContext.RequestAborted));
    }

    [HttpGet("owners/{ownerId:guid}/companies")]
    [ProducesResponseType(typeof(OwnerCompanies), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<OwnerCompanies>> OwnerCompanies(Guid ownerId)
    {
        if (!Enabled)
            return NotFound();
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        return Ok(await settings.GetOwnerCompaniesAsync(orgId, ownerId, HttpContext.RequestAborted));
    }

    [HttpPut("owners/{ownerId:guid}/companies")]
    [Authorize(Policy = CasazenPolicies.AgencyOwnerFinancialManage)]
    [ProducesResponseType(typeof(OwnerCompanies), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<ActionResult<OwnerCompanies>> SetOwnerCompanies(Guid ownerId, [FromBody] OwnerCompanies command)
    {
        if (!Enabled)
            return NotFound();
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        return Ok(await settings.SetOwnerCompaniesAsync(orgId, ownerId, command, HttpContext.RequestAborted));
    }

    [HttpGet("payouts/{payoutId:guid}/slip")]
    [Produces("application/pdf")]
    [ProducesResponseType(typeof(FileContentResult), StatusCodes.Status200OK)]
    [ProducesResponseType(StatusCodes.Status404NotFound)]
    public async Task<IActionResult> Slip(Guid payoutId, [FromQuery] string? lang)
    {
        if (!Enabled)
            return NotFound();
        if (await OrgAsync() is not { } orgId)
            return Forbid();
        var slip = await slips.RenderAsync(orgId, payoutId, lang ?? "it", HttpContext.RequestAborted);
        Response.Headers.CacheControl = "no-store";
        return File(slip.Content, "application/pdf", slip.FileName);
    }

    private bool Enabled => featureFlags.IsEnabled(FeatureFlags.OwnerSettlementRules);

    private Task<Guid?> OrgAsync() =>
        HostCallerResolver.OrgWideAsync(User, orgContextResolver, hostScopeResolver, HttpContext.RequestAborted);
}
