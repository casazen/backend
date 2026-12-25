using System.Collections;
using System.Globalization;
using System.Reflection;
using System.Resources;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Agents;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Portals;
using Casazen.Web.Resources;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Portals;

public partial class PortalTextTests
{
    private static readonly Dictionary<string, string> Italian = Read(PortalTexts.Resources, CultureInfo.InvariantCulture);

    private static readonly Dictionary<string, string> English = Read(PortalTexts.Resources, CultureInfo.GetCultureInfo("en"));

    [Fact]
    public void Texts_AreTheSameInBothLanguages()
    {
        Assert.Equal(Italian.Keys.Order(), English.Keys.Order());
        // The English sentence uses the names the facts have in English.
        Assert.All(Italian, text => Assert.Equal(Facts(text.Value), Facts(English[text.Key]).Select(fact => fact.EndsWith("En", StringComparison.Ordinal) ? fact[..^2] : fact)));
        Assert.All(Italian.Values.Concat(English.Values), text => Assert.False(string.IsNullOrWhiteSpace(text)));
    }

    [Fact]
    public void Reasons_AllHaveASentenceThatNeedsNoFact()
    {
        var codes = typeof(PortalReasons).GetFields(BindingFlags.Public | BindingFlags.Static).Where(field => field.IsLiteral).Select(field => (string)field.GetRawConstantValue()!).ToList();

        Assert.NotEmpty(codes);
        Assert.All(codes, code =>
        {
            var key = $"AgentReason{AgentTextKeys.Pascal(code)}";
            var variants = new[] { key, $"{key}Short", $"{key}Bare" }.Where(Italian.ContainsKey).ToList();
            Assert.True(variants.Exists(variant => Facts(Italian[variant]).Count == 0), $"{code} has no text without facts");
        });
    }

    [Fact]
    public void Errors_HaveTheirMessageInBothLanguages()
    {
        var shared = new ResourceManager(typeof(SharedResources));
        var keys = typeof(PortalReasons).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field.IsLiteral)
            .Select(field => ((DomainConflictException)PortalErrors.Stopped((string)field.GetRawConstantValue()!)).MessageKey!)
            .Distinct();

        Assert.All(keys, key =>
        {
            Assert.False(string.IsNullOrWhiteSpace(shared.GetString(key, CultureInfo.InvariantCulture)), key);
            Assert.NotEqual(shared.GetString(key, CultureInfo.InvariantCulture), shared.GetString(key, CultureInfo.GetCultureInfo("en")));
        });
    }

    // The people who said yes agreed to these words, and the register names them by version: a row here is only added. New words are a new version, that asks everybody again.
    [Theory]
    [InlineData("spid-2026-12-24", "6a27965579a2bd55")]
    [InlineData("codes-2026-12-24", "23116aa0fbed350c")]
    public void Consent_OnceShown_KeepsItsWords(string version, string words)
    {
        var key = PortalConsent.Texts[version];

        Assert.Equal(words, Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes($"{version}\n{Italian[key]}\n{English[key]}")))[..16]);
    }

    [Fact]
    public void Consent_HasTheWordsOfEveryVersion()
    {
        var kept = typeof(PortalTextTests).GetMethod(nameof(Consent_OnceShown_KeepsItsWords))!.GetCustomAttributes<InlineDataAttribute>().Select(row => (string)row.GetData(null!).Single()[0]);

        Assert.Equal(PortalConsent.Texts.Keys.Order(StringComparer.Ordinal), kept.Order(StringComparer.Ordinal));
        Assert.All(Enum.GetValues<PortalAccessKind>().Select(PortalConsent.VersionFor).OfType<string>(), version => Assert.Contains(version, PortalConsent.Texts.Keys));
    }

    private static List<string> Facts(string text) => [.. Fact().Matches(text).Select(match => match.Groups[1].Value).Order(StringComparer.Ordinal)];

    private static Dictionary<string, string> Read(ResourceManager resources, CultureInfo culture) =>
        resources.GetResourceSet(culture, createIfNotExists: true, tryParents: false)!.Cast<DictionaryEntry>().ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!);

    [GeneratedRegex(@"\{([A-Za-z]+)\}")]
    private static partial Regex Fact();
}
