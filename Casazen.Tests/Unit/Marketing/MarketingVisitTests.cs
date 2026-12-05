using System.Reflection;
using Casazen.Web.Controllers;
using Casazen.Web.Extensions;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.RateLimiting;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Casazen.Tests.Unit.Marketing;

public class MarketingVisitTests
{
    private const string DesktopChrome =
        "Mozilla/5.0 (Windows NT 10.0; Win64; x64) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/131.0.0.0 Safari/537.36";

    [Theory]
    [InlineData(DesktopChrome)]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 18_1 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/18.1 Mobile/15E148 Safari/604.1")]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 17_5 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Mobile/15E148 [LinkedInApp]/9.30.1")]
    [InlineData("Mozilla/5.0 (Linux; Android 14; Pixel 8 Build/AP2A; wv) AppleWebKit/537.36 (KHTML, like Gecko) Version/4.0 Chrome/131.0.0.0 Mobile Safari/537.36 Telegram-Android/11.4.2")]
    [InlineData("Mozilla/5.0 (Linux; Android 10; CUBOT X30) AppleWebKit/537.36 (KHTML, like Gecko) Chrome/120.0.0.0 Mobile Safari/537.36")]
    [InlineData("Mozilla/5.0 (iPhone; CPU iPhone OS 17_5 like Mac OS X) AppleWebKit/605.1.15 (KHTML, like Gecko) Mobile/15E148 [FBAN/FBIOS;FBAV/470.0.0;FBBV/1]")]
    [InlineData("Mozilla/5.0 (Macintosh; Intel Mac OS X 10_15_7) AppleWebKit/605.1.15 (KHTML, like Gecko) Version/16.1 Safari/605.1.15")]
    public void IsAutomatedUserAgent_APersonsBrowserOrInAppBrowser_IsNot(string userAgent)
    {
        Assert.False(AutomatedVisit.IsAutomatedUserAgent(userAgent));
    }

    [Theory]
    [InlineData("facebookexternalhit/1.1 (+http://www.facebook.com/externalhit_uatext.php)")]
    [InlineData("WhatsApp/2.23.20.0 A")]
    [InlineData("Slackbot-LinkExpanding 1.0 (+https://api.slack.com/robots)")]
    [InlineData("LinkedInBot/1.0 (compatible; Mozilla/5.0; Apache-HttpClient +http://www.linkedin.com)")]
    [InlineData("Twitterbot/1.0")]
    [InlineData("TelegramBot (like TwitterBot)")]
    [InlineData("Mozilla/5.0 (compatible; Googlebot/2.1; +http://www.google.com/bot.html)")]
    [InlineData("Mozilla/5.0 (Windows NT 6.1; WOW64) AppleWebKit/534+ (KHTML, like Gecko) BingPreview/1.0b")]
    [InlineData("Microsoft Office/16.0 (Windows NT 10.0; Microsoft Outlook 16.0.17928; Pro)")]
    [InlineData("Barracuda Sentinel (EE)")]
    [InlineData("python-requests/2.31.0")]
    [InlineData("curl/8.4.0")]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(null)]
    public void IsAutomatedUserAgent_APreviewAScannerOrAScript_Is(string? userAgent)
    {
        Assert.True(AutomatedVisit.IsAutomatedUserAgent(userAgent));
    }

    [Fact]
    public void IsAutomatedUserAgent_AHugeHeader_IsReadUpToTheLimitWithoutThrowing()
    {
        Assert.False(AutomatedVisit.IsAutomatedUserAgent(DesktopChrome + new string('a', 5000)));
        Assert.False(AutomatedVisit.IsAutomatedUserAgent(new string('a', AutomatedVisit.MaxReadLength) + "Googlebot"));
    }

    [Theory]
    [InlineData("Sec-Purpose", "prefetch")]
    [InlineData("Sec-Purpose", "prefetch;prerender")]
    [InlineData("Purpose", "prefetch")]
    [InlineData("X-Purpose", "preview")]
    [InlineData("X-Moz", "prefetch")]
    public void IsAutomated_ABrowserPrefetch_Is(string header, string value)
    {
        var context = new DefaultHttpContext();
        context.Request.Headers.UserAgent = DesktopChrome;
        Assert.False(AutomatedVisit.IsAutomated(context.Request));

        context.Request.Headers[header] = value;

        Assert.True(AutomatedVisit.IsAutomated(context.Request));
    }

    [Fact]
    public void Counts_OncePerAssetAndClientInTheWindow()
    {
        using var counter = new MarketingVisitCountLimiter(new ConfigurationBuilder().Build());
        var asset = Guid.NewGuid();

        Assert.True(counter.Counts(asset, "203.0.113.7"));
        Assert.False(counter.Counts(asset, "203.0.113.7"));
        Assert.True(counter.Counts(asset, "198.51.100.7"));
        Assert.True(counter.Counts(Guid.NewGuid(), "203.0.113.7"));
    }

    [Fact]
    public void Counter_IsAFixedThirtyMinuteWindow_SetByItsOwnKeys_AndIsNotAPolicyOfThePipeline()
    {
        var defaults = RateLimitingServiceCollectionExtensions.ResolveOptions(MarketingVisitCountLimiter.Policy, new ConfigurationBuilder().Build());
        var configured = RateLimitingServiceCollectionExtensions.ResolveOptions(MarketingVisitCountLimiter.Policy, new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                ["RateLimiting:MarketingVisitCount:PermitLimit"] = "2",
                ["RateLimiting:MarketingVisitCount:WindowSeconds"] = "60",
            }).Build());

        Assert.Equal(("MarketingVisitCount", 1, TimeSpan.FromMinutes(30)), (MarketingVisitCountLimiter.Policy.Name, defaults.PermitLimit, defaults.Window));
        Assert.Equal((2, TimeSpan.FromSeconds(60)), (configured.PermitLimit, configured.Window));
        Assert.DoesNotContain(MarketingVisitCountLimiter.Policy.Name, RateLimitingServiceCollectionExtensions.Policies.Select(p => p.Name));
        var flood = RateLimitingServiceCollectionExtensions.ResolveOptions(
            RateLimitingServiceCollectionExtensions.Policies.Single(p => p.Name == RateLimitPolicies.PublicMarketingVisit), new ConfigurationBuilder().Build());
        Assert.Equal((120, TimeSpan.FromMinutes(1)), (flood.PermitLimit, flood.Window));
    }

    [Fact]
    public void TheRedirect_IsAnonymousAndUnderTheFloodPolicyPerIp()
    {
        var action = typeof(MarketingVisitController).GetMethod(nameof(MarketingVisitController.Visit))!;

        Assert.Equal(RateLimitPolicies.PublicMarketingVisit, action.GetCustomAttribute<EnableRateLimitingAttribute>()!.PolicyName);
        Assert.NotNull(action.GetCustomAttribute<AllowAnonymousAttribute>());
    }
}
