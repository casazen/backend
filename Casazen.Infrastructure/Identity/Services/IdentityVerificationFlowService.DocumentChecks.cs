using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Identity;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// The document step of the self-hosted identity verification (E71/F01/US03/T01, NF-189, NF-190, NF-191, <c>Features:CheckInIdentitySelfHosted</c> together with
/// <c>Features:CheckInIdentityVerification</c>): on top of the reading of today (<see cref="IdentityVerificationFlowService.SubmitDocumentAsync(GuestCheckInSession, Stream, DocumentSide, CancellationToken)"/>)
/// every picture of the document is checked, after the consent and the reading of its MRZ, and only the pictures that pass are kept. With the flow off none of this runs and the step
/// reads exactly as before.
/// </summary>
/// <remarks>
/// <para><b>The format</b> comes from the MRZ as soon as one is read (<see cref="DocumentFormatRegistry.DetectFromMrz"/>) and is kept in <see cref="GuestCheckInSession.IdentityFormatId"/>;
/// an MRZ of a format the registry does not hold closes the verification with the outcome <c>format_unsupported</c> (a person decides, counted apart). Before an MRZ is read the format is
/// not known and the checks use the card the registry holds (<see cref="DocumentPictureAnalyzer.DefaultCardFormat"/>, the Italian electronic identity card, the only registered two-sided
/// ID-1 layout): a second ID-1 format needs the MRZ read first, which only the back of a card has, so its front is still checked as the default until its back comes.</para>
/// <para><b>A picture is good or it is refused.</b> A picture with any guidance code (the geometry of its card, the side it shows or a repeated side, the quality of the capture) is refused
/// with those codes: nothing of it is kept, it is not an attempt (<c>BiometricAttempts</c> never moves) and it counts as a refusal of its side (<c>StoredDocumentCheck.Refusals</c>). After
/// <c>policy.document.maxRecapturesPerSide</c> refusals of one side the next refusal of it answers <c>document_unreadable</c> and a person decides (<c>review</c>).</para>
/// <para><b>A card held crooked</b> (IDENT-TILT): the geometry of the picture finds the card at its angle up to <see cref="DocumentGeometryRules.MaxTiltDegrees"/> either way and hands the step the card levelled
/// (<see cref="DocumentGeometryReport.RectifiedCard"/>, owned by the <see cref="DocumentPicture"/> and zeroed with it): the zones of the format, the MRZ band and the portrait are read on that card, not on
/// the picture, so that they are where the layout puts them. A card held more crooked is a picture with the guidance code <c>document_edges_not_visible</c> like any other. Nothing changes for a card that lies straight.</para>
/// <para><b>The MRZ is read on the card</b> (<see cref="CardMrzReader"/>), the one the zones are read on, and not on the whole photo: the ground around the card fills the rows the band is looked for in.
/// The upload is opened and inspected once, for the format of the attempt (<see cref="ReadUploadMrzAsync"/>), and the checks take that report unless the MRZ names another format; the picture kept of
/// the other side is read the same way. Only a picture with no card to straighten is read as it lies.</para>
/// <para><b>Fail closed.</b> A model that fails, a policy file or a registry that is not usable, a service that is not there: the verification goes to a person and nothing is approved.</para>
/// <para><b>Privacy</b>: the log names the session, the side, the codes and the counts; never a picture, a value read, an MRZ text or a hash. The values read live in the memory of the
/// request, are handed to the checker of the coherence and dropped; what is kept is flags, hashes and the names and results of the checks.</para>
/// </remarks>
public sealed partial class IdentityVerificationFlowService
{
    private sealed record DocumentStepServices(
        DocumentPictureAnalyzer Pictures,
        DocumentSideClassifier Sides,
        DocumentCoherenceChecker Coherence,
        DocumentFormatRegistry Formats,
        IdentityDecisionPolicy Policy);

    private sealed record DocumentPictureChecks(
        DocumentFormat Format,
        bool FormatDetected,
        string? ClassifiedSide,
        string DHash,
        IReadOnlyList<ZonedField> Fields,
        bool AcceptedFromSavedEvidence);

    private sealed record DocumentPictureStep(DocumentStepResult? Answer, DocumentPictureChecks? Checks);

    private sealed record KeptSide(IReadOnlyList<ZonedField> Fields, MrzReading Mrz);

