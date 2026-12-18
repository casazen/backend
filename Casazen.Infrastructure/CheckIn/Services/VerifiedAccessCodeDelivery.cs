using System.Globalization;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Identity.Contracts;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.CheckIn.Services;

// Sends the access code to the guest of a verified booking on every channel that reaches them, and records each channel (never the code)
// in the release log and in the register of the verifications. A guest with no e-mail and no open conversation gets nothing here: the
// operator then reads the code out to them (RevealAsync), which is recorded the same way.
public sealed class VerifiedAccessCodeDelivery(
    AppDbContext db,
    IAccessCodeService accessCodes,
    IEmailQueue emails,
    IGuestEmailLanguageProvider languages,
    GuestChatDelivery chats,
    IIdentityVerificationRegister register,
    TimeProvider clock,
    ILogger<VerifiedAccessCodeDelivery> logger)
{
    public async Task<AccessCodeDeliveryResult> SendAsync(Guid orgId, Guid bookingId, string? actorUserId, CancellationToken ct)
    {
        var booking = await db.Bookings.AsNoTracking()
            .Include(b => b.Property)
            .Include(b => b.Guest)
            .FirstOrDefaultAsync(b => b.Id == bookingId && b.OrgId == orgId, ct);
        if (booking is null)
            return AccessCodeDeliveryResult.Failed(AccessCodeDeliveryStatuses.NotFound);

        var code = await accessCodes.GetReleasableCodeAsync(bookingId, AccessCodeReleaseChannels.Email, ct);
        if (string.IsNullOrWhiteSpace(code))
            return AccessCodeDeliveryResult.Failed(await WhyNotAsync(orgId, booking.PropertyId, bookingId, ct));

        var culture = await languages.CultureOrAsync(orgId, bookingId, EmailTemplates.DefaultCulture, cancellationToken: ct);
        var key = $"verified-access/{bookingId:N}/{clock.GetUtcNow().UtcDateTime:yyyyMMddHHmmss}";
        var channels = new List<string>();

        if (booking.Guest.DataAnonymizedDate is null && AutopilotContacts.IsUsableEmail(booking.Guest.Email))
        {
            try
            {
                var content = EmailTemplates.GuestAccessCode(culture, booking.Guest.FirstName, booking.Property.Name, booking.CheckInDate, code)
                    with
                { IdempotencyKey = key };
                if (emails.Enqueue(booking.Guest.Email, content, EmailTemplates.Names.GuestAccessCode))
                {
                    await accessCodes.RecordReleaseAsync(bookingId, AccessCodeReleaseChannels.Email, ct);
                    channels.Add(AccessCodeReleaseChannels.Email);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning("Access code e-mail for booking {BookingId} not queued ({ErrorType})", bookingId, ex.GetType().Name);
            }
        }

        var text = string.Format(culture, EmailTexts.Get("GuestVerifiedAccess_Chat", culture), booking.Property.Name, code);
        foreach (var channel in await chats.SendAsync(orgId, bookingId, text, key, ct))
        {
            var release = channel == GuestChatDelivery.WhatsApp ? AccessCodeReleaseChannels.WhatsApp : AccessCodeReleaseChannels.PortalChat;
            await accessCodes.RecordReleaseAsync(bookingId, release, ct);
            channels.Add(release);
        }

        if (channels.Count == 0)
            return AccessCodeDeliveryResult.Failed(AccessCodeDeliveryStatuses.NoChannel);

        await register.AppendAsync(new IdentityRegisterAppend(
            orgId, bookingId, booking.PropertyId, IdentityRegisterActions.AccessCodeSent, null, actorUserId,
            IdentityRegisterPayload.Empty(GuestName(booking.Guest.FirstName, booking.Guest.LastName)) with { Channels = channels },
            clock.GetUtcNow().UtcDateTime), ct);
        logger.LogInformation("Access code of booking {BookingId} sent on {Channels}", bookingId, string.Join(',', channels));
        return new AccessCodeDeliveryResult(AccessCodeDeliveryStatuses.Sent, channels);
    }

    public async Task<AccessCodeReveal> RevealAsync(Guid orgId, Guid bookingId, string actorUserId, CancellationToken ct)
    {
        var booking = await db.Bookings.AsNoTracking()
            .Include(b => b.Guest)
            .FirstOrDefaultAsync(b => b.Id == bookingId && b.OrgId == orgId, ct);
        if (booking is null)
            return new AccessCodeReveal(AccessCodeDeliveryStatuses.NotFound, null);

        var code = await accessCodes.GetReleasableCodeAsync(bookingId, AccessCodeReleaseChannels.OperatorShown, ct);
        if (string.IsNullOrWhiteSpace(code))
            return new AccessCodeReveal(await WhyNotAsync(orgId, booking.PropertyId, bookingId, ct), null);

        await accessCodes.RecordReleaseAsync(bookingId, AccessCodeReleaseChannels.OperatorShown, ct);
        await register.AppendAsync(new IdentityRegisterAppend(
            orgId, bookingId, booking.PropertyId, IdentityRegisterActions.AccessCodeShown, null, actorUserId,
            IdentityRegisterPayload.Empty(GuestName(booking.Guest.FirstName, booking.Guest.LastName)) with { Channels = [AccessCodeReleaseChannels.OperatorShown] },
            clock.GetUtcNow().UtcDateTime), ct);
        return new AccessCodeReveal(AccessCodeDeliveryStatuses.Sent, code);
    }

    private async Task<string> WhyNotAsync(Guid orgId, Guid propertyId, Guid bookingId, CancellationToken ct)
    {
        if (!await db.PropertyAccessCodes.AnyAsync(c => c.OrgId == orgId && c.PropertyId == propertyId, ct))
            return AccessCodeDeliveryStatuses.NoCode;
        if (await accessCodes.GetHoldReasonAsync(bookingId, ct) is not null)
            return AccessCodeDeliveryStatuses.Hold;

        var latest = await db.BiometricVerificationLogs.AsNoTracking()
            .Where(l => l.OrgId == orgId && l.BookingId == bookingId)
            .OrderByDescending(l => l.CreatedAt)
            .Select(l => (BiometricOutcome?)l.Outcome)
            .FirstOrDefaultAsync(ct);
        return latest == BiometricOutcome.Accept ? AccessCodeDeliveryStatuses.Unavailable : AccessCodeDeliveryStatuses.NotVerified;
    }

    private static string GuestName(string? first, string? last) => $"{first} {last}".Trim();
}

public static class AccessCodeDeliveryStatuses
{
    public const string Sent = "sent";
    public const string NotFound = "not_found";
    public const string NoCode = "no_code";
    public const string Hold = "hold";
    public const string NotVerified = "not_verified";
    public const string Unavailable = "unavailable";
    public const string NoChannel = "no_channel";
}

public sealed record AccessCodeDeliveryResult(string Status, IReadOnlyList<string> Channels)
{
    public static AccessCodeDeliveryResult Failed(string status) => new(status, []);
}

public sealed record AccessCodeReveal(string Status, string? Code);
