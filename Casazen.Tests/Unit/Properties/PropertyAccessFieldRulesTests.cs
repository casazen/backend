using Casazen.Core.Properties.Enums;
using Casazen.Core.Properties.Services;
using Xunit;

namespace Casazen.Tests.Unit.Properties;

public class PropertyAccessFieldRulesTests
{
    [Theory]
    [InlineData("codice_portone", true)]
    [InlineData("wifi2", true)]
    [InlineData("a", false)]
    [InlineData("Codice", false)]
    [InlineData("codice-portone", false)]
    [InlineData("guest_name", false)]
    [InlineData("access_code", false)]
    public void IsValidKey_AcceptsLowercaseKeys_ThatAreNoMessageVariable(string key, bool valid) =>
        Assert.Equal(valid, PropertyAccessFieldRules.IsValidKey(key));

    [Theory]
    [InlineData(AccessFieldType.Link, "https://example.com/test", null)]
    [InlineData(AccessFieldType.Link, "javascript:alert(1)", "value")]
    [InlineData(AccessFieldType.Number, "12,5", null)]
    [InlineData(AccessFieldType.Number, "dodici", "value")]
    [InlineData(AccessFieldType.Text, "", "value")]
    [InlineData(AccessFieldType.Secret, "", "value")]
    public void InvalidFieldOf_ChecksTheValueByType(AccessFieldType type, string value, string? expected) =>
        Assert.Equal(expected, PropertyAccessFieldRules.InvalidFieldOf("campo", "Campo", type, AccessFieldVisibility.Internal, value, creating: true));

    [Fact]
    public void InvalidFieldOf_LetsASecretKeepItsValue_OnAnUpdate() =>
        Assert.Null(PropertyAccessFieldRules.InvalidFieldOf("campo", "Campo", AccessFieldType.Secret, AccessFieldVisibility.VerifiedGuest, null, creating: false));

    [Theory]
    [InlineData("4821", true)]
    [InlineData("A7B9C2", true)]
    [InlineData("Casa Lago", false)]
    [InlineData("123", false)]
    [InlineData("ciaociao", false)]
    public void LooksLikeCode_SpotsDigitsAndMixedCodes(string value, bool expected) =>
        Assert.Equal(expected, PropertyAccessFieldRules.LooksLikeCode(value));

    [Fact]
    public void WarningsOf_WarnsOnlyForPublicTextOrNumberThatLooksLikeACode()
    {
        Assert.Equal([PropertyAccessFieldRules.PublicLooksLikeCode], PropertyAccessFieldRules.WarningsOf(AccessFieldType.Number, AccessFieldVisibility.Public, "4821"));
        Assert.Empty(PropertyAccessFieldRules.WarningsOf(AccessFieldType.Number, AccessFieldVisibility.VerifiedGuest, "4821"));
        Assert.Empty(PropertyAccessFieldRules.WarningsOf(AccessFieldType.Link, AccessFieldVisibility.Public, "https://example.com/4821"));
    }

    [Theory]
    [InlineData(AccessFieldVisibility.Public, false, false, true)]
    [InlineData(AccessFieldVisibility.VerifiedGuest, true, false, false)]
    [InlineData(AccessFieldVisibility.VerifiedGuest, false, true, false)]
    [InlineData(AccessFieldVisibility.VerifiedGuest, true, true, true)]
    [InlineData(AccessFieldVisibility.Internal, true, true, false)]
    public void GuestMaySee_PublicAlways_VerifiedOnlyApprovedDuringTheStay_InternalNever(
        AccessFieldVisibility visibility, bool approved, bool inProgress, bool expected) =>
        Assert.Equal(expected, PropertyAccessFieldRules.GuestMaySee(visibility, approved, inProgress));

    [Fact]
    public void Merge_PutsWrittenTranslationsToReview_WhenTheItalianChanges_AndKeepsWhatIsSent()
    {
        AccessFieldTranslation[] previous =
        [
            new("en", "Home", AccessFieldTranslationStatus.Written),
            new("de", null, AccessFieldTranslationStatus.Missing),
        ];

        var merged = PropertyAccessFieldRules.Merge(previous, [("fr", "Maison")], italianChanged: true);

        Assert.Equal(AccessFieldTranslationStatus.ToReview, merged.Single(t => t.Language == "en").Status);
        Assert.Equal(AccessFieldTranslationStatus.Missing, merged.Single(t => t.Language == "de").Status);
        Assert.Equal(AccessFieldTranslationStatus.Written, merged.Single(t => t.Language == "fr").Status);
    }

    [Fact]
    public void ValueIn_UsesTheTranslation_AndFallsBackToItalian()
    {
        AccessFieldTranslation[] translations = [new("en", "Home", AccessFieldTranslationStatus.Written)];

        Assert.Equal("Home", PropertyAccessFieldRules.ValueIn("Casa", translations, "en-GB"));
        Assert.Equal("Casa", PropertyAccessFieldRules.ValueIn("Casa", translations, "de"));
        Assert.Equal("Casa", PropertyAccessFieldRules.ValueIn("Casa", translations, "it"));
    }
}