    private sealed class OpenedDocumentPicture(DocumentPicture picture, DocumentFormat format, DocumentSide side) : IDisposable
    {
        public DocumentPicture Picture { get; } = picture;

        public DocumentFormat Format { get; } = format;

        public DocumentSide Side { get; } = side;

        public DocumentGeometryReport? Report { get; set; }

        public void Dispose() => Picture.Dispose();
    }

    /// <summary>
    /// The services of the document step are all there. The application registers them (the part <c>DocumentStep</c> and the ones it relies on); a flow built by hand without them (a
    /// tool, a test of another task) reads the document as it always did, and a policy or a registry that is registered but cannot be used is a person, never a pass. That the application
    /// does register them all is proved by <c>DocumentStepRegistrationTests</c>: a service that stopped being registered would turn the checks off in silence, and that test fails.
    /// </summary>
    internal bool DocumentChecksWired =>
        documentPictures is not null && sideClassifier is not null && coherenceChecker is not null && formats is not null && identityPolicy is not null;

    private bool DocumentStepOn => SelfHostedOn && DocumentChecksWired;

    /// <summary>
    /// The document is complete: for a document of two sides (or of one) the face and the MRZ were found across its pictures (<see cref="IsComplete"/>), and with the checks of the
    /// self-hosted document step on (<see cref="DocumentStepOn"/>) every side of its format passed its checks and the format is known (a picture of the self-hosted flow that did not
    /// pass is never kept, so a kept picture has the geometry ok; one written before the flow was on has not).
    /// </summary>
    private bool DocumentComplete(GuestCheckInSession session, StoredDocumentCheck check)
    {
        if (!IsComplete(check))
            return false;

        if (!DocumentStepOn)
            return true;

        return check.Front is { GeometryOk: true } or { AcceptedFromSavedEvidence: true }
            && (!check.TwoSided || check.Back is { GeometryOk: true } or { AcceptedFromSavedEvidence: true })
            && !string.IsNullOrEmpty(session.IdentityFormatId);
    }

    private static List<string> RejectionGuidance(CaptureAssessment? assessment, MrzReading mrzReading) =>
        (assessment?.GuidanceCodes ?? [])
            .Concat(CaptureGuidanceCodes.FromMrzQuality(mrzReading.Quality))
            .Append(CaptureGuidanceCodes.ShowWholeDocument)
            .Append("document_not_recognized")
            .Distinct(StringComparer.Ordinal)
            .ToList();

    private DocumentStepServices? StepServices()
    {
        var snapshot = identityPolicy?.Snapshot;
        if (documentPictures is null || sideClassifier is null || coherenceChecker is null || formats is null || snapshot is null || !snapshot.IsReady)
            return null;

        return new DocumentStepServices(documentPictures, sideClassifier, coherenceChecker, formats, snapshot.Policy);
    }

    private int MrzWorkingSide => (mrzOptions?.Value ?? new MrzOcrOptions()).MaxWorkingSide;

