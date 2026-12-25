using System.Text;
using Casazen.Infrastructure.Http;
using Xunit;

namespace Casazen.Tests.Unit.Platform.Infrastructure.Http;

public class WebhookSignatureTests
{
    // The example of the specification of «Standard Webhooks».
    private const string Secret = "whsec_MfKQ9r8GKYqrTwjUPD8ILPZIo2LaLaSw";
    private const string Id = "msg_p5jXN8AQM9LWM0D4loKWxJek";
    private const long Timestamp = 1614265330;
    private const string Signature = "v1,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=";

    private static readonly byte[] Body = "{\"test\": 2432232314}"u8.ToArray();

    [Fact]
    public void Sign_ExampleOfTheSpecification_GivesTheSameSignature() => Assert.Equal(Signature, WebhookSignature.Sign(Secret, Id, Timestamp, Body));

    [Theory]
    [InlineData(0, true)]
    [InlineData(300, true)]
    [InlineData(-300, true)]
    [InlineData(301, false)]
    [InlineData(-301, false)]
    public void IsValid_Hour_CountsWithinFiveMinutes(int later, bool expected) =>
        Assert.Equal(expected, WebhookSignature.IsValid(Secret, Body, Id, $"{Timestamp}", Signature, Timestamp + later));

    [Fact]
    public void IsValid_AnyPartChanged_IsFalse()
    {
        Assert.False(WebhookSignature.IsValid(Secret, "{\"test\": 2432232315}"u8, Id, $"{Timestamp}", Signature, Timestamp));
        Assert.False(WebhookSignature.IsValid(Secret, Body, "msg_other", $"{Timestamp}", Signature, Timestamp));
        Assert.False(WebhookSignature.IsValid(Secret, Body, Id, $"{Timestamp + 1}", Signature, Timestamp));
        Assert.False(WebhookSignature.IsValid(WebhookSignature.NewSecret(), Body, Id, $"{Timestamp}", Signature, Timestamp));
    }

    [Theory]
    [InlineData(null, "1614265330", Signature)]
    [InlineData("", "1614265330", Signature)]
    [InlineData(Id, null, Signature)]
    [InlineData(Id, "domani", Signature)]
    [InlineData(Id, "-1614265330", Signature)]
    [InlineData(Id, "1614265330", null)]
    [InlineData(Id, "1614265330", "")]
    [InlineData(Id, "1614265330", "v1,")]
    [InlineData(Id, "1614265330", "v1,non-base64")]
    [InlineData(Id, "1614265330", "v2,g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=")]
    [InlineData(Id, "1614265330", "g0hM9SsE+OTPJTGt/tmIKtSyZlE3uFJELVlNIOLJ1OE=")]
    public void IsValid_MissingOrMalformedHeader_IsFalse(string? id, string? timestamp, string? signature) =>
        Assert.False(WebhookSignature.IsValid(Secret, Body, id, timestamp, signature, Timestamp));

    [Fact]
    public void IsValid_OneOfSeveralSignatures_IsEnough() =>
        Assert.True(WebhookSignature.IsValid(Secret, Body, Id, $"{Timestamp}", $"v1,{Convert.ToBase64String(new byte[32])} {Signature}", Timestamp));

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("whsec_")]
    [InlineData("whsec_@@@")]
    public void IsValid_NoUsableSecret_IsFalse(string? secret) => Assert.False(WebhookSignature.IsValid(secret, Body, Id, $"{Timestamp}", Signature, Timestamp));

    [Fact]
    public void NewSecret_EveryTime_IsAnother256BitKeyThatSigns()
    {
        var secret = WebhookSignature.NewSecret();

        Assert.StartsWith(WebhookSignature.SecretPrefix, secret, StringComparison.Ordinal);
        Assert.Equal(32, Convert.FromBase64String(secret[WebhookSignature.SecretPrefix.Length..]).Length);
        Assert.NotEqual(secret, WebhookSignature.NewSecret());
        var body = Encoding.UTF8.GetBytes("Città");
        Assert.True(WebhookSignature.IsValid(secret, body, "a", "100", WebhookSignature.Sign(secret, "a", 100, body), 100));
    }
}
