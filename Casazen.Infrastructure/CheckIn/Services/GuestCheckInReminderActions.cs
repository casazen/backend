using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Casazen.Core.Regulatory;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;

namespace Casazen.Infrastructure.Services;

public static class GuestCheckInReminderActions
{
    public static bool NeedsDocument(Booking booking, IReadOnlyList<StayGuest> guests) =>
        TouristTaxComune.IsItalianCountry(booking.Property.Country)
        && guests.Any(AlloggiatiRecordRules.HasInvalidStoredDocumentNumber);

    public static async Task<bool> NeedsIdentityAsync(
        AppDbContext db, IIdentityVerificationFlowService verification, GuestCheckInSession session, CancellationToken ct)
    {
        var latest = await db.BiometricVerificationLogs.AsNoTracking()
            .Where(l => l.BookingId == session.BookingId && l.OrgId == session.OrgId)
            .OrderByDescending(l => l.CreatedAt)
            .Select(l => (BiometricOutcome?)l.Outcome).FirstOrDefaultAsync(ct);
        if (latest == BiometricOutcome.Accept)
            return false;

        var state = await verification.GetStateAsync(session, ct);
        return state.BiometricOffered && !state.OperatorRequested && !state.Closed
            && state.Step is IdentityVerificationSteps.Consent or IdentityVerificationSteps.Document
                or IdentityVerificationSteps.Selfie or IdentityVerificationSteps.Presence;
    }
}
