using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Routines.Models;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Routines.Services;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Routines.Services;

public sealed class RoutineProposalServiceTests : IDisposable
{
    private static readonly Guid OrgA = Guid.NewGuid();
    private static readonly Guid OrgB = Guid.NewGuid();
    private static readonly DateTimeOffset Now = new(2026, 11, 12, 9, 0, 0, TimeSpan.Zero);

    private readonly AppDbContext _db = new(new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"proposal-{Guid.NewGuid()}").Options);
    private readonly TestFeatureFlags _flags = new(FeatureFlags.ScheduledMessages, FeatureFlags.GuestPortal);
    private AiRequest? _asked;

    public void Dispose() => _db.Dispose();

    [Fact]
    public async Task Propose_AHouseOfTheOrg_IsFoundByItsName_AndOneOfAnotherOrgIsNever()
    {
        AddProperty(OrgA, "Casa Trastevere (TEST)");
        AddProperty(OrgA, "Villa del Lago (TEST)");
        AddProperty(OrgB, "Villa Segreta (TEST)");
        await _db.SaveChangesAsync();

        var found = await AskAsync(OnProperty("villa del lago"));
        var foreign = await AskAsync(OnProperty("Villa Segreta (TEST)"));

        Assert.Equal((RoutineProposalOutcome.Proposal, "Villa del Lago (TEST)"), (found!.Outcome, found.Routine!.Conditions.PropertyName));
        Assert.NotNull(found.Routine.Conditions.PropertyId);
        Assert.Equal(RoutineProposalOutcome.Question, foreign!.Outcome);
        Assert.Null(foreign.Routine);
        Assert.Equal(["Casa Trastevere (TEST)", "Villa del Lago (TEST)"], foreign.Options!);
    }

    [Fact]
    public async Task Propose_ANameTwoHousesShare_AsksWhichOne()
    {
        AddProperty(OrgA, "Villa Nord (TEST)");
        AddProperty(OrgA, "Villa Sud (TEST)");
        AddProperty(OrgA, "Casa (TEST)");
        await _db.SaveChangesAsync();

        var read = await AskAsync(OnProperty("Villa"));

        Assert.Equal(RoutineProposalOutcome.Question, read!.Outcome);
        Assert.Equal(["Villa Nord (TEST)", "Villa Sud (TEST)"], read.Options!);
    }

    [Theory]
    [InlineData("\"event\":\"BookingConfirmed\"", "check_in_link", 7)]
    [InlineData("\"event\":\"BeforeCheckin\",\"days\":10", "check_in_link", 7)]
    [InlineData("\"event\":\"BeforeCheckin\",\"days\":3", "check_in_link", null)]
    [InlineData("\"event\":\"BookingConfirmed\"", "guest_portal_link", null)]
    public async Task Propose_ACheckInLinkThatWouldExpireBeforeTheArrival_IsSaid(string trigger, string variable, int? expected)
    {
        var read = await AskAsync("{\"outcome\":\"proposal\",\"routine\":{\"name\":\"a\",\"summary\":\"b\"," + trigger
            + ",\"actions\":[{\"type\":\"MessageToGuest\",\"language\":\"it\",\"body\":\"{{" + variable + "}}\"}]}}");

        Assert.Equal(expected, read!.Routine!.CheckInLinkDays);
    }

    [Fact]
    public async Task Propose_TooMuchWork_CountsWhatComesBackInTheLastMonth_AndSaysWhatCasaZenCanTake()
    {
        AddActivities(OrgA, nameof(ActivityType.CleaningDue), 5, Now.AddDays(-3));
        AddActivities(OrgA, nameof(ActivityType.CheckInLinkToSend), 3, Now.AddDays(-3));
        AddActivities(OrgA, nameof(ActivityType.BookingOverlap), 2, Now.AddDays(-3));
        AddActivities(OrgA, nameof(ActivityType.MessageToReply), 1, Now.AddDays(-3));
        AddActivities(OrgA, nameof(ActivityType.AlloggiatiDeadline), 9, Now.AddDays(-40));
        AddActivities(OrgB, nameof(ActivityType.MessageToReply), 8, Now.AddDays(-3));
        await _db.SaveChangesAsync();

        var read = await AskAsync("""{"outcome":"recurring"}""");
        _flags.Set(FeatureFlags.ScheduledMessages, false);
        var withoutLinks = await AskAsync("""{"outcome":"recurring"}""");

        Assert.Equal(
            [
                new RecurringWork("CleaningDue", 5, RecurringWorkAutomation.Cleaning),
                new RecurringWork("CheckInLinkToSend", 3, RecurringWorkAutomation.CheckInLink),
                new RecurringWork("BookingOverlap", 2, null),
            ],
            read!.Recurring!);
        Assert.Null(withoutLinks!.Recurring![1].Automation);
    }

    [Fact]
    public async Task Propose_WhatIsNotAvailable_IsNotOffered_AndContactDataNeverLeaves()
    {
        _flags.Set(FeatureFlags.ScheduledMessages, false);
        _flags.Set(FeatureFlags.GuestPortal, false);

        await AskAsync("""{"outcome":"recurring"}""", "Scrivi a mario.rossi@example.com");

        Assert.DoesNotContain("guest_portal_link", _asked!.SystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("check_in_link", _asked.SystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("AddTag", _asked.SystemPrompt, StringComparison.Ordinal);
        Assert.Contains("guest_name", _asked.SystemPrompt, StringComparison.Ordinal);
        Assert.DoesNotContain("mario.rossi", _asked.Prompt, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Propose_WithoutAProvider_IsNull()
    {
        Assert.Null(await AskAsync("", configured: false));
    }

    private Task<RoutineProposal?> AskAsync(string answer, string text = "Prova", bool configured = true)
    {
        var ai = new Mock<IAiProvider>(MockBehavior.Strict);
        ai.Setup(p => p.GenerateAsync(It.IsAny<AiRequest>(), AiModelTier.Standard, It.Is<string>(k => k.Contains(OrgA.ToString("N"))), It.IsAny<CancellationToken>()))
            .Callback((AiRequest request, AiModelTier _, string _, CancellationToken _) => _asked = request)
            .ReturnsAsync(new AiGenerationResult(answer, 1, 1, AiModelTier.Standard, false, configured));
        return new RoutineProposalService(
            _db, ai.Object, _flags, Microsoft.Extensions.Options.Options.Create(new GuestCheckInOptions()), new FixedTimeProvider(Now))
            .ProposeAsync(OrgA, [new RoutineConversationTurn(true, text)]);
    }

    private static string OnProperty(string name) =>
        "{\"outcome\":\"proposal\",\"routine\":{\"name\":\"a\",\"summary\":\"b\",\"event\":\"BookingNew\",\"property\":\"" + name
        + "\",\"actions\":[{\"type\":\"NotifyTeam\"}]}}";

    private void AddProperty(Guid orgId, string name) => _db.Properties.Add(new Property { Id = Guid.NewGuid(), OrgId = orgId, Name = name, OwnerId = "auth0|test" });

    private void AddActivities(Guid orgId, string type, int count, DateTimeOffset createdAt)
    {
        for (var i = 0; i < count; i++)
            _db.InternalActivities.Add(new InternalActivity { OrgId = orgId, ActivityType = type, CreatedAt = createdAt.UtcDateTime });
    }
}
