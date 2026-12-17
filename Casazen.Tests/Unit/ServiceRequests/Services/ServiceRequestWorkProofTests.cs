using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.ServiceRequests;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Microsoft.AspNetCore.Http;
using Xunit;

using Casazen.Tests.Unit.Services;

namespace Casazen.Tests.Unit.ServiceRequests.Services;

public class ServiceRequestWorkProofTests
{
    private static readonly byte[] JpegBytes =
        [0xFF, 0xD8, 0xFF, 0xE0, 0x00, 0x10, 0x4A, 0x46, 0x49, 0x46, 0x00, 0x01, 0x01, 0x00, 0x00, 0x01, 0x00, 0x01, 0x00, 0x00];

    [Fact]
    public async Task TakeAsync_FlagOff_GivesTheJobNoList()
    {
        using var s = await ServiceRequestScenario.CreateAsync();

        var taken = await s.TakenAsync();

        Assert.Empty(ServiceRequestJson.ReadChecklist((await s.ReadAsync(taken.Id)).ChecklistJson));
    }

    [Fact]
    public async Task TakeAsync_FlagOn_FixesTheListOfTheCategory()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        s.Flags.Set(FeatureFlags.ServiceWorkProof, true);

        var taken = await s.TakenAsync();

        var list = ServiceRequestJson.ReadChecklist((await s.ReadAsync(taken.Id)).ChecklistJson);
        Assert.Equal(WorkChecklist.TemplateFor(ServiceCategories.Cleaning), list.Select(entry => entry.Id));
    }

    [Fact]
    public async Task CreateAsync_FlagOn_FixesTheListWithTheHostPointsBeforeTheSupplierAccepts()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        s.Flags.Set(FeatureFlags.ServiceWorkProof, true);

        var request = await s.RequestAsync(checklistExtras: ["Bagna le piante"]);

        var list = ServiceRequestJson.ReadChecklist((await s.ReadAsync(request.Id)).ChecklistJson);
        Assert.Equal([.. WorkChecklist.TemplateFor(ServiceCategories.Cleaning), "host.1"], list.Select(entry => entry.Id));
        Assert.Equal("Bagna le piante", list[^1].Label);

        await s.Service.TakeAsync(request.Id, s.SupplierOrgId, ServiceRequestScenario.SupplierUserId);
        Assert.Equal(list.Count, ServiceRequestJson.ReadChecklist((await s.ReadAsync(request.Id)).ChecklistJson).Count);
    }

    [Fact]
    public async Task CreateAsync_FlagOff_LeavesTheRequestWithoutAList()
    {
        using var s = await ServiceRequestScenario.CreateAsync();

        var request = await s.RequestAsync(checklistExtras: ["Bagna le piante"]);

        Assert.Empty(ServiceRequestJson.ReadChecklist((await s.ReadAsync(request.Id)).ChecklistJson));
    }

    [Fact]
    public async Task CreateAsync_TooManyHostPoints_IsRefused()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        s.Flags.Set(FeatureFlags.ServiceWorkProof, true);

        var error = await Assert.ThrowsAsync<DomainRuleException>(() =>
            s.RequestAsync(checklistExtras: [.. Enumerable.Range(1, WorkChecklist.MaxExtras + 1).Select(n => $"Punto {n}")]));

        Assert.Equal(ServiceRequestErrorCodes.ChecklistExtrasInvalid, error.Code);
    }

    [Fact]
    public async Task StartAsync_JobTakenBeforeTheFlag_GetsItsListWhenStarted()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        var taken = await s.TakenAsync();
        s.Flags.Set(FeatureFlags.ServiceWorkProof, true);

        await s.Service.StartAsync(taken.Id, s.SupplierOrgId);

        Assert.NotEmpty(ServiceRequestJson.ReadChecklist((await s.ReadAsync(taken.Id)).ChecklistJson));
    }

    [Fact]
    public async Task CompleteAsync_ListTickedAndTwoPhotosOfTheFinishedWork_CompletesWithoutAReport()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        s.Flags.Set(FeatureFlags.ServiceWorkProof, true);
        var started = await StartOnTimeAsync(s);

        await s.Service.AddWorkPhotosAsync(started.Id, s.SupplierOrgId, [Image("prima.jpg")], WorkPhotoPhase.Before);
        foreach (var item in WorkChecklist.TemplateFor(ServiceCategories.Cleaning))
            await s.Service.MarkChecklistItemAsync(started.Id, s.SupplierOrgId, item, done: true);
        await s.Service.AddWorkPhotosAsync(started.Id, s.SupplierOrgId, [Image("bagno.jpg"), Image("camera.jpg")]);
        s.Clock.SetUtcNow(started.ScheduledEndUtc!.Value);

        var completed = await s.Service.CompleteAsync(started.Id, s.SupplierOrgId, new CompleteServiceRequestCommand());

        Assert.Equal(ServiceRequestStatus.Completato, completed.Status);
        var photos = ServiceRequestJson.ReadPhotos(completed.WorkPhotosJson);
        Assert.Equal([WorkPhotoPhase.Before, WorkPhotoPhase.After, WorkPhotoPhase.After], photos.Select(p => p.Phase));
        Assert.All(ServiceRequestJson.ReadChecklist(completed.ChecklistJson), entry => Assert.NotNull(entry.DoneAt));
    }

    [Fact]
    public async Task CompleteAsync_OnlyBeforePhotos_IsRefusedWithTheCountMissing()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        s.Flags.Set(FeatureFlags.ServiceWorkProof, true);
        var started = await StartOnTimeAsync(s);
        foreach (var item in WorkChecklist.TemplateFor(ServiceCategories.Cleaning))
            await s.Service.MarkChecklistItemAsync(started.Id, s.SupplierOrgId, item, done: true);
        await s.Service.AddWorkPhotosAsync(started.Id, s.SupplierOrgId, [Image("prima.jpg"), Image("prima-2.jpg")], WorkPhotoPhase.Before);
        s.Clock.SetUtcNow(started.ScheduledEndUtc!.Value);

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() =>
            s.Service.CompleteAsync(started.Id, s.SupplierOrgId, new CompleteServiceRequestCommand(Notes: "Pulizia completata come da lista")));

        Assert.Equal(ServiceRequestErrorCodes.AfterPhotosRequired, ex.Code);
        Assert.Equal(ServiceRequestStatus.InCorso, (await s.ReadAsync(started.Id)).Status);
    }

    [Fact]
    public async Task MarkChecklistItemAsync_AnotherSupplier_IsRefusedAndTheListStays()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        s.Flags.Set(FeatureFlags.ServiceWorkProof, true);
        var taken = await s.TakenAsync();

        await Assert.ThrowsAnyAsync<Exception>(() =>
            s.Service.MarkChecklistItemAsync(taken.Id, Guid.NewGuid(), "cleaning.kitchen", done: true));

        Assert.All(ServiceRequestJson.ReadChecklist((await s.ReadAsync(taken.Id)).ChecklistJson), entry => Assert.Null(entry.DoneAt));
    }

    [Fact]
    public async Task MarkChecklistItemAsync_CompletedJob_IsRefused()
    {
        using var s = await ServiceRequestScenario.CreateAsync();
        s.Flags.Set(FeatureFlags.ServiceWorkProof, true);
        var started = await StartOnTimeAsync(s);
        await s.Service.AddWorkPhotosAsync(started.Id, s.SupplierOrgId, [Image("arrivo.jpg")], WorkPhotoPhase.Before);
        await s.Service.AddWorkPhotosAsync(started.Id, s.SupplierOrgId, [Image("uno.jpg"), Image("due.jpg")]);
        await s.CompleteAfterWorkAsync(started.Id, s.SupplierOrgId, new CompleteServiceRequestCommand(Notes: "Fatto tutto tranne i vetri, pioveva"));

        var ex = await Assert.ThrowsAsync<DomainRuleException>(() =>
            s.Service.MarkChecklistItemAsync(started.Id, s.SupplierOrgId, "cleaning.kitchen", done: true));

        Assert.Equal(ServiceRequestErrorCodes.InvalidTransition, ex.Code);
    }

    private static async Task<Casazen.Core.Entities.ServiceRequest> StartOnTimeAsync(ServiceRequestScenario s)
    {
        var taken = await s.TakenAsync();
        s.Clock.SetUtcNow(taken.ScheduledStartUtc!.Value);
        return await s.Service.StartAsync(taken.Id, s.SupplierOrgId);
    }

    private static IFormFile Image(string fileName) =>
        new FormFile(new MemoryStream(JpegBytes), 0, JpegBytes.Length, "photos", fileName)
        {
            Headers = new HeaderDictionary(),
            ContentType = "image/jpeg",
        };
}
