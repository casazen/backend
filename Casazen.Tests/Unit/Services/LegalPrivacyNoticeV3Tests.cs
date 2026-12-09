using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Models;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Casazen.Tests.Unit.Services;

// The 2026-12-v3 draft adds the Facebook and Instagram connection. It ships inactive: activating a privacy version asks every host to
// accept it again, so only the configuration may do it, after a lawyer's review.
public class LegalPrivacyNoticeV3Tests
{
    private const string V3 = "2026-12-v3";

    [Theory]
    [InlineData("it", "Scollega Meta")]
    [InlineData("en", "Disconnect Meta")]
    public void V3_DescribesTheMetaConnection_TokenRetentionAndDeletion(string language, string disconnect)
    {
        var raw = ReadRaw(V3, language);

        Assert.Matches(@"<p><strong>3\.10</strong>", raw);
        Assert.Matches(@"<p><strong>6\.6</strong> <em>Meta\.</em>", raw);
        Assert.Matches(@"<p><strong>8\.7</strong>", raw);
        Assert.Contains(disconnect, raw);
        Assert.Contains("{{Site.BaseUrl}}/legale/dati-meta", raw);
        Assert.Contains("Instagram", raw);
        Assert.DoesNotContain("Instagram", ReadRaw("2026-10-v2", language));
    }

    [Fact]
    public void V3_ItalianAndEnglish_HaveTheSameSectionsLinksAndTokens()
    {
        var italian = ReadRaw(V3, "it");
        var english = ReadRaw(V3, "en");

        Assert.Equal(ParagraphNumbers(italian), ParagraphNumbers(english));
        Assert.Equal(Regex.Matches(italian, "<tr>").Count, Regex.Matches(english, "<tr>").Count);
        Assert.Equal(Links(italian), Links(english));
        Assert.Equal(
            LegalDocumentTemplate.TokensIn(italian).Order().ToArray(),
            LegalDocumentTemplate.TokensIn(english).Order().ToArray());
        Assert.Equal(ParagraphNumbers(italian).Count, ParagraphNumbers(italian).Distinct().Count());
    }

    [Fact]
    public void V3_IsPublishableWhenConfigured_ButAppSettingsDoNotActivateIt()
    {
        var settings = LegalTextFixtures.CompleteConfiguration();
        settings["Legal:Documents:Privacy:Version"] = V3;
        var service = new LegalDocumentService(
            new ConfigurationBuilder().AddInMemoryCollection(settings).Build(),
            NullLogger<LegalDocumentService>.Instance);

        Assert.True(service.GetPublication(LegalDocumentKind.Privacy).IsPublished);
        foreach (var language in new[] { "it", "en" })
        {
            var html = service.GetText(LegalDocumentKind.Privacy, language)!.Html;
            Assert.Contains("Meta Platforms Ireland Limited", html);
            Assert.DoesNotContain("{{", html);
            Assert.DoesNotContain("<!--", html);
        }

        using var appSettings = JsonDocument.Parse(File.ReadAllText(Path.Combine(LegalTextFixtures.RepositoryRoot(), "Casazen.Web", "appsettings.json")));
        Assert.NotEqual(V3, appSettings.RootElement.GetProperty("Legal").GetProperty("Documents").GetProperty("Privacy").GetProperty("Version").GetString());
    }

    private static string ReadRaw(string version, string language) =>
        File.ReadAllText(Path.Combine(LegalTextFixtures.ShippedRoot(), "privacy", $"{version}.{language}.html"));

    private static List<string> ParagraphNumbers(string raw) =>
        Regex.Matches(raw, @"<p><strong>(?<n>\d+(?:\.\d+)*)</strong>").Select(m => m.Groups["n"].Value).ToList();

    private static List<string> Links(string raw) =>
        Regex.Matches(raw, @"href=""(?<h>[^""]+)""").Select(m => m.Groups["h"].Value).ToList();
}
