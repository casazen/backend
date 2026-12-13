using System.ComponentModel.DataAnnotations;
using System.Text;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs.Billing;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/supplier/commission-invoices")]
[Authorize(Policy = CasazenPolicies.Supplier)]
[FeatureGate(FeatureFlags.PlatformFiscalAutomation)]
[FeatureGate(FeatureFlags.SupplierOnlinePayments)]
[PrivateAnswer]
public sealed class SupplierCommissionInvoicesController(
    ISupplierOrgContextResolver orgs, PlatformFiscalRegister register, AppDbContext db) : ControllerBase
{
    [HttpGet]
    public async Task<IActionResult> List([FromQuery] int page = 1, CancellationToken ct = default)
    {
        if (await orgs.GetLinkedSupplierOrgIdAsync(ct) is not { } supplier) return NotFound();
        return Ok(await register.ListAsync(supplier, null, null, page, ct, supplier: true));
    }

    [HttpGet("{id:guid}/xml")]
    public async Task<IActionResult> Xml(Guid id, CancellationToken ct)
    {
        if (await orgs.GetLinkedSupplierOrgIdAsync(ct) is not { } supplier) return NotFound();
        return await register.XmlAsync(id, supplier, null, ct, supplier: true) is { } file
            ? File(Encoding.UTF8.GetBytes(file.Content), "application/xml", file.FileName) : NotFound();
    }

    public sealed record BillingAddress(
        [MaxLength(200)] string? Street,
        [MaxLength(20)] string? Civic,
        [MaxLength(10)] string? PostalCode,
        [MaxLength(100)] string? City,
        [MaxLength(2)] string? Province,
        [MaxLength(2)] string? Country,
        string? RecipientCode, string? Pec, string? FiscalCode);

    private IQueryable<OrgFiscalIssuerProfile> Profiles(Guid supplier) =>
        db.OrgFiscalIssuerProfiles.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).OfOrganization(supplier);

    [HttpGet("address")]
    public async Task<IActionResult> Address(CancellationToken ct)
    {
        if (await orgs.GetLinkedSupplierOrgIdAsync(ct) is not { } supplier) return NotFound();
        var org = await db.Orgs.AsNoTracking().SingleAsync(o => o.Id == supplier && o.OrgType == OrgType.Supplier, ct);
        var profile = await Profiles(supplier).AsNoTracking().SingleOrDefaultAsync(ct);
        return Ok(new BillingAddress(profile?.AddressStreet, profile?.AddressCivic, profile?.PostalCode, profile?.City,
            profile?.Province, org.BillingCountry ?? profile?.CountryCode, org.BillingSdiRecipientCode, org.BillingPecEmail, org.BillingFiscalCode));
    }

    [HttpPut("address")]
    public async Task<IActionResult> SaveAddress([FromBody] BillingAddress address, CancellationToken ct)
    {
        if (await orgs.GetLinkedSupplierOrgIdAsync(ct) is not { } supplier) return NotFound();
        var country = address.Country?.Trim().ToUpperInvariant();
        var code = BillingProfileValidation.NormalizeCode(address.RecipientCode);
        var fiscalCode = BillingProfileValidation.NormalizeCode(address.FiscalCode);
        var pec = address.Pec?.Trim();
        if (country is not { Length: 2 } || !country.All(char.IsAsciiLetter) || string.IsNullOrWhiteSpace(address.Street)
            || string.IsNullOrWhiteSpace(address.City) || string.IsNullOrWhiteSpace(address.PostalCode)
            || country == "IT" && (address.PostalCode.Trim().Length != 5 || !address.PostalCode.Trim().All(char.IsAsciiDigit))
            || code != null && (code.Length != 7 || !BillingProfileValidation.IsValidSdiRecipientCode(code))
            || !BillingProfileValidation.IsValidPecEmail(pec) || !BillingProfileValidation.IsValidFiscalCode(fiscalCode))
            return BadRequest();

        var org = await db.Orgs.SingleAsync(o => o.Id == supplier && o.OrgType == OrgType.Supplier, ct);
        var profile = await Profiles(supplier).SingleOrDefaultAsync(ct);
        if (profile is null)
        {
            profile = new OrgFiscalIssuerProfile { OrgId = supplier };
            db.OrgFiscalIssuerProfiles.Add(profile);
        }
        profile.AddressStreet = address.Street.Trim();
        profile.AddressCivic = address.Civic?.Trim();
        profile.City = address.City.Trim();
        profile.PostalCode = address.PostalCode.Trim();
        profile.Province = address.Province?.Trim().ToUpperInvariant();
        profile.CountryCode = org.BillingCountry = country;
        org.BillingSdiRecipientCode = code;
        org.BillingFiscalCode = fiscalCode;
        org.BillingPecEmail = string.IsNullOrWhiteSpace(pec) ? null : pec;
        await db.SaveChangesAsync(ct);
        return NoContent();
    }
}
