using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Xunit;

namespace Casazen.Tests.Unit.Services;

public partial class OwnerCollaborationTests
{
    [Fact]
    public async Task OwnerDocument_ReaderState_GoesFromNewToReadToDownloaded_ForEachOwnerApart()
    {
        var w = await World.CreateAsync();
        var service = w.Service();
        var shared = await service.ShareDocumentAsync(
            w.OrgId, new ShareOwnerDocument(w.OwnerA, w.PropertyA, OwnerDocumentType.Insurance, "Polizza casa", null, Today.AddDays(200)), Pdf("A"), Agent);
        var ownerA = await w.AccessAsync(w.UserA);

        Assert.Equal(OwnerDocumentReaderStates.New, await StateAsync(service, ownerA, shared.Document.Id));

        await service.MarkDocumentReadAsync(ownerA, shared.Document.Id);
        await service.MarkDocumentReadAsync(ownerA, shared.Document.Id);
        Assert.Equal(OwnerDocumentReaderStates.Read, await StateAsync(service, ownerA, shared.Document.Id));
        Assert.Single(w.RawDb().OwnerDocumentReads);

        var file = await service.OpenDocumentForOwnerAsync(ownerA, shared.Document.Id, null);
        await file.Content.DisposeAsync();
        Assert.Equal(OwnerDocumentReaderStates.Downloaded, await StateAsync(service, ownerA, shared.Document.Id));

        await service.AddDocumentVersionAsync(w.OrgId, shared.Document.Id, new OwnerDocumentVersionInput(null, Today.AddDays(400)), Pdf("A2"), Agent);
        Assert.Equal(OwnerDocumentReaderStates.New, await StateAsync(service, ownerA, shared.Document.Id));
    }

    [Fact]
    public async Task OwnerDocument_MarkRead_ADocumentOfAnotherOwnerOrAgency_IsNotFound()
    {
        var w = await World.CreateAsync();
        var service = w.Service();
        var ofB = await service.ShareDocumentAsync(
            w.OrgId, new ShareOwnerDocument(w.OwnerB, null, OwnerDocumentType.Mandate, "Mandato", null, null), Pdf("B"), Agent);
        var ownerA = await w.AccessAsync(w.UserA);

        var error = await Assert.ThrowsAsync<NotFoundException>(() => service.MarkDocumentReadAsync(ownerA, ofB.Document.Id));
        Assert.Equal(OwnerCollaborationErrors.DocumentNotFound, error.Code);
        await Assert.ThrowsAsync<NotFoundException>(() => service.MarkDocumentReadAsync(ownerA, Guid.NewGuid()));
        Assert.Empty(w.RawDb().OwnerDocumentReads);
    }

    private static async Task<string?> StateAsync(OwnerCollaborationService service, OwnerPortalAccess access, Guid documentId)
    {
        var documents = (await service.ListDocumentsForOwnerAsync(access)).Documents;
        return (await service.WithReaderStatesAsync(access, documents)).Single(d => d.Id == documentId).ReaderState;
    }
}
