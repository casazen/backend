using System.Globalization;
using Casazen.Core.Agents;
using Casazen.Infrastructure.Agents;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public class AgentPagesTests
{
    private const string Id = "5b1c1c2e-2f0a-4a53-9b43-0a4f0d9a1a11";

    [Fact]
    public void Pages_HaveOneKeyEachANameAndAnAddressOfTheApp()
    {
        Assert.Equal(AgentPages.All.Count, AgentPages.All.Select(page => page.Key).Distinct().Count());
        Assert.All(AgentPages.All, page =>
        {
            Assert.StartsWith("/app/", page.Path);
            Assert.NotEmpty(page.Permissions);
            foreach (var language in new[] { "it", "en" })
                Assert.False(string.IsNullOrWhiteSpace(AgentBuilderTexts.Resources.GetString($"Page_{page.Key}", CultureInfo.GetCultureInfo(language))), page.Key);
            Assert.Equal(page.Path.Contains(AgentPageFilter.InPath), page.Filters.Any(filter => filter.Parameter == AgentPageFilter.InPath));
            Assert.All(page.Filters.Where(filter => filter.Kind == AgentPageFilterKind.Choice), filter => Assert.NotEmpty(filter.Values));
        });
    }

    [Fact]
    public void UrlOf_WritesOnlyTheValuesThatAreRight()
    {
        Assert.Equal(
            $"/app/short-rent/bookings?f_property={Id}&f_arrival=2027-01-01..2027-01-07&chip=upcoming&q=due%20letti%20%26%20culla",
            Url("bookings", ("house", Id), ("arrival", "2027-01-01..2027-01-07"), ("state", "upcoming"), ("checkin", "https://altro.example.net"), ("text", "due letti & culla"), ("inventato", "1")));
        Assert.Equal("/app/short-rent/bookings", Url("bookings", ("house", "Trastevere"), ("arrival", "2027-01-07..2027-01-01"), ("state", "tutte")));
        Assert.Equal($"/app/account/owner-close?period=2027-01&owner={Id}", Url("owner_month", ("month", "2027-01"), ("owner", Id)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData("../../account")]
    [InlineData("Casa Navigli")]
    public void UrlOf_WithoutTheHouseItNeeds_IsNoPage(string? house) => Assert.Null(house is null ? Url("house_prices") : Url("house_prices", ("house", house)));

    [Theory]
    [InlineData(AgentPageFilterKind.Day, "2027-02-29", false)]
    [InlineData(AgentPageFilterKind.Day, "2027-02-28", true)]
    [InlineData(AgentPageFilterKind.Days, "2027-01-01..", true)]
    [InlineData(AgentPageFilterKind.Days, "..", false)]
    [InlineData(AgentPageFilterKind.Month, "2027-13", false)]
    [InlineData(AgentPageFilterKind.Month, "2027-12", true)]
    [InlineData(AgentPageFilterKind.Booking, "{5b1c1c2e-2f0a-4a53-9b43-0a4f0d9a1a11}", false)]
    public void IsRight_ReadsTheExactShape(AgentPageFilterKind kind, string value, bool right) => Assert.Equal(right, AgentPages.IsRight(new AgentPageFilter("x", kind, "x"), value));

    private static string? Url(string key, params (string Name, string Value)[] values) => AgentPages.UrlOf(AgentPages.Find(key)!, values.ToDictionary(value => value.Name, value => value.Value));
}
