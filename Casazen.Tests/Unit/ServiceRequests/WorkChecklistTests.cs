using Casazen.Core.Services;
using Casazen.Core.Exceptions;
using Casazen.Core.ServiceRequests;
using Casazen.Core.Suppliers;
using Xunit;

namespace Casazen.Tests.Unit.ServiceRequests;

public class WorkChecklistTests
{
    private static readonly DateTime Now = new(2026, 12, 17, 9, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(ServiceCategories.Cleaning, "cleaning.bathrooms")]
    [InlineData(ServiceCategories.Plumbing, "repair.tested")]
    [InlineData(ServiceCategories.Electrical, "repair.tested")]
    [InlineData(ServiceCategories.Maintenance, "repair.cause")]
    [InlineData(ServiceCategories.Gardening, "garden.waste")]
    [InlineData(ServiceCategories.Linen, "linen.counted")]
    [InlineData(ServiceCategories.Rental, "rental.condition")]
    [InlineData(ServiceCategories.CheckIn, "checkin.keys")]
    [InlineData(ServiceCategories.Excursions, "excursion.participants")]
    [InlineData(ServiceCategories.Events, "events.setup")]
    public void FixedFor_CategoryWithAList_FixesEveryItemOpen(string category, string expectedItem)
    {
        var entries = ServiceRequestJson.ReadChecklist(WorkChecklist.FixedFor(category));

        Assert.Contains(entries, entry => entry.Id == expectedItem);
        Assert.All(entries, entry => Assert.Null(entry.DoneAt));
        Assert.Equal(entries.Count, WorkChecklist.OpenCount(entries));
    }

    [Theory]
    [InlineData("unknown")]
    [InlineData(null)]
    public void FixedFor_UnknownCategory_GivesNothing(string? category) =>
        Assert.Null(WorkChecklist.FixedFor(category));

    [Fact]
    public void Profiles_EveryCategoryOfTheCatalogHasOneWithUniqueItems()
    {
        foreach (var category in ServiceCategories.All)
        {
            var profile = WorkProofProfile.For(category);
            Assert.NotNull(profile);
            Assert.NotEmpty(profile.Items);
            Assert.Equal(profile.Items.Count, profile.Items.Distinct().Count());
        }

        var kinds = ServiceCategories.All.Select(category => WorkProofProfile.For(category)!.Kind).ToHashSet();
        string[] expected = [WorkProofProfile.OnSite, WorkProofProfile.Delivery, WorkProofProfile.Handover, WorkProofProfile.GuestService, WorkProofProfile.Event];
        Assert.Equal(expected.Order(StringComparer.Ordinal), kinds.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Profiles_ServicesGivenToGuests_NeverAskForPhotos()
    {
        foreach (var category in ServiceCategories.All.Where(c => WorkProofProfile.For(c)!.Kind == WorkProofProfile.GuestService))
        {
            Assert.Equal(0, WorkProofProfile.For(category)!.BeforePhotos);
            Assert.Equal(0, WorkProofProfile.For(category)!.AfterPhotos);
        }
    }

    [Fact]
    public void Mark_TickThenTickAgain_KeepsTheFirstTimeAndUntickClearsIt()
    {
        var json = WorkChecklist.FixedFor(ServiceCategories.Cleaning);

        json = WorkChecklist.Mark(json, "cleaning.kitchen", done: true, Now);
        json = WorkChecklist.Mark(json, "cleaning.kitchen", done: true, Now.AddMinutes(5));
        Assert.Equal(Now, ServiceRequestJson.ReadChecklist(json).Single(e => e.Id == "cleaning.kitchen").DoneAt);

        json = WorkChecklist.Mark(json, "cleaning.kitchen", done: false, Now.AddMinutes(6));
        Assert.Null(ServiceRequestJson.ReadChecklist(json).Single(e => e.Id == "cleaning.kitchen").DoneAt);
    }

    [Fact]
    public void Mark_ItemTheJobDoesNotHave_IsRefused()
    {
        var ex = Assert.Throws<DomainRuleException>(() =>
            WorkChecklist.Mark(WorkChecklist.FixedFor(ServiceCategories.Gardening), "cleaning.kitchen", done: true, Now));

        Assert.Equal(ServiceRequestErrorCodes.ChecklistItemUnknown, ex.Code);
    }

    [Fact]
    public void ReadPhotos_PhotoSavedBeforePhases_IsAPhotoOfTheFinishedWork()
    {
        var photos = ServiceRequestJson.ReadPhotos("""[{"id":"7b0d3c6e-1a65-4b5e-9a39-6f3b5c2a9b10","key":"service-requests/x/photos/a.jpg","uploadedAt":"2026-12-17T09:00:00Z"}]""");

        Assert.Equal(WorkPhotoPhase.After, Assert.Single(photos).Phase);
    }
}
