using Casazen.Core.Authorization;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Xunit;

namespace Casazen.Tests.Unit.Authorization;

public class LinkTokenTests
{
    [Fact]
    public void Existing_links_remain_valid_after_extracting_the_shared_format()
    {
        const string stored = "ba7816bf8f01cfea414140de5dae2223b00361a396177a9cb410ff61f20015ad";
        Assert.True(CheckoutOutcomes.TokenMatches(stored, " abc "));
        Assert.True(GuestCancellationTokens.TokenMatches(stored, " abc "));
        Assert.True(OnSiteRequests.EmailVerificationTokenMatches(stored, " abc "));
        Assert.True(ShowcaseBookingTokens.Matches(stored, " abc "));
        Assert.False(LinkToken.Matches(stored, " abc ", maxLength: 3));
        Assert.False(LinkToken.Matches(stored, "ABC"));
    }

    [Fact]
    public void Generated_values_are_url_safe_and_store_only_a_lowercase_digest()
    {
        var token = LinkToken.New();
        Assert.Matches("^[a-zA-Z0-9_-]{43}$", token);
        Assert.Matches("^[a-f0-9]{64}$", LinkToken.Hash(token));
    }
}