    private async Task<(MrzReading Reading, OpenedDocumentPicture? Opened)> ReadUploadMrzAsync(
        GuestCheckInSession session, byte[] bytes, DocumentSide side, bool consented, bool fromSavedScan, CancellationToken ct)
    {
        var services = DocumentStepOn && consented ? StepServices() : null;
        DocumentFormat? format = null;
        if (services is not null)
            format = services.Formats.Get(session.IdentityFormatId) ?? DocumentPictureAnalyzer.DefaultCardFormat(services.Formats.All);

        if (services is null || format is null || !format.Sides.Contains(DocumentSides.CodeOf(side), StringComparer.Ordinal))
            return (await CardMrzReader.ReadPhotoAsync(mrz, bytes, ct), null);

        DocumentPicture picture;
        try
        {
            picture = services.Pictures.Open(bytes, allowPortraitCrop: fromSavedScan);
        }
        catch (InvalidDataException)
        {
            return (await CardMrzReader.ReadPhotoAsync(mrz, bytes, ct), null);
        }

        var opened = new OpenedDocumentPicture(picture, format, side);
        try
        {
            try
            {
                opened.Report = picture.Inspect(format, side, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // The checks inspect the picture again, fail the same way and hand the verification to a person.
                return (await CardMrzReader.ReadPhotoAsync(mrz, bytes, ct), opened);
            }

            return (await CardMrzReader.ReadAsync(mrz, picture, opened.Report, bytes, MrzWorkingSide, ct), opened);
        }
        catch
        {
            opened.Dispose();
            throw;
        }
    }

    private async Task<DocumentPictureStep> CheckDocumentPictureAsync(
        GuestCheckInSession session,
        FlowContext context,
        byte[] bytes,
        DocumentSide side,
        MrzReading mrzReading,
        DocumentReading reading,
        CaptureAssessment? assessment,
        OpenedDocumentPicture? opened,
        CancellationToken ct,
        bool fromSavedScan,
        bool canUseSavedPortrait,
        bool canUseSavedMrz)
    {
        Task<DocumentStepResult> DocumentProblem(string outcome, string reason, string guidance)
        {
            if (!fromSavedScan)
                return HandOffDocumentAsync(session, context, side, outcome, reason, guidance, ct);

            var previous = ReadCheck(session);
            return Task.FromResult(new DocumentStepResult(DocumentReading.Nothing, false, [guidance], false,
                context.DocumentNotArchived, side, previous is null ? [] : SidesOf(previous.TwoSided, previous.Front, previous.Back)));
        }

        var services = StepServices();
        if (services is null)
        {
            logger.LogWarning("Document step of session {SessionId}: the policy of the self-hosted flow is not usable", session.Id);
            return Answer(await DocumentProblem(IdentityOutcomeCodes.Unavailable, VerificationAlertReasons.TechnicalError, IdentityGuidanceCodes.DocumentUnreadable));
        }

        var pictureSha256 = Sha256(bytes);
        var policy = services.Policy;
        Task<DocumentStepResult> Refuse(IReadOnlyList<string> codes) => RefuseDocumentAsync(session, context, side, codes, pictureSha256, policy, fromSavedScan, ct);

        DocumentFormat? format;
        var detected = false;
        if (mrzReading.Result is { } machine)
        {
            format = services.Formats.DetectFromMrz(machine.DocumentCode, machine.IssuingState, machine.MrzType);
            if (format is null)
            {
                if (!machine.CheckDigitsValid)
                {
                    logger.LogInformation("Document step of session {SessionId}: the MRZ is doubtful and its format is not in the registry; the picture is asked again", session.Id);
                    return Answer(await Refuse(RejectionGuidance(assessment, mrzReading)));
                }

                logger.LogInformation("Document step of session {SessionId}: the format of the document is not in the registry", session.Id);
                return Answer(await DocumentProblem(IdentityOutcomeCodes.FormatUnsupported, VerificationAlertReasons.Review, IdentityGuidanceCodes.DocumentFormatUnsupported));
            }

            detected = true;
        }
        else
        {
            format = services.Formats.Get(session.IdentityFormatId) ?? DocumentPictureAnalyzer.DefaultCardFormat(services.Formats.All);
            if (format is null)
            {
                logger.LogWarning("Document step of session {SessionId}: the registry holds no format to check the document as", session.Id);
                return Answer(await DocumentProblem(IdentityOutcomeCodes.Unavailable, VerificationAlertReasons.TechnicalError, IdentityGuidanceCodes.DocumentUnreadable));
            }
        }

        if (!format.Sides.Contains(DocumentSides.CodeOf(side), StringComparer.Ordinal))
            return Answer(await Refuse([IdentityGuidanceCodes.DocumentWrongSide]));

        DocumentPicture? own = null;
        DocumentPicture picture;
        if (opened is not null)
        {
            picture = opened.Picture;
        }
        else
        {
            try
            {
                own = services.Pictures.Open(bytes, allowPortraitCrop: fromSavedScan);
            }
            catch (InvalidDataException)
            {
                return Answer(await Refuse([CaptureGuidanceCodes.RetakePicture]));
            }

            picture = own;
        }

        using (own)
        {
            DocumentGeometryReport report;
            ulong hash;
            try
            {
                report = opened is { Report: { } inspected } && opened.Side == side && string.Equals(opened.Format.Id, format.Id, StringComparison.Ordinal)
                    ? inspected
                    : picture.Inspect(format, side, ct);
                hash = picture.DHash();
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogError("Document geometry of session {SessionId} failed ({ErrorType})", session.Id, ex.GetType().Name);
                return Answer(await DocumentProblem(IdentityOutcomeCodes.TechnicalError, VerificationAlertReasons.TechnicalError, IdentityGuidanceCodes.DocumentUnreadable));
            }

            // The side the picture shows by its content, and whether it repeats the other side: the first code, since the guest is asked for the other side either way.
            var shown = services.Sides.Classify(report, mrzReading.Result is not null, format);
            var fingerprint = new DocumentPictureFingerprint(pictureSha256, hash, shown);
            var pair = services.Sides.CheckPair(
                side, fingerprint, OtherSideFingerprint(ReadCheck(session), side), services.Policy.Document.PerceptualDuplicateMaxDistance);

            var codes = new List<string>();
            if (pair is not null)
                codes.Add(pair);

            var acceptedFromSavedEvidence = (canUseSavedPortrait || canUseSavedMrz)
                && report.Codes.Any(IsFramingIssue);
            codes.AddRange(acceptedFromSavedEvidence ? report.Codes.Where(code => !IsFramingIssue(code)) : report.Codes);
            codes.AddRange(assessment?.GuidanceCodes ?? []);
            var refusal = codes.Distinct(StringComparer.Ordinal).ToList();
            if (refusal.Count > 0)
                return Answer(await Refuse(refusal));

            if (reading.Method == DocumentReadingMethod.None && !canUseSavedPortrait)
                return Answer(await Refuse(RejectionGuidance(assessment, mrzReading)));

            IReadOnlyList<ZonedField> fields = [];
            if (ZonesAreNeeded(format, side, ReadCheck(session), context.DocumentNotArchived && !fromSavedScan))
                fields = await picture.ReadFieldsAsync(format, side, report, ct);

            return new DocumentPictureStep(
                null,
                new DocumentPictureChecks(format, detected, shown is { } showed ? DocumentSides.CodeOf(showed) : null, PerceptualHash.ToHex(hash), fields, acceptedFromSavedEvidence));
        }
    }

    private static bool IsFramingIssue(string code) =>
        code is IdentityGuidanceCodes.DocumentNotFound or IdentityGuidanceCodes.DocumentEdgesNotVisible;

    private static DocumentPictureStep Answer(DocumentStepResult answer) => new(answer, null);

    /// <summary>
    /// Whether the fields of this picture are read by zone now: only when <see cref="CheckCoherenceAsync"/> can use them. A format of one side checks the picture against its own MRZ, so its
    /// zones are always needed. A format of two sides needs the other side in as well, and kept (outside Ticino) to be read again with this one: the first picture of a card, and every
    /// picture of a property that keeps no document (the two sides are never in memory together), would have their zones read to be thrown away, the heaviest reading of the step.
    /// </summary>
    private static bool ZonesAreNeeded(DocumentFormat format, DocumentSide side, StoredDocumentCheck? previous, bool noSavedSide)
    {
        if (format.Sides.Count == 1)
            return true;

        if (noSavedSide)
            return false;

        return side switch
        {
            DocumentSide.Front => previous?.Back is not null,
            DocumentSide.Back => previous?.Front is not null,
            _ => false,
        };
    }

    private static DocumentPictureFingerprint? OtherSideFingerprint(StoredDocumentCheck? stored, DocumentSide side)
    {
        if (stored is null || side == DocumentSide.Single)
            return null;

        var (other, sha) = side == DocumentSide.Front ? (stored.Back, stored.BackSha256) : (stored.Front, stored.PhotoSha256);
        if (other is null)
            return null;

        ulong? hash = PerceptualHash.TryParseHex(other.DHash, out var parsedHash) ? parsedHash : null;
        DocumentSide? shown = !string.IsNullOrWhiteSpace(other.ClassifiedSide) && DocumentSides.TryParse(other.ClassifiedSide, out var parsedSide) ? parsedSide : null;
        return new DocumentPictureFingerprint(sha ?? string.Empty, hash, shown);
    }

    /// <summary>
    /// Refuses a picture with its guidance <paramref name="codes"/>: nothing of it is kept and it is not an attempt, but it counts as a refusal of its side. The refusal that goes
    /// beyond <c>policy.document.maxRecapturesPerSide</c> answers <c>document_unreadable</c> instead, and a person decides (<c>review</c>). The same file refused again (the SHA-256
    /// <paramref name="pictureSha256"/> is the one of the picture last refused for this side: a request the network repeated, a double submit) is refused with the same codes and is not
    /// counted a second time. The record is read here, under the lock of the row of the session (<c>SubmitDocumentAsync</c>), so two refusals at the same time are two refusals.
    /// </summary>
    private async Task<DocumentStepResult> RefuseDocumentAsync(
        GuestCheckInSession session,
        FlowContext context,
        DocumentSide side,
        IReadOnlyList<string> codes,
        string pictureSha256,
        IdentityDecisionPolicy policy,
        bool fromSavedScan,
        CancellationToken ct)
    {
        var now = UtcNow();
        var sideCode = DocumentSides.CodeOf(side);
        var previous = ReadCheck(session) ?? NewDocumentCheck(session, context, now);
        if (previous.RefusedSha256 is { } lastRefused
            && lastRefused.TryGetValue(sideCode, out var lastSha)
            && string.Equals(lastSha, pictureSha256, StringComparison.Ordinal))
        {
            logger.LogInformation(
                "Document step of session {SessionId}: the same picture of the {Side} side was refused again ({Codes}), not counted twice",
                session.Id, sideCode, string.Join(',', codes));
            return new DocumentStepResult(
                DocumentReading.Nothing, false, codes, false, context.DocumentNotArchived, side, SidesOf(previous.TwoSided, previous.Front, previous.Back));
        }

        var refusals = new Dictionary<string, int>(previous.Refusals ?? new Dictionary<string, int>(), StringComparer.Ordinal);
        refusals[sideCode] = refusals.GetValueOrDefault(sideCode) + 1;
        var refused = new Dictionary<string, string>(previous.RefusedSha256 ?? new Dictionary<string, string>(), StringComparer.Ordinal) { [sideCode] = pictureSha256 };
        var kept = previous with { Refusals = refusals, RefusedSha256 = refused };
        session.DocumentCheckJson = JsonSerializer.Serialize(kept, Json);
        session.UpdatedAt = now;

        var sides = SidesOf(kept.TwoSided, kept.Front, kept.Back);
        if (!fromSavedScan && refusals[sideCode] > policy.Document.MaxRecapturesPerSide)
        {
            logger.LogInformation(
                "Document step of session {SessionId}: the {Side} side was refused {Refusals} times; a person decides", session.Id, sideCode, refusals[sideCode]);
            CloseIdentitySession(session, IdentityOutcomeCodes.Review);
            await HandDocumentToOperatorAsync(session, ct);
            await ToOperatorAsync(session, VerificationAlertReasons.Review, ct);
            return new DocumentStepResult(
                DocumentReading.Nothing, false, [IdentityGuidanceCodes.DocumentUnreadable], false, context.DocumentNotArchived, side, sides);
        }

        await db.SaveChangesAsync(ct);
        logger.LogInformation(
            "Document step of session {SessionId}: a picture of the {Side} side was refused ({Codes}), refusal {Refusals} of {Max}",
            session.Id, sideCode, string.Join(',', codes), refusals[sideCode], policy.Document.MaxRecapturesPerSide);
        return new DocumentStepResult(DocumentReading.Nothing, false, codes, false, context.DocumentNotArchived, side, sides);
    }

    private async Task<DocumentStepResult> HandOffDocumentAsync(
        GuestCheckInSession session,
        FlowContext context,
        DocumentSide side,
        string outcomeCode,
        string alertReason,
        string guidanceCode,
        CancellationToken ct)
    {
        CloseIdentitySession(session, outcomeCode);
        await HandDocumentToOperatorAsync(session, ct);
        await ToOperatorAsync(session, alertReason, ct);
        var existing = ReadCheck(session);
        return new DocumentStepResult(
            DocumentReading.Nothing,
            false,
            [guidanceCode],
            false,
            context.DocumentNotArchived,
            side,
            existing is null ? [] : SidesOf(existing.TwoSided, existing.Front, existing.Back));
    }

    private static StoredDocumentCheck NewDocumentCheck(GuestCheckInSession session, FlowContext context, DateTime now) =>
        new(
            new DocumentCheck(false, false, null, null, null, null, null, false),
            string.Empty,
            now,
            TwoSided: true,
            VerifyingGuestPosition: context.VerifyingGuestPosition,
            ProofKey: session.TokenHash);

    private static IReadOnlyDictionary<string, T>? WithoutSide<T>(IReadOnlyDictionary<string, T>? entries, DocumentSide side)
    {
        if (entries is null)
            return null;

        var sideCode = DocumentSides.CodeOf(side);
        var rest = entries
            .Where(entry => !string.Equals(entry.Key, sideCode, StringComparison.Ordinal))
            .ToDictionary(entry => entry.Key, entry => entry.Value, StringComparer.Ordinal);
        return rest.Count == 0 ? null : rest;
    }

    /// <summary>
    /// The coherence of the sides (<see cref="DocumentCoherenceChecker"/>) as its entries, names and results only, once every side of the format is in; null before, and null when the
    /// values of a side cannot be had at the same time as the ones of this picture. The values of a picture are never kept, so the other side of a document of two sides is read again from
    /// its kept picture (outside Ticino, where it is kept encrypted): in Ticino nothing is kept, the two sides are never in memory together here and the checks across them stay unknown
    /// (never a pass) until the pictures come again. An identifying conflict, an invalid MRZ or an expired document do not stop the step: they are in the entries for the decision.
    /// </summary>
    private async Task<IReadOnlyList<DocumentCoherenceCheck>?> CheckCoherenceAsync(
        GuestCheckInSession session,
        FlowContext context,
        DocumentPictureChecks self,
        DocumentSide side,
        MrzReading mrzReading,
        StoredDocumentPicture? front,
        StoredDocumentPicture? back,
        CancellationToken ct,
        bool fromSavedScan)
    {
        var services = StepServices();
        if (services is null)
            return null;

        var format = self.Format;
        var fields = new List<ZonedField>(self.Fields);
        MrzReading? machine = mrzReading.Result is null ? null : mrzReading;
        if (format.Sides.Count > 1)
        {
            if (front is null || back is null)
                return null;

            var otherSide = side == DocumentSide.Front ? DocumentSide.Back : DocumentSide.Front;
            var kept = await ReadKeptSideAsync(session, context, services, format, otherSide, fromSavedScan, ct);
            if (kept is null)
                return null;

            fields.AddRange(kept.Fields);
            machine ??= kept.Mrz;
        }
        else if (front is null)
        {
            return null;
        }

        var report = services.Coherence.Check(
            fields, machine, new DocumentCoherenceContext(DateOnly.FromDateTime(session.Booking.CheckInDate), context.Identity), format, services.Policy);
        return report.Checks;
    }

    /// <summary>
    /// Reads the kept picture of <paramref name="side"/> again: its MRZ with the check digits and its fields by zone. Null when nothing is kept (Ticino, a minor, a side never sent). A
    /// picture that cannot be read again is a side with no field: the checks that need it stay unknown. The storage and Data Protection errors propagate (the guest tries again), as
    /// they do when the selfie loads the kept picture.
    /// </summary>
    private async Task<KeptSide?> ReadKeptSideAsync(
        GuestCheckInSession session, FlowContext context, DocumentStepServices services, DocumentFormat format, DocumentSide side,
        bool fromSavedScan, CancellationToken ct)
    {
        if (context.DocumentNotArchived && !fromSavedScan)
            return null;

        byte[]? bytes = null;
        try
        {
            bytes = fromSavedScan ? LoadScannedDocument(session, side) : await LoadStoredSideAsync(session, side, ct);
            if (bytes is null)
                return null;

            MrzReading? machine = null;
            IReadOnlyList<ZonedField> fields = [];
            try
            {
                using var picture = services.Pictures.Open(bytes, allowPortraitCrop: fromSavedScan);
                var report = picture.Inspect(format, side, ct);
                machine = await CardMrzReader.ReadAsync(mrz, picture, report, bytes, MrzWorkingSide, ct);
                fields = await picture.ReadFieldsAsync(format, side, report, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(
                    "Document step of session {SessionId}: the {Side} side kept could not be read again ({ErrorType})", session.Id, DocumentSides.CodeOf(side), ex.GetType().Name);
            }

            return new KeptSide(fields, machine ?? await CardMrzReader.ReadPhotoAsync(mrz, bytes, ct));
        }
        finally
        {
            ImageBytes.Zero(bytes);
        }
    }

    private async Task<byte[]?> LoadStoredSideAsync(GuestCheckInSession session, DocumentSide side, CancellationToken ct)
    {
        var row = await db.DocumentImages
            .AsNoTracking()
            .IgnoreQueryFilters()
            .Where(i => i.OrgId == session.OrgId && i.BookingId == session.BookingId && i.DeletedAt == null)
            .OrderByDescending(i => i.UploadedAt)
            .Select(i => new { i.FrontImageUrl, i.BackImageUrl })
            .FirstOrDefaultAsync(ct);
        var key = side == DocumentSide.Back ? row?.BackImageUrl : row?.FrontImageUrl;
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
}
