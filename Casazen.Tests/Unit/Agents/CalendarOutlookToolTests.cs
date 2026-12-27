using System.Text.Json;
using Casazen.Core.Agents.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.Services.Steps;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Tests.Integration.Agents;
using Xunit;

namespace Casazen.Tests.Unit.Agents;

public class CalendarOutlookToolTests
{
    private static readonly DateOnly Today = new(2027, 2, 10);

    [Fact]
    public void OutputOf_TenHousesWithAGapEveryOtherNight_FitsInWhatTheAiCanRead()
    {
        var houses = Enumerable.Range(0, ToolHouses.Most).Select(number => House($"Casa con un nome piuttosto lungo numero {number} TEST", "FT", 100 * number)).ToList();

        var output = AgentJson.ToElement(CalendarOutlookTool.OutputOf(Today, Today.AddDays(91), houses.Count, houses));

        Assert.InRange(output.GetRawText().Length, 1, AgentStepPrompt.MaxResultLength);
        ToolOutline.AssertHolds(new CalendarOutlookTool(null!, null!, null!, null!, null!, null!).Descriptor, output);
        var cite = output.GetProperty("cite");
        Assert.All(output.GetProperty("houses").EnumerateArray(), house =>
        {
            Assert.Equal((92, 46, 0, 46, 50), (Number(house, "nights"), Number(house, "taken"), Number(house, "closed"), Number(house, "free"), Number(house, "occupancy")));
            Assert.Equal((2, 44, 46), (house.GetProperty("stretches").GetArrayLength(), Number(house, "moreStretches"), Number(house, "tooShortStretches")));
            Assert.All(house.GetProperty("stretches").EnumerateArray(), stretch =>
            {
                Assert.True(stretch.GetProperty("tooShort").GetBoolean());
                Assert.True(cite.TryGetProperty(stretch.GetProperty("price").GetProperty("least").GetString()!, out _));
                Assert.True(cite.TryGetProperty(stretch.GetProperty("price").GetProperty("most").GetString()!, out _));
            });
        });
    }

    [Fact]
    public void OutputOf_ShowsFirstTheStretchesNobodyCanBook_InTheOrderOfTheCalendar()
    {
        var house = House("Casa TEST", string.Concat(Enumerable.Repeat("FFFT", 25)) + "TFFT", 0, minimum: 3);

        var output = AgentJson.ToElement(CalendarOutlookTool.OutputOf(Today, Today.AddDays(110), 1, [house]));

        var shown = output.GetProperty("houses")[0].GetProperty("stretches").EnumerateArray().ToList();
        Assert.Equal(CalendarOutlookTool.MostStretches, shown.Count);
        Assert.Equal(shown.Select(stretch => stretch.GetProperty("from").GetString()).Order(StringComparer.Ordinal), shown.Select(stretch => stretch.GetProperty("from").GetString()));
        var last = shown[^1];
        Assert.Equal((Today.AddDays(101).ToString("yyyy-MM-dd"), 2, 3, true), (last.GetProperty("from").GetString(), Number(last, "nights"), Number(last, "minNights"), last.GetProperty("tooShort").GetBoolean()));
        Assert.Equal((4, 1), (Number(output.GetProperty("houses")[0], "moreStretches"), Number(output.GetProperty("houses")[0], "tooShortStretches")));
    }

    [Fact]
    public void OutputOf_TheSameAmountHasOneReference_AndAnotherReadingHasOthers()
    {
        var first = AgentJson.ToElement(CalendarOutlookTool.OutputOf(Today, Today.AddDays(9), 1, [House("Casa TEST", "FFT", 0, samePrice: true)]));
        var second = AgentJson.ToElement(CalendarOutlookTool.OutputOf(Today, Today.AddDays(9), 1, [House("Casa TEST", "FFT", 500, samePrice: true)]));

        var (cited, later) = (first.GetProperty("cite").EnumerateObject().ToList(), second.GetProperty("cite").EnumerateObject().ToList());
        Assert.Single(cited);
        Assert.Empty(cited.Select(amount => amount.Name).Intersect(later.Select(amount => amount.Name)));
        Assert.All(first.GetProperty("houses")[0].GetProperty("stretches").EnumerateArray(), stretch =>
            Assert.Equal((cited[0].Name, cited[0].Name), (stretch.GetProperty("price").GetProperty("least").GetString(), stretch.GetProperty("price").GetProperty("most").GetString())));
    }

    [Fact]
    public void OutputOf_PastNightsAndClosedNights_AreNotOnSale()
    {
        var days = Enumerable.Range(-5, 20).Select(index => Day(Today.AddDays(index), free: index is not (2 or 3), cents: 10_000, minimum: 1, closed: index == 3)).ToList();
        var house = new OutlookHouse("Casa TEST", Today, new CalendarDaysProperty(Guid.NewGuid(), "Europe/Rome", "EUR", false, days));

        var output = AgentJson.ToElement(CalendarOutlookTool.OutputOf(Today.AddDays(-5), Today.AddDays(5), 1, [house]));

        var read = output.GetProperty("houses")[0];
        Assert.Equal(Today.ToString("yyyy-MM-dd"), output.GetProperty("from").GetString());
        Assert.Equal((6, 1, 1, 4, 20), (Number(read, "nights"), Number(read, "taken"), Number(read, "closed"), Number(read, "free"), Number(read, "occupancy")));
        Assert.Equal(
            [(Today.ToString("yyyy-MM-dd"), 2, false), (Today.AddDays(4).ToString("yyyy-MM-dd"), 11, true)],
            read.GetProperty("stretches").EnumerateArray().Select(stretch => (stretch.GetProperty("from").GetString()!, Number(stretch, "nights"), stretch.TryGetProperty("goesOn", out _))));
    }

    private static OutlookHouse House(string name, string shape, int cents, int minimum = 2, bool samePrice = false)
    {
        var days = Enumerable.Range(0, 122)
            .Select(index => Day(Today.AddDays(index), shape[index % shape.Length] == 'F' && index < shape.Length * 200, 10_000 + cents + (samePrice ? 0 : index), minimum))
            .ToList();
        return new OutlookHouse(name, Today, new CalendarDaysProperty(Guid.NewGuid(), "Europe/Rome", "EUR", false, days));
    }

    private static CalendarDay Day(DateOnly date, bool free, long cents, int minimum, bool closed = false) =>
        new(date, cents, DayPriceSource.Base, minimum, null, false, false, null, null, false, !free && !closed, closed);

    private static int Number(JsonElement from, string name) => from.GetProperty(name).GetInt32();
}
