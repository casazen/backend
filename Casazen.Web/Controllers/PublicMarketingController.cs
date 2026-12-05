using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Controllers;

/// <summary>
/// The anonymous targets of the signed links of the marketing e-mails: the double opt-in confirmation and the unsubscribe. The logs never
/// carry the e-mail address nor the hash that stands for it. <b>Not behind <c>Features:CrmMarketing</c></b>: a link already sent has to keep
/// working whatever the flag says.
/// </summary>
[ApiController]
[Route("api/public/marketing")]
[AllowAnonymous]
public class PublicMarketingController(
    AppDbContext db,
    MarketingUnsubscribeLinks unsubscribeLinks,
    ISuppressionService suppressionService,
    IMarketingConfirmationService confirmation,
    ILogger<PublicMarketingController> logger) : ControllerBase
{
    /// <summary>
    /// The page <c>/marketing/confirm</c> reads the values from the fragment of its address and posts them here unchanged. The link names the
    /// contact, never the address, and the org is the contact's: HMAC-SHA256 of <c>contactId.expiresAt</c> with the secret of the signed links,
    /// checked in constant time by <see cref="IMarketingConfirmationService.ConfirmAsync"/>. A second click changes nothing; 404
    /// <c>contact_not_found</c> only after a valid signature; 409 <c>contact_suppressed</c> when the address opted out, and the opt-out stands,
    /// or <c>contact_undeliverable</c> when it was suppressed after a bounce, a spam report or the provider's own list, which the guest must not
    /// be told was their choice.
    /// </summary>
    [HttpPost("confirm")]
    [EnableRateLimiting(RateLimitPolicies.PublicMarketingConsent)]
    public async Task<IActionResult> Confirm(
        [FromQuery] Guid contactId,
        [FromQuery] string? expiresAt,
        [FromQuery] string? signature)
    {
        if (contactId == Guid.Empty)
            return this.ApiProblem(StatusCodes.Status400BadRequest, "contact_id_missing", "ContactIdMissing");

        if (string.IsNullOrWhiteSpace(expiresAt))
            return this.ApiProblem(StatusCodes.Status400BadRequest, "expires_at_missing", "ExpiresAtMissing");

        if (string.IsNullOrWhiteSpace(signature))
            return this.ApiProblem(StatusCodes.Status400BadRequest, "signature_missing", "SignatureMissing");

        switch (await confirmation.ConfirmAsync(contactId, expiresAt, signature, HttpContext.RequestAborted))
        {
            case MarketingConfirmationOutcome.Confirmed:
                return Ok(new { confirmed = true, alreadyConfirmed = false });
            case MarketingConfirmationOutcome.AlreadyConfirmed:
                return Ok(new { confirmed = true, alreadyConfirmed = true });
            case MarketingConfirmationOutcome.InvalidTimestamp:
                return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, "invalid_timestamp", "InvalidTimestamp");
            case MarketingConfirmationOutcome.LinkExpired:
                return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, "link_expired", "LinkExpired");
            case MarketingConfirmationOutcome.NotConfigured:
                logger.LogError("{Variable} is not configured: confirmation links cannot be checked", MarketingConfirmationLinks.SecretVariable);
                return this.ApiProblem(StatusCodes.Status500InternalServerError, "configuration_error", "ConfigurationError");
            case MarketingConfirmationOutcome.ContactNotFound:
                return this.ApiProblem(StatusCodes.Status404NotFound, "contact_not_found", "ContactNotFound");
            case MarketingConfirmationOutcome.ContactSuppressed:
                return this.ApiProblem(StatusCodes.Status409Conflict, "contact_suppressed", "MarketingContactSuppressed");
            case MarketingConfirmationOutcome.ContactUndeliverable:
                return this.ApiProblem(StatusCodes.Status409Conflict, "contact_undeliverable", "MarketingContactUndeliverable");
            default:
                logger.LogWarning("Invalid HMAC signature for marketing confirmation: contactId={ContactId}", contactId);
                return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, "invalid_signature", "InvalidSignature");
        }
    }

    /// <summary>
    /// One-click unsubscribe, checked by <see cref="MarketingUnsubscribeLinks"/>, which also builds the links of the campaigns: a campaign link
    /// signs <c>orgId.emailHash</c> and never expires (<c>expiresAt</c> is <c>v2-</c> and the delivery), an older link signs
    /// <c>emailHash.expiresAt</c> and expires. It is the target of their <c>List-Unsubscribe</c> header too: a mail client posts
    /// <c>List-Unsubscribe=One-Click</c> here (RFC 8058), a body this action does not read. A valid signature adds the address to the
    /// suppression list through <see cref="ISuppressionService.AddByHashAsync"/> (idempotent; it also flags the CRM contacts with the same hash).
    /// </summary>
    /// <param name="emailHash">The keyed hash (HMAC-SHA256) of the normalized address; the plain SHA-256 in a link issued before the keyed index.</param>
    /// <param name="expiresAt">Link expiration timestamp in format yyyy-MM-ddTHH:mm:ssZ</param>
    /// <param name="signature">HMAC-SHA256 signature (hex lowercase)</param>
    /// <param name="orgId">The org of the campaign: the hash alone does not say whose suppression list it belongs to.</param>
    [HttpPost("unsubscribe")]
    [EnableRateLimiting(RateLimitPolicies.GuestCheckIn)]
    public async Task<IActionResult> Unsubscribe(
        [FromQuery] string? emailHash,
        [FromQuery] string? expiresAt,
        [FromQuery] string? signature,
        [FromQuery] Guid orgId)
    {
        if (string.IsNullOrWhiteSpace(emailHash))
            return this.ApiProblem(StatusCodes.Status400BadRequest, "email_hash_missing", "EmailHashMissing");

        if (string.IsNullOrWhiteSpace(expiresAt))
            return this.ApiProblem(StatusCodes.Status400BadRequest, "expires_at_missing", "ExpiresAtMissing");

        if (string.IsNullOrWhiteSpace(signature))
            return this.ApiProblem(StatusCodes.Status400BadRequest, "signature_missing", "SignatureMissing");

        if (orgId == Guid.Empty)
            return this.ApiProblem(StatusCodes.Status400BadRequest, "org_id_missing", "OrgIdMissing");

        switch (unsubscribeLinks.Verify(orgId, emailHash, expiresAt, signature))
        {
            case MarketingUnsubscribeCheck.Valid:
                break;
            case MarketingUnsubscribeCheck.InvalidTimestamp:
                return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, "invalid_timestamp", "InvalidTimestamp");
            case MarketingUnsubscribeCheck.Expired:
                return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, "link_expired", "LinkExpired");
            case MarketingUnsubscribeCheck.NotConfigured:
                logger.LogError("{Variable} is not configured: unsubscribe links cannot be checked", MarketingUnsubscribeLinks.SecretVariable);
                return this.ApiProblem(StatusCodes.Status500InternalServerError, "configuration_error", "ConfigurationError");
            case MarketingUnsubscribeCheck.InvalidSignature:
                logger.LogWarning("Invalid HMAC signature for unsubscribe: orgId={OrgId}", orgId);
                return this.ApiProblem(StatusCodes.Status422UnprocessableEntity, "invalid_signature", "InvalidSignature");
        }

        // The address cannot be rebuilt from the hash, so the service stores the hash the link carries (keyed for a recent link, the plain
        // SHA-256 for an older one), once, and flags the contacts with the same hash. It logs the org and the source only.
        await suppressionService.AddByHashAsync(orgId, emailHash, "unsubscribe", HttpContext.RequestAborted);

        if (expiresAt.StartsWith("v2-", StringComparison.Ordinal) && Guid.TryParseExact(expiresAt[3..], "N", out var deliveryId))
        {
            var deliveries = db.CampaignDeliveries.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).Where(d => d.OrgId == orgId);
            var delivery = await deliveries.SingleOrDefaultAsync(d => d.Id == deliveryId, HttpContext.RequestAborted);
            if (delivery != null && delivery.UnsubscribedAt == null)
            {
                delivery.UnsubscribedAt = DateTime.UtcNow;
                await db.SaveChangesAsync(HttpContext.RequestAborted);
                await db.Campaigns.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).Where(c => c.Id == delivery.CampaignId && c.OrgId == orgId).ExecuteUpdateAsync(
                    update => update.SetProperty(c => c.UnsubscribeCount, c => deliveries.Count(d => d.CampaignId == c.Id && d.UnsubscribedAt != null)),
                    HttpContext.RequestAborted);
            }
        }
        return Ok(new { unsubscribed = true });
    }
}
