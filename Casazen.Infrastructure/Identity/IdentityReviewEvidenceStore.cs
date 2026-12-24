using System.Security.Cryptography;
using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Identity;
using Casazen.Core.Options;
using Casazen.Core.OrgTeam;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Identity;

/// <summary>
/// The evidence kept for the person who reviews a self-hosted verification (E73/F01/US02/T01, T02, NF-195, ADR-013-R20, decision D9), behind
/// <c>Features:CheckInIdentityReviewEvidence</c> together with <c>Features:CheckInIdentityVerification</c> and <c>Features:CheckInIdentitySelfHosted</c>: the MINIMUM a
/// reviewer needs to compare the document with the person, kept encrypted for <c>IdentityVerification:Evidence:RetentionHours</c> hours, read only with the permission of
/// the verification on a reachable property and with a line in the activity log, and deleted at the decision, at its expiry, with an abandoned session and with an erasure.
/// </summary>
/// <remarks>
/// <para><b>What is kept</b> (<see cref="SaveForReviewAsync"/>), only for a review of the closure; for a property that keeps no document (Ticino, ADR-013-R6) only when the
/// operator workbench is on, because the operator cannot decide without the pictures, and they are deleted at the decision like any other: the crop of the portrait of the document (the box <c>DocumentPortrait</c> finds, with a margin of <see cref="PortraitMargin"/> of its size on
/// each side, its longest side at most <c>Evidence:MaxSide</c>, written as a PNG by <see cref="CardPngEncoder"/>) and at most <c>Evidence:MaxFrames</c> of the frames the server
/// chose for the match (0 keeps the crop only): a frame whose longest side fits <c>Evidence:MaxSide</c> as the JPEG received, with every application segment and comment taken
/// out (<see cref="JpegMetadata"/>: no EXIF, no data of the device); a larger frame, or one the browser turned with an EXIF tag, as a PNG of the frame the server decoded,
/// scaled. Never an embedding, a score or the whole document.</para>
/// <para><b>The values read</b> (<see cref="KeepReadingAsync"/>, <see cref="ReadReadingAsync"/>), only with the operator workbench: names, birth date, number, nationality and expiry, so the
/// operator compares them with the check-in data. They live as a picture does: encrypted, deleted at the decision or at the expiry, each reading in the activity log. They are not in the
/// list of the pictures and have no hash of the content, which a short text would not protect.</para>
/// <para><b>How</b>: each picture is encrypted with Data Protection (purpose <see cref="ContentPurpose"/>, the id of the evidence as sub-purpose) and written to the private
/// bucket at <c>identity-evidence/{orgId}/{bookingId}/{evidenceId}</c>; one <see cref="IdentityReviewEvidence"/> row each, with the kind, the key, the content type, the
/// SHA-256 of the stored ciphertext (the entity's rule: a hash of the encrypted object, which says nothing of the picture, checked again before a read) and
/// <c>ExpiresAt</c>. One set per booking: the set of an earlier review of the booking is deleted first (<see cref="IdentityEvidenceDeletionReasons.Replaced"/>).</para>
/// <para><b>Optional</b>: an error of the models, of the storage or of the encryption leaves the review without evidence; it never blocks the hand-off to the operators and never
/// changes the decision. What was written before the error is deleted, best effort. The pictures in clear are zeroed in <c>finally</c>.</para>
/// <para><b>Privacy</b>: the log has ids, counts, codes and the type of an exception; never a picture, a key of an object with a name in it, a score or a name. Nothing of it
/// goes to a job, a queue or an e-mail.</para>
/// </remarks>
public sealed class IdentityReviewEvidenceStore(
    AppDbContext db,
    IFileStorage storage,
    IDataProtectionProvider dataProtection,
    IFeatureFlags featureFlags,
    IOptions<IdentityVerificationOptions> identityOptions,
    IOptions<BiometricModelOptions> biometricOptions,
    IFaceDetector detector,
    TimeProvider clock,
    ILogger<IdentityReviewEvidenceStore> logger,
    IActivityLog? activityLog = null)
{
    public const string ContentPurpose = "Casazen.IdentityEvidence.Content.v1";

    public const string StorageKeyPrefix = "identity-evidence/";

    public const string PngContentType = "image/png";

    public const string JpegContentType = "image/jpeg";

    public const string WebpContentType = "image/webp";

    public const string PdfContentType = "application/pdf";

    public const string ReadingContentType = "application/json";

    public const double PortraitMargin = 0.25;

    private const string StoredContentType = "application/octet-stream";

    public const int MaxUploadBytes = IdentityVerificationFlowService.MaxImageBytes;

    private static readonly JsonSerializerOptions ReadingJson = new(JsonSerializerDefaults.Web);

    public bool EvidenceOn => IsOn(featureFlags);

    public bool WorkbenchOn => IsWorkbenchOn(featureFlags);

    public static bool IsOn(IFeatureFlags flags) =>
        IsWorkbenchOn(flags)
        || (flags.IsEnabled(FeatureFlags.CheckInIdentityVerification)
            && flags.IsEnabled(FeatureFlags.CheckInIdentitySelfHosted)
            && flags.IsEnabled(FeatureFlags.CheckInIdentityReviewEvidence));

    public static bool IsWorkbenchOn(IFeatureFlags flags) => flags.IsEnabled(FeatureFlags.IdentityOperatorWorkbench);

    // With the workbench the pictures wait for the decision, however long the guest takes; the day after the check-out is the
    // limit when nobody decides, so a forgotten verification never keeps a document past the stay.
    public static DateTime WorkbenchExpiry(DateTime now, DateTime checkOutDate, int retentionHours)
    {
        var afterStay = DateTime.SpecifyKind(checkOutDate.Date.AddDays(2), DateTimeKind.Utc);
        var minimum = now.AddHours(retentionHours);
        return afterStay > minimum ? afterStay : minimum;
    }

    public async Task<IReadOnlyList<IdentityEvidenceItem>> KeepAsync(KeepEvidenceInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!WorkbenchOn || input.Pictures.Count == 0)
            return [];

        var checkOut = await db.Bookings.IgnoreQueryFilters().AsNoTracking()
            .Where(b => b.Id == input.BookingId && b.OrgId == input.OrgId)
            .Select(b => (DateTime?)b.CheckOutDate)
            .FirstOrDefaultAsync(ct);
        if (checkOut is null)
            return [];

        var now = UtcNow();
        var expiresAt = WorkbenchExpiry(now, checkOut.Value, identityOptions.Value.Evidence.RetentionHours);
        var live = await db.IdentityReviewEvidences.IgnoreQueryFilters().AsNoTracking()
            .Where(evidence => evidence.OrgId == input.OrgId && evidence.BookingId == input.BookingId && evidence.DeletedAt == null && evidence.ContentSha256 != null)
            .Select(evidence => evidence.ContentSha256!)
            .ToListAsync(ct);
        // The same side can reach the operator twice (when it is read and again at the hand-off): it is kept once.
        var pictures = input.Pictures
            .Where(p => !live.Contains(Convert.ToHexString(SHA256.HashData(p.Bytes)).ToLowerInvariant()))
            .Select(p => new EvidencePicture(p.Kind, p.ContentType, p.Bytes))
            .ToList();
        if (pictures.Count == 0)
            return [];

        var rows = await WriteRowsAsync(
            new ReviewEvidenceInput(input.OrgId, input.BookingId, input.CheckInSessionId ?? Guid.Empty, input.GuestId, null, false, null, null, null),
            pictures, now, expiresAt, input.Source, input.AddedByUserId, ct);
        logger.LogInformation(
            "Evidence of booking {BookingId}: {Pictures} pictures kept until the decision ({Source})", input.BookingId, rows.Count, input.Source);
        return rows.Select(ItemOf).ToList();
    }

    // A guided retry closes nothing, but the guest may then ask for a person: the frames of the attempt are what the operator compares with the document.
    public IReadOnlyList<EvidencePictureInput> AttemptFrames(FrameSequence sequence, IReadOnlyList<int>? chosen)
    {
        ArgumentNullException.ThrowIfNull(sequence);
        if (!WorkbenchOn || sequence.Frames.Count == 0)
            return [];

        var options = identityOptions.Value;
        var indices = chosen is { Count: > 0 } ? chosen : [sequence.Frames.Count / 2];
        var pictures = new List<EvidencePictureInput>();
        foreach (var index in indices.Where(i => i >= 0 && i < sequence.Frames.Count).Distinct().Take(Math.Max(1, options.Evidence.MaxFrames)))
        {
            if (FramePicture(sequence.Frames[index], options.Evidence.MaxSide) is { } frame)
                pictures.Add(new EvidencePictureInput(frame.Kind, frame.ContentType, frame.Bytes));
        }

        return pictures;
    }

    // The kind of a picture is read from its bytes, never from what the client says.
    public static string? SniffContentType(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF)
            return JpegContentType;
        if (bytes.Length >= 8 && bytes[..8].SequenceEqual(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A }))
            return PngContentType;
        if (bytes.Length >= 12 && bytes[..4].SequenceEqual("RIFF"u8) && bytes[8..12].SequenceEqual("WEBP"u8))
            return WebpContentType;
        if (bytes.Length >= 5 && bytes[..5].SequenceEqual("%PDF-"u8))
            return PdfContentType;
        return null;
    }

    public static string StorageKeyOf(Guid orgId, Guid bookingId, Guid evidenceId) =>
        StorageKeys.EnsureValid($"{StorageKeyPrefix}{orgId}/{bookingId}/{evidenceId}");

    public async Task<int> SaveForReviewAsync(ReviewEvidenceInput input, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(input);
        if (!EvidenceOn)
            return 0;

        // With the operator workbench the pictures of a Ticino stay are kept like any other, only until the operator decides.
        if (input.PropertyKeepsNoDocument && !WorkbenchOn)
        {
            logger.LogInformation("Review evidence of session {SessionId}: the property keeps no document, nothing is kept", input.CheckInSessionId);
            return 0;
        }

        var options = identityOptions.Value;
        if (options.Validate().Count > 0)
        {
            logger.LogWarning("Review evidence of session {SessionId}: the section IdentityVerification is not valid, nothing is kept (evidence_config_invalid)", input.CheckInSessionId);
            return 0;
        }

        var pictures = new List<EvidencePicture>();
        try
        {
            var now = UtcNow();

            var replaced = WorkbenchOn ? 0 : await DeleteLiveAsync(input.OrgId, input.BookingId, IdentityEvidenceDeletionReasons.Replaced, now, ct);

            if (PortraitCrop(input.DocumentFront, options.Evidence.MaxSide, input.CheckInSessionId) is { } crop)
                pictures.Add(new EvidencePicture(IdentityEvidenceKind.DocumentPortrait, PngContentType, crop));

            foreach (var index in (input.ChosenFrames ?? []).Take(options.Evidence.MaxFrames))
            {
                if (input.Sequence is not { } sequence || index < 0 || index >= sequence.Frames.Count)
                    continue;

                if (FramePicture(sequence.Frames[index], options.Evidence.MaxSide) is { } frame)
                    pictures.Add(frame);
            }

            if (pictures.Count == 0)
            {
                logger.LogInformation(
                    "Review evidence of session {SessionId}: nothing to keep ({Replaced} earlier pictures deleted)", input.CheckInSessionId, replaced);
                return 0;
            }

            var expiresAt = now.AddHours(options.Evidence.RetentionHours);
            if (WorkbenchOn && await db.Bookings.IgnoreQueryFilters().AsNoTracking()
                    .Where(b => b.Id == input.BookingId && b.OrgId == input.OrgId)
                    .Select(b => (DateTime?)b.CheckOutDate).FirstOrDefaultAsync(ct) is { } checkOut)
                expiresAt = WorkbenchExpiry(now, checkOut, options.Evidence.RetentionHours);

            var kept = (await WriteRowsAsync(input, pictures, now, expiresAt, IdentityEvidenceSources.CheckIn, null, ct)).Count;
            logger.LogInformation(
                "Review evidence of session {SessionId} kept: {Pictures} pictures for {Hours} hours ({Replaced} earlier pictures deleted)",
                input.CheckInSessionId, kept, options.Evidence.RetentionHours, replaced);
            return kept;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("Review evidence of session {SessionId} not kept (evidence_store_failed, {ErrorType})", input.CheckInSessionId, ex.GetType().Name);
            return 0;
        }
        finally
        {
            foreach (var picture in pictures)
                ImageBytes.Zero(picture.Bytes);
        }
    }

    public async Task<IReadOnlyList<IdentityEvidenceItem>?> ListAsync(HostScope scope, Guid bookingId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var reachable = await db.Bookings
            .Where(booking => booking.OrgId == scope.OrgId && booking.Id == bookingId)
            .InScope(scope)
            .AnyAsync(ct);
        if (!reachable)
            return null;

        var now = UtcNow();
        return await db.IdentityReviewEvidences
            .AsNoTracking()
            .Where(evidence => evidence.OrgId == scope.OrgId && evidence.BookingId == bookingId && evidence.DeletedAt == null && evidence.ExpiresAt > now
                               && evidence.Kind != IdentityEvidenceKind.DocumentReading)
            .OrderBy(evidence => evidence.Kind)
            .ThenBy(evidence => evidence.CreatedAt)
            .Select(evidence => new IdentityEvidenceItem(evidence.Id, evidence.Kind, evidence.CreatedAt, evidence.ExpiresAt, evidence.Source, evidence.ContentSha256, evidence.ContentType))
            .ToListAsync(ct);
    }

    public async Task<IdentityEvidenceContent?> ReadAsync(HostScope scope, Guid bookingId, Guid evidenceId, string actorUserId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(actorUserId);
        if (activityLog is null)
        {
            logger.LogWarning("Review evidence {EvidenceId} not served: no activity log to record the read (evidence_audit_unavailable)", evidenceId);
            return null;
        }

        var now = UtcNow();
        var bookings = db.Bookings.Where(booking => booking.OrgId == scope.OrgId).InScope(scope);
        var row = await db.IdentityReviewEvidences
            .AsNoTracking()
            .Where(evidence => evidence.Id == evidenceId
                               && evidence.OrgId == scope.OrgId
                               && evidence.BookingId == bookingId
                               && evidence.Kind != IdentityEvidenceKind.DocumentReading
                               && evidence.DeletedAt == null
                               && evidence.ExpiresAt > now
                               && bookings.Any(booking => booking.Id == evidence.BookingId))
            .FirstOrDefaultAsync(ct);
        if (row is null || !StorageKeys.IsValid(row.StorageKey))
            return null;

        var plain = await OpenAsync(row, ct);
        if (plain is null)
            return null;

        try
        {
            activityLog.Record(OrgActivity.Of(
                scope.OrgId,
                OrgActivityType.IdentityEvidenceViewed,
                actorUserId,
                row.BookingId.ToString(),
                (OrgActivityDetailKeys.Part, IdentityEvidenceKinds.Code(row.Kind))));
            await db.SaveChangesAsync(ct);
        }
        catch
        {
            Array.Clear(plain);
            throw;
        }

        logger.LogInformation("Review evidence {EvidenceId} of booking {BookingId} read by {UserId}", row.Id, row.BookingId, actorUserId);
        return new IdentityEvidenceContent(row.Id, row.Kind, row.ContentType, plain);
    }

    private async Task<byte[]?> OpenAsync(IdentityReviewEvidence row, CancellationToken ct)
    {
        byte[]? cipher = null;
        try
        {
            await using (var stream = await storage.OpenReadAsync(StorageBucket.Private, row.StorageKey, ct))
            {
                if (stream is null)
                {
                    logger.LogWarning("Review evidence {EvidenceId} not served: its object is gone (evidence_object_missing)", row.Id);
                    return null;
                }

                cipher = await ImageBytes.ReadAllAsync(stream, IdentityVerificationFlowService.MaxImageBytes * 2, ct);
            }

            if (!string.Equals(Convert.ToHexString(SHA256.HashData(cipher)), row.Sha256, StringComparison.OrdinalIgnoreCase))
            {
                logger.LogWarning("Review evidence {EvidenceId} not served: the object is not the one stored (evidence_integrity)", row.Id);
                return null;
            }

            try
            {
                return Protector(row.Id).Unprotect(cipher);
            }
            catch (CryptographicException)
            {
                logger.LogWarning("Review evidence {EvidenceId} not served: it cannot be decrypted (evidence_undecryptable)", row.Id);
                return null;
            }
        }
        finally
        {
            ImageBytes.Zero(cipher);
        }
    }

    // One reading per booking: the document sent again replaces the values of the one before.
    public async Task KeepReadingAsync(Guid orgId, Guid bookingId, Guid checkInSessionId, Guid? guestId, DocumentReadingEvidence reading, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(reading);
        if (!WorkbenchOn)
            return;

        var checkOut = await db.Bookings.IgnoreQueryFilters().AsNoTracking()
            .Where(b => b.Id == bookingId && b.OrgId == orgId)
            .Select(b => (DateTime?)b.CheckOutDate)
            .FirstOrDefaultAsync(ct);
        if (checkOut is null)
            return;

        var now = UtcNow();
        await DeleteLiveAsync(orgId, bookingId, IdentityEvidenceDeletionReasons.Replaced, now, ct, IdentityEvidenceKind.DocumentReading);

        var bytes = JsonSerializer.SerializeToUtf8Bytes(reading, ReadingJson);
        try
        {
            await WriteRowsAsync(
                new ReviewEvidenceInput(orgId, bookingId, checkInSessionId, guestId, null, false, null, null, null),
                [new EvidencePicture(IdentityEvidenceKind.DocumentReading, ReadingContentType, bytes)],
                now, WorkbenchExpiry(now, checkOut.Value, identityOptions.Value.Evidence.RetentionHours), IdentityEvidenceSources.CheckIn, null, ct);
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    public async Task<DocumentReadingEvidence?> ReadReadingAsync(HostScope scope, Guid bookingId, Guid checkInSessionId, string actorUserId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentException.ThrowIfNullOrWhiteSpace(actorUserId);
        if (!WorkbenchOn || activityLog is null)
            return null;

        var now = UtcNow();
        var bookings = db.Bookings.Where(booking => booking.OrgId == scope.OrgId).InScope(scope);
        var row = await db.IdentityReviewEvidences
            .AsNoTracking()
            .Where(evidence => evidence.OrgId == scope.OrgId
                               && evidence.BookingId == bookingId
                               && evidence.CheckInSessionId == checkInSessionId
                               && evidence.Kind == IdentityEvidenceKind.DocumentReading
                               && evidence.DeletedAt == null
                               && evidence.ExpiresAt > now
                               && bookings.Any(booking => booking.Id == evidence.BookingId))
            .OrderByDescending(evidence => evidence.CreatedAt)
            .FirstOrDefaultAsync(ct);
        if (row is null || !StorageKeys.IsValid(row.StorageKey))
            return null;

        var plain = await OpenAsync(row, ct);
        if (plain is null)
            return null;

        try
        {
            var reading = JsonSerializer.Deserialize<DocumentReadingEvidence>(plain, ReadingJson);
            await RecordReadingViewAsync(scope.OrgId, bookingId, actorUserId, now, ct);
            return reading;
        }
        catch (JsonException)
        {
            logger.LogWarning("Review evidence {EvidenceId} not served: it is not a reading (evidence_unreadable)", row.Id);
            return null;
        }
        finally
        {
            Array.Clear(plain);
        }
    }

    // The page of the case reads itself again while it is open: one line per person and hour says who saw the values without filling the log.
    private async Task RecordReadingViewAsync(Guid orgId, Guid bookingId, string actorUserId, DateTime now, CancellationToken ct)
    {
        var activity = OrgActivity.Of(
            orgId, OrgActivityType.IdentityEvidenceViewed, actorUserId, bookingId.ToString(),
            (OrgActivityDetailKeys.Part, IdentityEvidenceKinds.DocumentReading));
        var details = OrgActivityDetails.Serialize(activity.Details);
        var since = now.AddHours(-1);
        var subject = activity.SubjectId;
        if (await db.OrgActivityEntries.AsNoTracking().AnyAsync(
                entry => entry.OrgId == orgId && entry.Type == OrgActivityType.IdentityEvidenceViewed && entry.SubjectId == subject
                         && entry.ActorUserId == actorUserId && entry.When > since && entry.DetailsJson == details, ct))
            return;

        activityLog!.Record(activity);
        await db.SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyDictionary<Guid, PendingEvidenceSummary>> SummariesAsync(Guid orgId, IReadOnlyCollection<Guid> bookingIds, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bookingIds);
        if (!EvidenceOn || bookingIds.Count == 0)
            return new Dictionary<Guid, PendingEvidenceSummary>();

        var now = UtcNow();
        var ids = bookingIds.ToList();
        var groups = await db.IdentityReviewEvidences
            .AsNoTracking()
            .Where(evidence => evidence.OrgId == orgId && ids.Contains(evidence.BookingId) && evidence.DeletedAt == null && evidence.ExpiresAt > now
                               && evidence.Kind != IdentityEvidenceKind.DocumentReading)
            .GroupBy(evidence => evidence.BookingId)
            .Select(group => new { BookingId = group.Key, Count = group.Count(), ExpiresAt = group.Min(evidence => evidence.ExpiresAt) })
            .ToListAsync(ct);
        return groups.ToDictionary(group => group.BookingId, group => new PendingEvidenceSummary(group.Count, group.ExpiresAt));
    }

    /// <summary>
    /// Deletes the live evidence of a booking (the objects, then the rows marked with <paramref name="reason"/>, a code of <see cref="IdentityEvidenceDeletionReasons"/>), whatever
    /// the flags say: a deletion is never behind a flag. What was deleted before a failure of the storage is saved, and the failure is thrown: the purge finishes it.
    /// Returns how many pictures were deleted.
    /// </summary>
    public async Task<int> DeleteForBookingAsync(Guid orgId, Guid bookingId, string reason, CancellationToken ct)
    {
        if (!IdentityEvidenceDeletionReasons.All.Contains(reason, StringComparer.Ordinal))
            throw new ArgumentException("Not a reason of the deletion of an evidence.", nameof(reason));

        var deleted = await DeleteLiveAsync(orgId, bookingId, reason, UtcNow(), ct);
        if (deleted > 0)
            logger.LogInformation("Review evidence of booking {BookingId}: {Pictures} pictures deleted ({Reason})", bookingId, deleted, reason);

        return deleted;
    }

    private async Task<int> DeleteLiveAsync(
        Guid orgId, Guid bookingId, string reason, DateTime now, CancellationToken ct, IdentityEvidenceKind? only = null)
    {
        var live = await db.IdentityReviewEvidences
            .IgnoreQueryFilters()
            .Where(evidence => evidence.OrgId == orgId && evidence.BookingId == bookingId && evidence.DeletedAt == null && (only == null || evidence.Kind == only))
            .ToListAsync(ct);
        if (live.Count == 0)
            return 0;

        var deleted = 0;
        try
        {
            deleted = await IdentityReviewEvidenceCleaner.DeleteAsync(storage, live, reason, now, ct);
        }
        finally
        {
            if (live.Any(evidence => evidence.DeletedAt is not null))
                await db.SaveChangesAsync(CancellationToken.None);
        }

        return deleted;
    }

    private static IdentityEvidenceItem ItemOf(IdentityReviewEvidence evidence) =>
        new(evidence.Id, evidence.Kind, evidence.CreatedAt, evidence.ExpiresAt, evidence.Source, evidence.ContentSha256, evidence.ContentType);

    private async Task<List<IdentityReviewEvidence>> WriteRowsAsync(
        ReviewEvidenceInput input,
        List<EvidencePicture> pictures,
        DateTime now,
        DateTime expiresAt,
        string source,
        string? addedByUserId,
        CancellationToken ct)
    {
        var rows = new List<IdentityReviewEvidence>(pictures.Count);
        try
        {
            foreach (var picture in pictures)
            {
                var row = new IdentityReviewEvidence
                {
                    Id = Guid.NewGuid(),
                    OrgId = input.OrgId,
                    BookingId = input.BookingId,
                    GuestId = input.GuestId,
                    CheckInSessionId = input.CheckInSessionId,
                    VerificationLogId = input.VerificationLogId,
                    Kind = picture.Kind,
                    ContentType = picture.ContentType,
                    CreatedAt = now,
                    ExpiresAt = expiresAt,
                    ContentSha256 = picture.Kind == IdentityEvidenceKind.DocumentReading ? null : Convert.ToHexString(SHA256.HashData(picture.Bytes)).ToLowerInvariant(),
                    Source = source,
                    AddedByUserId = string.IsNullOrWhiteSpace(addedByUserId) ? null : addedByUserId,
                };
                row.StorageKey = StorageKeyOf(row.OrgId, row.BookingId, row.Id);
                rows.Add(row);

                var cipher = Protector(row.Id).Protect(picture.Bytes);
                try
                {
                    row.Sha256 = Convert.ToHexString(SHA256.HashData(cipher));
                    using var content = new MemoryStream(cipher, writable: false);
                    await storage.PutAsync(StorageBucket.Private, row.StorageKey, content, StoredContentType, ct);
                }
                finally
                {
                    Array.Clear(cipher);
                }

                db.Set<IdentityReviewEvidence>().Add(row);
            }

            await db.SaveChangesAsync(ct);
            return rows;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            foreach (var row in rows)
            {
                var entry = db.Entry(row);
                if (entry.State != EntityState.Detached)
                    entry.State = EntityState.Detached;

                try
                {
                    await storage.DeleteAsync(StorageBucket.Private, row.StorageKey, CancellationToken.None);
                }
                catch (Exception cleanup) when (cleanup is not OperationCanceledException)
                {
                    logger.LogWarning("Review evidence {EvidenceId}: its object could not be deleted after a failure ({ErrorType}); the purge deletes it", row.Id, cleanup.GetType().Name);
                }
            }

            throw;
        }
    }

    private byte[]? PortraitCrop(byte[]? documentFront, int maxSide, Guid sessionId)
    {
        if (documentFront is not { Length: > 0 })
            return null;

        var settings = biometricOptions.Value;
        if (settings.VerificationTimeoutMs <= 0)
            return null;

        RasterImage? document = null;
        RasterImage? rotated = null;
        RasterImage? crop = null;
        RasterImage? scaled = null;
        using var budget = new CancellationTokenSource(TimeSpan.FromMilliseconds(settings.VerificationTimeoutMs));
        try
        {
            document = RasterImage.Decode(documentFront, settings.MaxImagePixels);
            var face = DocumentPortrait.Find(detector, document, settings, budget.Token, out rotated);
            if (face is null)
            {
                logger.LogInformation("Review evidence of session {SessionId}: no portrait found on the document (evidence_no_portrait)", sessionId);
                return null;
            }

            var source = rotated ?? document;
            var marginX = face.Width * PortraitMargin;
            var marginY = face.Height * PortraitMargin;
            var left = Math.Max(0, (int)Math.Floor(face.X - marginX));
            var top = Math.Max(0, (int)Math.Floor(face.Y - marginY));
            var right = Math.Min(source.Width, (int)Math.Ceiling(face.X + face.Width + marginX));
            var bottom = Math.Min(source.Height, (int)Math.Ceiling(face.Y + face.Height + marginY));
            if (right - left < 1 || bottom - top < 1)
                return null;

            crop = source.Cropped(left, top, right - left, bottom - top);
            scaled = Fit(crop, maxSide);
            return CardPngEncoder.Encode(scaled ?? crop);
        }
        catch (InvalidDataException)
        {
            logger.LogInformation("Review evidence of session {SessionId}: the document cannot be decoded (evidence_document_undecodable)", sessionId);
            return null;
        }
        catch (BiometricUnavailableException)
        {
            logger.LogInformation("Review evidence of session {SessionId}: the models are not available, no crop (evidence_models_unavailable)", sessionId);
            return null;
        }
        catch (OperationCanceledException) when (budget.IsCancellationRequested)
        {
            logger.LogWarning("Review evidence of session {SessionId}: the portrait was not found in time (evidence_portrait_timeout)", sessionId);
            return null;
        }
        finally
        {
            scaled?.Dispose();
            crop?.Dispose();
            rotated?.Dispose();
            document?.Dispose();
        }
    }

    /// <summary>
    /// A frame chosen by the server, as it is kept: the JPEG received without its metadata when it fits <paramref name="maxSide"/> and was sent upright; otherwise a PNG of
    /// the decoded frame (upright), scaled to fit. Null for a frame whose pixels are gone.
    /// </summary>
    private static EvidencePicture? FramePicture(SequenceFrame frame, int maxSide)
    {
        var image = frame.Image;
        if (image.Rgb.Length == 0)
            return null;

        if (Math.Max(image.Width, image.Height) <= maxSide
            && ExifOrientation.Read(frame.Jpeg) == 1
            && JpegMetadata.TryStrip(frame.Jpeg, out var stripped))
        {
            return new EvidencePicture(IdentityEvidenceKind.Frame, JpegContentType, stripped);
        }

        using var scaled = Fit(image, maxSide);
        return new EvidencePicture(IdentityEvidenceKind.Frame, PngContentType, CardPngEncoder.Encode(scaled ?? image));
    }

    private static RasterImage? Fit(RasterImage image, int maxSide)
    {
        var longest = Math.Max(image.Width, image.Height);
        if (longest <= maxSide)
            return null;

        var scale = (double)maxSide / longest;
        return image.Resized(Math.Max(1, (int)Math.Round(image.Width * scale)), Math.Max(1, (int)Math.Round(image.Height * scale)));
    }

    private IDataProtector Protector(Guid evidenceId) => dataProtection.CreateProtector(ContentPurpose, evidenceId.ToString("N"));

    private DateTime UtcNow() => clock.GetUtcNow().UtcDateTime;

    private sealed record EvidencePicture(IdentityEvidenceKind Kind, string ContentType, byte[] Bytes);
}

public sealed record ReviewEvidenceInput(
    Guid OrgId,
    Guid BookingId,
    Guid CheckInSessionId,
    Guid? GuestId,
    Guid? VerificationLogId,
    bool PropertyKeepsNoDocument,
    byte[]? DocumentFront,
    FrameSequence? Sequence,
    IReadOnlyList<int>? ChosenFrames);

public sealed record IdentityEvidenceItem(
    Guid Id,
    IdentityEvidenceKind Kind,
    DateTime CreatedAt,
    DateTime ExpiresAt,
    string? Source = null,
    string? ContentSha256 = null,
    string? ContentType = null);

public sealed record EvidencePictureInput(IdentityEvidenceKind Kind, string ContentType, byte[] Bytes);

public sealed record KeepEvidenceInput(
    Guid OrgId,
    Guid BookingId,
    Guid? CheckInSessionId,
    Guid? GuestId,
    bool PropertyKeepsNoDocument,
    string Source,
    string? AddedByUserId,
    IReadOnlyList<EvidencePictureInput> Pictures);

public sealed record DocumentReadingEvidence(
    string? FirstName,
    string? LastName,
    DateOnly? BirthDate,
    string? DocumentNumber,
    string? Nationality,
    DateOnly? ExpiryDate);

public sealed record IdentityEvidenceContent(Guid Id, IdentityEvidenceKind Kind, string ContentType, byte[] Bytes);

public static class IdentityEvidenceKinds
{
    public const string DocumentPortrait = "documentPortrait";
    public const string Frame = "frame";
    public const string DocumentFront = "documentFront";
    public const string DocumentBack = "documentBack";
    public const string Selfie = "selfie";
    public const string Other = "other";
    public const string DocumentReading = "documentReading";

    public static string Code(IdentityEvidenceKind kind) => kind switch
    {
        IdentityEvidenceKind.DocumentPortrait => DocumentPortrait,
        IdentityEvidenceKind.Frame => Frame,
        IdentityEvidenceKind.DocumentFront => DocumentFront,
        IdentityEvidenceKind.DocumentBack => DocumentBack,
        IdentityEvidenceKind.Selfie => Selfie,
        IdentityEvidenceKind.Other => Other,
        IdentityEvidenceKind.DocumentReading => DocumentReading,
        _ => throw new ArgumentOutOfRangeException(nameof(kind), kind, "Unknown kind of evidence"),
    };

    public static IdentityEvidenceKind? Parse(string? code) => code switch
    {
        DocumentFront => IdentityEvidenceKind.DocumentFront,
        DocumentBack => IdentityEvidenceKind.DocumentBack,
        Selfie => IdentityEvidenceKind.Selfie,
        Other => IdentityEvidenceKind.Other,
        _ => null,
    };
}

/// <summary>
/// Deletes evidence kept for a reviewer (E73/F01/US02): the encrypted object in the private bucket, then the row marked deleted with its reason; the row stays as the trace of
/// the deletion. The one place, used by the store (a decision, a new set), the purge (expired, decided, abandoned) and the erasure of a guest. The objects go at once and the
/// rows are only staged: the caller saves. A failure of the storage is thrown; the rows marked before it stay marked in the context, for the caller to save.
/// </summary>
internal static class IdentityReviewEvidenceCleaner
{
    public static async Task<int> DeleteAsync(
        IFileStorage storage,
        IEnumerable<IdentityReviewEvidence> rows,
        string reason,
        DateTime now,
        CancellationToken ct)
    {
        var deleted = 0;
        foreach (var row in rows)
        {
            if (row.DeletedAt is not null)
                continue;

            if (StorageKeys.IsValid(row.StorageKey))
                await storage.DeleteAsync(StorageBucket.Private, row.StorageKey, ct);

            row.DeletedAt = now;
            row.DeletionReason = reason;
            deleted++;
        }

        return deleted;
    }
}
