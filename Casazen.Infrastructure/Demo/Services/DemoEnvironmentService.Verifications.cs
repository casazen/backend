using System.Security.Cryptography;
using Casazen.Core.Demo;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Identity;
using Casazen.Core.Services;
using Casazen.Infrastructure.Demo.Services;
using Casazen.Infrastructure.Identity;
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
        switch (template.Kind)
        {
            case DemoPendingVerificationKind.UncertainMatch:
                session.IdentityChoice = IdentityChoices.Automatic;
                session.BiometricConsentAt = handedOver.AddMinutes(-10);
                session.BiometricConsentVersion = DemoConsentVersion;
                session.BiometricAttempts = 2;
                session.BiometricOutcome = BiometricOutcome.Escalate;
                session.IdentityOutcomeCode = IdentityOutcomeCodes.Review;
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
        await MarkAsync(orgId, TestDataEntities.GuestCheckInSession, session.Id, TestDataOrigins.Showcase, template.BookingKey, cancellationToken);

        if (template.Kind == DemoPendingVerificationKind.UncertainMatch)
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
            await MarkAsync(orgId, TestDataEntities.BiometricVerificationLog, log.Id, TestDataOrigins.Showcase, template.BookingKey, cancellationToken);
        }

        // The store writes the pictures only while the operator workbench is on, as for a real check-in: with it off the demo shows no photo either.
        if (pictures.Count == 0 || evidenceStore is null)
            return;

        await evidenceStore.KeepAsync(
            new KeepEvidenceInput(orgId, booking.Id, session.Id, booking.GuestId, false, IdentityEvidenceSources.CheckIn, null, pictures),
            cancellationToken);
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
