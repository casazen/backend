using System.Collections;
using System.Globalization;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Portals;
using Casazen.Infrastructure.Regulatory;
using Casazen.Tests.Unit.Services;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Regulatory;

public class IstatMonthTextsTests
{
    private static readonly DateOnly Today = new(2027, 1, 20);

    private static readonly CultureInfo Italian = ComplianceReviewTexts.CultureOf("it");

    private static readonly CultureInfo English = ComplianceReviewTexts.CultureOf("en");

    private static readonly IstatMonthPlan Plan = new(Guid.NewGuid(), "Casa TEST", new DateOnly(2026, 12, 1), IstatRoute.Person, IstatMonthCodes.NoRoute, new IstatMonthTotals(12, 10, 41), "seal")
    {
        DirectBlock = IstatBlockCodes.DirectNone,
        SiteBlock = IstatBlockCodes.SiteUnknown,
        StaysToComplete = 3,
    };

    public static TheoryData<string> Endings() =>
    [
        IstatMonthCodes.NoRoute, IstatMonthCodes.DataIncomplete, IstatMonthCodes.SentToCheck, IstatMonthCodes.Declined, IstatMonthCodes.SiteStopped, IstatMonthCodes.Changed, IstatMonthCodes.MonthOver, IstatMonthCodes.Left,
    ];

    [Fact]
    public void Resources_HaveTheSameKeysInBothLanguages()
    {
        static IEnumerable<string> Keys(CultureInfo culture) =>
            IstatMonthTexts.Resources.GetResourceSet(culture, true, false)!.Cast<DictionaryEntry>().Select(entry => (string)entry.Key).Order(StringComparer.Ordinal);

        Assert.Equal(Keys(CultureInfo.InvariantCulture), Keys(CultureInfo.GetCultureInfo("en")));
    }

    [Theory]
    [MemberData(nameof(Endings))]
    public void Of_EveryEndingIsSaidInBothLanguagesWithoutHoles(string code)
    {
        foreach (var plan in new[] { Plan, Plan with { RegionSite = "https://regione.example.com", DueAt = new DateTime(2027, 1, 24, 23, 0, 0, DateTimeKind.Utc) } })
        {
            var left = new IstatMonthLeft(plan, code, null);
            var (italian, english) = (IstatMonthTexts.Of(left, Today, Italian), IstatMonthTexts.Of(left, Today, English));

            Assert.NotEqual(italian, english);
            Assert.Contains("dicembre 2026", italian, StringComparison.Ordinal);
            Assert.All(new[] { italian, english }, text =>
            {
                Assert.EndsWith(".", text, StringComparison.Ordinal);
                Assert.DoesNotContain("{", text, StringComparison.Ordinal);
                Assert.InRange(text.Length, 1, TodoLimits.ReasonMaxLength);
                Assert.Equal(text, new AgentPromptShield().Protect(text));
            });
        }
    }

    [Fact]
    public void Of_EveryReasonFitsWithTheNumbers()
    {
        var pairs = from direct in IstatBlockCodes.All.Where(code => code.StartsWith("direct_", StringComparison.Ordinal))
                    from site in IstatBlockCodes.All.Where(code => code.StartsWith("site_", StringComparison.Ordinal))
                    from culture in new[] { Italian, English }
                    select (direct, site, culture);

        Assert.All(pairs, pair =>
        {
            var plan = Plan with { DirectBlock = pair.direct, SiteBlock = pair.site };
            var text = IstatMonthTexts.Of(new IstatMonthLeft(plan, IstatMonthCodes.NoRoute, null), Today, pair.culture);

            Assert.All(IstatMonthTexts.Why(plan, pair.culture), why => Assert.Contains(why, text, StringComparison.Ordinal));
            Assert.Contains("41", text, StringComparison.Ordinal);
        });
    }

    [Fact]
    public void Why_WhereCasaZenWorksOnNoSite_SaysOnlyWhyTheDirectLinkCannot()
    {
        var plan = Plan with { DirectBlock = IstatBlockCodes.DirectToVerify, SiteBlock = IstatBlockCodes.SiteOff };

        Assert.Equal(["Il collegamento diretto con la tua Regione è ancora da verificare."], IstatMonthTexts.Why(plan, Italian));
    }

    [Fact]
    public async Task Site_WithTheSitesOff_IsNotLookedFor()
    {
        var site = new IstatPortalSite(Mock.Of<IPortalCatalog>(MockBehavior.Strict), Mock.Of<IPortalWork>(MockBehavior.Strict), null!, new TestFeatureFlags());

        var check = await site.CheckAsync(new IstatSiteWork(Guid.NewGuid(), null, Guid.NewGuid(), Plan.Month, Plan.Totals), "03", CancellationToken.None);

        Assert.Equal(new IstatSiteCheck(IstatBlockCodes.SiteOff, null, null, null, false), check);
    }

    [Fact]
    public void Of_SaysWhatToDoAndWhere()
    {
        var plan = Plan with { RegionSite = "https://regione.example.com", DueAt = new DateTime(2027, 1, 24, 23, 0, 0, DateTimeKind.Utc) };

        var left = IstatMonthTexts.Of(new IstatMonthLeft(plan, IstatMonthCodes.NoRoute, null), Today, Italian);
        var toComplete = IstatMonthTexts.Of(new IstatMonthLeft(plan, IstatMonthCodes.DataIncomplete, null), Today, Italian);
        var stopped = IstatMonthTexts.Of(new IstatMonthLeft(plan, IstatMonthCodes.SiteStopped, "Il sito non risponde."), Today, Italian);

        Assert.Contains("https://regione.example.com", left, StringComparison.Ordinal);
        Assert.Contains("Scadenza: 25/01/2027.", left, StringComparison.Ordinal);
        Assert.Contains("Da completare: 3.", toComplete, StringComparison.Ordinal);
        // The numbers are not certain yet: they are not to be copied anywhere.
        Assert.DoesNotContain("41", toComplete, StringComparison.Ordinal);
        Assert.Contains("Il sito non risponde.", stopped, StringComparison.Ordinal);
    }

    [Fact]
    public void Of_WhatAlreadyLeftHasTheWordsOfItsProblem()
    {
        var problem = new ReviewProblem(ComplianceReviewCodes.IstatReceiptDiffers, Plan.PropertyId, Plan.Month, null, null, [], null, null, IstatDays: 31);

        var text = IstatMonthTexts.Of(new IstatMonthLeft(Plan with { Problem = problem }, IstatMonthCodes.SentToCheck, null), Today, Italian);

        Assert.Equal(ComplianceReviewTexts.Of(problem, Today, Italian), text);
    }
}
