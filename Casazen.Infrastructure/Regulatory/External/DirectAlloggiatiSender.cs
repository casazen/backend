using System.Xml;
using Casazen.Core.Entities;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Regulatory.External;

public sealed class DirectAlloggiatiSender(
    AppDbContext db,
    DirectAlloggiatiDispatch dispatch,
    IDirectAlloggiatiRoute route,
    AlloggiatiTransportEnvironment environment,
    ILogger<DirectAlloggiatiSender> logger) : IDirectAlloggiatiSender
{
    public Task<IReadOnlySet<Guid>> ReadyAsync(Guid orgId, IReadOnlyCollection<Guid> bookingIds, CancellationToken ct = default) =>
        dispatch.ReadyAsync(orgId, bookingIds, ct);

    public async Task<DirectAlloggiatiSendOutcome> SendAsync(Guid orgId, Guid bookingId, CancellationToken ct = default)
    {
        var booking = await db.Bookings.AsNoTracking()
            .Where(b => b.Id == bookingId && b.OrgId == orgId)
            .Select(b => new { b.PropertyId, b.GuestId })
            .FirstOrDefaultAsync(ct);
        if (booking is null || !environment.Live || await route.EffectiveFromAsync(orgId, booking.PropertyId, ct) is null)
            return DirectAlloggiatiSendOutcome.NotAvailable;

        var reports = db.AlloggiatiWebReports.AsNoTracking()
            .Where(r => r.BookingId == bookingId && r.OrgId == orgId && r.GuestId == booking.GuestId);
        if (await reports.Select(r => (Guid?)r.Id).FirstOrDefaultAsync(ct) is not { } reportId)
            return DirectAlloggiatiSendOutcome.NotReady;

        try
        {
            await dispatch.ProcessAsync(reportId, ct, AlloggiatiAttemptTriggers.Host);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or OperationCanceledException or XmlException or InvalidDataException)
        {
            // The dispatch only lets these through before the records are sent: what comes after is stored as «to verify».
            logger.LogWarning("Alloggiati communication of booking {BookingId} not sent ({ErrorType})", bookingId, ex.GetType().Name);
            return ex is InvalidDataException ? DirectAlloggiatiSendOutcome.NotReady : DirectAlloggiatiSendOutcome.Unreachable;
        }

        var status = await reports.Select(r => r.Status).FirstAsync(ct);
        if (status is AlloggiatiWebStatus.SentReceiptPending or AlloggiatiWebStatus.Inviato)
            return DirectAlloggiatiSendOutcome.Accepted;
        if (status is AlloggiatiWebStatus.Rifiutato or AlloggiatiWebStatus.PartiallyAccepted)
            return DirectAlloggiatiSendOutcome.NotAccepted;
        if (status is AlloggiatiWebStatus.ToVerify or AlloggiatiWebStatus.Sending)
            return DirectAlloggiatiSendOutcome.ToVerify;

        var lastAttempt = await db.AlloggiatiSendAttempts.AsNoTracking()
            .Where(a => a.OrgId == orgId && a.BookingId == bookingId && a.Mode == AlloggiatiMode.Live)
            .OrderByDescending(a => a.ReservedAt)
            .Select(a => (AlloggiatiAttemptStatus?)a.Status)
            .FirstOrDefaultAsync(ct);
        return lastAttempt == AlloggiatiAttemptStatus.TestRejected ? DirectAlloggiatiSendOutcome.NotAccepted : DirectAlloggiatiSendOutcome.NotReady;
    }
}
