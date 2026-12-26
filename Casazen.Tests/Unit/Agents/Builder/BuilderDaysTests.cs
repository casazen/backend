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
    public void Ahead_DaysWithoutAYear_AreTheNextOnes(string said, string arrival, string departure, string expectedArrival, string expectedDeparture)
    {
        var moved = BuilderDays.Ahead(AgentJson.ToElement(new { checkIn = arrival, checkOut = departure, adults = 2 }), said, Today);

        Assert.Equal((expectedArrival, expectedDeparture, 2), (moved.GetProperty("checkIn").GetString(), moved.GetProperty("checkOut").GetString(), moved.GetProperty("adults").GetInt32()));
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
