using Casazen.Core.Entities.Enums;
using Casazen.Core.Suppliers;
using Xunit;

namespace Casazen.Tests.Unit.Suppliers;

public class SupplierInboxQueryTests
{
    [Theory]
    [InlineData("da-rispondere", SupplierInboxTab.ToAnswer)]
    [InlineData("Da-Rispondere", SupplierInboxTab.ToAnswer)]
    [InlineData("da_rispondere", SupplierInboxTab.ToAnswer)]
    [InlineData(" in-attesa ", SupplierInboxTab.AwaitingCustomer)]
    [InlineData("IN_ATTESA", SupplierInboxTab.AwaitingCustomer)]
    [InlineData("nuove", SupplierInboxTab.New)]
    public void Tabs_TryParse_TheNewValuesAndTheOldOnes(string value, SupplierInboxTab expected)
    {
        Assert.True(SupplierInboxTabs.TryParse(value, out var tab));
        Assert.Equal(expected, tab);
    }

    [Theory]
    [InlineData("rispondere")]
    [InlineData("attesa")]
    [InlineData("da-rispondere,in-attesa")]
    [InlineData("6")]
    public void Tabs_TryParse_AnythingElse_IsRefused(string value)
    {
        Assert.False(SupplierInboxTabs.TryParse(value, out _));
    }

    [Theory]
    [InlineData("tutte", SupplierInboxDispute.All)]
    [InlineData(" Da-Rispondere ", SupplierInboxDispute.ToAnswer)]
    [InlineData("in-valutazione", SupplierInboxDispute.InReview)]
    [InlineData("chiuse", SupplierInboxDispute.Closed)]
    public void Disputes_TryParse_KnownValues(string value, SupplierInboxDispute expected)
    {
        Assert.True(SupplierInboxDisputes.TryParse(value, out var dispute));
        Assert.Equal(expected, dispute);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("1")]
    [InlineData("ToAnswer")]
    public void Disputes_TryParse_AnythingElse_IsRefused(string? value)
    {
        Assert.False(SupplierInboxDisputes.TryParse(value, out _));
    }

    [Fact]
    public void Tabs_ToAnswerAndAwaitingCustomer_SplitTheNewRequestsInTwo()
    {
        Assert.Equal(SupplierInboxTabs.StatusesOf(SupplierInboxTab.New), SupplierInboxTabs.StatusesOf(SupplierInboxTab.ToAnswer));
        Assert.Equal(SupplierInboxTabs.StatusesOf(SupplierInboxTab.New), SupplierInboxTabs.StatusesOf(SupplierInboxTab.AwaitingCustomer));
        Assert.Equal(SupplierInboxSort.Urgency, SupplierInboxTabs.SortOf(SupplierInboxTab.ToAnswer));
        Assert.Equal(SupplierInboxSort.Urgency, SupplierInboxTabs.SortOf(SupplierInboxTab.AwaitingCustomer));

        Assert.False(SupplierInboxTabs.AwaitingCustomerOf(SupplierInboxTab.ToAnswer));
        Assert.True(SupplierInboxTabs.AwaitingCustomerOf(SupplierInboxTab.AwaitingCustomer));
    }

    [Theory]
    [InlineData(SupplierInboxTab.New)]
    [InlineData(SupplierInboxTab.Scheduled)]
    [InlineData(SupplierInboxTab.ToCollect)]
    [InlineData(SupplierInboxTab.Archive)]
    public void Tabs_TheOtherTabs_DoNotLookAtWhatTheSupplierDid(SupplierInboxTab tab)
    {
        Assert.Null(SupplierInboxTabs.AwaitingCustomerOf(tab));
    }

    [Theory]
    [InlineData("casazen", ServiceRequestSource.Host)]
    [InlineData("CasaZen", ServiceRequestSource.Host)]
    [InlineData(" showcase ", ServiceRequestSource.Showcase)]
    [InlineData("SHOWCASE", ServiceRequestSource.Showcase)]
    public void Sources_TryParse_KnownValue_ReturnsTheOrigin(string value, ServiceRequestSource expected)
    {
        Assert.True(SupplierRequestSources.TryParse(value, out var source));
        Assert.Equal(expected, source);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("host")]
    [InlineData("Host")]
    [InlineData("0")]
    [InlineData("casazen,showcase")]
    public void Sources_TryParse_AnythingElse_IsRefused_TheEnumNamesAndNumbersIncluded(string? value)
    {
        Assert.False(SupplierRequestSources.TryParse(value, out _));
    }

    [Fact]
    public void Sources_TryParse_IsTheInverseOfOf()
    {
        foreach (var source in Enum.GetValues<ServiceRequestSource>())
        {
            Assert.True(SupplierRequestSources.TryParse(SupplierRequestSources.Of(source), out var parsed));
            Assert.Equal(source, parsed);
        }
    }

    [Theory]
    [InlineData(null, true, null)]
    [InlineData("", true, null)]
    [InlineData("   ", true, null)]
    [InlineData("ab", true, "ab")]
    [InlineData("  pulizia  ", true, "pulizia")]
    [InlineData("a", false, null)]
    [InlineData(" a ", false, null)]
    public void Search_TryNormalize_NothingIsNothing_AndAShortTextIsRefused(string? value, bool valid, string? expected)
    {
        Assert.Equal(valid, SupplierInboxSearch.TryNormalize(value, out var text));
        Assert.Equal(expected, text);
    }

    [Fact]
    public void Search_TryNormalize_TheLongestTextIsSixtyCharacters()
    {
        Assert.True(SupplierInboxSearch.TryNormalize(new string('a', 60), out var text));
        Assert.Equal(60, text!.Length);
        Assert.False(SupplierInboxSearch.TryNormalize(new string('a', 61), out _));
        Assert.Equal(2, SupplierInboxSearch.MinLength);
        Assert.Equal(60, SupplierInboxSearch.MaxLength);
    }

    [Fact]
    public void Search_TryNormalize_TheLengthIsOfTheTrimmedText()
    {
        Assert.True(SupplierInboxSearch.TryNormalize("  " + new string('a', 60) + "  ", out _));
        Assert.False(SupplierInboxSearch.TryNormalize("  a  ", out _));
    }

    [Theory]
    [InlineData("\0\0")]
    [InlineData("\0ab")]
    [InlineData("ab\0")]
    [InlineData("a\0b")]
    [InlineData("a\tb")]
    [InlineData("a\nb")]
    [InlineData("pu\u001Flizie")]
    [InlineData("pulizie\u007F")]
    public void Search_TryNormalize_AControlCharacter_IsRefused(string value)
    {
        Assert.False(SupplierInboxSearch.TryNormalize(value, out var text));
        Assert.Null(text);
    }

    [Theory]
    [InlineData("  pulizie\t\r\n ")]
    [InlineData("forlì")]
    [InlineData("caffè e c.")]
    [InlineData("a%b_c")]
    public void Search_TryNormalize_LettersAccentsAndPunctuation_AreFine(string value)
    {
        Assert.True(SupplierInboxSearch.TryNormalize(value, out var text));
        Assert.Equal(value.Trim(), text);
    }
}
