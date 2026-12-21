using System.Globalization;
using System.IO.Compression;
using Casazen.Core.Authorization;
using Casazen.Core.Documents;
using Casazen.Core.Entities;
using Casazen.Core.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.GuestRegistration;
using Casazen.Core.Services;
using Casazen.Core.TouristTax;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Jobs;
using Hangfire;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Services;

/// <inheritdoc cref="IComplianceArchiveService" />
/// <remarks>
/// <para><b>One boundary for every read.</b> A proof, a stay or a property is read with the org of the scope and <c>InScope(scope)</c>, and
/// <c>IgnoreQueryFilters([SoftDelete])</c> so the history of a property deleted since stays reachable (the tenant filter stays). Anything that
/// is another org's, out of the caller's reach, or unknown answers the same <see cref="NotFoundException"/>: the answer tells nothing about
/// which check refused it. The receipts of a tourist tax declaration or payment are records of money: every read leaves them out unless the caller
/// says it may read money (<c>payment.read</c>), and then they are not listed, not counted, not exported and the download is that same 404.</para>
/// <para><b>The report is the traffic light's.</b> The obligations and the proof of each are the ones <see cref="IComplianceStatusService"/> decides
/// with <see cref="ComplianceLightRules"/>, over a window of days instead of the lookback of the cockpit; this service only reads them, names them
/// and adds the stays that owe nothing (a no-show). It decides no state of its own.</para>
/// <para><b>Swiss stays.</b> The traffic light is Italian: its rows and the no-shows are the Italian properties' only. A stay at a Swiss property owes the
/// notification of its guests to the canton where CasaZen tracks it, under the same rules as the Ticino and the other cantons' notification services: a
/// property in Ticino always (the place resolver says where it is), one of another canton only with <c>Features:GuestRegistrationRegimes</c> on, a regime the
/// assisted notification covers and a duty that is <c>Required</c>. The proof is the <c>Police</c> receipt of the portal archived for the property and the
/// arrival day; a day declared notified without it is still missing, as a declaration never proves anything.</para>
/// <para><b>Files.</b> A proof is a file of the private bucket under a key made by the server (<see cref="StorageKeys.ManualComplianceProof"/>); it
/// is handed out by a short-lived signed address or, where the storage cannot sign, through the authenticated endpoint. An export is built in
/// memory, bounded, and never stored.</para>
/// </remarks>
public sealed class ComplianceArchiveService(
    AppDbContext db,
    IFileStorage storage,
    IComplianceStatusService status,
    IPdfDocumentRenderer pdfRenderer,
    IFeatureFlags featureFlags,
    IOptions<ComplianceOptions> options,
    ILogger<ComplianceArchiveService> logger,
    TimeProvider? timeProvider = null,
    IBackgroundJobClient? jobs = null,
    IPropertySwissPlaceResolver? swissPlaces = null,
    IGuestRegistrationRegimeResolver? guestRegistration = null) : IComplianceArchiveService
{
    private const string PoliceReceiptType = nameof(SwissComplianceFileType.Police);

    private const int ReadChunkBytes = 81920;

    private const int MaxPage = 100_000;

    private readonly TimeProvider _clock = timeProvider ?? TimeProvider.System;

    private readonly IPropertySwissPlaceResolver _swissPlaces = swissPlaces ?? new PropertySwissPlaceResolver(db);

    private ComplianceArchiveOptions Archive => options.Value.Archive;

    public async Task<ComplianceArchivePage> ListAsync(HostScope scope, ComplianceArchiveQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(query);

        await EnsurePropertyInScopeAsync(scope, query.PropertyId, ct);

        var page = Math.Clamp(query.Page, 1, MaxPage);
        var size = Math.Clamp(query.PageSize, 1, ComplianceArchiveLimits.MaxPageSize);
        var proofs = ProofsInScope(scope, query.PropertyId, query.Kind, query.From, query.To, query.MoneyProofs);

        var total = await proofs.CountAsync(ct);
        var rows = await proofs
            .OrderByDescending(p => p.UploadedAt)
            .ThenByDescending(p => p.Id)
            .Skip((page - 1) * size)
            .Take(size)
            .Select(p => new ProofRow(p.Id, p.Kind, p.PropertyId, p.Property.Name, p.Day, p.ContentType, p.UploadedAt))
            .ToListAsync(ct);

        var covered = await CoveredPropertiesAsync(scope.OrgId, rows, ct);
        return new ComplianceArchivePage(rows.Select(row => ToEntry(row, covered[row.Id])).ToList(), page, size, total);
    }

    public async Task<ComplianceBookingCompliance> GetBookingComplianceAsync(HostScope scope, Guid bookingId, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var orgId = scope.OrgId;

        var booking = await db.Bookings
            .AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
            .Where(b => b.OrgId == orgId && b.Id == bookingId)
            .InScope(scope)
            .Select(b => new { b.Id, b.PropertyId, b.CheckInDate })
            .FirstOrDefaultAsync(ct)
            ?? throw BookingNotFound();

        // The proofs of the stay are the receipts filed under its arrival day that cover its property (the key the traffic light reads them by: a
        // receipt may cover several flats, E20/F02/US01/T01). They are the Alloggiati receipts and nothing else: a record of money (a tourist tax
        // receipt) never belongs to a stay, whoever asks. A receipt of flats the caller does not all reach is not listed (its file is about them all).
        var arrival = RomeCalendar.DateInRome(booking.CheckInDate);
        var proofs = await ProofsInScope(scope, booking.PropertyId, ManualProofKind.AlloggiatiReceipt, arrival, arrival, moneyProofs: false)
            .OrderByDescending(p => p.UploadedAt)
            .ThenByDescending(p => p.Id)
            .Select(p => new ProofRow(p.Id, p.Kind, p.PropertyId, p.Property.Name, p.Day, p.ContentType, p.UploadedAt))
            .ToListAsync(ct);
        var covered = await CoveredPropertiesAsync(orgId, proofs, ct);

        var lines = await db.ComplianceSendLogEntries
            .AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
            .Where(e => e.OrgId == orgId && e.BookingId == bookingId)
            .InScope(scope)
            .OrderByDescending(e => e.SentAt)
            .ThenByDescending(e => e.Id)
            .Select(e => new SendLogRow(e.Id, e.Kind, e.Sender, e.SentAt, e.Reference, e.ByUserId))
            .ToListAsync(ct);

        var names = await NamesOfMembersAsync(orgId, lines.Select(l => l.ByUserId), ct);
        return new ComplianceBookingCompliance(
            booking.Id,
            booking.PropertyId,
            proofs.Select(row => ToEntry(row, covered[row.Id])).ToList(),
            lines
                .Select(l => new ComplianceSendLogLine(
                    l.Id, l.Kind, l.Sender, l.SentAt, l.Reference, l.ByUserId is { } user ? names.GetValueOrDefault(user) : null))
                .ToList());
    }

    public async Task<ComplianceArchiveDownload> OpenDownloadAsync(HostScope scope, Guid proofId, bool moneyProofs, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        var orgId = scope.OrgId;

        var proof = await ProofsInScope(scope, null, null, null, null, moneyProofs)
            .Where(p => p.Id == proofId)
            .Select(p => new { p.Kind, p.Day, p.FileKey, p.ContentType })
            .FirstOrDefaultAsync(ct)
            ?? throw ProofNotFound();

        var fileName = ComplianceArchiveRules.DownloadName(proof.Kind, proof.Day, proof.ContentType);
        if (!StorageKeys.IsValid(proof.FileKey))
        {
            logger.LogWarning("The stored key of compliance proof {ProofId} of org {OrgId} is not a storage key", proofId, orgId);
            throw ProofNotFound();
        }

        var signed = await storage.GetSignedReadUrlAsync(proof.FileKey, Archive.SignedUrlLifetime, fileName, ct);
        if (signed is not null)
            return new ComplianceArchiveDownload(signed, null, fileName, proof.ContentType);

        var content = await storage.OpenReadAsync(StorageBucket.Private, proof.FileKey, ct);
        if (content is null)
        {
            logger.LogWarning("The file of compliance proof {ProofId} of org {OrgId} is missing from the private bucket", proofId, orgId);
            throw ProofNotFound();
        }

        return new ComplianceArchiveDownload(null, content, fileName, proof.ContentType);
    }

    public async Task<ComplianceArchiveExportFile> ExportAsync(HostScope scope, ComplianceArchiveExportQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(query);
        if (query.From > query.To)
            throw new ArgumentException("The first day of the period is after the last.", nameof(query));

        await EnsurePropertyInScopeAsync(scope, query.PropertyId, ct);

        var settings = Archive;
        var fileLimit = settings.ExportFileLimit;
        var byteLimit = settings.ExportByteLimit;

        var rows = await ProofsInScope(scope, query.PropertyId, null, query.From, query.To, query.MoneyProofs)
            .OrderBy(p => p.Day)
            .ThenBy(p => p.UploadedAt)
            .ThenBy(p => p.Id)
            .Select(p => new ExportRow(p.Id, p.Kind, p.PropertyId, p.Property.Name, p.Day, p.ContentType, p.UploadedAt, p.FileKey))
            .Take(fileLimit + 1)
            .ToListAsync(ct);
        if (rows.Count > fileLimit)
            throw new DomainRuleException(ComplianceArchiveErrorCodes.ExportTooLarge, "ComplianceExportTooLarge");

        var buffer = new MemoryStream();
        try
        {
            var included = 0;
            long bytes = 0;
            var index = new List<IReadOnlyList<object?>>();
            index.Add([.. ComplianceArchiveDocuments.IndexHeader]);
            using (var zip = new ZipArchive(buffer, ZipArchiveMode.Create, leaveOpen: true))
            {
                foreach (var row in rows)
                {
                    var entry = ToEntry(new ProofRow(row.Id, row.Kind, row.PropertyId, row.PropertyName, row.Day, row.ContentType, row.UploadedAt));
                    string? name = null;

                    if (StorageKeys.IsValid(row.FileKey)
                        && await storage.OpenReadAsync(StorageBucket.Private, row.FileKey, ct) is { } source)
                    {
                        await using (source)
                        {
                            name = ZipName(row);
                            var zipEntry = zip.CreateEntry(name, CompressionLevel.Fastest);
                            await using var target = zipEntry.Open();
                            bytes += await CopyBoundedAsync(source, target, byteLimit - bytes, ct);
                        }

                        included++;
                    }
                    else
                    {
                        logger.LogWarning("The file of compliance proof {ProofId} of org {OrgId} is missing: left out of the export", row.Id, scope.OrgId);
                    }

                    index.Add(ComplianceArchiveDocuments.IndexRow(entry, name));
                }

                var indexEntry = zip.CreateEntry("index.csv", CompressionLevel.Optimal);
                await using (var indexTarget = indexEntry.Open())
                    await indexTarget.WriteAsync(CsvWriter.Write(index, CsvWriter.NoLimit), ct);

                // With the traffic light on, the pack also carries the coverage of the period: what is proven, what is missing and what only Octorate
                // holds («Da verificare nel Cassetto Compliance», source Octorate, no outcome), so whoever reads the ZIP never takes a gap for a proof.
                if (featureFlags.IsEnabled(FeatureFlags.ComplianceTrafficLight))
                {
                    var coverage = await GetCoverageReportAsync(scope, new ComplianceReportQuery(query.From, query.To, query.PropertyId), ct);
                    var coverageEntry = zip.CreateEntry(ComplianceArchiveDocuments.CoverageFileName, CompressionLevel.Optimal);
                    await using var coverageTarget = coverageEntry.Open();
                    await coverageTarget.WriteAsync(ComplianceArchiveDocuments.Csv(coverage), ct);
                }
            }

            buffer.Position = 0;
            logger.LogInformation(
                "Compliance proofs exported. OrgId={OrgId} Files={Files} Bytes={Bytes} From={From} To={To}",
                scope.OrgId, included, bytes, query.From, query.To);
            return new ComplianceArchiveExportFile(buffer, ComplianceArchiveDocuments.ExportFileName(query), included);
        }
        catch
        {
            await buffer.DisposeAsync();
            throw;
        }
    }

    public async Task<ComplianceCoverageReport> GetCoverageReportAsync(HostScope scope, ComplianceReportQuery query, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(query);
        if (query.From > query.To)
            throw new ArgumentException("The first day of the period is after the last.", nameof(query));

        var orgId = scope.OrgId;
        await EnsurePropertyInScopeAsync(scope, query.PropertyId, ct);

        var evaluation = await status.EvaluateAsync(scope, new ComplianceStatusWindow(query.From, query.To, query.PropertyId), ct);
        var items = evaluation.Items
            .Where(i => i.Kind is ComplianceItemKind.Alloggiati or ComplianceItemKind.Istat or ComplianceItemKind.TouristTax)
            .ToList();

        var from = query.From.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var to = query.To.ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var noShowQuery = db.Bookings
            .AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
            .Where(b => b.OrgId == orgId);
        if (query.PropertyId is { } onlyProperty)
            noShowQuery = noShowQuery.Where(b => b.PropertyId == onlyProperty);

        var noShows = await noShowQuery
            .InScope(scope)
            .Where(AlloggiatiStatusRules.ItalianProperties)
            .Where(b => AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status) && b.NoShowAt != null)
            .Where(b => b.CheckInDate >= from && b.CheckInDate <= to)
            .Select(b => new StayRow(b.Id, b.PropertyId, b.Property.Name, b.BookingCode, b.CheckInDate))
            .ToListAsync(ct);

        var propertyIds = items.Select(i => i.PropertyId).Distinct().ToList();
        var propertyNames = propertyIds.Count == 0
            ? new Dictionary<Guid, string>()
            : await db.Properties
                .AsNoTracking()
                .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
                .Where(p => p.OrgId == orgId && propertyIds.Contains(p.Id))
                .Select(p => new { p.Id, p.Name })
                .ToDictionaryAsync(p => p.Id, p => p.Name, ct);

        var bookingIds = items.Where(i => i.BookingId.HasValue).Select(i => i.BookingId!.Value).Distinct().ToList();
        var stays = bookingIds.Count == 0
            ? new Dictionary<Guid, StayRow>()
            : await db.Bookings
                .AsNoTracking()
                .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
                .Where(b => b.OrgId == orgId && bookingIds.Contains(b.Id))
                .Select(b => new StayRow(b.Id, b.PropertyId, b.Property.Name, b.BookingCode, b.CheckInDate))
                .ToDictionaryAsync(b => b.Id, ct);

        var rows = new List<ComplianceReportRow>();
        foreach (var item in items)
        {
            stays.TryGetValue(item.BookingId ?? Guid.Empty, out var stay);
            rows.Add(ToRow(
                item,
                propertyNames.GetValueOrDefault(item.PropertyId, string.Empty),
                stay is null ? null : BookingCodes.Format(stay.BookingCode),
                stay is null ? null : RomeCalendar.DateInRome(stay.CheckInDate)));
        }

        rows.AddRange(noShows.Select(stay => new ComplianceReportRow(
            ComplianceItemKind.Alloggiati,
            stay.PropertyId,
            stay.PropertyName,
            stay.Id,
            BookingCodes.Format(stay.BookingCode),
            RomeCalendar.DateInRome(stay.CheckInDate),
            null,
            ComplianceEvidenceClass.NotApplicable,
            null,
            null,
            null,
            null,
            ComplianceReportReasons.NoShow,
            null)));

        rows.AddRange(await SwissRowsAsync(scope, query, ct));

        var ordered = rows
            .OrderBy(r => r.Day is null ? 1 : 0)
            .ThenBy(r => r.Day)
            .ThenBy(r => r.Period, StringComparer.Ordinal)
            .ThenBy(r => r.PropertyName, StringComparer.Ordinal)
            .ThenBy(r => r.Kind)
            .ThenBy(r => r.BookingCode, StringComparer.Ordinal)
            .ToList();

        var counts = new ComplianceCoverageCounts(
            ordered.Count(r => r.EvidenceClass == ComplianceEvidenceClass.OfficialProof),
            ordered.Count(r => r.EvidenceClass == ComplianceEvidenceClass.ExternalVerificationRequired),
            ordered.Count(r => r.EvidenceClass == ComplianceEvidenceClass.Missing),
            ordered.Count(r => r.EvidenceClass == ComplianceEvidenceClass.NotApplicable));

        var complete = counts.ExternalVerificationRequired == 0 && counts.Missing == 0;
        return new ComplianceCoverageReport(
            query.From, query.To, query.PropertyId, _clock.GetUtcNow().UtcDateTime, complete, counts, ordered);
    }

    // One row per stay, but the receipt and the declaration are per property and arrival day, as the notification services read them; the day is the stored
    // check-in date there too (Switzerland and Italy share the time zone rules). An arrival after today owes nothing yet.
    private async Task<List<ComplianceReportRow>> SwissRowsAsync(HostScope scope, ComplianceReportQuery query, CancellationToken ct)
    {
        var lastDay = query.To < _clock.TodayInRomeAsDateOnly() ? query.To : _clock.TodayInRomeAsDateOnly();
        if (query.From > lastDay)
            return [];

        var orgId = scope.OrgId;
        var propertyQuery = db.Properties
            .AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
            .Where(p => p.OrgId == orgId && p.Country.Trim().ToUpper() == SwissPlace.CountryCode)
            .Where(PropertyRentalModeRules.IsShortRent);
        if (query.PropertyId is { } onlyProperty)
            propertyQuery = propertyQuery.Where(p => p.Id == onlyProperty);

        var swiss = await propertyQuery.InScope(scope).ToListAsync(ct);
        if (swiss.Count == 0)
            return [];

        var duties = await SwissDutiesAsync(swiss, ct);
        if (duties.Count == 0)
            return [];

        var ids = duties.Keys.ToList();
        var from = StoredDay(query.From);
        var to = StoredDay(lastDay.AddDays(1));
        var stays = await db.Bookings
            .AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
            .Where(b => b.OrgId == orgId && ids.Contains(b.PropertyId))
            .InScope(scope)
            .Where(b => AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status))
            .Where(b => b.CheckInDate >= from && b.CheckInDate < to)
            .Select(b => new SwissStayRow(b.Id, b.PropertyId, b.BookingCode, b.CheckInDate, b.ArrivedAt, b.NoShowAt != null))
            .ToListAsync(ct);
        if (stays.Count == 0)
            return [];

        var ticinoIds = duties.Values.Where(d => d.InTicino).Select(d => d.Property.Id).ToList();
        var receipts = ticinoIds.Count == 0
            ? new Dictionary<(Guid, DateOnly), DateTime>()
            : (await db.SwissComplianceReceipts
                    .AsNoTracking()
                    .Where(r => r.OrgId == orgId && ticinoIds.Contains(r.PropertyId) && r.Type == PoliceReceiptType)
                    .Where(r => r.ReportDate >= from && r.ReportDate < to)
                    .Select(r => new { r.PropertyId, r.ReportDate, r.UploadedAt })
                    .ToListAsync(ct))
                .GroupBy(r => (r.PropertyId, DateOnly.FromDateTime(r.ReportDate)))
                .ToDictionary(g => g.Key, g => g.Min(r => r.UploadedAt));

        var declared = (await db.SwissNotificationDeclarations
                .AsNoTracking()
                .Where(d => d.OrgId == orgId && ids.Contains(d.PropertyId) && d.ArrivalDay >= query.From && d.ArrivalDay <= lastDay)
                .Select(d => new { d.PropertyId, d.RegimeCode, d.ArrivalDay })
                .ToListAsync(ct))
            .Select(d => (d.PropertyId, d.RegimeCode, d.ArrivalDay))
            .ToHashSet();

        var nowUtc = _clock.GetUtcNow().UtcDateTime;
        var rows = new List<ComplianceReportRow>(stays.Count);
        foreach (var day in stays.GroupBy(s => (s.PropertyId, Day: DateOnly.FromDateTime(s.CheckInDate))))
        {
            var duty = duties[day.Key.PropertyId];
            var due = day.Where(s => !s.NoShow).ToList();
            var proven = receipts.TryGetValue((duty.Property.Id, day.Key.Day), out var receiptAt);
            var dueAt = due.Count == 0 ? null : duty.DueAtUtc(day.Key.Day, due.Select(s => s.ArrivedAt));
            var reason = declared.Contains((duty.Property.Id, duty.RegimeCode, day.Key.Day))
                ? ComplianceReasonCodes.ReceiptMissing
                : dueAt is { } deadline && nowUtc > deadline ? ComplianceReasonCodes.DeadlineOverdue : ComplianceReportReasons.GuestNotificationPending;

            foreach (var stay in day)
            {
                var code = BookingCodes.Format(stay.BookingCode);
                rows.Add(stay.NoShow
                    ? new ComplianceReportRow(
                        ComplianceItemKind.SwissGuestNotification, duty.Property.Id, duty.Property.Name, stay.Id, code, day.Key.Day, null,
                        ComplianceEvidenceClass.NotApplicable, null, null, null, null, ComplianceReportReasons.NoShow, null)
                    : proven
                        ? new ComplianceReportRow(
                            ComplianceItemKind.SwissGuestNotification, duty.Property.Id, duty.Property.Name, stay.Id, code, day.Key.Day, null,
                            ComplianceEvidenceClass.OfficialProof, ComplianceEvidenceSources.ManualUpload, receiptAt, dueAt, null,
                            ComplianceReasonCodes.ReceiptArchived, null)
                        : new ComplianceReportRow(
                            ComplianceItemKind.SwissGuestNotification, duty.Property.Id, duty.Property.Name, stay.Id, code, day.Key.Day, null,
                            ComplianceEvidenceClass.Missing, null, null, dueAt, duty.Action, reason, null));
            }
        }

        return rows;
    }

    // The same properties the Ticino and the Swiss notification services raise days for, so the report never asks what the cockpit does not.
    private async Task<Dictionary<Guid, SwissDuty>> SwissDutiesAsync(List<Property> swiss, CancellationToken ct)
    {
        var places = await _swissPlaces.ResolveManyAsync([.. swiss.Select(SwissPlaceLookup.From)], ct);
        var duties = swiss
            .Where(p => places.TryGetValue(p.Id, out var place) && place.IsInTicino)
            .ToDictionary(p => p.Id, p => new SwissDuty(p, null, null));

        var others = swiss.Where(p => !duties.ContainsKey(p.Id)).ToList();
        if (others.Count == 0 || guestRegistration is null || !featureFlags.IsEnabled(FeatureFlags.GuestRegistrationRegimes))
            return duties;

        var resolutions = await guestRegistration.ResolveManyAsync(others, ct);
        foreach (var property in others)
        {
            if (resolutions.TryGetValue(property.Id, out var resolution)
                && SwissAssistedNotification.Covers(resolution.Regime)
                && resolution.EffectiveDuty == GuestRegistrationEffectiveDuty.Required)
            {
                duties[property.Id] = new SwissDuty(property, resolution.Regime!.Code, resolution.Regime);
            }
        }

        return duties;
    }

    private static DateTime StoredDay(DateOnly day) => DateTime.SpecifyKind(day.ToDateTime(TimeOnly.MinValue), DateTimeKind.Utc);

    public async Task<ComplianceReportFile> ExportReportAsync(
        HostScope scope,
        ComplianceReportQuery query,
        ComplianceReportFormat format,
        CancellationToken ct)
    {
        var report = await GetCoverageReportAsync(scope, query, ct);
        var name = ComplianceArchiveDocuments.ReportFileName(query, format);
        if (format == ComplianceReportFormat.Csv)
            return new ComplianceReportFile(ComplianceArchiveDocuments.Csv(report), "text/csv", name);

        var scopeLabel = "quelli accessibili a chi ha generato il rapporto";
        if (query.PropertyId is { } propertyId && await PropertyNameAsync(scope.OrgId, propertyId, ct) is { Length: > 0 } propertyName)
            scopeLabel = propertyName;

        var content = ComplianceArchiveDocuments.Pdf(report, scopeLabel);
        return new ComplianceReportFile(pdfRenderer.Render(content), "application/pdf", name);
    }

    public async Task<ComplianceArchiveEntry> UploadProofAsync(
        HostScope scope,
        UploadComplianceProofRequest request,
        Stream content,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(request);
        ArgumentNullException.ThrowIfNull(content);
        ArgumentException.ThrowIfNullOrWhiteSpace(request.UploadedByUserId);

        if (!Enum.IsDefined(request.Kind))
            throw new DomainRuleException(ComplianceArchiveErrorCodes.ProofKindInvalid, "ComplianceProofKindInvalid");
        if (request.Day > _clock.TodayInRomeAsDateOnly() || request.Day.Year < ComplianceArchiveLimits.MinYear)
            throw new DomainRuleException(ComplianceArchiveErrorCodes.ProofDayInvalid, "ComplianceProofDayInvalid");

        // The flats the proof covers: the flat of the request and, for an Alloggiati receipt, the others it names (E20/F02/US01/T01, decision O3). Each
        // one must be a flat of the org the caller reaches: another org's, one out of its reach and one that does not exist are the same 404.
        var orgId = scope.OrgId;
        var flatIds = CoveredIdsOf(request.PropertyId, request.Kind, request.CoveredPropertyIds);
        var flats = await ResolveFlatsAsync(scope, flatIds, ct);
        var property = flats[0];

        int? coveredStays = null;
        if (request.Kind == ManualProofKind.AlloggiatiReceipt)
            coveredStays = (await CountStaysAsync(scope, request.Day, flatIds, ct)).Values.Sum();

        var (file, kind) = await ReadProofAsync(content, Archive.UploadMaxBytes, ct);
        await using (file)
        {
            var id = Guid.NewGuid();
            var now = _clock.GetUtcNow().UtcDateTime;
            var key = StorageKeys.ManualComplianceProof(orgId, id, StorageKeys.NewFileName(kind.Extension));

            await storage.PutAsync(StorageBucket.Private, key, file, kind.ContentType, ct);
            var proof = new ManualComplianceProof
            {
                Id = id,
                OrgId = orgId,
                PropertyId = property.Id,
                Kind = request.Kind,
                Day = ComplianceArchiveRules.FileDay(request.Kind, request.Day),
                FileKey = key,
                ContentType = kind.ContentType,
                UploadedByUserId = request.UploadedByUserId,
                UploadedAt = now,
            };

            try
            {
                db.ManualComplianceProofs.Add(proof);

                foreach (var flat in flats)
                    db.ManualComplianceProofProperties.Add(new ManualComplianceProofProperty { OrgId = orgId, ProofId = id, PropertyId = flat.Id });

                await db.SaveChangesAsync(ct);
            }
            catch
            {
                await TryDeleteFileAsync(key);
                throw;
            }

            logger.LogInformation(
                "Compliance proof uploaded. ProofId={ProofId} OrgId={OrgId} PropertyId={PropertyId} Kind={Kind} Properties={Properties}",
                proof.Id, orgId, property.Id, proof.Kind, flats.Count);
            QueueDeletionOfTheDocuments(orgId, proof.Kind);
            return ToEntry(
                new ProofRow(proof.Id, proof.Kind, proof.PropertyId, property.Name, proof.Day, proof.ContentType, proof.UploadedAt),
                flats.Select(flat => new ComplianceCoveredProperty(flat.Id, flat.Name)).ToList(),
                coveredStays);
        }
    }

    /// <summary>
    /// Queues the run that deletes the documents of the stays a receipt covers (E20/F02/US01/T02, NF-121): never in the request, only for the receipt of the Alloggiati
    /// communication and only while <c>Features:PurgeDocumentsAfterReceipt</c> is on. The proof is stored by now, so a queue that does not answer never fails the upload:
    /// the daily run of the same job does the work, and the failure is logged.
    /// </summary>
    private void QueueDeletionOfTheDocuments(Guid orgId, ManualProofKind kind)
    {
        if (jobs is null || kind != ManualProofKind.AlloggiatiReceipt || !featureFlags.IsEnabled(FeatureFlags.PurgeDocumentsAfterReceipt))
            return;

        try
        {
            var jobId = jobs.Enqueue<GuestDocumentPurgeJob>(job => job.ExecuteForOrgAsync(orgId, CancellationToken.None));
            logger.LogInformation("The deletion of the documents after the receipt is queued. OrgId={OrgId} JobId={JobId}", orgId, jobId);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "The deletion of the documents after the receipt could not be queued: the daily run does it. OrgId={OrgId}", orgId);
        }
    }

    public async Task<ComplianceReceiptCoverage> GetReceiptCoverageAsync(
        HostScope scope,
        DateOnly day,
        IReadOnlyList<Guid> propertyIds,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scope);
        ArgumentNullException.ThrowIfNull(propertyIds);

        if (day > _clock.TodayInRomeAsDateOnly() || day.Year < ComplianceArchiveLimits.MinYear)
            throw new DomainRuleException(ComplianceArchiveErrorCodes.ProofDayInvalid, "ComplianceProofDayInvalid");

        if (propertyIds.Count == 0 || propertyIds.Count > ComplianceArchiveLimits.MaxCoveredProperties)
            throw CoverageInvalid();

        var flatIds = propertyIds.Distinct().ToList();
        var flats = await ResolveFlatsAsync(scope, flatIds, ct);
        var counts = await CountStaysAsync(scope, day, flatIds, ct);
        return new ComplianceReceiptCoverage(
            day,
            counts.Values.Sum(),
            flats.Select(flat => new ComplianceReceiptCoverageProperty(flat.Id, flat.Name, counts.GetValueOrDefault(flat.Id))).ToList());
    }

    /// <summary>
    /// The proofs of the caller's org, in the reach of its scope, the history of deleted properties included, narrowed as asked. The one place
    /// every read of the proofs goes through (list, download, export): the records of money (<see cref="ComplianceArchiveRules.MoneyKinds"/>) are
    /// in it only when <paramref name="moneyProofs"/> says the caller may read money; otherwise they are not there, for any kind asked.
    /// </summary>
    private IQueryable<ManualComplianceProof> ProofsInScope(
        HostScope scope,
        Guid? propertyId,
        ManualProofKind? kind,
        DateOnly? from,
        DateOnly? to,
        bool moneyProofs)
    {
        var orgId = scope.OrgId;
        var proofs = db.ManualComplianceProofs
            .AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
            .Where(p => p.OrgId == orgId)
            .InScope(scope);

        if (!moneyProofs)
            proofs = proofs.Where(p => !ComplianceArchiveRules.MoneyKinds.Contains(p.Kind));

        if (propertyId is { } property)
            proofs = proofs.Where(p => p.PropertyId == property || p.CoveredProperties.Any(link => link.PropertyId == property));
        if (kind is { } proofKind)
            proofs = proofs.Where(p => p.Kind == proofKind);
        if (from is { } first)
            proofs = proofs.Where(p => p.Day >= first);
        if (to is { } last)
            proofs = proofs.Where(p => p.Day <= last);

        return proofs;
    }

    /// <summary>404 unless the property is the org's and in the reach of the caller (a property deleted since still counts: its history is kept).</summary>
    private async Task EnsurePropertyInScopeAsync(HostScope scope, Guid? propertyId, CancellationToken ct)
    {
        if (propertyId is not { } id)
            return;

        var orgId = scope.OrgId;
        var reachable = await db.Properties
            .AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
            .Where(p => p.OrgId == orgId && p.Id == id)
            .InScope(scope)
            .AnyAsync(ct);
        if (!reachable)
            throw PropertyNotFound(id);
    }

    /// <summary>
    /// The ids of the flats a proof covers, the flat of the request first, with no repeat (E20/F02/US01/T01, decision O3). Only the receipt of the Alloggiati
    /// communication may name more than its own flat; a list for another kind, or one longer than <see cref="ComplianceArchiveLimits.MaxCoveredProperties"/>,
    /// is a 422. No list, or an empty one, is the flat of the request alone: never «every flat».
    /// </summary>
    private static List<Guid> CoveredIdsOf(Guid propertyId, ManualProofKind kind, IReadOnlyList<Guid>? others)
    {
        var ids = new List<Guid> { propertyId };
        if (others is not { Count: > 0 })
            return ids;

        if (kind != ManualProofKind.AlloggiatiReceipt || others.Count > ComplianceArchiveLimits.MaxCoveredProperties)
            throw CoverageInvalid();

        foreach (var id in others.Distinct())
        {
            if (!ids.Contains(id))
                ids.Add(id);
        }

        return ids;
    }

    /// <summary>
    /// The flats of <paramref name="ids"/>, in the order asked for, each one a flat of the caller's org in its reach (a flat deleted since is not one:
    /// nothing new is filed under it). A flat that is not the org's, is out of the reach or does not exist is the same 404. When the receipt covers more
    /// than one flat every flat must be in Italy, where the Alloggiati communication is made (422).
    /// </summary>
    private async Task<List<FlatRow>> ResolveFlatsAsync(HostScope scope, IReadOnlyList<Guid> ids, CancellationToken ct)
    {
        var orgId = scope.OrgId;
        var flats = db.Properties.AsNoTracking().Where(p => p.OrgId == orgId);

        if (ids.Count == 1)
        {
            var only = ids[0];
            flats = flats.Where(p => p.Id == only);
        }
        else
        {
            var wanted = ids.ToList();
            flats = flats.Where(p => wanted.Contains(p.Id));
        }

        var found = (await flats
                .InScope(scope)
                .Select(p => new FlatRow(p.Id, p.Name, p.Country))
                .ToListAsync(ct))
            .ToDictionary(flat => flat.Id);
        var ordered = new List<FlatRow>(ids.Count);
        foreach (var id in ids)
        {
            if (!found.TryGetValue(id, out var flat))
                throw PropertyNotFound(id);

            ordered.Add(flat);
        }

        if (ordered.Count > 1 && ordered.Any(flat => !TouristTaxComune.IsItalianCountry(flat.Country)))
            throw CoverageInvalid();

        return ordered;
    }

    /// <summary>
    /// The stays of <paramref name="flatIds"/> that arrived on <paramref name="day"/> (the Europe/Rome day), owe the Alloggiati communication (the one definition,
    /// <see cref="AlloggiatiStatusRules.ActiveBookingStatuses"/> and no no-show mark) and are in the reach of the caller, <b>that the receipt turns green</b>, counted for
    /// each flat: the verdict of the traffic light decides (<see cref="IComplianceStatusService.GetStaysAReceiptTurnsGreenAsync"/>, the same one the deletion of the guests'
    /// documents asks), so a stay whose communication failed or was only partly accepted, which stays red whatever receipt exists, is not counted. A flat with no such stay is
    /// not in the answer.
    /// </summary>
    private async Task<Dictionary<Guid, int>> CountStaysAsync(HostScope scope, DateOnly day, IReadOnlyList<Guid> flatIds, CancellationToken ct)
    {
        var orgId = scope.OrgId;
        var wanted = flatIds.ToList();
        var from = RomeCalendar.StartOfDayUtc(day);
        var to = RomeCalendar.StartOfDayUtc(day.AddDays(1));
        var stays = await db.Bookings
            .AsNoTracking()
            .Where(b => b.OrgId == orgId && wanted.Contains(b.PropertyId))
            .InScope(scope)
            .Where(b => AlloggiatiStatusRules.ActiveBookingStatuses.Contains(b.Status) && b.NoShowAt == null)
            .Where(b => b.CheckInDate >= from && b.CheckInDate < to)
            .Select(b => new { b.Id, b.PropertyId })
            .ToListAsync(ct);
        if (stays.Count == 0)
            return new Dictionary<Guid, int>();

        var green = await status.GetStaysAReceiptTurnsGreenAsync(orgId, stays.Select(stay => stay.Id).ToList(), ct);
        return stays
            .Where(stay => green.Contains(stay.Id))
            .GroupBy(stay => stay.PropertyId)
            .ToDictionary(group => group.Key, group => group.Count());
    }

    /// <summary>
    /// The flats each of <paramref name="rows"/> covers, with their names (E20/F02/US01/T01): the flat the proof was filed under first, then the others by
    /// name, in one statement for all the proofs of the page. The caller reads a proof only when it reaches every flat of it, so no name is shown that it
    /// may not see; a flat deleted since keeps its name (the history of compliance is kept).
    /// </summary>
    private async Task<Dictionary<Guid, IReadOnlyList<ComplianceCoveredProperty>>> CoveredPropertiesAsync(
        Guid orgId,
        IReadOnlyCollection<ProofRow> rows,
        CancellationToken ct)
    {
        var covered = rows.ToDictionary(row => row.Id, row => new List<ComplianceCoveredProperty> { new(row.PropertyId, row.PropertyName) });
        if (rows.Count == 0)
            return covered.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<ComplianceCoveredProperty>)pair.Value);

        var proofIds = rows.Select(row => row.Id).ToList();
        var links = await db.ManualComplianceProofProperties
            .AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
            .Where(link => link.OrgId == orgId && proofIds.Contains(link.ProofId))
            .Select(link => new { link.ProofId, link.PropertyId, link.Property.Name })
            .ToListAsync(ct);
        foreach (var group in links.GroupBy(link => link.ProofId))
        {
            var list = covered[group.Key];
            var others = group
                .Where(link => list.TrueForAll(flat => flat.Id != link.PropertyId))
                .OrderBy(link => link.Name, StringComparer.Ordinal)
                .Select(link => new ComplianceCoveredProperty(link.PropertyId, link.Name))
                .ToList();
            list.AddRange(others);
        }

        return covered.ToDictionary(pair => pair.Key, pair => (IReadOnlyList<ComplianceCoveredProperty>)pair.Value);
    }

    private async Task<string> PropertyNameAsync(Guid orgId, Guid propertyId, CancellationToken ct) =>
        await db.Properties
            .AsNoTracking()
            .IgnoreQueryFilters([AppDbContext.SoftDeleteQueryFilter])
            .Where(p => p.OrgId == orgId && p.Id == propertyId)
            .Select(p => p.Name)
            .FirstOrDefaultAsync(ct)
        ?? string.Empty;

    private async Task<Dictionary<string, string>> NamesOfMembersAsync(Guid orgId, IEnumerable<string?> userIds, CancellationToken ct)
    {
        var ids = userIds.Where(id => !string.IsNullOrEmpty(id)).Select(id => id!).Distinct().ToList();
        if (ids.Count == 0)
            return [];

        var people = await db.Users
            .AsNoTracking()
            .Where(u => ids.Contains(u.Id) && u.OrgId == orgId)
            .Select(u => new { u.Id, u.FirstName, u.LastName })
            .ToListAsync(ct);
        return people
            .Select(u => (u.Id, Name: $"{u.FirstName} {u.LastName}".Trim()))
            .Where(u => u.Name.Length > 0)
            .ToDictionary(u => u.Id, u => u.Name);
    }

    private static ComplianceArchiveEntry ToEntry(
        ProofRow row,
        IReadOnlyList<ComplianceCoveredProperty>? covered = null,
        int? coveredStays = null) =>
        new(
            row.Id,
            row.Kind,
            row.PropertyId,
            row.PropertyName,
            row.Day,
            ComplianceArchiveRules.PeriodOf(row.Kind, row.Day),
            ComplianceEvidenceSources.ManualUpload,
            row.UploadedAt,
            ComplianceArchiveRules.RetainUntil(row.UploadedAt),
            row.ContentType,
            covered,
            coveredStays);

    private static ComplianceReportRow ToRow(ComplianceStatusItem item, string propertyName, string? bookingCode, DateOnly? arrival)
    {
        var verdict = item.Verdict;
        var proven = verdict.EvidenceClass == ComplianceEvidenceClass.OfficialProof;
        return new ComplianceReportRow(
            item.Kind,
            item.PropertyId,
            propertyName,
            item.BookingId,
            bookingCode,
            arrival,
            item.Period,
            verdict.EvidenceClass,
            verdict.EvidenceSource,
            verdict.LastVerifiedAt,
            item.DueAt,
            proven ? null : item.Action,
            verdict.Reason,
            verdict.HandoffTopic);
    }

    private static string ZipName(ExportRow row) =>
        $"prove/{row.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}_{ComplianceArchiveRules.SlugOf(row.Kind)}_{row.Id.ToString("N")[..8]}"
        + ComplianceArchiveRules.ExtensionOf(row.ContentType);

    private static async Task<(MemoryStream Content, TouristTaxReceiptKind Kind)> ReadProofAsync(Stream source, long limit, CancellationToken ct)
    {
        var buffer = new MemoryStream();
        try
        {
            var chunk = new byte[ReadChunkBytes];
            int read;
            while ((read = await source.ReadAsync(chunk, ct)) > 0)
            {
                if (buffer.Length + read > limit)
                {
                    throw new DomainPayloadTooLargeException(
                        ComplianceArchiveErrorCodes.ProofTooLarge, "ComplianceProofTooLarge", limit / (1024 * 1024));
                }

                buffer.Write(chunk, 0, read);
            }

            if (buffer.Length == 0)
                throw new DomainRuleException(ComplianceArchiveErrorCodes.ProofFileInvalid, "ComplianceProofFileInvalid");

            var kind = TouristTaxReceiptRules.Sniff(buffer.GetBuffer().AsSpan(0, (int)buffer.Length))
                ?? throw new DomainUnsupportedMediaTypeException(ComplianceArchiveErrorCodes.ProofTypeUnsupported, "ComplianceProofTypeUnsupported");
            buffer.Position = 0;
            return (buffer, kind);
        }
        catch
        {
            await buffer.DisposeAsync();
            throw;
        }
    }

    private static async Task<long> CopyBoundedAsync(Stream source, Stream target, long room, CancellationToken ct)
    {
        var chunk = new byte[ReadChunkBytes];
        long copied = 0;
        int read;
        while ((read = await source.ReadAsync(chunk, ct)) > 0)
        {
            copied += read;
            if (copied > room)
                throw new DomainRuleException(ComplianceArchiveErrorCodes.ExportTooLarge, "ComplianceExportTooLarge");

            await target.WriteAsync(chunk.AsMemory(0, read), ct);
        }

        return copied;
    }

    private async Task TryDeleteFileAsync(string key)
    {
        try
        {
            await storage.DeleteAsync(StorageBucket.Private, key, CancellationToken.None);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not delete a compliance proof from the private bucket");
        }
    }

    private static NotFoundException ProofNotFound() =>
        new("Compliance proof not found.")
        {
            Code = ComplianceArchiveErrorCodes.ProofNotFound,
            MessageKey = "ComplianceProofNotFound",
        };

    private static NotFoundException BookingNotFound() =>
        new("Booking not found.")
        {
            Code = ComplianceArchiveErrorCodes.BookingNotFound,
            MessageKey = "ComplianceBookingNotFound",
        };

    private static NotFoundException PropertyNotFound(Guid propertyId) =>
        new($"Property {propertyId} not found") { MessageKey = "PropertyNotFound" };

    private static DomainRuleException CoverageInvalid() =>
        new(ComplianceArchiveErrorCodes.ProofCoverageInvalid, "ComplianceProofCoverageInvalid");

    private sealed record FlatRow(Guid Id, string Name, string Country);

    private sealed record ProofRow(Guid Id, ManualProofKind Kind, Guid PropertyId, string PropertyName, DateOnly Day, string ContentType, DateTime UploadedAt);

    private sealed record ExportRow(
        Guid Id,
        ManualProofKind Kind,
        Guid PropertyId,
        string PropertyName,
        DateOnly Day,
        string ContentType,
        DateTime UploadedAt,
        string FileKey);

    private sealed record SendLogRow(Guid Id, ComplianceSendKind Kind, ComplianceSender Sender, DateTime SentAt, string? Reference, string? ByUserId);

    private sealed record StayRow(Guid Id, Guid PropertyId, string PropertyName, string BookingCode, DateTime CheckInDate);

    private sealed record SwissStayRow(Guid Id, Guid PropertyId, string BookingCode, DateTime CheckInDate, DateTime? ArrivedAt, bool NoShow);

    // RegimeCode is what a declaration of the day carries: null is the notification to the Ticino police (SwissNotificationDeclaration).
    private sealed record SwissDuty(Property Property, string? RegimeCode, GuestRegistrationRegime? Regime)
    {
        public bool InTicino => Regime is null;

        public ComplianceCockpitAction Action => InTicino ? ComplianceCockpitAction.NotifyTicinoPolice : ComplianceCockpitAction.NotifyGuestsAuthority;

        public DateTime? DueAtUtc(DateOnly day, IEnumerable<DateTime?> arrivedAt)
        {
            if (Regime is null)
                return TicinoNotificationService.DueAt(day, arrivedAt);

            var recorded = arrivedAt.Where(a => a.HasValue).Select(a => a!.Value).ToList();
            return SwissAssistedNotification.DueAtUtc(Regime, day, RomeCalendar.ZoneOf(Property.Timezone), recorded.Count == 0 ? null : recorded.Min());
        }
    }
}
