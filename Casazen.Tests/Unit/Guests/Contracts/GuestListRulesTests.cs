using Casazen.Core.Guests.Contracts;
using Xunit;

namespace Casazen.Tests.Unit.Guests.Contracts;

public class GuestListRulesTests
{
    [Theory]
    [InlineData(true, false, false, false, GuestMarketingConsentState.Granted, "email")]
    [InlineData(false, true, true, true, GuestMarketingConsentState.Granted, "email,whatsapp")]
    [InlineData(false, false, true, false, GuestMarketingConsentState.Granted, "whatsapp")]
    [InlineData(false, false, false, true, GuestMarketingConsentState.Refused, "")]
    [InlineData(false, false, false, false, GuestMarketingConsentState.ToAsk, "")]
    public void ConsentOf_GuestAndProfileFlags_GiveTheStateAndTheChannels(
        bool guest, bool email, bool whatsApp, bool asked, GuestMarketingConsentState expected, string channels)
    {
        var (state, granted) = GuestListRules.ConsentOf(guest, email, whatsApp, asked);

        Assert.Equal(expected, state);
        Assert.Equal(channels, string.Join(',', granted));
    }

    [Theory]
    [InlineData(" de ", "DE")]
    [InlineData("", null)]
    [InlineData(null, null)]
    public void NormalizeCountry_TrimsAndUppercases(string? input, string? expected) =>
        Assert.Equal(expected, GuestListRules.NormalizeCountry(input));

    [Theory]
    [InlineData(" EN ", "en")]
    [InlineData("  ", null)]
    public void NormalizeLanguage_TrimsAndLowercases(string? input, string? expected) =>
        Assert.Equal(expected, GuestListRules.NormalizeLanguage(input));

    [Fact]
    public void ArrivingSoonEnd_IsSevenDaysAfterToday()
    {
        var today = new DateTime(2026, 12, 19, 0, 0, 0, DateTimeKind.Utc);

        Assert.Equal(new DateTime(2026, 12, 26, 0, 0, 0, DateTimeKind.Utc), GuestListRules.ArrivingSoonEnd(today));
    }
}
