using System.Security.Cryptography;
using Casazen.Core.Demo;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Identity;
using Casazen.Core.Identity.Contracts;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Demo.Services;
using Casazen.Infrastructure.Identity;
using Casazen.Infrastructure.Identity.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

public partial class DemoEnvironmentService
{
    private const string DemoConsentVersion = "TEST-biometric-consent-v1";

    internal async Task CreatePendingVerificationAsync(
        Guid orgId, DemoPendingVerificationTemplate template, int seed, CancellationToken cancellationToken)
    {
        var bookingId = await ShowcaseIdAsync(orgId, TestDataEntities.Booking, template.BookingKey, cancellationToken);
        var booking = bookingId is null
            ? null
            : await db.Bookings.IgnoreQueryFilters([Tenant]).AsNoTracking()
                .FirstOrDefaultAsync(b => b.Id == bookingId && b.OrgId == orgId, cancellationToken);
        if (booking is null)
        {
            logger.LogWarning("Demo verification {Key} of org {OrgId} was skipped: its stay was not created", template.BookingKey, orgId);
            return;
        }

        await SeedVerificationAsync(booking, template.Kind, seed, TestDataOrigins.Showcase, template.BookingKey, cancellationToken);
    }

    public async Task<DemoVerificationResult> AddVerificationToReviewAsync(Guid orgId, CancellationToken cancellationToken = default)
    {
        await EnsureEnabledAsync(cancellationToken);
        await RequireOrgAsync(orgId, cancellationToken);
        if (evidenceStore is not { WorkbenchOn: true })
            return new DemoVerificationResult(DemoVerificationStatuses.PhotosOff, null, null, null);

        var booking = await NextStayToVerifyAsync(orgId, cancellationToken);
        if (booking is null)
            return new DemoVerificationResult(DemoVerificationStatuses.NoStay, null, null, null);

        await SeedVerificationAsync(
            booking, DemoPendingVerificationKind.UncertainMatch, booking.Id.ToByteArray()[0], TestDataOrigins.Verification, booking.Id.ToString("N")[..8], cancellationToken);
        logger.LogInformation("Test verification to review added to booking {BookingId} of org {OrgId}", booking.Id, orgId);
        return new DemoVerificationResult(DemoVerificationStatuses.Created, booking.Id, booking.Property.Name, booking.CheckInDate);
    }

    // Only an invented guest (@example.com): approving sends the access code by e-mail. Only a house outside Switzerland, which may keep the
    // photos of a review; and only a stay with no check-in yet, so nothing of a real check-in is touched.
    private async Task<Booking?> NextStayToVerifyAsync(Guid orgId, CancellationToken cancellationToken)
    {
        var today = clock.TodayInRome();
        var candidates = await db.Bookings.IgnoreQueryFilters([Tenant]).AsNoTracking()
            .Include(b => b.Property)
            .Include(b => b.Guest)
            .Where(b => b.OrgId == orgId
                        && (b.Status == BookingStatus.Confirmed || b.Status == BookingStatus.CheckedIn)
                        && b.NoShowAt == null
                        && b.CheckOutDate >= today
                        && b.Property.DeletedAt == null
                        && b.Guest.Email != null && b.Guest.Email.ToLower().EndsWith("@example.com")
                        && b.Guest.DataAnonymizedDate == null
                        && !db.GuestCheckInSessions.IgnoreQueryFilters().Any(s => s.BookingId == b.Id)
                        && !db.BiometricVerificationLogs.IgnoreQueryFilters().Any(l => l.BookingId == b.Id))
            .OrderBy(b => b.CheckInDate)
            .Take(50)
            .ToListAsync(cancellationToken);
        return candidates.FirstOrDefault(b => !SwissPlace.IsSwissCountry(b.Property.Country));
    }

