using Casazen.Core.Agents.Models;
using Casazen.Infrastructure.Agents.Services.Builder;
using Xunit;

namespace Casazen.Tests.Unit.Agents.Builder;

public class BuilderDaysTests
{
    private static readonly DateOnly Today = new(2026, 12, 26);

    [Theory]
    [InlineData("torna dal 10 al 13 marzo", "2026-03-10", "2026-03-13", "2027-03-10", "2027-03-13")]
    [InlineData("dal 30 dicembre al 2 gennaio", "2026-12-30", "2027-01-02", "2026-12-30", "2027-01-02")]
    [InlineData("dal 10 al 13 marzo", "2026-03-10", "2027-03-13", "2027-03-10", "2027-03-13")]
    [InlineData("dal 10 al 13 marzo 2026", "2026-03-10", "2026-03-13", "2026-03-10", "2026-03-13")]
    [InlineData("dal 10/03/26 al 13/03/26", "2026-03-10", "2026-03-13", "2026-03-10", "2026-03-13")]
    [InlineData("arrivati ieri", "2026-12-25", "2026-12-28", "2026-12-25", "2026-12-28")]
    [InlineData("dal 26 al 28", "2026-12-26", "2026-12-28", "2026-12-26", "2026-12-28")]
    [InlineData("dal 20 al 22", "2026-12-20", "2026-12-22", "2027-01-20", "2027-01-22")]
    [InlineData("dal 20 al 22 dicembre", "2026-12-20", "2026-12-22", "2027-12-20", "2027-12-22")]
    [InlineData("dal 20 al 22 dic", "2026-12-20", "2026-12-22", "2027-12-20", "2027-12-22")]
    [InlineData("from Dec. 20 to 22", "2026-12-20", "2026-12-22", "2027-12-20", "2027-12-22")]
    [InlineData("dal 20/12 al 22/12", "2026-12-20", "2026-12-22", "2027-12-20", "2027-12-22")]
    [InlineData("set the stay from the 20th to the 22nd", "2026-12-20", "2026-12-22", "2027-01-20", "2027-01-22")]
    [InlineData("dal 20 al 22", "2026-11-20", "2026-11-22", "2027-11-20", "2027-11-22")]
    [InlineData("arrivati ieri, 25 euro a notte", "2026-12-25", "2026-12-28", "2026-12-25", "2026-12-28")]
    public void Ahead_DaysWithoutAYear_AreTheNextOnes(string said, string arrival, string departure, string expectedArrival, string expectedDeparture)
    {
        var moved = BuilderDays.Ahead(AgentJson.ToElement(new { checkIn = arrival, checkOut = departure, adults = 2 }), said, Today);

        Assert.Equal((expectedArrival, expectedDeparture, 2), (moved.GetProperty("checkIn").GetString(), moved.GetProperty("checkOut").GetString(), moved.GetProperty("adults").GetInt32()));
    }

