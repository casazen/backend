using System.Text.Json;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Events;
using Casazen.Core.Features;
using Casazen.Core.Identity.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Identity.Services;

// A verification that passed on its own is a verification too: it goes to the register as automatic, so the register lists every
// stay whose guest was identified, whoever identified them. The operators' decisions are written where they are taken.
public sealed class IdentityRegisterAutoApprovals(AppDbContext db, IIdentityVerificationRegister register, IFeatureFlags flags) : IEventHandler<DomainEvent>
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    public async Task HandleAsync(DomainEvent domainEvent, CancellationToken ct)
    {
        if (domainEvent.Type != DomainEventType.IdVerificationCompleted || !flags.IsEnabled(FeatureFlags.IdentityOperatorWorkbench))
            return;

        IdVerificationCompletedPayload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<IdVerificationCompletedPayload>(domainEvent.PayloadJson, Json);
        }
        catch (JsonException)
        {
            return;
        }

        if (payload is null || payload.Method != IdVerificationMethods.Biometric)
            return;

        var occurredAt = IdentityVerificationRegister.ToMicroseconds(domainEvent.OccurredAt);
        if (await db.IdentityVerificationRegisterEntries.AsNoTracking().AnyAsync(e =>
                e.OrgId == domainEvent.OrgId && e.BookingId == payload.BookingId
                && e.Action == IdentityRegisterActions.AutoApproved && e.CreatedAt == occurredAt, ct))
            return;

        var guest = await db.Bookings.AsNoTracking()
            .Where(b => b.Id == payload.BookingId && b.OrgId == domainEvent.OrgId)
            .Select(b => new { b.Guest.FirstName, b.Guest.LastName })
            .FirstOrDefaultAsync(ct);
        if (guest is null)
            return;

        await register.AppendAsync(new IdentityRegisterAppend(
            domainEvent.OrgId,
            payload.BookingId,
            payload.PropertyId,
            IdentityRegisterActions.AutoApproved,
            IdentityVerificationMethods.Automatic,
            null,
            IdentityRegisterPayload.Empty($"{guest.FirstName} {guest.LastName}".Trim()),
            occurredAt), ct);
    }
}
