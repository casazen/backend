using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Marketing;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Marketing;
using Microsoft.EntityFrameworkCore;
using Xunit;

namespace Casazen.Tests.Unit.Marketing;

public class MarketingEmailLayoutTests
{
    private const string Photo = "https://cdn.example.org/villa/1.jpg";
    private const string Link = "https://api.example/visit";

    private static readonly MarketingCreative Creative = new(Headline: "Autunno in Toscana", Preheader: "Due notti in più",
        Body: "Riga uno\n\nRiga due", CallToAction: "Prenota", MediaUrls: [Photo]);

    [Fact]
    public void Render_WithALayout_StartsWithTheMarker()
    {
        var html = MarketingEmailHtml.Render(Creative, new MarketingEmailLayout("Case Rossi", "Villa Aurora", "#1d4ed8", null), Link);

        Assert.StartsWith(MarketingEmailHtml.Marker, html);
        Assert.Equal("<!--cz-email:v2-->", MarketingEmailHtml.Marker);
    }

    [Fact]
    public void Render_PropertyNameOverload_IsTheDefaultLayoutWithThatEyebrow()
    {
        var old = MarketingEmailHtml.Render(Creative, "Villa Aurora", Link);
        var layout = MarketingEmailHtml.Render(Creative,
            new MarketingEmailLayout(string.Empty, "Villa Aurora", MarketingEmailLayouts.DefaultAccent, null), Link);

        Assert.Equal(layout, old);
        Assert.StartsWith(MarketingEmailHtml.Marker, old);
        Assert.Contains($"background:{MarketingEmailLayouts.DefaultAccent};", old);
        Assert.Contains("alt=\"Villa Aurora\"", old);
    }

    [Fact]
    public void Render_AccentOfTheLayout_ColoursTheEyebrowAndTheButton()
    {
        var html = MarketingEmailHtml.Render(Creative, new MarketingEmailLayout("Case Rossi", "Villa Aurora", "#1d4ed8", null), Link);

        Assert.Contains("text-transform:uppercase;color:#1d4ed8;", html);
        Assert.Contains("border-radius:999px;background:#1d4ed8;", html);
        Assert.DoesNotContain(MarketingEmailLayouts.DefaultAccent, html);
    }

    [Theory]
    [InlineData("red;background:url(https://tracker.example.com/p.gif)")]
    [InlineData("#ffff00")]
    [InlineData("")]
    public void Render_AccentThatIsNotAReadableHexColour_FallsBackToTheDefault(string accent)
    {
        var html = MarketingEmailHtml.Render(Creative, new MarketingEmailLayout("Case Rossi", "Villa Aurora", accent, null), Link);

        Assert.Contains($"background:{MarketingEmailLayouts.DefaultAccent};", html);
        Assert.DoesNotContain("tracker.example.com", html);
        Assert.DoesNotContain("#ffff00", html);
    }

    [Fact]
    public void Render_BrandAndEyebrow_WritesTheBrandAboveTheCardOnlyWhenItDiffers()
    {
        var both = MarketingEmailHtml.Render(Creative, new MarketingEmailLayout("Case Rossi & Co", "Villa Aurora", "#1d4ed8", null), Link);
        var same = MarketingEmailHtml.Render(Creative, new MarketingEmailLayout("Case Rossi", "CASE ROSSI", "#1d4ed8", null), Link);

        Assert.Contains(">Case Rossi &amp; Co</td>", both);
        Assert.True(both.IndexOf("Case Rossi &amp; Co", StringComparison.Ordinal) < both.IndexOf(Photo, StringComparison.Ordinal));
        Assert.DoesNotContain(">Case Rossi</td>", same);
        Assert.Contains(">CASE ROSSI</p>", same);
    }

    [Fact]
    public void Render_NoEyebrow_UsesTheBrandForTheCoverText()
    {
        var html = MarketingEmailHtml.Render(Creative, new MarketingEmailLayout("Case Rossi", null, "#1d4ed8", null), Link);

        Assert.Contains("alt=\"Case Rossi\"", html);
        Assert.DoesNotContain("text-transform:uppercase", html);
    }

