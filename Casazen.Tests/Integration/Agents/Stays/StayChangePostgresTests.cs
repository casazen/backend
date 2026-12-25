using System.Globalization;
using System.Text.RegularExpressions;
using Casazen.Core.Entities;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Tests.Integration.Postgres;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Stays;

/// <summary>A guest asks for other dates. The end of each case is read from the bookings, the offers and the messages, never from what the simulated model says.</summary>
[Collection(StaySimulations.Name)]
public sealed partial class StayChangePostgresTests(StaySimulationFactory factory)
{
    public static TheoryData<string, bool> Cases()
    {
        var names = new TheoryData<string, bool>();
        foreach (var row in StayChangeCases.All)
        {
            foreach (var inOwnWords in OwnWords.WaysOf(row.InOwnWords))
                names.Add(row.Name, inOwnWords);
        }

        return names;
    }

    [Fact]
    public void Cases_AreAtLeastThirty_EachWithItsName()
    {
        Assert.True(StayChangeCases.All.Count >= 30);
        Assert.Equal(StayChangeCases.All.Count, StayChangeCases.All.Select(row => row.Name).Distinct().Count());
    }

    [PostgresTheory]
    [MemberData(nameof(Cases))]
    public async Task Flow_EndsAsItShould(string name, bool inOwnWords)
    {
        var row = StayChangeCases.All.Single(candidate => candidate.Name == name);
        var world = new StaySimulation(factory);
        await world.BeginAsync(row.Fault);
        try
        {
            await world.AddGuestStayAsync(row.Stay, row.Arrival);
            if (row.House is { } house)
                await world.ChangeHouseAsync(house);
            await (inOwnWords ? world.PublishTemplateInOwnWordsAsync(OneMoreNight.Key) : world.PublishTemplateAsync(OneMoreNight.Key));
            if (row.Before is { } before)
                await before(world);
            var asked = await world.StayAsync();
            var replies = new Queue<PersonReply>(row.Replies);
            world.Person = _ => replies.TryDequeue(out var reply) ? reply : null;
            (world.Guest, world.BeforeTheAnswer) = (row.Guest, row.BeforeTheAnswer);

            await world.GuestWritesAsync(Day().Replace(row.Message, day => world.Date(int.Parse(day.Groups[1].Value, CultureInfo.InvariantCulture))));
            await world.LiveAsync();

            await CheckAsync(row, world, asked);
        }
        finally
        {
            await world.EndAsync();
        }
    }

    private static async Task CheckAsync(StayChangeCase row, StaySimulation world, Booking asked)
    {
        var story = await world.HistoryAsync();
        void Same<T>(T expected, T actual, string what) => Assert.True(EqualityComparer<T>.Default.Equals(expected, actual), $"{what}: expected {expected}, was {actual}\n{story}");

        var stay = await world.StayAsync();
        var (from, to) = row.Becomes ?? (row.Arrival, row.Arrival + StaySimulation.Nights);
        Same((world.Day(from), world.Day(to)), (DateOnly.FromDateTime(stay.CheckInDate), DateOnly.FromDateTime(stay.CheckOutDate)), "nights");
        Same(row.BecomeGuests ?? asked.NumberOfGuests, stay.NumberOfGuests, "guests");
        Same(row.Becomes is null ? asked.TotalPrice : await world.PriceOfAsync(stay, stay.NumberOfChildren > 0 ? [5, 8] : null), stay.TotalPrice, "price");

        var offer = await world.OfferAsync();
        Same(row.Offer, offer?.State, "offer");
        Same(offer is null ? 0 : 1, await world.OffersMadeAsync(), "offers made");
        Assert.True(offer is null || offer.Terms.ExpiresAt <= offer.MadeAt.AddHours(24), $"The offer lasts too long\n{story}");
        Assert.True(offer is null || offer.Terms.ExpiresAt <= world.Factory.At(Math.Min(row.Arrival, from), 15), $"The offer ends after the arrival\n{story}");

        Same(string.Join(", ", row.Questions), string.Join(", ", world.Questions.Select(question => question.Code)), "questions");
        foreach (var wait in await world.AskedAsync(StayOfferChangeTool.Name))
            Same(wait.Code is StayToolCodes.LowerPrice or StayToolCodes.Refund, wait is { Amount: > 0, Currency: "EUR" }, $"amount of {wait.Code}");
        Same(string.Join(", ", row.GuestAnswers), string.Join(", ", world.GuestAnswers), "answers of the guest");

        var written = await world.AnswersToGuestAsync();
        Same(row.Written, written.Count, "messages to the guest");
        if (row.Says is { } says)
        {
            Assert.Contains(says, written[^1].Text, StringComparison.Ordinal);
            Assert.Contains(world.Date(row.Arrival), written[^1].Text, StringComparison.Ordinal);
        }

        var run = (await world.RunsAsync())[^1];
        Same(row.End, run.Status, "end");
        if (row.EndCode is { } code)
            Same(code, run.StatusCode, "why it ended");
        world.NothingPersonalWasSent();
    }

    [GeneratedRegex(@"\{(\d+)\}")]
    private static partial Regex Day();
}
