using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Infrastructure.Octorate;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Casazen.Tests.Unit.Octorate;

public class OctorateWebhookSignatureTests
{
    private const string PlainKey = "casazen-test-webhook-key-0001";

    private const string Content = """{"accommodation":{"id":"970168"},"id":130876515,"status":"CONFIRMED"}""";

    // Computed apart from .NET (Python hmac, SHA-1) so the check is not proven only against itself.
    private const string ContentSignedWithPlainKey = "6afc71fdb540b6b017f0059bbd1c0ea20d290566";

    // Built at run time: a literal "whsec_" value in the repository would look like a leaked secret to a scanner.
    private static readonly byte[] PrefixedKeyBytes = Encoding.UTF8.GetBytes("casazen-unit-test-hmac-key-bytes");
    private static readonly string PrefixedKey = "whsec_" + Convert.ToBase64String(PrefixedKeyBytes);

    [Fact]
    public void CheckSignature_SignedWithTheKey_IsValid_InLowerOrUpperCaseHex()
    {
        var verifier = Verifier(PlainKey);

        var lower = verifier.CheckSignature(Delivery(Content, ContentSignedWithPlainKey), "application/json");
        var upper = verifier.CheckSignature(Delivery(Content, ContentSignedWithPlainKey.ToUpperInvariant()), "application/json");

        Assert.Equal(new OctorateWebhookSignatureCheck(OctorateWebhookSignature.Valid, "sha1/key"), lower);
        Assert.Equal(OctorateWebhookSignature.Valid, upper.Outcome);
    }

    [Theory]
    [InlineData("key")]
    [InlineData("key-without-prefix")]
    [InlineData("key-base64")]
    public void CheckSignature_PrefixedKey_EachReadingOfTheKeyIsTried_AndTheOneThatMatchedIsNamed(string form)
    {
        var key = form switch
        {
            "key" => Encoding.UTF8.GetBytes(PrefixedKey),
            "key-without-prefix" => Encoding.UTF8.GetBytes(PrefixedKey["whsec_".Length..]),
            _ => PrefixedKeyBytes,
        };

        var check = Verifier(PrefixedKey).CheckSignature(Delivery(Content, Hex(HMACSHA1.HashData(key, Encoding.UTF8.GetBytes(Content)))), null);

        Assert.Equal(new OctorateWebhookSignatureCheck(OctorateWebhookSignature.Valid, $"sha1/{form}"), check);
    }

    [Fact]
    public void CheckSignature_Sha256Signature_IsValid()
    {
        var signature = Hex(HMACSHA256.HashData(Encoding.UTF8.GetBytes(PlainKey), Encoding.UTF8.GetBytes(Content)));

        var check = Verifier(PlainKey).CheckSignature(Delivery(Content, signature), "application/json");

        Assert.Equal(new OctorateWebhookSignatureCheck(OctorateWebhookSignature.Valid, "sha256/key"), check);
    }

    [Theory]
    [InlineData("""{"accommodation":{"id":"970169"},"id":130876515,"status":"CONFIRMED"}""", ContentSignedWithPlainKey)]
    [InlineData(Content, "6afc71fdb540b6b017f0059bbd1c0ea20d290567")]
    [InlineData(Content, "6afc71fdb540b6b017f0059bbd1c0ea20d2905")]
    [InlineData(Content, "zzfc71fdb540b6b017f0059bbd1c0ea20d290566")]
    [InlineData(Content, "6afc71fdb540b6b017f0059bbd1c0ea20d29056")]
    public void CheckSignature_ChangedContentOrSignature_IsInvalid(string content, string signature)
    {
        var check = Verifier(PlainKey).CheckSignature(Delivery(content, signature), "application/json");

        Assert.Equal(new OctorateWebhookSignatureCheck(OctorateWebhookSignature.Invalid), check);
    }

    [Fact]
    public void CheckSignature_SignatureWithoutContent_IsInvalid()
    {
        var body = $$"""{"hmac":"{{ContentSignedWithPlainKey}}","type":"RESERVATION_CREATED"}""";

        Assert.Equal(OctorateWebhookSignature.Invalid, Verifier(PlainKey).CheckSignature(body, "application/json").Outcome);
    }

    [Theory]
    [InlineData("""{"ping":"hello"}""", "application/json")]
    [InlineData("""{"content":"{}","hmac":""}""", "application/json")]
    [InlineData("""{"content":"{}","hmac":42}""", "application/json")]
    [InlineData("not json", "application/json")]
    [InlineData("[1,2]", "application/json")]
    [InlineData("", "application/json")]
    [InlineData("content=%7B%7D&hmac=6afc71fdb540b6b017f0059bbd1c0ea20d290566", "application/x-www-form-urlencoded")]
    public void CheckSignature_NoSignatureInTheBody_IsMissing(string body, string contentType)
    {
        Assert.Equal(OctorateWebhookSignature.Missing, Verifier(PlainKey).CheckSignature(body, contentType).Outcome);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("whsec_YOUR_SECRET")]
    [InlineData("short-key")]
    public void CheckSignature_NoUsableKey_IsNoKey_AndNothingIsCompared(string? key)
    {
        var verifier = Verifier(key);

        Assert.False(verifier.HasHmacKey);
        Assert.Equal(OctorateWebhookSignature.NoKey, verifier.CheckSignature(Delivery(Content, ContentSignedWithPlainKey), null).Outcome);
    }

    private static OctorateWebhookVerifier Verifier(string? hmacKey) =>
        new(new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?> { [OctorateWebhookVerifier.HmacKeyKey] = hmacKey })
            .Build());

    private static string Delivery(string content, string signature) =>
        $$"""
        {
          "content": {{JsonSerializer.Serialize(content)}},
          "id": "d0c1",
          "reference": "130876515",
          "retry": 0,
          "subscription": "s1",
          "type": "RESERVATION_CREATED",
          "hmac": "{{signature}}"
        }
        """;

    private static string Hex(byte[] bytes) => Convert.ToHexString(bytes).ToLowerInvariant();
}
