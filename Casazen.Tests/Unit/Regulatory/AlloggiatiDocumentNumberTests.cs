using Casazen.Core.Entities;
using Casazen.Core.Regulatory;
using Xunit;

namespace Casazen.Tests.Unit.Regulatory;

public class AlloggiatiDocumentNumberTests
{
    private const string Italy = AlloggiatiRecordRules.ItalyStateCode;
    private const string France = "100000217";

    [Theory]
    [InlineData("CA12345AB", GuestDocumentType.IdentityCard)]
    [InlineData("AU1234567", GuestDocumentType.IdentityCard)]
    [InlineData("YA1234567", GuestDocumentType.Passport)]
    public void IsValidDocumentNumber_AnItalianDocument_HasTheFormatOfItsKind(string number, GuestDocumentType kind)
    {
        Assert.True(AlloggiatiRecordRules.IsValidDocumentNumber(number, kind, Italy));
    }

    [Theory]
    [InlineData("CA12345ABPINO", GuestDocumentType.IdentityCard)]
    [InlineData("CA12345AB", GuestDocumentType.Passport)]
    [InlineData("AB123CD", GuestDocumentType.IdentityCard)]
    [InlineData("12345678", GuestDocumentType.IdentityCard)]
    [InlineData("ABCDEFG", GuestDocumentType.Passport)]
    public void IsValidDocumentNumber_AnItalianDocumentWrongForItsKind_IsRefused(string number, GuestDocumentType kind)
    {
        Assert.False(AlloggiatiRecordRules.IsValidDocumentNumber(number, kind, Italy));
    }

    [Theory]
    [InlineData("X9Y8Z7W6V5")]
    [InlineData("1234ABCD")]
    public void IsValidDocumentNumber_AForeignDocument_HasTheCommonShapeOnly(string number)
    {
        Assert.True(AlloggiatiRecordRules.IsValidDocumentNumber(number, GuestDocumentType.Passport, France));
    }

    [Theory]
    [InlineData("ABC")]
    [InlineData("ABCDEF")]
    [InlineData("AB-1234")]
    public void IsValidDocumentNumber_AForeignDocumentWithoutDigitOrTooShort_IsRefused(string number)
    {
        Assert.False(AlloggiatiRecordRules.IsValidDocumentNumber(number, GuestDocumentType.Passport, France));
    }

    [Fact]
    public void IsValidDocumentNumber_NoCitizenshipKnown_UsesTheCommonShape()
    {
        Assert.True(AlloggiatiRecordRules.IsValidDocumentNumber("AB123CD1", GuestDocumentType.IdentityCard, null));
    }
}
