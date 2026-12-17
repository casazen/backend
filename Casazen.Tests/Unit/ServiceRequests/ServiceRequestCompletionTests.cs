using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.ServiceRequests;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Xunit;

namespace Casazen.Tests.Unit.Suppliers;

public class ServiceRequestCompletionTests
{
    private static readonly DateTime Start = new(2026, 12, 15, 8, 0, 0, DateTimeKind.Utc);
    private static readonly DateTime End = Start.AddHours(4);

    private static ServiceRequest Request(string category, DateTime uploadedAt) => new()
    {
        Category = category,
        ScheduledStartUtc = Start,
        ScheduledEndUtc = End,
        WorkPhotosJson = ServiceRequestJson.Serialize(new[] { new ServiceRequestPhoto(Guid.NewGuid(), "photos/work.jpg", uploadedAt) }),
    };

    [Fact]
    public void Excursion_CannotFinishOnDecember12OrBeforeEndOnDecember15()
    {
        var request = Request(ServiceCategories.Excursions, Start);
        foreach (var now in new[] { Start.AddDays(-3), Start, End.AddTicks(-1) })
        {
            var ex = Assert.Throws<DomainRuleException>(() => ServiceRequestCompletion.Validate(request, "Escursione al lago conclusa", now));
            Assert.Equal("service_request_too_early", ex.Code);
        }

        ServiceRequestCompletion.Validate(request, "Escursione al lago conclusa", End);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("  ")]
    [InlineData("..........")]
    [InlineData("OK")]
    public void Excursion_PhotoWithoutReport_IsNotEnough(string? notes)
    {
        var ex = Assert.Throws<DomainRuleException>(() =>
            ServiceRequestCompletion.Validate(Request(ServiceCategories.Excursions, Start), notes, End));
        Assert.Equal("service_request_report_required", ex.Code);
    }

    [Fact]
    public void Cleaning_AcceptsPhotoOnlyFromScheduledStart()
    {
        Assert.Throws<DomainRuleException>(() =>
            ServiceRequestCompletion.Validate(Request(ServiceCategories.Cleaning, Start.AddTicks(-1)), null, End));
        ServiceRequestCompletion.Validate(Request(ServiceCategories.Cleaning, Start), null, End);
    }

    private static ServiceRequest WithProof(string category, int ticked, params (WorkPhotoPhase Phase, DateTime At)[] photos)
    {
        var json = WorkChecklist.FixedFor(category)!;
        foreach (var entry in ServiceRequestJson.ReadChecklist(json).Take(ticked))
            json = WorkChecklist.Mark(json, entry.Id, done: true, Start);

        return new ServiceRequest
        {
            Category = category,
            ScheduledStartUtc = Start,
            ScheduledEndUtc = End,
            ChecklistJson = json,
            WorkPhotosJson = ServiceRequestJson.Serialize(photos.Select(p => new ServiceRequestPhoto(Guid.NewGuid(), "photos/work.jpg", p.At, p.Phase))),
        };
    }

    [Fact]
    public void WorkProof_OpenItemWithoutReport_AsksToTickOrExplain()
    {
        var request = WithProof(
            ServiceCategories.Cleaning, ticked: 6, (WorkPhotoPhase.Before, Start), (WorkPhotoPhase.After, Start), (WorkPhotoPhase.After, End));

        var ex = Assert.Throws<DomainRuleException>(() => ServiceRequestCompletion.Validate(request, null, End));

        Assert.Equal(ServiceRequestErrorCodes.ChecklistOpen, ex.Code);
        ServiceRequestCompletion.Validate(request, "Lavatrice guasta, biancheria non lavata", End);
    }

    [Fact]
    public void WorkProof_CleaningWithArrivalAndTwoFinalPhotos_IsComplete()
    {
        var request = WithProof(
            ServiceCategories.Cleaning, ticked: 7, (WorkPhotoPhase.Before, Start), (WorkPhotoPhase.After, Start), (WorkPhotoPhase.After, End));

        ServiceRequestCompletion.Validate(request, null, End);
    }

