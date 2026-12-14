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

        Assert.Equal(OctorateWebhookSignature.Valid, verifier.CheckSignature(Delivery(Content, ContentSignedWithPlainKey), "application/json"));
        Assert.Equal(
            OctorateWebhookSignature.Valid,
            verifier.CheckSignature(Delivery(Content, ContentSignedWithPlainKey.ToUpperInvariant()), "application/json"));
    }

    [Fact]
    public void CheckSignature_PrefixedKey_IsUsedWhole()
    {
        var signature = Hex(HMACSHA1.HashData(Encoding.UTF8.GetBytes(PrefixedKey), Encoding.UTF8.GetBytes(Content)));

        Assert.Equal(OctorateWebhookSignature.Valid, Verifier(PrefixedKey).CheckSignature(Delivery(Content, signature), null));
    }

    [Theory]
    [InlineData("key-without-prefix")]
    [InlineData("key-base64")]
    [InlineData("sha256")]
    public void CheckSignature_AnyOtherReadingOfTheKeyOrAlgorithm_IsInvalid(string form)
    {
        var content = Encoding.UTF8.GetBytes(Content);
        var signature = form switch
        {
            "key-without-prefix" => HMACSHA1.HashData(Encoding.UTF8.GetBytes(PrefixedKey["whsec_".Length..]), content),
            "key-base64" => HMACSHA1.HashData(PrefixedKeyBytes, content),
            _ => HMACSHA256.HashData(Encoding.UTF8.GetBytes(PrefixedKey), content),
        };

        Assert.Equal(OctorateWebhookSignature.Invalid, Verifier(PrefixedKey).CheckSignature(Delivery(Content, Hex(signature)), null));
    }

    [Theory]
    [InlineData("""{"accommodation":{"id":"970169"},"id":130876515,"status":"CONFIRMED"}""", ContentSignedWithPlainKey)]
    [InlineData(Content, "6afc71fdb540b6b017f0059bbd1c0ea20d290567")]
    [InlineData(Content, "6afc71fdb540b6b017f0059bbd1c0ea20d2905")]
    [InlineData(Content, "zzfc71fdb540b6b017f0059bbd1c0ea20d290566")]
    [InlineData(Content, "6afc71fdb540b6b017f0059bbd1c0ea20d29056")]
    public void CheckSignature_ChangedContentOrSignature_IsInvalid(string content, string signature)
    {
        Assert.Equal(OctorateWebhookSignature.Invalid, Verifier(PlainKey).CheckSignature(Delivery(content, signature), "application/json"));
    }

    [Fact]
    public void CheckSignature_SignatureWithoutContent_IsInvalid()
    {
        var body = $$"""{"hmac":"{{ContentSignedWithPlainKey}}","type":"RESERVATION_CREATED"}""";

        Assert.Equal(OctorateWebhookSignature.Invalid, Verifier(PlainKey).CheckSignature(body, "application/json"));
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
        Assert.Equal(OctorateWebhookSignature.Missing, Verifier(PlainKey).CheckSignature(body, contentType));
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
        Assert.Equal(OctorateWebhookSignature.NoKey, verifier.CheckSignature(Delivery(Content, ContentSignedWithPlainKey), null));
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
