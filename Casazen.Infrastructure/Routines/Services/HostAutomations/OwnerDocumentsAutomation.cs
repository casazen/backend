using System.Globalization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Routines.Contracts;
using Casazen.Core.Routines.Entities;
using Casazen.Core.Routines.Enums;
using Casazen.Core.Routines.Services;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Email;
using Casazen.Infrastructure.Email.Templates;
using Casazen.Infrastructure.Owners.Services;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Routines.Services.HostAutomations;

public sealed class OwnerDocumentsAutomation(
    AppDbContext db, IOwnerCollaborationService owners, PublicSiteLinks links, IFeatureFlags flags, TimeProvider clock) : IHostAutomationWork
{
    private const int MaxDue = 200;
    private const int PastDays = 365;

    private static readonly CultureInfo OwnerCulture = CultureInfo.GetCultureInfo("it-IT");

    public HostAutomationKind Kind => HostAutomationKind.OwnerDocuments;

    public bool OnlyInWritingHours => true;

    public async Task<IReadOnlyList<AutomationSubject>> DueAsync(HostAutomation settings, CancellationToken ct)
    {
        var today = clock.TodayInRomeAsDateOnly();
        var until = today.AddDays(settings.DaysBefore);
        var rows = await Expiring(settings).Where(r => r.Version.ExpiresOn >= today && r.Version.ExpiresOn <= until)
            .OrderBy(r => r.Version.ExpiresOn).ThenBy(r => r.Version.Id).Take(MaxDue).ToListAsync(ct);
        return rows.Select(SubjectOf).ToList();
    }

    public async Task<AutomationSubject?> SubjectAsync(Guid orgId, Guid subjectId, CancellationToken ct)
    {
        var row = await Expiring(new HostAutomation { OrgId = orgId, Kind = Kind }).FirstOrDefaultAsync(r => r.Version.Id == subjectId, ct);
        return row is null ? null : SubjectOf(row);
    }

    public async Task<AutomationCheck> CheckAsync(HostAutomation settings, AutomationSubject subject, CancellationToken ct)
    {
        var row = await RowAsync(settings.OrgId, subject.Id, ct);
        if (row.Document.RevokedAt is not null)
            return new AutomationCheck(false, HostAutomationCodes.NotApplicable);
        if (await db.OwnerDocumentVersions.AnyAsync(v => v.OwnerDocumentId == row.Document.Id && v.VersionNumber > row.Version.VersionNumber, ct))
            return new AutomationCheck(false, HostAutomationCodes.DocumentRenewed);
        return await CanReachAsync(settings.OrgId, row.Document.PropertyOwnerId, ct)
            ? new AutomationCheck(true, HostAutomationCodes.WouldSend)
            : new AutomationCheck(false, HostAutomationCodes.OwnerNoAccess);
    }

    public async Task<AutomationResult> PrepareAsync(HostAutomation settings, AutomationSubject subject, CancellationToken ct)
    {
        var row = await RowAsync(settings.OrgId, subject.Id, ct);
        return new AutomationResult(HostAutomationOutcome.Prepared, HostAutomationCodes.Prepared, Recommended: true, Text: BodyOf(row));
    }

    public async Task<AutomationResult> ActAsync(HostAutomation settings, AutomationSubject subject, CancellationToken ct)
    {
        var row = await RowAsync(settings.OrgId, subject.Id, ct);
        try
        {
            await owners.StartConversationByAgencyAsync(
                settings.OrgId,
                new StartOwnerConversation(
                    row.Document.PropertyOwnerId, null, OwnerConversationTopic.Document, null, null, row.Document.Id, null,
                    string.Format(OwnerCulture, EmailTexts.Get("OwnerDocumentRenewal_Subject", OwnerCulture), row.Document.Title), BodyOf(row)),
                settings.UpdatedByUserId ?? InternalActivity.ClosedBySystem,
                ct);
            return new AutomationResult(HostAutomationOutcome.Sent, HostAutomationCodes.Sent);
        }
        catch (DomainException)
        {
            return new AutomationResult(HostAutomationOutcome.Failed, HostAutomationCodes.SendFailed);
        }
    }

    public async Task<IReadOnlyList<HostAutomationCase>> PastCasesAsync(HostAutomation settings, CancellationToken ct)
    {
        var today = clock.TodayInRomeAsDateOnly();
        var from = today.AddDays(-PastDays);
        var until = today.AddDays(settings.DaysBefore);
        var rows = await Expiring(settings).Where(r => r.Version.ExpiresOn >= from && r.Version.ExpiresOn <= until)
            .OrderByDescending(r => r.Version.ExpiresOn).ThenBy(r => r.Version.Id).Take(StayAutomationReader.PastCases).ToListAsync(ct);
        var documentIds = rows.Select(r => r.Document.Id).ToList();
        var later = await db.OwnerDocumentVersions.AsNoTracking()
            .Where(v => documentIds.Contains(v.OwnerDocumentId))
            .Select(v => new { v.OwnerDocumentId, v.VersionNumber, v.UploadedAt })
            .ToListAsync(ct);
        return rows.Select(row =>
        {
            var planned = row.Version.ExpiresOn!.Value.AddDays(-settings.DaysBefore);
            var uploaded = RomeCalendar.DateInRome(row.Version.UploadedAt);
            var on = uploaded > planned ? uploaded : planned;
            var renewed = later.Any(v => v.OwnerDocumentId == row.Document.Id && v.VersionNumber > row.Version.VersionNumber && RomeCalendar.DateInRome(v.UploadedAt) <= on);
            return new HostAutomationCase(
                row.Version.Id, $"{row.OwnerName}, {row.Document.Title}", row.PropertyName, null, row.Version.ExpiresOn,
                !renewed, renewed ? null : on, renewed ? HostAutomationCodes.DocumentRenewed : HostAutomationCodes.WouldSend);
        }).ToList();
    }

    private sealed class Row
    {
        public required OwnerDocumentVersion Version { get; init; }
        public required OwnerDocument Document { get; init; }
        public required PropertyOwner Owner { get; init; }
        public string OwnerName => $"{Owner.FirstName} {Owner.LastName}".Trim();
        public string? PropertyName { get; init; }
    }

    private IQueryable<Row> Expiring(HostAutomation settings)
    {
        var documents = db.OwnerDocuments.AsNoTracking()
            .Where(d => d.OrgId == settings.OrgId && d.RevokedAt == null && d.Type != OwnerDocumentType.Statement);
        if (settings.OwnerIds.Length > 0)
            documents = documents.Where(d => settings.OwnerIds.Contains(d.PropertyOwnerId));
        return from version in db.OwnerDocumentVersions.AsNoTracking()
               join document in documents on version.OwnerDocumentId equals document.Id
               join owner in db.PropertyOwners.AsNoTracking() on document.PropertyOwnerId equals owner.Id
               where version.OrgId == settings.OrgId && version.ExpiresOn != null && owner.AnonymizedAt == null
               select new Row
               {
                   Version = version,
                   Document = document,
                   Owner = owner,
                   PropertyName = db.Properties.Where(p => p.Id == document.PropertyId).Select(p => p.Name).FirstOrDefault(),
               };
    }

    private Task<Row> RowAsync(Guid orgId, Guid versionId, CancellationToken ct) =>
        Expiring(new HostAutomation { OrgId = orgId, Kind = Kind }).FirstAsync(r => r.Version.Id == versionId, ct);

    private static AutomationSubject SubjectOf(Row row) => new(
        row.Version.Id, $"owner-document:{row.Version.Id:N}:{row.Version.ExpiresOn:yyyyMMdd}", row.Document.PropertyId, null, null, row.Document.PropertyOwnerId);

    private static string BodyOf(Row row) => string.Format(
        OwnerCulture, EmailTexts.Get("OwnerDocumentRenewal_Body", OwnerCulture),
        row.OwnerName, row.Document.Title, row.Version.ExpiresOn!.Value.ToString("d MMMM yyyy", OwnerCulture));

    // The message is written even when nobody gets the e-mail about it: without a reader it would only look sent.
    private async Task<bool> CanReachAsync(Guid orgId, Guid ownerId, CancellationToken ct)
    {
        if (!links.IsConfigured || !(await OwnerPortalVisibility.OfAsync(db, flags, orgId, ct)).AllowMessages)
            return false;

        var people = OwnerPortalAccessResolver.InForce(db, clock.GetUtcNow().UtcDateTime)
            .Where(o => o.OrgId == orgId && o.PropertyOwnerId == ownerId && o.OwnerUserId != null)
            .Select(o => o.OwnerUserId!.Value);
        return await db.OwnerUsers.AnyAsync(u => people.Contains(u.Id) && !u.InboxEmailOptOut, ct);
    }
}
