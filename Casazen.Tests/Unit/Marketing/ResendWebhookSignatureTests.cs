using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Casazen.Infrastructure.External;
using Xunit;

namespace Casazen.Tests.Unit.Marketing;

public class ResendWebhookSignatureTests
{
    // The example of the Svix manual-verification documentation, which Resend uses to sign its webhooks.
    private const string SvixSecret = "whsec_plJ3nmyCDGBKInavdOK15jsl";
    private const string SvixId = "msg_loFOjxBNrRLzqYUf";
    private const long SvixTimestamp = 1731705121;
    private const string SvixPayload = """{"event_type":"ping","data":{"success":true}}""";
    private const string SvixSignature = "v1,rAvfW3dJ/X/qxhsaXPOyyCGmRKsaKWcsNccKXlIktD0=";

    private static readonly string Timestamp = SvixTimestamp.ToString(CultureInfo.InvariantCulture);

    [Fact]
    public void IsValid_SvixDocumentedVector_IsAccepted()
    {
        Assert.True(ResendWebhookSignature.IsValid(SvixSecret, SvixPayload, SvixId, Timestamp, SvixSignature, SvixTimestamp));
    }

    [Fact]
    public void IsValid_BareBase64Secret_IsAccepted()
    {
        Assert.True(ResendWebhookSignature.IsValid("plJ3nmyCDGBKInavdOK15jsl", SvixPayload, SvixId, Timestamp, SvixSignature, SvixTimestamp));
        Assert.True(ResendWebhookSignature.IsValid("  " + SvixSecret + " ", SvixPayload, SvixId, Timestamp, SvixSignature, SvixTimestamp));
    }

    [Theory]
    [InlineData(SvixTimestamp + 301)]
    [InlineData(SvixTimestamp - 301)]
    public void IsValid_TimestampOutsideFiveMinutes_IsRefused(long now)
    {
        Assert.False(ResendWebhookSignature.IsValid(SvixSecret, SvixPayload, SvixId, Timestamp, SvixSignature, now));
    }

    [Fact]
    public void IsValid_TamperedPayloadAnotherKeyOrMissingId_AreRefused()
    {
        var anotherKey = "whsec_" + Convert.ToBase64String(RandomNumberGenerator.GetBytes(24));

        Assert.False(ResendWebhookSignature.IsValid(SvixSecret, SvixPayload.Replace("true", "false"), SvixId, Timestamp, SvixSignature, SvixTimestamp));
        Assert.False(ResendWebhookSignature.IsValid(anotherKey, SvixPayload, SvixId, Timestamp, SvixSignature, SvixTimestamp));
        Assert.False(ResendWebhookSignature.IsValid(SvixSecret, SvixPayload, "", Timestamp, SvixSignature, SvixTimestamp));
        Assert.False(ResendWebhookSignature.IsValid(SvixSecret, SvixPayload, SvixId, "not-a-number", SvixSignature, SvixTimestamp));
        Assert.False(ResendWebhookSignature.IsValid(SvixSecret, SvixPayload, SvixId, Timestamp, "", SvixTimestamp));
    }

    [Fact]
    public void IsValid_OneGoodSignatureAmongSeveral_IsAccepted()
    {
        var bad = "v1," + Convert.ToBase64String(new byte[32]);

        Assert.True(ResendWebhookSignature.IsValid(SvixSecret, SvixPayload, SvixId, Timestamp, $"{bad} v2,abc {SvixSignature}", SvixTimestamp));
        Assert.False(ResendWebhookSignature.IsValid(SvixSecret, SvixPayload, SvixId, Timestamp, $"{bad} {SvixSignature[3..]}", SvixTimestamp));
    }

    [Theory]
    [InlineData("whsec-plJ3nmyCDGBKInavdOK15jsl")]
    [InlineData("whsec_not base64!")]
    [InlineData("whsec_")]
    [InlineData("")]
    [InlineData(null)]
    public void IsValid_SecretThatIsNotAResendKey_IsRefusedWithoutThrowing(string? secret)
    {
        Assert.False(ResendWebhookSignature.IsValid(secret, SvixPayload, SvixId, Timestamp, SvixSignature, SvixTimestamp));
    }

    [Fact]
    public void IsValid_SignatureMadeTheWaySvixDoes_IsAccepted()
    {
        var key = RandomNumberGenerator.GetBytes(32);
        var signature = Convert.ToBase64String(HMACSHA256.HashData(key, Encoding.UTF8.GetBytes($"msg_1.{Timestamp}.{{}}")));

        Assert.True(ResendWebhookSignature.IsValid("whsec_" + Convert.ToBase64String(key), "{}", "msg_1", Timestamp, "v1," + signature, SvixTimestamp));
    }

    [Theory]
    [InlineData(SvixSecret, true)]
    [InlineData(" whsec_plJ3nmyCDGBKInavdOK15jsl ", true)]
    [InlineData("plJ3nmyCDGBKInavdOK15jsl", true)]
    [InlineData("whsec-plJ3nmyCDGBKInavdOK15jsl", false)]
    [InlineData("whsec_YOUR_RESEND_MARKETING_WEBHOOK_SECRET", false)]
    [InlineData("whsec_", false)]
    [InlineData(null, false)]
    public void HasUsableKey_MatchesWhatIsValidCanVerifyWith(string? secret, bool expected)
    {
        Assert.Equal(expected, ResendWebhookSignature.HasUsableKey(secret));
    }
}