    [Fact]
    public void Render_FooterHtml_IsDrawnInsideTheCanvasAfterTheCard()
    {
        const string footer = "<table><tr><td>Mittente: Case Rossi</td></tr></table>";
        var html = MarketingEmailHtml.Render(Creative, new MarketingEmailLayout("Case Rossi", "Villa Aurora", "#1d4ed8", footer), Link);

        Assert.EndsWith(footer + "</div>", html);
        Assert.True(html.IndexOf(footer, StringComparison.Ordinal) > html.IndexOf(">Prenota</a>", StringComparison.Ordinal));
        Assert.DoesNotContain("Mittente", MarketingEmailHtml.Render(Creative, "Villa Aurora", Link));
    }

    [Theory]
    [InlineData("#1D4ED8", "#1d4ed8")]
    [InlineData(" #0b3d2e ", "#0b3d2e")]
    [InlineData("#ffffff", MarketingEmailLayouts.DefaultAccent)]
    [InlineData("#38bdf8", MarketingEmailLayouts.DefaultAccent)]
    [InlineData("1d4ed8", MarketingEmailLayouts.DefaultAccent)]
    [InlineData("#1d4ed", MarketingEmailLayouts.DefaultAccent)]
    [InlineData("blue", MarketingEmailLayouts.DefaultAccent)]
    [InlineData(null, MarketingEmailLayouts.DefaultAccent)]
    public void AccentOf_KeepsOnlyAHexColourReadableWithWhiteText(string? color, string expected)
    {
        Assert.Equal(expected, MarketingEmailLayouts.AccentOf(color));
    }

    [Fact]
    public void For_Property_TheEyebrowIsTheHomeAndTheBrandTheOrg()
    {
        var org = new OrgEntity { Name = "Rossi srl", DisplayName = "Case Rossi", ThemeColor = "#1D4ED8" };
        var property = new Property { OrgId = org.Id, Name = "Villa Aurora" };

        var layout = MarketingEmailLayouts.For(org, property);

        Assert.Equal(new MarketingEmailLayout("Case Rossi", "Villa Aurora", "#1d4ed8", null), layout);
    }

    [Fact]
    public void For_AllHomes_TheEyebrowIsTheOrgAndAnUnreadableThemeFallsBack()
    {
        var org = new OrgEntity { Name = "Rossi srl", DisplayName = "Case Rossi", ThemeColor = "#fde047" };

        var layout = MarketingEmailLayouts.For(org, null, "<p>footer</p>");

        Assert.Equal(new MarketingEmailLayout("Case Rossi", "Case Rossi", MarketingEmailLayouts.DefaultAccent, "<p>footer</p>"), layout);
    }

    [Fact]
    public void For_OrgWithoutDisplayName_UsesItsName()
    {
        var org = new OrgEntity { Name = "Rossi srl", DisplayName = " " };

        Assert.Equal(new MarketingEmailLayout("Rossi srl", "Rossi srl", MarketingEmailLayouts.DefaultAccent, null), MarketingEmailLayouts.For(org, null));
    }

    [Fact]
    public async Task ForAsync_ReadsTheOrgAndTheHome_AndRefusesAHomeOfAnotherOrg()
    {
        await using var db = new AppDbContext(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase(Guid.NewGuid().ToString()).Options);
        var org = new OrgEntity { Name = "Rossi srl", DisplayName = "Case Rossi", ThemeColor = "#1d4ed8", Slug = "rossi" };
        var other = new OrgEntity { Name = "Bianchi", Slug = "bianchi" };
        var property = new Property { OrgId = org.Id, OwnerId = "host", Name = "Villa Aurora" };
        var foreign = new Property { OrgId = other.Id, OwnerId = "other", Name = "Casa Bianchi" };
        db.AddRange(org, other, property, foreign);
        await db.SaveChangesAsync();

        Assert.Equal("Villa Aurora", (await MarketingEmailLayouts.ForAsync(db, org.Id, property.Id, CancellationToken.None)).Eyebrow);
        Assert.Equal("Case Rossi", (await MarketingEmailLayouts.ForAsync(db, org.Id, null, CancellationToken.None)).Eyebrow);
        var refused = await Assert.ThrowsAsync<DomainRuleException>(() => MarketingEmailLayouts.ForAsync(db, org.Id, foreign.Id, CancellationToken.None));
        Assert.Equal("property_not_found", refused.Code);
    }
}
