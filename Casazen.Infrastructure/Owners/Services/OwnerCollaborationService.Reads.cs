using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Owners.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed partial class OwnerCollaborationService
{
    public async Task MarkDocumentReadAsync(OwnerPortalAccess access, Guid documentId, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(access);
        access.Require(OwnerPortalPermission.DocumentsRead);

        var document = await Documents().AsNoTracking().FirstOrDefaultAsync(d => d.Id == documentId && d.RevokedAt == null, cancellationToken);
        if (document is null || !CanRead(access, document))
            throw DocumentNotFound(documentId);

        var version = await VersionOfAsync(document.Id, null, cancellationToken) ?? throw DocumentNotFound(documentId);
        var known = await db.OwnerDocumentReads.IgnoreQueryFilters([AppDbContext.TenantQueryFilter])
            .AnyAsync(r => r.OwnerDocumentVersionId == version.Id && r.OwnerUserId == access.OwnerUserId, cancellationToken);
        if (known)
            return;

        db.OwnerDocumentReads.Add(new OwnerDocumentRead
        {
            OrgId = document.OrgId,
            OwnerDocumentId = document.Id,
            OwnerDocumentVersionId = version.Id,
            OwnerUserId = access.OwnerUserId,
            ReadAt = Now(),
        });
        try
        {
            await db.SaveChangesAsync(cancellationToken);
        }
        catch (DbUpdateException)
        {
            db.ChangeTracker.Clear();
            // Two tabs opened the document at once: the unique index kept the first read, which is all the state needs.
            if (!await ReadExistsAsync(version.Id, access.OwnerUserId, cancellationToken))
                throw;
        }
    }

    public async Task<IReadOnlyList<OwnerDocumentView>> WithReaderStatesAsync(
        OwnerPortalAccess access,
        IReadOnlyList<OwnerDocumentView> documents,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(access);
        ArgumentNullException.ThrowIfNull(documents);
        var current = documents
            .Select(d => (d.Id, Version: d.Versions.FirstOrDefault(v => v.State is "current" or "expired") ?? d.Versions.MaxBy(v => v.VersionNumber)))
            .Where(d => d.Version is not null)
            .ToDictionary(d => d.Id, d => d.Version!.Id);
        var versionIds = current.Values.ToList();
        var caller = access.OwnerUserId;
        var downloaded = (await db.OwnerDocumentDownloads.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
                .Where(d => d.OwnerUserId == caller && versionIds.Contains(d.OwnerDocumentVersionId))
                .Select(d => d.OwnerDocumentVersionId)
                .ToListAsync(cancellationToken))
            .ToHashSet();
        var read = (await db.OwnerDocumentReads.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
                .Where(r => r.OwnerUserId == caller && versionIds.Contains(r.OwnerDocumentVersionId))
                .Select(r => r.OwnerDocumentVersionId)
                .ToListAsync(cancellationToken))
            .ToHashSet();

        return documents.Select(d => d with
        {
            ReaderState = !current.TryGetValue(d.Id, out var version) ? OwnerDocumentReaderStates.New
                : downloaded.Contains(version) ? OwnerDocumentReaderStates.Downloaded
                : read.Contains(version) ? OwnerDocumentReaderStates.Read
                : OwnerDocumentReaderStates.New,
        }).ToList();
    }

    private Task<bool> ReadExistsAsync(Guid versionId, Guid ownerUserId, CancellationToken cancellationToken) =>
        db.OwnerDocumentReads.IgnoreQueryFilters([AppDbContext.TenantQueryFilter]).AsNoTracking()
            .AnyAsync(r => r.OwnerDocumentVersionId == versionId && r.OwnerUserId == ownerUserId, cancellationToken);
}
