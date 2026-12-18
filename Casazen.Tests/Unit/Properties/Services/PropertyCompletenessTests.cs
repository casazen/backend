using Casazen.Core.Properties.Services;
using Xunit;

namespace Casazen.Tests.Unit.Properties.Services;

public class PropertyCompletenessTests
{
    private static PropertyCompletenessFacts Complete(params string[] modules) => new(
        Guid.NewGuid(), "Casa Test", "Via Test 1", 4, "CT", true, "Descrizione", 6, 2, 3, 90m,
        new TimeOnly(15, 0), new TimeOnly(20, 0), new TimeOnly(10, 0), 1, 1, "IT", "IT058091C2TEST0001", true, true, 2, 1,
        modules.Length == 0 ? ["compliance", "operations", "channels"] : modules);

    [Fact]
    public void Evaluate_EveryFactPresent_AllSectionsComplete()
    {
        var report = PropertyCompleteness.Evaluate(Complete());

        Assert.Equal(13, report.Sections.Count);
        Assert.Equal(PropertyCompleteness.SectionOrder, report.Sections.Select(s => s.Key));
        Assert.Equal(13, report.Total);
        Assert.Equal(13, report.Complete);
    }

    [Fact]
    public void Evaluate_FewPhotosAndNoShortCode_ListsWhatIsMissing()
    {
        var report = PropertyCompleteness.Evaluate(Complete() with { Photos = 3, ShortCode = null });

        var photos = report.Sections.Single(s => s.Key == PropertyCompleteness.Photos);
        Assert.Equal(PropertySectionStatus.ToComplete, photos.Status);
        Assert.Equal(["photos_min_5"], photos.Missing);
        Assert.Contains("short_code", report.Sections.Single(s => s.Key == PropertyCompleteness.General).Missing);
    }

    [Fact]
    public void Evaluate_ShortCodeNotExpected_GeneralStaysComplete()
    {
        var report = PropertyCompleteness.Evaluate(Complete() with { ShortCode = null, ShortCodeExpected = false });

        Assert.Equal(PropertySectionStatus.Complete, report.Sections.Single(s => s.Key == PropertyCompleteness.General).Status);
    }

    [Fact]
    public void Evaluate_ModulesNotActive_SectionsNotIncludedAndNotCounted()
    {
        var report = PropertyCompleteness.Evaluate(Complete("compliance"));

        Assert.Equal(PropertySectionStatus.NotIncluded, report.Sections.Single(s => s.Key == PropertyCompleteness.Operations).Status);
        Assert.Equal(PropertySectionStatus.NotIncluded, report.Sections.Single(s => s.Key == PropertyCompleteness.Channels).Status);
        Assert.Equal(11, report.Total);
    }

    [Fact]
    public void Evaluate_InvalidCin_ComplianceToComplete()
    {
        var report = PropertyCompleteness.Evaluate(Complete() with { CinCode = "IT-ABC123-DEF456" });

        Assert.Contains("cin", report.Sections.Single(s => s.Key == PropertyCompleteness.Compliance).Missing);
    }

    [Fact]
    public void Evaluate_NoOwnerNoTemplates_Optional()
    {
        var report = PropertyCompleteness.Evaluate(Complete() with { Owners = 0, MessageTemplates = 0 });

        Assert.Equal(PropertySectionStatus.Optional, report.Sections.Single(s => s.Key == PropertyCompleteness.Owner).Status);
        Assert.Equal(PropertySectionStatus.Optional, report.Sections.Single(s => s.Key == PropertyCompleteness.Messages).Status);
    }

    [Fact]
    public void TimesOf_PropertyWithoutTimes_UsesAgencyFallback()
    {
        var times = PropertyCompleteness.TimesOf(Complete() with { CheckInFrom = null, CheckOutBy = null });

        Assert.Equal(PropertyTimeSource.Agency, times.CheckInFrom.Source);
        Assert.Equal(new TimeOnly(15, 0), times.CheckInFrom.Value);
        Assert.Equal(PropertyTimeSource.Agency, times.CheckOutBy.Source);
        Assert.Equal(PropertyTimeSource.Property, times.CheckInTo.Source);
    }
}
