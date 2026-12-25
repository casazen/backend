using Casazen.Core.Properties.Services;
using Xunit;

namespace Casazen.Tests.Unit.Properties.Services;

public class HouseSetupRulesTests
{
    private static readonly Guid House = Guid.Parse("7a1f0c5e-3f0d-4f6e-9a53-0d1f6c2b8e11");

    [Fact]
    public void Steps_StartFromTheCinAndEndWithThePortals()
    {
        var steps = HouseSetupRules.Of(Report("channel_connected", "photos_min_5", "nightly_rate", "cin", "rooms"), active: false, canPublish: true);

        Assert.Equal(["cin", "rooms", "nightly_rate", "photos_min_5", HouseSetupRules.Activation, HouseSetupRules.Channel], steps.Select(step => step.Code));
        Assert.Equal(
            [HouseSetupWay.Say, HouseSetupWay.Say, HouseSetupWay.Say, HouseSetupWay.Page, HouseSetupWay.Page, HouseSetupWay.Publish], steps.Select(step => step.Way));
        Assert.All(steps, step => Assert.StartsWith($"/app/short-rent/properties/{House:D}", step.Page, StringComparison.Ordinal));
    }

    [Fact]
    public void SecretsAndFiles_AreAlwaysForThePage()
    {
        var steps = HouseSetupRules.Of(Report("access_fields", "alloggiati_credentials", "photos_min_5"), active: true, canPublish: false);

        Assert.All(steps, step => Assert.Equal(HouseSetupWay.Page, step.Way));
    }

    [Fact]
    public void ACheckAddedLater_IsNotLost() =>
        Assert.Equal(["cin", "a_new_check"], HouseSetupRules.Of(Report("a_new_check", "cin"), active: true, canPublish: false).Select(step => step.Code));

    [Fact]
    public void CompleteAndActiveHouse_HasNothingLeft() => Assert.Empty(HouseSetupRules.Of(Report(), active: true, canPublish: true));

    // What the completeness can ask of a house has its place in the order, or it would come after everything else.
    [Fact]
    public void EveryCheckOfTheCompleteness_HasItsPlace()
    {
        var empty = PropertyCompleteness.Evaluate(new PropertyCompletenessFacts(
            House, "", "", 0, null, true, null, 0, 0, 0, 0m, null, null, null, 0, 0, "IT", null, false, false, 0, 0, ["compliance", "operations", "messages", "channels"]));
        var asked = empty.Sections.Where(section => section.Status == PropertySectionStatus.ToComplete).SelectMany(section => section.Missing).ToList();

        var steps = HouseSetupRules.Of(empty, active: true, canPublish: true);

        Assert.Equal(asked.Count, steps.Count);
        Assert.Equal(HouseSetupRules.Channel, steps[^1].Code);
        Assert.Equal("cleaning_setup", steps[^2].Code);
    }

    private static PropertyCompletenessReport Report(params string[] missing) => new(
        House, [new PropertySectionState("general", missing.Length == 0 ? PropertySectionStatus.Complete : PropertySectionStatus.ToComplete, null, missing)], null!);
}