    [Theory]
    [InlineData("alza del 20% le notti dal 30 dicembre al 2 gennaio", "2025-12-30", "2026-01-02", "2026-12-30", "2027-01-02")]
    [InlineData("abbassa i prezzi di marzo", "2026-03-01", "2026-03-31", "2027-03-01", "2027-03-31")]
    [InlineData("raise the prices in March", "2026-03-01", "2026-03-31", "2027-03-01", "2027-03-31")]
    [InlineData("abbassa i prezzi di marzo 2026", "2026-03-01", "2026-03-31", "2026-03-01", "2026-03-31")]
    [InlineData("alza i prezzi della settimana scorsa", "2026-12-14", "2026-12-20", "2026-12-14", "2026-12-20")]
    [InlineData("alza i prezzi dal 20 dicembre al 5 gennaio", "2026-12-20", "2027-01-05", "2026-12-20", "2027-01-05")]
    [InlineData("abbassa i prezzi di marzo", "2024-03-01", "2024-03-31", "2024-03-01", "2024-03-31")]
    [InlineData("alza i prezzi dal 28 al 30", "2026-12-28", "2026-12-30", "2026-12-28", "2026-12-30")]
    [InlineData("alza i prezzi dal 20 al 22", "2026-12-20", "2026-12-22", "2027-01-20", "2027-01-22")]
    [InlineData("alza i prezzi dal 20 al 22 dicembre", "2026-12-20", "2026-12-22", "2027-12-20", "2027-12-22")]
    [InlineData("alza del 14% le notti della settimana scorsa", "2026-12-14", "2026-12-20", "2026-12-14", "2026-12-20")]
    [InlineData("metti 14 euro in più nelle notti della settimana scorsa", "2026-12-14", "2026-12-20", "2026-12-14", "2026-12-20")]
    public void PeriodAhead_NightsAllBehindWithoutAYear_AreTheOnesThatCome(string said, string first, string last, string expectedFirst, string expectedLast)
    {
        var moved = BuilderDays.PeriodAhead(AgentJson.ToElement(new { from = first, to = last, how = "percent", value = 20 }), said, Today);

        Assert.Equal((expectedFirst, expectedLast, 20), (moved.GetProperty("from").GetString(), moved.GetProperty("to").GetString(), moved.GetProperty("value").GetInt32()));
    }

    [Theory]
    [InlineData("dal 29 al 31", "2027-01-29", "2027-01-31")]
    [InlineData("dal 27 al 30", "2027-01-27", "2027-01-30")]
    public void Days_TheMonthThatComesDoesNotHave_StayWhereTheyAre(string said, string first, string last)
    {
        var today = new DateOnly(2027, 1, 31);
        var (stay, nights) = (AgentJson.ToElement(new { checkIn = first, checkOut = last }), AgentJson.ToElement(new { from = first, to = last }));

        Assert.Equal(stay.GetRawText(), BuilderDays.Ahead(stay, said, today).GetRawText());
        Assert.Equal(nights.GetRawText(), BuilderDays.PeriodAhead(nights, said, today).GetRawText());
    }

    [Fact]
    public void PeriodAhead_WithoutBothDays_ChangesNothing()
    {
        var input = AgentJson.ToElement(new { from = "2026-03-01", days = 7 });

        Assert.Equal(input.GetRawText(), BuilderDays.PeriodAhead(input, "abbassa i prezzi di marzo", Today).GetRawText());
    }

    [Theory]
    [InlineData("fammi un preventivo per 4 notti a pasqua", "2027-03-28")]
    [InlineData("4 nights over Easter", "2027-03-28")]
    [InlineData("4 notti a marzo", null)]
    public void EasterIn_IsTheNextOneWhenTheySpeakOfIt(string said, string? day) => Assert.Equal(day, BuilderDays.EasterIn(said, Today));

    [Theory]
    [InlineData("Marzo 2027 è già passato: intendi marzo 2028?", true)]
    [InlineData("February 2027 è già passato, intendi febbraio 2028?", true)]
    [InlineData("March 2027 is already past: do you mean 2028?", true)]
    [InlineData("Dicembre 2026 è già passato, intendi il prossimo?", true)]
    [InlineData("Marzo 2026 è già passato: intendi marzo 2027?", false)]
    [InlineData("Per marzo 2027 quale casa?", false)]
    [InlineData("È già passato: quale periodo intendi?", false)]
    [InlineData("Il 24–26 aprile è già passato: intendi 24–26 maggio?", true)]
    [InlineData("Il 3 dicembre è già passato: intendi il prossimo?", false)]
    public void IsWronglyPast_IsAMonthThatStillHasToCome(string question, bool isWrong) => Assert.Equal(isWrong, BuilderDays.IsWronglyPast(question, Today));

    [Fact]
    public void Ahead_WithoutAnArrival_ChangesNothing()
    {
        var input = AgentJson.ToElement(new { nights = 3 });

        Assert.Equal(input.GetRawText(), BuilderDays.Ahead(input, "3 notti", Today).GetRawText());
    }
}
