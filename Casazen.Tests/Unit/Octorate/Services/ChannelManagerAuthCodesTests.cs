using Casazen.Core.Entities;
using Casazen.Core.Octorate.Services;
using Casazen.Core.Services;
using Casazen.Infrastructure.Octorate;
using Xunit;

namespace Casazen.Tests.Unit.Octorate.Services;

public class ChannelManagerAuthCodesTests
{
    [Theory]
    [InlineData("octorate_auth_failed", "cm_auth_failed")]
    [InlineData("cm_auth_failed", "cm_auth_failed")]
    [InlineData("octorate_unavailable", "octorate_unavailable")]
    [InlineData(null, null)]
    public void Normalize_ReadsTheCodeThatNamedTheProvider_AsTheRefusal(string? stored, string? expected) =>
        Assert.Equal(expected, ChannelManagerAuthCodes.Normalize(stored));

    [Fact]
    public void RefusedCode_NeverNamesTheProvider() =>
        Assert.DoesNotContain("octorate", ChannelManagerAuthCodes.Refused, StringComparison.OrdinalIgnoreCase);

    [Theory]
    [InlineData("octorate_auth_failed")]
    [InlineData("cm_auth_failed")]
    public void ListingChannelErrors_AnswerBothCodesWithTheRefusal(string stored)
    {
        Assert.Equal("cm_auth_failed", ListingChannelErrors.CodeOfOctorateError(stored));
        Assert.Equal("OctorateAuthFailed", ListingChannelErrors.MessageKey(stored));
        Assert.NotNull(ListingChannelErrors.ItalianMessage(stored));
        Assert.DoesNotContain("octorate", ListingChannelErrors.ItalianMessage(stored)!, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("octorate_auth_failed")]
    [InlineData("cm_auth_failed")]
    public void HostReason_OfBothCodes_IsAccessRefused(string stored) =>
        Assert.Equal("AccessRefused", OctoratePreparationService.HostReason(OctoratePreparationStatus.NeedsReview, stored));
}
