using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.ServiceRequests;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace Casazen.Infrastructure.Agents.Services.Evaluations;

/// <summary>The suppliers of a stay, or of the whole business. Each one answers an hour after it is asked. Who takes the job starts it and ends it on time, with the photos the job asks for.</summary>
internal sealed class EvaluationSuppliers(AgentScene scene, Guid? stayId, IReadOnlySet<Guid> refuse)
{
    private static readonly TimeSpan TimeToAnswer = TimeSpan.FromHours(1);

    private readonly HashSet<string> _done = [];

    /// <summary>Who never answers.</summary>
    public IReadOnlySet<Guid> Silent { get; init; } = new HashSet<Guid>();

    /// <summary>Does the next thing one of them has to do, when it comes before the engine has something to do.</summary>
    public async Task<bool> ActAsync(DateTime? before)
    {
        var requests = await scene.ReadAsync(db => db.ServiceRequests.AsNoTracking()
            .Where(request => request.OrgId == scene.OrgId && (stayId == null || request.BookingId == stayId) && !Silent.Contains(request.SupplierOrgId)).ToListAsync());
        var next = requests.Select(NextOf).OfType<Step>().Where(step => !_done.Contains(step.Name)).OrderBy(step => step.At).FirstOrDefault();
        if (next is null || next.At > before)
            return false;

        if (next.At > scene.Now)
            scene.Wait(next.At - scene.Now);
        _done.Add(next.Name);
        await next.DoAsync();
        return true;
    }

    private Step? NextOf(ServiceRequest request) => request.Status switch
    {
        ServiceRequestStatus.Richiesto when refuse.Contains(request.SupplierOrgId) =>
            When((request.ReassignedAt ?? request.CreatedAt) + TimeToAnswer, "refuses", request, work => work.RejectAsync(request.Id, request.SupplierOrgId, "Non disponibile TEST")),
        ServiceRequestStatus.Richiesto =>
            When((request.ReassignedAt ?? request.CreatedAt) + TimeToAnswer, "takes", request, async work =>
                await work.TakeAsync(request.Id, request.SupplierOrgId, await scene.ReadAsync(db => db.Users.AsNoTracking().Where(user => user.SupplierOrgId == request.SupplierOrgId).Select(user => user.Id).SingleAsync()))),
        ServiceRequestStatus.PresoInCarico => When(request.ScheduledStartUtc ?? scene.Now, "starts", request, work => work.StartAsync(request.Id, request.SupplierOrgId)),
        ServiceRequestStatus.InCorso => When(request.ScheduledEndUtc ?? scene.Now, "ends", request, async work =>
        {
            await scene.ChangeAsync(async db => (await db.ServiceRequests.SingleAsync(row => row.Id == request.Id)).WorkPhotosJson = Photos());
            await work.CompleteAsync(request.Id, request.SupplierOrgId, new CompleteServiceRequestCommand("Pulizia finita TEST"));
        }),
        _ => null,
    };

    public string Photos() => ServiceRequestJson.Serialize(
        Enumerable.Repeat(WorkPhotoPhase.Before, ServiceRequestCompletion.RequiredBeforePhotos(ServiceCategories.Cleaning, hasChecklist: true))
            .Concat(Enumerable.Repeat(WorkPhotoPhase.After, ServiceRequestCompletion.RequiredAfterPhotos(ServiceCategories.Cleaning, hasChecklist: true)))
            .Select(phase => new ServiceRequestPhoto(Guid.NewGuid(), $"test/{Guid.NewGuid():N}.jpg", scene.Now, phase)));

    private Step When(DateTime at, string what, ServiceRequest request, Func<IServiceRequestService, Task> act) =>
        new(at, $"{what} {request.Id:N} {request.SupplierOrgId:N}", () => scene.Rehearsal.InScopeAsync(scope => act(scope.GetRequiredService<IServiceRequestService>())));

    private sealed record Step(DateTime At, string Name, Func<Task> DoAsync);
}