    private async Task SeedVerificationAsync(
        Booking booking, DemoPendingVerificationKind kind, int seed, string origin, string templateKey, CancellationToken cancellationToken)
    {
        var orgId = booking.OrgId;
        var now = UtcNow();
        var handedOver = now.AddHours(-2);
        var session = new GuestCheckInSession
        {
            OrgId = orgId,
            BookingId = booking.Id,
            TokenHash = Convert.ToHexString(RandomNumberGenerator.GetBytes(32)),
            Status = GuestCheckInSessionStatus.Completo,
            SentAt = now.AddDays(-1),
            CompletedAt = handedOver,
            CreatedAt = now.AddDays(-1),
            UpdatedAt = handedOver,
            ExpiresAt = DateTime.SpecifyKind(booking.CheckOutDate.Date.AddDays(1), DateTimeKind.Utc),
            OperatorRequestedAt = handedOver,
            IdentityClosedAt = handedOver,
        };
        IReadOnlyList<EvidencePictureInput> pictures;
        switch (kind)
        {
            case DemoPendingVerificationKind.UncertainMatch:
                session.IdentityChoice = IdentityChoices.Automatic;
                session.BiometricConsentAt = handedOver.AddMinutes(-10);
                session.BiometricConsentVersion = DemoConsentVersion;
                session.BiometricAttempts = 2;
                session.BiometricOutcome = BiometricOutcome.Escalate;
                session.IdentityOutcomeCode = IdentityOutcomeCodes.Review;
                session.DocumentCheckJson = IdentityVerificationFlowService.DocumentCheckOf(
                    new DocumentCheck(MrzRead: true, CheckDigitsValid: true, Expired: false, NamesConsistent: true, BirthDateConsistent: true, DocumentNumberConsistent: true, NationalityConsistent: true, HolderIsMinor: false), handedOver);
                pictures =
                [
                    new(IdentityEvidenceKind.DocumentFront, DemoIdentityPictures.ContentType, DemoIdentityPictures.Document(seed)),
                    new(IdentityEvidenceKind.Selfie, DemoIdentityPictures.ContentType, DemoIdentityPictures.Selfie(seed)),
                ];
                break;
            case DemoPendingVerificationKind.ConsentRefused:
                session.BiometricConsentRefusedAt = handedOver.AddMinutes(-5);
                session.IdentityOutcomeCode = IdentityOutcomeCodes.ConsentRefused;
                pictures = [new(IdentityEvidenceKind.DocumentFront, DemoIdentityPictures.ContentType, DemoIdentityPictures.Document(seed))];
                break;
            default:
                session.IdentityChoice = IdentityChoices.Assisted;
                session.IdentityOutcomeCode = IdentityOutcomeCodes.Assisted;
                pictures = [];
                break;
        }

        db.GuestCheckInSessions.Add(session);
        await db.SaveChangesAsync(cancellationToken);
        await MarkAsync(orgId, TestDataEntities.GuestCheckInSession, session.Id, origin, templateKey, cancellationToken);

        if (kind == DemoPendingVerificationKind.UncertainMatch)
        {
            var log = new BiometricVerificationLog
            {
                OrgId = orgId,
                BookingId = booking.Id,
                GuestId = booking.GuestId,
                Outcome = BiometricOutcome.Escalate,
                Attempts = 2,
                ModelName = "TEST",
                ModelVersion = "demo",
                Method = VerificationMethod.Biometric,
                ReasonsJson = VerificationReasons.Serialize(
                [
                    new(VerificationReasons.Checks.Similarity, VerificationReasons.Results.BetweenThresholds, 0.58, 0.62),
                    new(VerificationReasons.Checks.Liveness, VerificationReasons.Results.Passed),
                    new(VerificationReasons.Checks.DocumentValidity, VerificationReasons.Results.Passed),
                ]),
                CreatedAt = handedOver,
            };
            db.BiometricVerificationLogs.Add(log);
            await db.SaveChangesAsync(cancellationToken);
            await MarkAsync(orgId, TestDataEntities.BiometricVerificationLog, log.Id, origin, templateKey, cancellationToken);
        }

        // The store writes the pictures only while the operator workbench is on, as for a real check-in: with it off the demo shows no photo either.
        if (pictures.Count == 0 || evidenceStore is null)
            return;

        await evidenceStore.KeepAsync(
            new KeepEvidenceInput(orgId, booking.Id, session.Id, booking.GuestId, false, IdentityEvidenceSources.CheckIn, null, pictures),
            cancellationToken);

        // The seeded comparison finds every field equal, so what was «read» is what the guest wrote.
        if (kind == DemoPendingVerificationKind.UncertainMatch)
        {
            var head = await db.StayGuests.IgnoreQueryFilters([Tenant]).AsNoTracking()
                .Where(g => g.OrgId == orgId && g.BookingId == booking.Id)
                .OrderBy(g => g.Position)
                .FirstOrDefaultAsync(cancellationToken);
            await evidenceStore.KeepReadingAsync(
                orgId, booking.Id, session.Id, booking.GuestId,
                new DocumentReadingEvidence(
                    head?.FirstName ?? booking.Guest.FirstName,
                    head?.LastName ?? booking.Guest.LastName,
                    head?.DateOfBirth is { } born ? DateOnly.FromDateTime(born) : null,
                    head?.DocumentNumber,
                    head?.CitizenshipName,
                    head?.DocumentExpiresOn),
                cancellationToken);
        }
    }

    // The log of a verification holds its stay (RESTRICT), and the pictures of a review live in storage: both go before the houses.
    private async Task<List<string>> RemoveShowcaseVerificationsAsync(Guid orgId, IReadOnlyCollection<Guid> propertyIds, CancellationToken cancellationToken)
    {
        var bookingIds = db.Bookings.IgnoreQueryFilters([Tenant]).Where(b => b.OrgId == orgId && propertyIds.Contains(b.PropertyId)).Select(b => b.Id);
        var evidence = db.IdentityReviewEvidences.IgnoreQueryFilters().Where(e => e.OrgId == orgId && bookingIds.Contains(e.BookingId));
        var files = await evidence.Where(e => e.DeletedAt == null).Select(e => e.StorageKey).ToListAsync(cancellationToken);
        await evidence.ExecuteDeleteAsync(cancellationToken);
        await db.BiometricVerificationLogs.IgnoreQueryFilters()
            .Where(l => l.OrgId == orgId && bookingIds.Contains(l.BookingId))
            .ExecuteDeleteAsync(cancellationToken);
        return files;
    }
}