    [Fact]
    public void WorkProof_CleaningWithoutArrivalPhoto_IsRefusedWithTheCount()
    {
        var request = WithProof(ServiceCategories.Cleaning, ticked: 7, (WorkPhotoPhase.After, Start), (WorkPhotoPhase.After, End));

        var ex = Assert.Throws<DomainRuleException>(() => ServiceRequestCompletion.Validate(request, "Tutto pulito come da lista", End));

        Assert.Equal(ServiceRequestErrorCodes.BeforePhotosRequired, ex.Code);
        Assert.Equal(new object[] { 1, 0 }, ex.MessageArgs);
    }

    [Fact]
    public void WorkProof_ArrivalPhotoTakenBeforePressingStart_Counts()
    {
        var request = WithProof(
            ServiceCategories.Gardening, ticked: 3, (WorkPhotoPhase.Before, Start.AddMinutes(-10)), (WorkPhotoPhase.After, End), (WorkPhotoPhase.After, End));

        ServiceRequestCompletion.Validate(request, null, End);
    }

    [Theory]
    [InlineData(ServiceCategories.CheckIn)]
    [InlineData(ServiceCategories.Excursions)]
    public void WorkProof_ServiceGivenToGuests_NeedsTheListAndNoPhotos(string category)
    {
        Assert.Equal(0, ServiceRequestCompletion.RequiredBeforePhotos(category, hasChecklist: true));
        Assert.Equal(0, ServiceRequestCompletion.RequiredAfterPhotos(category, hasChecklist: true));
        Assert.Equal(WorkProofProfile.GuestService, ServiceRequestCompletion.ProofKind(category, hasChecklist: true));

        ServiceRequestCompletion.Validate(WithProof(category, ticked: 4), null, End);
    }

    [Fact]
    public void WorkProof_RentalNeedsTwoPhotosOfTheVehicleHandedOver()
    {
        var oneShot = WithProof(ServiceCategories.Rental, ticked: 4, (WorkPhotoPhase.After, End));

        var ex = Assert.Throws<DomainRuleException>(() => ServiceRequestCompletion.Validate(oneShot, null, End));

        Assert.Equal(ServiceRequestErrorCodes.AfterPhotosRequired, ex.Code);
        ServiceRequestCompletion.Validate(WithProof(ServiceCategories.Rental, ticked: 4, (WorkPhotoPhase.After, End), (WorkPhotoPhase.After, End)), null, End);
    }

    [Fact]
    public void WorkProof_ReportDoesNotReplaceThePhotosOfTheFinishedWork()
    {
        var request = WithProof(
            ServiceCategories.Plumbing, ticked: 4, (WorkPhotoPhase.Before, Start), (WorkPhotoPhase.Before, End), (WorkPhotoPhase.After, Start.AddTicks(-1)), (WorkPhotoPhase.After, End));

        var ex = Assert.Throws<DomainRuleException>(() =>
            ServiceRequestCompletion.Validate(request, "Sostituito il sifone del lavandino", End));

        Assert.Equal(ServiceRequestErrorCodes.AfterPhotosRequired, ex.Code);
        Assert.Equal(new object[] { 2, 1 }, ex.MessageArgs);
    }

    [Fact]
    public void WorkProof_LinenNeedsTheListAndOnePhotoOfTheDelivery()
    {
        Assert.Equal(0, ServiceRequestCompletion.RequiredBeforePhotos(ServiceCategories.Linen, hasChecklist: true));
        Assert.Equal(1, ServiceRequestCompletion.RequiredAfterPhotos(ServiceCategories.Linen, hasChecklist: true));
        Assert.Throws<DomainRuleException>(() => ServiceRequestCompletion.Validate(WithProof(ServiceCategories.Linen, ticked: 3), null, End));

        ServiceRequestCompletion.Validate(WithProof(ServiceCategories.Linen, ticked: 3, (WorkPhotoPhase.After, End)), null, End);
    }

    [Fact]
    public void WorkProof_RequestWithoutAList_KeepsTheFormerRule()
    {
        Assert.Equal(0, ServiceRequestCompletion.RequiredAfterPhotos(ServiceCategories.Cleaning, hasChecklist: false));
        Assert.Equal(0, ServiceRequestCompletion.RequiredBeforePhotos(ServiceCategories.Cleaning, hasChecklist: false));
        Assert.Null(ServiceRequestCompletion.ProofKind(ServiceCategories.Cleaning, hasChecklist: false));
    }
}
