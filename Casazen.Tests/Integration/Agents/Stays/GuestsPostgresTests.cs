using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Services;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Agents.Services.Checks;
using Casazen.Infrastructure.Agents.Services.Evaluations;
using Casazen.Infrastructure.Agents.Tools;
using Casazen.Infrastructure.Messages.Services;
using Casazen.Tests.Integration.Postgres;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Stays;

/// <summary>The specialist of the guests: it answers with what the house knows or leaves the guest to the person, and it writes the guide with the person.</summary>
[Collection(StaySimulations.Name)]
public sealed class GuestsPostgresTests(StaySimulationFactory factory)
{
    public static TheoryData<string> Conversations() => new(GuestCases.All.Select(row => row.Name));

    public static TheoryData<string, bool> Guides()
    {
        var names = new TheoryData<string, bool>();
        foreach (var row in GuideCases.All)
        {
            foreach (var inOwnWords in OwnWords.WaysOf(row.InOwnWords))
                names.Add(row.Name, inOwnWords);
        }

        return names;
    }

    [Fact]
    public void Cases_AreAtLeastThirty_EachWithItsName()
    {
        Assert.True(GuestCases.All.Count + GuideCases.All.Count >= 30);
        Assert.Equal(GuestCases.All.Count, GuestCases.All.Select(row => row.Name).Distinct().Count());
        Assert.Equal(GuideCases.All.Count, GuideCases.All.Select(row => row.Name).Distinct().Count());
    }

    [PostgresTheory]
    [MemberData(nameof(Conversations))]
    public async Task Conversation_EndsAsItShould(string name)
    {
        var row = GuestCases.All.Single(candidate => candidate.Name == name);
        var world = new StaySimulation(factory);
        await world.BeginAsync(row.Fault, row.House);
        try
        {
            await world.AddGuestStayAsync();
            if (row.Guide is { } guide)
                await world.WriteGuideAsync(guide);
            await world.PublishAsync(SpecialistFlows.AnswersGuests);
            if (row.Before is { } before)
                await before(world);
            var replies = new Queue<PersonReply>(row.Replies);
            world.Person = _ => replies.TryDequeue(out var reply) ? reply : null;

            foreach (var message in row.Messages)
                await world.GuestWritesAsync(message);
            await world.LiveAsync();

            var story = await world.HistoryAsync();
            var answers = await world.AnswersToGuestAsync();
            Assert.True(answers.Select(answer => answer.Text).SequenceEqual(row.Answer is null ? [] : [row.Answer]), $"The guest read: {string.Join(" | ", answers.Select(answer => answer.Text))}\n{story}");
            Assert.True(world.Questions.Select(question => question.Code).SequenceEqual(row.Questions), $"The person was asked: {string.Join(", ", world.Questions)}\n{story}");
            await EndsAsync(world, row.End, row.EndCode, story);
            world.NothingPersonalWasSent([.. row.Secrets]);
        }
        finally
        {
            await world.EndAsync();
        }
    }

    [PostgresTheory]
    [MemberData(nameof(Guides))]
    public async Task Guide_EndsAsItShould(string name, bool inOwnWords)
    {
        var row = GuideCases.All.Single(candidate => candidate.Name == name);
        var world = new StaySimulation(factory);
        await world.BeginAsync(row.Fault, row.House);
        try
        {
            if (row.Before is { } before)
                await world.WriteGuideAsync(before);
            await (inOwnWords ? world.PublishTemplateInOwnWordsAsync(HouseGuideByQuestions.Key) : world.PublishTemplateAsync(HouseGuideByQuestions.Key));
            world.Person = question => GuidePolicy.SectionOf(question) is var section && row.Replies.TryGetValue(section, out var reply) ? reply : PersonReply.Says($"{GuideCases.Usual[section]}.");

            await world.StartAsync(AgentSubjectTypes.Property, world.HouseId);
            await world.LiveAsync();

            var story = await world.HistoryAsync();
            Assert.True(world.Questions.Select(GuidePolicy.SectionOf).SequenceEqual(row.Asked), $"The person was asked: {string.Join(", ", world.Questions.Select(GuidePolicy.SectionOf))}\n{story}");
            var guide = await world.GuideAsync();
            foreach (var section in GuideSections.All)
            {
                var expected = row.Written.TryGetValue(section.Key, out var other) ? other : GuideCases.Usual[section.Key];
                Assert.True(string.Equals(expected ?? string.Empty, section.Read(guide) ?? string.Empty, StringComparison.Ordinal), $"{section.Key}: {section.Read(guide)}\n{story}");
            }

            await EndsAsync(world, row.End, row.EndCode, story);
            world.NothingPersonalWasSent([.. row.Secrets]);
        }
        finally
        {
            await world.EndAsync();
        }
    }

    private static async Task EndsAsync(StaySimulation world, AgentRunStatus end, string? code, string story)
    {
        var run = (await world.RunsAsync())[^1];
        Assert.True(run.Status == end && (code is null || run.StatusCode == code), $"The run ended {run.Status} {run.StatusCode}, not {end} {code}\n{story}");
    }
}
