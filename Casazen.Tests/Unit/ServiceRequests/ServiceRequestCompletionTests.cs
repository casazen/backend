using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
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
}
