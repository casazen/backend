using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Identity;
using Casazen.Core.Services;
using Casazen.Infrastructure.Identity;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

// With the operator workbench the person who decides sees what the guest sent: the sides of the document go to the evidence of the
// review before they are deleted from the check-in, and the selfie of a failed attempt is kept with them. Optional: a failure here is
// logged and the hand-off goes on.
public sealed partial class IdentityVerificationFlowService
{
    private bool WorkbenchOn => reviewEvidence?.WorkbenchOn == true;

    private async Task HandDocumentToOperatorAsync(GuestCheckInSession session, CancellationToken ct)
    {
        if (WorkbenchOn)
            await KeepDocumentForOperatorAsync(session, ct);

        await DeleteStoredDocumentAsync(session, ct);
    }

    // The verification passed on its own: what was kept for a person who never had to decide goes now (the hourly purge would find it too).
    private async Task ForgetOperatorEvidenceAsync(GuestCheckInSession session)
    {
        if (reviewEvidence is null || !WorkbenchOn)
            return;

        try
        {
            await reviewEvidence.DeleteForBookingAsync(session.OrgId, session.BookingId, IdentityEvidenceDeletionReasons.Decided, CancellationToken.None);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("Session {SessionId}: the evidence of the passed verification was not deleted ({ErrorType}); the purge deletes it", session.Id, ex.GetType().Name);
        }
    }

    private async Task KeepDocumentForOperatorAsync(GuestCheckInSession session, CancellationToken ct)
    {
        var pictures = new List<EvidencePictureInput>();
        try
        {
            var kept = await db.DocumentImages
                .IgnoreQueryFilters()
                .AsNoTracking()
                .Where(i => i.OrgId == session.OrgId && i.BookingId == session.BookingId && i.DeletedAt == null)
                .OrderByDescending(i => i.UploadedAt)
                .Select(i => new { i.FrontImageUrl, i.BackImageUrl })
                .FirstOrDefaultAsync(ct);
            if (kept is not null)
            {
                if (await ReadKeptObjectAsync(kept.FrontImageUrl, ct) is { } front)
                    pictures.Add(new EvidencePictureInput(IdentityEvidenceKind.DocumentFront, ContentTypeOf(front), front));
                if (await ReadKeptObjectAsync(kept.BackImageUrl, ct) is { } back)
                    pictures.Add(new EvidencePictureInput(IdentityEvidenceKind.DocumentBack, ContentTypeOf(back), back));
            }

            // A document read from the scan of the check-in form is never copied to the archive: without this the operator would not see the
            // document the guest already sent.
            if (pictures.Count == 0)
                AddSavedScan(session, pictures);

            await KeepForOperatorAsync(session, pictures, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("Session {SessionId}: the document was not kept for the operator ({ErrorType})", session.Id, ex.GetType().Name);
        }
        finally
        {
            foreach (var picture in pictures)
                ImageBytes.Zero(picture.Bytes);
        }
    }

    private void AddSavedScan(GuestCheckInSession session, List<EvidencePictureInput> pictures)
    {
        if (LoadScannedDocument(session, DocumentSide.Front) is { Length: > 0 } front)
            pictures.Add(new EvidencePictureInput(IdentityEvidenceKind.DocumentFront, ContentTypeOf(front), front));
        if (!session.CheckInDocumentIsSingle && LoadScannedDocument(session, DocumentSide.Back) is { Length: > 0 } back)
            pictures.Add(new EvidencePictureInput(IdentityEvidenceKind.DocumentBack, ContentTypeOf(back), back));
    }

    private Task KeepSelfieForOperatorAsync(GuestCheckInSession session, byte[]? selfie, CancellationToken ct) =>
        KeepPictureForOperatorAsync(session, IdentityEvidenceKind.Selfie, selfie, ct);

    private Task KeepSideForOperatorAsync(GuestCheckInSession session, DocumentSide side, byte[] bytes, CancellationToken ct) =>
        KeepPictureForOperatorAsync(session, SideKind(side), bytes, ct);

    private async Task KeepPictureForOperatorAsync(GuestCheckInSession session, IdentityEvidenceKind kind, byte[]? picture, CancellationToken ct)
    {
        if (!WorkbenchOn || picture is not { Length: > 0 })
            return;

        var copy = picture.ToArray();
        try
        {
            await KeepForOperatorAsync(session, [new EvidencePictureInput(kind, ContentTypeOf(copy), copy)], ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("Session {SessionId}: a picture was not kept for the operator ({ErrorType})", session.Id, ex.GetType().Name);
        }
        finally
        {
            ImageBytes.Zero(copy);
        }
    }

    private async Task KeepForOperatorAsync(GuestCheckInSession session, List<EvidencePictureInput> pictures, CancellationToken ct)
    {
        if (reviewEvidence is null || pictures.Count == 0)
            return;

        var keepsNoDocument = await DocumentNotArchivedAsync(session.Booking.Property, ct);
        await reviewEvidence.KeepAsync(
            new KeepEvidenceInput(
                session.OrgId,
                session.BookingId,
                session.Id,
                session.IdentityGuestId ?? session.Booking.GuestId,
                keepsNoDocument,
                IdentityEvidenceSources.CheckIn,
                null,
                pictures),
            ct);
    }

    private async Task<byte[]?> ReadKeptObjectAsync(string? key, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(key))
            return null;

        await using var stream = await storage.OpenReadAsync(StorageBucket.Private, key, ct);
        if (stream is null)
            return null;

        var cipher = await ImageBytes.ReadAllAsync(stream, MaxImageBytes * 2, ct);
        try
        {
            return dataProtection.CreateProtector(DocumentImageContentPurpose).Unprotect(cipher);
        }
        finally
        {
            Array.Clear(cipher);
        }
    }

    private async Task KeepReadingForOperatorAsync(GuestCheckInSession session, DocumentReadingFields? fields, CancellationToken ct)
    {
        if (reviewEvidence is null || !WorkbenchOn || fields is null)
            return;

        try
        {
            await reviewEvidence.KeepReadingAsync(
                session.OrgId, session.BookingId, session.Id, session.IdentityGuestId ?? session.Booking.GuestId,
                new DocumentReadingEvidence(
                    fields.GivenNames, fields.Surname, fields.DateOfBirth, fields.DocumentNumber, fields.Nationality, fields.ExpirationDate),
                ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError("Session {SessionId}: the values of the document were not kept for the operator ({ErrorType})", session.Id, ex.GetType().Name);
        }
    }

    private static IdentityEvidenceKind SideKind(DocumentSide side) =>
        side == DocumentSide.Back ? IdentityEvidenceKind.DocumentBack : IdentityEvidenceKind.DocumentFront;

    private static string ContentTypeOf(byte[] bytes) =>
        IdentityReviewEvidenceStore.SniffContentType(bytes) ?? IdentityReviewEvidenceStore.JpegContentType;
}
