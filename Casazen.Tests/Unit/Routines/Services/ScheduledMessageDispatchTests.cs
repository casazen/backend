using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Octorate;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Services;

/// <summary>
/// E05/F07/US01/T03 (NF-71, ADR-022-R11): the one place that sends a scheduled message. One test for each rule that costs a guest, a host or the trust in the product if it is wrong: a message goes out once whichever
/// of the routine, the sweep and «Send now» reaches it first, the access code never leaves without the verification of the guest, what cannot go out is held back with ONE «To do» or skipped with an alert, and what
/// the channel answers is the state of the row.
/// </summary>
public class ScheduledMessageDispatchTests
{
    private static readonly Guid OrgA = ScheduledMessageRig.OrgA;

    private static DateTime Now => ScheduledMessageRig.Now.UtcDateTime;

    private static async Task<(Property Property, Booking Booking, MessageTemplate Template, Routine Routine, ScheduledMessage Row)> SeedAsync(
        ScheduledMessageRig rig,
        string body = "Ciao {{guest_name}}, benvenuto a {{property_name}}! (TEST)",
        BookingStatus status = BookingStatus.Confirmed,
        string guestCountry = "IT",
        ScheduledMessageStatus rowStatus = ScheduledMessageStatus.Scheduled,
        DateTime? plannedAt = null,
        string? siteProfileJson = null)
    {
        var property = await rig.SeedPropertyAsync(OrgA, siteProfileJson: siteProfileJson);
        var booking = await rig.SeedBookingAsync(property, status, guestCountry: guestCountry);
        var template = await rig.SeedTemplateAsync(OrgA, body);
        var routine = await rig.SeedRoutineAsync(OrgA, template);
        var row = await rig.SeedRowAsync(booking, routine, template, rowStatus, plannedAt);
        return (property, booking, template, routine, row);
    }

    private static async Task<ScheduledMessageDispatchResult> DispatchAsync(
        ScheduledMessageRig rig,
        Guid id,
        ScheduledMessageDispatchMode mode = ScheduledMessageDispatchMode.Routine,
        string? userId = null,
        DateTime? now = null)
    {
        await using var db = rig.NewDb();
        return await rig.Dispatcher(db).TryDispatchAsync(id, now ?? Now, mode, userId);
    }

    private static async Task AddPropertyAccessCodeAsync(ScheduledMessageRig rig, Property property)
    {
        await using var db = rig.NewDb();
        db.PropertyAccessCodes.Add(new PropertyAccessCode { OrgId = property.OrgId, PropertyId = property.Id, EncryptedCode = "1234" });
        await db.SaveChangesAsync();
    }

    [Fact]
    public async Task APlannedMessageGoesOutAtItsTime_ThroughTheChannel_WithTheKeyOfTheRow_AsAnAutomaticMessage()
    {
        var rig = new ScheduledMessageRig();
        var (_, booking, _, _, row) = await SeedAsync(rig);

        var result = await DispatchAsync(rig, row.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Sent, result.Outcome);
        var sent = Assert.Single(rig.Sent);
        Assert.Equal("Ciao Giulia, benvenuto a Casa Rosa (TEST)! (TEST)", sent.Text);
        Assert.Equal($"sm-{row.Id:N}", sent.Key);
        Assert.Equal(MessageOrigin.Automation, sent.Origin);
        Assert.Null(sent.UserId);
        Assert.Equal(OrgA, sent.Scope.OrgId);
        Assert.True(sent.Scope.IsOrgWide);

        var saved = await rig.RowAsync(row.Id);
        Assert.Equal(ScheduledMessageStatus.Sent, saved.Status);
        Assert.Equal(Now, saved.SentAt);
        Assert.Equal($"direct:{booking.Id:D}", saved.SentThreadKey);
        Assert.False(saved.OutsideHours);
        Assert.Null(saved.LastCheckedAt);
        Assert.Equal(1, saved.Attempts);
    }

    [Fact]
    public async Task ScheduledMessage_ConcurrentTriggers_SendOnce_Test()
    {
        var sequential = new ScheduledMessageRig();
        var (_, _, _, _, first) = await SeedAsync(sequential);

        var routine = await DispatchAsync(sequential, first.Id, ScheduledMessageDispatchMode.Routine);
        var sweep = await DispatchAsync(sequential, first.Id, ScheduledMessageDispatchMode.Sweep);
        var sendNow = await DispatchAsync(sequential, first.Id, ScheduledMessageDispatchMode.SendNow, "auth0|owner");

        Assert.Equal(ScheduledMessageDispatchOutcome.Sent, routine.Outcome);
        Assert.Equal(ScheduledMessageDispatchOutcome.NothingToDo, sweep.Outcome);
        Assert.Equal(ScheduledMessageDispatchOutcome.NothingToDo, sendNow.Outcome);
        Assert.Single(sequential.Sent);
        Assert.Equal(1, sequential.Delivered);

        var racing = new ScheduledMessageRig();
        var (_, _, _, _, second) = await SeedAsync(racing);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        racing.SendGate = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        var underWay = DispatchAsync(racing, second.Id, ScheduledMessageDispatchMode.Routine);
        await entered.Task;

        var meanwhileSweep = await DispatchAsync(racing, second.Id, ScheduledMessageDispatchMode.Sweep);
        var meanwhileSendNow = await DispatchAsync(racing, second.Id, ScheduledMessageDispatchMode.SendNow, "auth0|owner");
        release.SetResult();
        var underWayResult = await underWay;

        Assert.Equal(ScheduledMessageDispatchOutcome.Sent, underWayResult.Outcome);
        Assert.Equal(ScheduledMessageDispatchOutcome.InProgress, meanwhileSweep.Outcome);
        Assert.Equal(ScheduledMessageDispatchOutcome.InProgress, meanwhileSendNow.Outcome);
        Assert.Single(racing.Sent);
        Assert.Equal(1, racing.Delivered);
        Assert.Equal(ScheduledMessageStatus.Sent, (await racing.RowAsync(second.Id)).Status);
    }

    [Fact]
    public async Task AMessageThatWasWrittenWhenTheClaimLapsed_IsNotWrittenAgain_ByTheKeyOfTheRow()
    {
        var rig = new ScheduledMessageRig();
        var (_, _, _, _, row) = await SeedAsync(rig);
        await DispatchAsync(rig, row.Id);

        await using (var db = rig.NewDb())
        {
            var undone = await db.ScheduledMessages.SingleAsync(m => m.Id == row.Id);
            undone.Status = ScheduledMessageStatus.Scheduled;
            undone.SentAt = null;
            undone.LastCheckedAt = Now.AddMinutes(-10);
            await db.SaveChangesAsync();
        }

        var again = await DispatchAsync(rig, row.Id, ScheduledMessageDispatchMode.Sweep);

        Assert.Equal(ScheduledMessageDispatchOutcome.Sent, again.Outcome);
        Assert.Equal(1, rig.Delivered);
        Assert.All(rig.Sent, s => Assert.Equal($"sm-{row.Id:N}", s.Key));
    }

    [Fact]
    public async Task ARowHeldByASendUnderWay_IsNotSentASecondTime_UntilTheClaimLapses()
    {
        var rig = new ScheduledMessageRig();
        var (_, _, _, _, row) = await SeedAsync(rig);
        await using (var db = rig.NewDb())
        {
            var held = await db.ScheduledMessages.SingleAsync(m => m.Id == row.Id);
            held.LastCheckedAt = Now.AddSeconds(-30);
            await db.SaveChangesAsync();
        }

        var inProgress = await DispatchAsync(rig, row.Id, ScheduledMessageDispatchMode.SendNow, "auth0|owner");
        Assert.Equal(ScheduledMessageDispatchOutcome.InProgress, inProgress.Outcome);
        Assert.Empty(rig.Sent);

        var later = await DispatchAsync(rig, row.Id, ScheduledMessageDispatchMode.Sweep, now: Now.Add(ScheduledMessageRules.ClaimLease));
        Assert.Equal(ScheduledMessageDispatchOutcome.Sent, later.Outcome);
        Assert.Single(rig.Sent);
    }

    [Fact]
    public async Task ScheduledMessage_AccessCode_NeverSentWithoutVerification_Test()
    {
        var rig = new ScheduledMessageRig { AccessCode = null };
        var (property, booking, template, _, row) = await SeedAsync(rig, "Il codice è {{access_code}} (TEST)");
        await AddPropertyAccessCodeAsync(rig, property);
        var otherRoutine = await rig.SeedRoutineAsync(OrgA, template, eventConfig: """{"days":2}""");
        var other = await rig.SeedRowAsync(booking, otherRoutine, template);

        var first = await DispatchAsync(rig, row.Id);
        var second = await DispatchAsync(rig, other.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Blocked, first.Outcome);
        Assert.Equal(ScheduledMessageReasons.IdNotVerified, first.Code);
        Assert.Equal(ScheduledMessageDispatchOutcome.Blocked, second.Outcome);
        Assert.Empty(rig.Sent);
        Assert.Equal(0, rig.Delivered);
        Assert.Equal(ScheduledMessageStatus.Blocked, (await rig.RowAsync(row.Id)).Status);
        Assert.Equal(ScheduledMessageReasons.IdNotVerified, (await rig.RowAsync(row.Id)).BlockedReason);
        var todo = Assert.Single(await rig.OpenTodosAsync(booking.Id));
        Assert.Equal(ActivityAction.FixScheduledMessage, todo.Action);
        Assert.Equal(nameof(ActivityType.ScheduledMessageIssue), todo.ActivityType);
        Assert.Equal(todo.Id, (await rig.RowAsync(row.Id)).ActivityId);
        Assert.Equal(todo.Id, (await rig.RowAsync(other.Id)).ActivityId);

        Assert.Equal(4, (await rig.BellAsync()).Count);
        Assert.Equal(2, rig.Push.Queued.Count);
        Assert.All(
            rig.Push.Queued,
            p =>
            {
                Assert.Equal(PushTypes.ScheduledMessageIssue, p.Payload.Type);
                Assert.Equal(booking.Id, p.Payload.BookingId);
                Assert.Equal(PushRoutes.Booking(booking.Id), p.Payload.Route);
                Assert.Equal(ScheduledMessageRig.Manager, p.Audience.UserId);
                Assert.DoesNotContain("4321", p.Payload.Body, StringComparison.Ordinal);
            });

        // A retry of the sweep that still finds the guest not verified raises nothing more.
        await using (var db = rig.NewDb())
            await rig.Dispatcher(db).SweepAsync(Now.AddMinutes(20));
        Assert.Single(await rig.OpenTodosAsync(booking.Id));
        Assert.Equal(4, (await rig.BellAsync()).Count);

        rig.AccessCode = "4321";
        await using (var db = rig.NewDb())
            await rig.Dispatcher(db).SweepAsync(Now.AddMinutes(40));
        Assert.All(rig.Released, channel => Assert.Equal(AccessCodeReleaseChannels.GuestArea, channel));
        Assert.All(rig.Sent, s => Assert.Equal("Il codice è 4321 (TEST)", s.Text));
        Assert.Equal(2, rig.Delivered);
        Assert.Empty(await rig.OpenTodosAsync(booking.Id));
        Assert.All(await rig.RowsAsync(booking.Id), r => Assert.Equal(ScheduledMessageStatus.Sent, r.Status));
    }

    [Fact]
    public async Task APropertyWithNoCodeSet_BlocksTheMessageAsAMissingVariable_NotAsAGuestNotVerified()
    {
        var rig = new ScheduledMessageRig { AccessCode = "4321" };
        var (_, _, _, _, row) = await SeedAsync(rig, "Il codice è {{access_code}} (TEST)");

        var result = await DispatchAsync(rig, row.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Blocked, result.Outcome);
        Assert.Equal("variable_missing:access_code", result.Code);
        Assert.Empty(rig.Released);
        Assert.Empty(rig.Sent);
    }

    [Fact]
    public async Task AVariableTheBookingHasNoValueFor_HoldsTheMessageBack_WithOneTodoAndOneAlert_AndTheSweepSendsItOnceTheDataIsThere()
    {
        var rig = new ScheduledMessageRig();
        var (property, booking, _, _, row) = await SeedAsync(rig, "Come arrivare: {{check_in_method}} (TEST)");

        var blocked = await DispatchAsync(rig, row.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Blocked, blocked.Outcome);
        Assert.Equal("variable_missing:check_in_method", blocked.Code);
        Assert.Empty(rig.Sent);
        var saved = await rig.RowAsync(row.Id);
        Assert.Equal(ScheduledMessageStatus.Blocked, saved.Status);
        Assert.Equal(row.PlannedAtUtc, saved.PlannedAtUtc);
        Assert.Single(await rig.OpenTodosAsync(booking.Id));
        Assert.Equal(2, (await rig.BellAsync()).Count);

        await using (var early = rig.NewDb())
            Assert.Equal(0, await rig.Dispatcher(early).SweepAsync(Now.AddMinutes(5)));

        await using (var db = rig.NewDb())
        {
            var tracked = await db.Properties.SingleAsync(p => p.Id == property.Id);
            tracked.SiteProfileJson = """{"checkInMethod":{"it":"ritiro delle chiavi nella cassetta (TEST)"}}""";
            await db.SaveChangesAsync();
        }

        await using (var db = rig.NewDb())
            Assert.Equal(1, await rig.Dispatcher(db).SweepAsync(Now.AddMinutes(20)));

        Assert.Equal("Come arrivare: ritiro delle chiavi nella cassetta (TEST) (TEST)", Assert.Single(rig.Sent).Text);
        Assert.Equal(ScheduledMessageStatus.Sent, (await rig.RowAsync(row.Id)).Status);
        Assert.Empty(await rig.OpenTodosAsync(booking.Id));
        Assert.Equal(2, (await rig.BellAsync()).Count);
    }

    [Fact]
    public async Task ABlockedMessageWhoseTodoCouldNotBeRaised_GetsItAtTheNextPass_WithoutAnotherAlert()
    {
        var rig = new ScheduledMessageRig();
        var raised = Guid.NewGuid();
        var todos = new Mock<IInternalActivityService>();
        todos
            .SetupSequence(t => t.CreateAsync(It.IsAny<CreateTodoRequest>(), It.IsAny<CancellationToken>()))
            .ThrowsAsync(new InvalidOperationException("the database hiccuped"))
            .ReturnsAsync(raised);
        rig.ActivitiesDouble = todos.Object;
        var (_, _, _, _, row) = await SeedAsync(rig, "Come arrivare: {{check_in_method}} (TEST)");

        var first = await DispatchAsync(rig, row.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Blocked, first.Outcome);
        Assert.Null((await rig.RowAsync(row.Id)).ActivityId);
        Assert.Equal(2, (await rig.BellAsync()).Count);

        await using (var db = rig.NewDb())
            await rig.Dispatcher(db).SweepAsync(Now.AddMinutes(20));
        Assert.Equal(raised, (await rig.RowAsync(row.Id)).ActivityId);
        Assert.Equal(2, (await rig.BellAsync()).Count);

        await using (var db = rig.NewDb())
            await rig.Dispatcher(db).SweepAsync(Now.AddMinutes(40));
        todos.Verify(t => t.CreateAsync(It.IsAny<CreateTodoRequest>(), It.IsAny<CancellationToken>()), Times.Exactly(2));
        Assert.Equal(2, (await rig.BellAsync()).Count);
    }

    [Fact]
    public async Task TheDatesAndTheTimesOfTheStay_AreWrittenInTheLanguageOfTheGuest_AsTheComposerWritesThem()
    {
        var italian = new ScheduledMessageRig();
        var (_, _, _, _, italianRow) = await SeedAsync(italian, "Arrivo il {{check_in_date}} dalle {{check_in_time}}, partenza il {{check_out_date}} entro le {{check_out_time}} (TEST)");
        await DispatchAsync(italian, italianRow.Id);
        Assert.Equal("Arrivo il 20 novembre 2026 dalle 15:00, partenza il 23 novembre 2026 entro le 10:00 (TEST)", Assert.Single(italian.Sent).Text);

        var english = new ScheduledMessageRig();
        var (_, _, _, _, englishRow) = await SeedAsync(english, "Arrivo il {{check_in_date}} (TEST)", guestCountry: "GB");
        await english.SeedTemplateAsync(OrgA, "Arrival on {{check_in_date}} (TEST)", language: "en");
        await DispatchAsync(english, englishRow.Id);
        Assert.Equal("Arrival on 20 November 2026 (TEST)", Assert.Single(english.Sent).Text);
    }

    [Fact]
    public async Task TheCheckInLink_IsIssuedAtTheMomentOfTheSend_Once_AndNeverInAPreview()
    {
        var rig = new ScheduledMessageRig();
        var (_, booking, _, _, row) = await SeedAsync(rig, "Check-in: {{check_in_link}} (TEST)");

        await using (var db = rig.NewDb())
        {
            var view = Assert.Single(await rig.Service(db).ListForBookingAsync(new HostScope(OrgA), booking.Id));
            Assert.Equal("Check-in: [check_in_link] (TEST)", view.Text);
            Assert.Empty(view.MissingVariables);
        }

        rig.CheckIn.Verify(c => c.IssueLinkAsync(It.IsAny<Guid>(), It.IsAny<Guid>()), Times.Never);
        Assert.Empty(rig.Released);

        var result = await DispatchAsync(rig, row.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Sent, result.Outcome);
        var text = Assert.Single(rig.Sent).Text!;
        Assert.StartsWith("Check-in: https://", text, StringComparison.Ordinal);
        Assert.EndsWith("/checkin/token-1 (TEST)", text, StringComparison.Ordinal);
        rig.CheckIn.Verify(c => c.IssueLinkAsync(booking.Id, OrgA), Times.Once);
    }

    [Fact]
    public async Task ThePortalLink_IsMadeAtTheMomentOfTheSend_AndNeverInAPreview()
    {
        var rig = new ScheduledMessageRig();
        rig.Flags.Set(FeatureFlags.GuestPortal, true);
        var (_, booking, _, _, row) = await SeedAsync(rig, "Portale: {{guest_portal_link}} (TEST)");
        rig.StayLinks.Setup(l => l.UrlAsync(OrgA, booking.Id, It.IsAny<CancellationToken>())).ReturnsAsync("https://example.com/s/TEST");

        await using (var db = rig.NewDb())
        {
            var view = Assert.Single(await rig.Service(db).ListForBookingAsync(new HostScope(OrgA), booking.Id));
            Assert.Equal("Portale: [guest_portal_link] (TEST)", view.Text);
            Assert.Empty(view.MissingVariables);
        }

        rig.StayLinks.Verify(l => l.UrlAsync(It.IsAny<Guid>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);

        var result = await DispatchAsync(rig, row.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Sent, result.Outcome);
        Assert.Equal("Portale: https://example.com/s/TEST (TEST)", Assert.Single(rig.Sent).Text);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ThePortalLink_WithoutThePortalOrWithoutALink_TheMessageIsNotSent(bool portalOn)
    {
        var rig = new ScheduledMessageRig();
        rig.Flags.Set(FeatureFlags.GuestPortal, portalOn);
        var (_, _, _, _, row) = await SeedAsync(rig, "Portale: {{guest_portal_link}} (TEST)");

        var result = await DispatchAsync(rig, row.Id);

        Assert.NotEqual(ScheduledMessageDispatchOutcome.Sent, result.Outcome);
        Assert.Empty(rig.Sent);
    }

    [Fact]
    public async Task TheTextIsTheTemplateInTheLanguageOfTheGuest_ElseItalian()
    {
        var german = new ScheduledMessageRig();
        var (_, _, _, _, germanRow) = await SeedAsync(german, "Ciao {{guest_name}}! (TEST)", guestCountry: "DE");
        await german.SeedTemplateAsync(OrgA, "Hallo {{guest_name}}! (TEST)", language: "de");
        await DispatchAsync(german, germanRow.Id);
        Assert.Equal("Hallo Giulia! (TEST)", Assert.Single(german.Sent).Text);

        var french = new ScheduledMessageRig();
        var (_, _, _, _, frenchRow) = await SeedAsync(french, "Ciao {{guest_name}}! (TEST)", guestCountry: "FR");
        await DispatchAsync(french, frenchRow.Id);
        Assert.Equal("Ciao Giulia! (TEST)", Assert.Single(french.Sent).Text);
    }

    [Fact]
    public async Task TheEditOfTheHostWinsOverTheTemplate_AndItsVariablesAreFilled()
    {
        var rig = new ScheduledMessageRig();
        var (_, booking, template, _, _) = await SeedAsync(rig, "Ciao {{guest_name}}! (TEST)");
        var routine = await rig.SeedRoutineAsync(OrgA, template, eventConfig: """{"days":3}""");
        var row = await rig.SeedRowAsync(booking, routine, template, textOverride: "Solo per te, {{guest_name}} (TEST)");

        await DispatchAsync(rig, row.Id);

        Assert.Equal("Solo per te, Giulia (TEST)", Assert.Single(rig.Sent).Text);
    }

    [Fact]
    public async Task ARefusalOfTheRulesOfTheChannel_IsASkipOfTheSystem_ToldToEveryoneWhoReachesTheProperty()
    {
        var rig = new ScheduledMessageRig { SendThrows = new DomainRuleException(MessageChannelRules.ContactDetailsCode, "MessageChannelRuleViolation") };
        var (_, booking, _, _, row) = await SeedAsync(rig);

        var result = await DispatchAsync(rig, row.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Skipped, result.Outcome);
        Assert.Equal(ScheduledMessageReasons.ChannelRule, result.Code);
        var saved = await rig.RowAsync(row.Id);
        Assert.Equal(ScheduledMessageStatus.Skipped, saved.Status);
        Assert.Equal(ScheduledMessageReasons.ChannelRule, saved.SkipReason);
        Assert.Null(saved.SkippedByUserId);
        Assert.Equal(2, (await rig.BellAsync()).Count);
        Assert.Equal(ScheduledMessageRig.Manager, Assert.Single(rig.Push.Queued).Audience.UserId);
        Assert.Empty(await rig.OpenTodosAsync(booking.Id));
        var context = Assert.Single(rig.Contexts);
        Assert.Equal(NotificationEventType.ScheduledMessageIssue, context.EventType);
        Assert.Equal(row.PropertyId, context.PropertyId);
    }

    [Theory]
    [InlineData("mapping_not_confirmed", ScheduledMessageReasons.MappingNotConfirmed)]
    [InlineData("contact_info_unavailable", ScheduledMessageReasons.ContactUnavailable)]
    [InlineData("no_contact_channel", ScheduledMessageReasons.ContactUnavailable)]
    [InlineData("thread_closed", ScheduledMessageReasons.ContactUnavailable)]
    public async Task AGuestTheChannelCannotReach_IsASkipOfTheSystem_WithTheReasonOfTheRefusal(string code, string reason)
    {
        var rig = new ScheduledMessageRig { SendThrows = new DomainConflictException(code, "AnyKey") };
        var (_, _, _, _, row) = await SeedAsync(rig);

        var result = await DispatchAsync(rig, row.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Skipped, result.Outcome);
        Assert.Equal(reason, (await rig.RowAsync(row.Id)).SkipReason);
    }

    [Fact]
    public async Task WithNoWayToTheGuest_NothingIsSent_AndTheRowIsSkippedBeforeTheCodeIsReleasedOrALinkIssued()
    {
        var rig = new ScheduledMessageRig
        {
            AccessCode = "4321",
            Channel = new MessageContactOptions(MessageContactChannel.None, null, MessageContactOptions.NoConversationReason, false, false),
        };
        var (property, _, _, _, row) = await SeedAsync(rig, "Il codice è {{access_code}} e il link {{check_in_link}} (TEST)");
        await AddPropertyAccessCodeAsync(rig, property);

        var result = await DispatchAsync(rig, row.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Skipped, result.Outcome);
        Assert.Equal(ScheduledMessageReasons.ContactUnavailable, result.Code);
        Assert.Empty(rig.Sent);
        Assert.Empty(rig.Released);
        rig.CheckIn.Verify(c => c.IssueLinkAsync(It.IsAny<Guid>(), It.IsAny<Guid>()), Times.Never);
    }

    [Fact]
    public async Task AMessageSentOutsideTheSendWindow_StillGoes_IsFlagged_AndTheOthersAreTold_NotThePersonWhoAskedForIt()
    {
        var rig = new ScheduledMessageRig();
        var (_, _, _, _, row) = await SeedAsync(rig);
        var night = new DateTime(2026, 11, 18, 21, 30, 0, DateTimeKind.Utc);

        var result = await DispatchAsync(rig, row.Id, ScheduledMessageDispatchMode.SendNow, ScheduledMessageRig.Owner, night);

        Assert.Equal(ScheduledMessageDispatchOutcome.Sent, result.Outcome);
        Assert.Single(rig.Sent);
        var saved = await rig.RowAsync(row.Id);
        Assert.True(saved.OutsideHours);
        var bell = Assert.Single(await rig.BellAsync());
        Assert.Equal(ScheduledMessageRig.Manager, bell.UserId);
    }

    [Fact]
    public async Task ARoutineThatFiresBeforeTheTimeOfTheMessage_LeavesItToTheSweep()
    {
        var rig = new ScheduledMessageRig();
        var (_, _, _, _, row) = await SeedAsync(rig, plannedAt: Now.AddHours(10));

        var result = await DispatchAsync(rig, row.Id, ScheduledMessageDispatchMode.Routine);

        Assert.Equal(ScheduledMessageDispatchOutcome.NotDue, result.Outcome);
        Assert.Empty(rig.Sent);
        var saved = await rig.RowAsync(row.Id);
        Assert.Equal(0, saved.Attempts);
        Assert.Null(saved.LastCheckedAt);
    }

    [Fact]
    public async Task AMessageTheChannelRefused_Fails_AndTheNextTryUsesTheNextKey_UntilTheTriesAreUsed()
    {
        var threadId = Guid.NewGuid();
        var rig = new ScheduledMessageRig { Channel = new MessageContactOptions(MessageContactChannel.Ota, MessageThreadKey.ForOta(threadId), null, false, false) };
        var (_, booking, _, _, row) = await SeedAsync(rig);
        rig.Refuse($"sm-{row.Id:N}");

        var failed = await DispatchAsync(rig, row.Id);
        Assert.Equal(ScheduledMessageDispatchOutcome.Failed, failed.Outcome);
        Assert.Equal("octorate_request_rejected", failed.Code);
        Assert.Equal(ScheduledMessageStatus.Failed, (await rig.RowAsync(row.Id)).Status);
        Assert.Empty(await rig.OpenTodosAsync(booking.Id));

        await using (var db = rig.NewDb())
        {
            db.OtaMessages.Add(new OtaMessage { OrgId = OrgA, ThreadId = threadId, Direction = OtaMessageDirection.Outbound, Text = "x", IdempotencyKey = $"sm-{row.Id:N}", DeliveryState = OtaMessageDeliveryState.Error });
            await db.SaveChangesAsync();
        }

        await using (var db = rig.NewDb())
            Assert.Equal(1, await rig.Dispatcher(db).SweepAsync(Now.AddMinutes(20)));

        Assert.Equal(new[] { $"sm-{row.Id:N}", $"sm-{row.Id:N}-2" }, rig.Sent.Select(s => s.Key));
        var sent = await rig.RowAsync(row.Id);
        Assert.Equal(ScheduledMessageStatus.Sent, sent.Status);
        Assert.Equal(2, sent.Attempts);
    }

    [Fact]
    public async Task AMessageThatWaitedBlockedForDays_HasAllItsTriesLeft_WhenItGoesOut()
    {
        var threadId = Guid.NewGuid();
        var rig = new ScheduledMessageRig { Channel = new MessageContactOptions(MessageContactChannel.Ota, MessageThreadKey.ForOta(threadId), null, false, false) };
        var (property, _, _, _, row) = await SeedAsync(rig, "Come arrivare: {{check_in_method}} (TEST)");
        await DispatchAsync(rig, row.Id);
        for (var pass = 1; pass <= 6; pass++)
        {
            await using var db = rig.NewDb();
            await rig.Dispatcher(db).SweepAsync(Now.AddMinutes(20 * pass));
        }

        Assert.Equal((ScheduledMessageStatus.Blocked, 0), ((await rig.RowAsync(row.Id)).Status, (await rig.RowAsync(row.Id)).Attempts));

        await using (var db = rig.NewDb())
        {
            (await db.Properties.SingleAsync(p => p.Id == property.Id)).SiteProfileJson = """{"checkInMethod":{"it":"ritiro delle chiavi (TEST)"}}""";
            await db.SaveChangesAsync();
        }

        rig.Refuse($"sm-{row.Id:N}");
        await using (var db = rig.NewDb())
            Assert.Equal(1, await rig.Dispatcher(db).SweepAsync(Now.AddMinutes(200)));
        var failed = await rig.RowAsync(row.Id);
        Assert.Equal((ScheduledMessageStatus.Failed, 1), (failed.Status, failed.Attempts));

        await using (var db = rig.NewDb())
            Assert.Equal(1, await rig.Dispatcher(db).SweepAsync(Now.AddMinutes(220)));
        var again = await rig.RowAsync(row.Id);
        Assert.Equal((ScheduledMessageStatus.Failed, 2), (again.Status, again.Attempts));
        Assert.Equal(2, (await rig.BellAsync()).Count);
    }

    [Fact]
    public async Task AnOutcomeNobodyKnows_IsAFailedTry_NeverASentMessage_AndTheKeyFindsTheMessageSoNothingIsWrittenTwice()
    {
        var rig = new ScheduledMessageRig { State = OtaMessageDeliveryState.ManualVerify };
        var (_, _, _, _, row) = await SeedAsync(rig);

        var first = await DispatchAsync(rig, row.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Failed, first.Outcome);
        Assert.Equal("manual_verify", first.Code);
        var tried = await rig.RowAsync(row.Id);
        Assert.Equal(ScheduledMessageStatus.Failed, tried.Status);
        Assert.Equal("manual_verify", tried.BlockedReason);
        Assert.Equal(1, tried.Attempts);
        Assert.Null(tried.SentAt);

        await using (var db = rig.NewDb())
            Assert.Equal(1, await rig.Dispatcher(db).SweepAsync(Now.AddMinutes(20)));

        Assert.Equal(1, rig.Delivered);
        Assert.Equal(2, (await rig.RowAsync(row.Id)).Attempts);

        rig.State = OtaMessageDeliveryState.Sent;
        await using (var db = rig.NewDb())
            Assert.Equal(1, await rig.Dispatcher(db).SweepAsync(Now.AddMinutes(40)));

        var sent = await rig.RowAsync(row.Id);
        Assert.Equal(ScheduledMessageStatus.Sent, sent.Status);
        Assert.Null(sent.BlockedReason);
        Assert.NotNull(sent.SentAt);
        Assert.Equal(1, rig.Delivered);
    }

    [Theory]
    [InlineData(OtaMessageDeliveryState.ManualVerify, "manual_verify")]
    [InlineData(OtaMessageDeliveryState.Created, "message_unconfirmed")]
    [InlineData(OtaMessageDeliveryState.WaitingAuthorization, "message_unconfirmed")]
    public async Task AMessageTheChannelHoldsButHasNotTaken_IsNotSent_AndTheHostIsToldWhenTheTriesAreUsed(OtaMessageDeliveryState state, string code)
    {
        var rig = new ScheduledMessageRig { State = state };
        var (_, booking, _, _, row) = await SeedAsync(rig);

        await DispatchAsync(rig, row.Id);
        for (var pass = 1; pass < ScheduledMessageRules.MaxSendAttempts; pass++)
        {
            await using var db = rig.NewDb();
            await rig.Dispatcher(db).SweepAsync(Now.AddMinutes(20 * pass));
        }

        var saved = await rig.RowAsync(row.Id);
        Assert.Equal(ScheduledMessageStatus.Failed, saved.Status);
        Assert.Equal(ScheduledMessageRules.MaxSendAttempts, saved.Attempts);
        Assert.Equal(code, saved.BlockedReason);
        Assert.Equal(1, rig.Delivered);
        Assert.Single(await rig.OpenTodosAsync(booking.Id));
        Assert.Equal(2, (await rig.BellAsync()).Count);

        await using (var db = rig.NewDb())
            Assert.Equal(0, await rig.Dispatcher(db).SweepAsync(Now.AddMinutes(200)));
    }

    [Theory]
    [InlineData(OtaMessageDeliveryState.ManualVerify, "manual_verify")]
    [InlineData(OtaMessageDeliveryState.Created, "message_unconfirmed")]
    [InlineData(OtaMessageDeliveryState.WaitingAuthorization, "message_unconfirmed")]
    public async Task AMessageTheMessageLayerAlreadyHolds_IsNotMarkedSentWhenItIsNotSent_AndNothingIsIssuedTakenOrSentAgain(OtaMessageDeliveryState state, string code)
    {
        var threadId = Guid.NewGuid();
        var rig = new ScheduledMessageRig { Channel = new MessageContactOptions(MessageContactChannel.Ota, MessageThreadKey.ForOta(threadId), null, false, false), AccessCode = "4321" };
        var (property, _, _, _, row) = await SeedAsync(rig, "Check-in: {{check_in_link}}, codice {{access_code}} (TEST)");
        await AddPropertyAccessCodeAsync(rig, property);
        await using (var db = rig.NewDb())
        {
            db.OtaMessages.Add(new OtaMessage { OrgId = OrgA, ThreadId = threadId, Direction = OtaMessageDirection.Outbound, Text = "x", IdempotencyKey = $"sm-{row.Id:N}", DeliveryState = state });
            await db.SaveChangesAsync();
        }

        var result = await DispatchAsync(rig, row.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Failed, result.Outcome);
        Assert.Equal(code, result.Code);
        Assert.Empty(rig.Sent);
        rig.CheckIn.Verify(c => c.IssueLinkAsync(It.IsAny<Guid>(), It.IsAny<Guid>()), Times.Never);
        Assert.Empty(rig.Taken);
        Assert.Empty(rig.Released);
        Assert.Equal((ScheduledMessageStatus.Failed, 1), ((await rig.RowAsync(row.Id)).Status, (await rig.RowAsync(row.Id)).Attempts));
    }

    [Fact]
    public async Task AFailureNobodyExpected_IsRecordedOnTheRow_AndThrown()
    {
        var rig = new ScheduledMessageRig { SendThrows = new InvalidOperationException("boom") };
        var (_, _, _, _, row) = await SeedAsync(rig);

        await Assert.ThrowsAsync<InvalidOperationException>(() => DispatchAsync(rig, row.Id));

        var saved = await rig.RowAsync(row.Id);
        Assert.Equal(ScheduledMessageStatus.Failed, saved.Status);
        Assert.Equal(ScheduledMessageDispatcher.UnexpectedErrorCode, saved.BlockedReason);
        Assert.Null(saved.LastCheckedAt);
    }

    [Theory]
    [InlineData(BookingStatus.Cancelled)]
    [InlineData(BookingStatus.Pending)]
    public async Task ABookingThatDoesNotHappen_CancelsTheMessage_AndSendsNothing(BookingStatus status)
    {
        var rig = new ScheduledMessageRig();
        var (_, _, _, _, row) = await SeedAsync(rig, status: status);

        var result = await DispatchAsync(rig, row.Id, ScheduledMessageDispatchMode.SendNow, "auth0|owner");

        Assert.Equal(ScheduledMessageDispatchOutcome.Cancelled, result.Outcome);
        Assert.Empty(rig.Sent);
        var saved = await rig.RowAsync(row.Id);
        Assert.Equal(ScheduledMessageStatus.Cancelled, saved.Status);
        Assert.Equal(ScheduledMessageReasons.BookingCancelled, saved.SkipReason);
    }

    [Fact]
    public async Task ARoutineSwitchedOffOrInTestMode_CancelsTheMessage_AndSendsNothing()
    {
        var rig = new ScheduledMessageRig();
        var (_, _, _, routine, row) = await SeedAsync(rig);
        await using (var db = rig.NewDb())
        {
            (await db.Routines.SingleAsync(r => r.Id == routine.Id)).Active = false;
            await db.SaveChangesAsync();
        }

        var result = await DispatchAsync(rig, row.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Cancelled, result.Outcome);
        Assert.Equal(ScheduledMessageReasons.RoutineInactive, (await rig.RowAsync(row.Id)).SkipReason);
        Assert.Empty(rig.Sent);
    }

    [Theory]
    [InlineData(FeatureFlags.ScheduledMessages)]
    [InlineData(FeatureFlags.Routines)]
    public async Task WithTheModuleOfTheMessagesOrOfTheRoutinesClosed_NothingIsSent_ByAnyActor(string flag)
    {
        var rig = new ScheduledMessageRig();
        rig.Flags.Set(flag, false);
        var (_, _, _, _, row) = await SeedAsync(rig);

        Assert.Equal(ScheduledMessageDispatchOutcome.NothingToDo, (await DispatchAsync(rig, row.Id)).Outcome);
        Assert.Equal(ScheduledMessageDispatchOutcome.NothingToDo, (await DispatchAsync(rig, row.Id, ScheduledMessageDispatchMode.SendNow, "auth0|owner")).Outcome);
        await using (var db = rig.NewDb())
            Assert.Equal(0, await rig.Dispatcher(db).SweepAsync(Now.AddDays(1)));

        Assert.Empty(rig.Sent);
        Assert.Equal(ScheduledMessageStatus.Scheduled, (await rig.RowAsync(row.Id)).Status);
    }

    [Fact]
    public async Task AHeldMessageWhoseStayMovedToLater_WaitsForItsNewTime_AndOnlyTheHostCanSendItBefore()
    {
        var rig = new ScheduledMessageRig();
        var (_, _, _, _, row) = await SeedAsync(rig, rowStatus: ScheduledMessageStatus.Blocked, plannedAt: Now.AddDays(3));

        await using (var db = rig.NewDb())
            Assert.Equal(0, await rig.Dispatcher(db).SweepAsync(Now.AddHours(1)));
        Assert.Equal(ScheduledMessageDispatchOutcome.NotDue, (await DispatchAsync(rig, row.Id, ScheduledMessageDispatchMode.Sweep, now: Now.AddHours(1))).Outcome);
        Assert.Equal(ScheduledMessageDispatchOutcome.NotDue, (await DispatchAsync(rig, row.Id, ScheduledMessageDispatchMode.Routine, now: Now.AddHours(1))).Outcome);
        Assert.Empty(rig.Sent);

        var sendNow = await DispatchAsync(rig, row.Id, ScheduledMessageDispatchMode.SendNow, ScheduledMessageRig.Owner);
        Assert.Equal(ScheduledMessageDispatchOutcome.Sent, sendNow.Outcome);
        Assert.Single(rig.Sent);
    }

    private const string StayOfMoreThanThreeNights = """{"version":"1.0","groups":[{"operator":"AND","rules":[{"fieldId":"stayDuration","operator":"greaterThan","value":3}]}]}""";

    private const string StayOfMoreThanTwoNights = """{"version":"1.0","groups":[{"operator":"AND","rules":[{"fieldId":"stayDuration","operator":"greaterThan","value":2}]}]}""";

    [Fact]
    public async Task TheConditionOfTheRoutine_IsReadAsTheEngineReadsIt_AndAStayThatDoesNotMeetItGetsNothing()
    {
        var rig = new ScheduledMessageRig();
        var property = await rig.SeedPropertyAsync(OrgA);
        var template = await rig.SeedTemplateAsync(OrgA, "Ciao {{guest_name}}! (TEST)");
        var strict = await rig.SeedRoutineAsync(OrgA, template, conditionJson: StayOfMoreThanThreeNights);
        var loose = await rig.SeedRoutineAsync(OrgA, template, eventConfig: """{"days":2}""", conditionJson: StayOfMoreThanTwoNights);
        var booking = await rig.SeedBookingAsync(property);
        var refused = await rig.SeedRowAsync(booking, strict, template);
        var accepted = await rig.SeedRowAsync(booking, loose, template);
        var forced = await rig.SeedRowAsync(await rig.SeedBookingAsync(property), strict, template);

        var no = await DispatchAsync(rig, refused.Id, ScheduledMessageDispatchMode.Sweep);
        var yes = await DispatchAsync(rig, accepted.Id, ScheduledMessageDispatchMode.Sweep);
        var host = await DispatchAsync(rig, forced.Id, ScheduledMessageDispatchMode.SendNow, ScheduledMessageRig.Owner);

        Assert.Equal(ScheduledMessageDispatchOutcome.Cancelled, no.Outcome);
        var saved = await rig.RowAsync(refused.Id);
        Assert.Equal(ScheduledMessageStatus.Cancelled, saved.Status);
        Assert.Equal(ScheduledMessageReasons.ConditionNotMet, saved.SkipReason);
        Assert.Equal(ScheduledMessageDispatchOutcome.Sent, yes.Outcome);
        Assert.Equal(ScheduledMessageDispatchOutcome.Sent, host.Outcome);
        Assert.Equal(2, rig.Sent.Count);
    }

    [Theory]
    [InlineData("{not json")]
    [InlineData("""{"version":"1.0","groups":[{"operator":"AND","rules":[{"fieldId":"guestLanguage","operator":"equals","value":"it"}]}]}""")]
    [InlineData("""{"conditions":[]}""")]
    public async Task ACondition_NobodyCanRead_IsNeverAReasonToSend(string conditionJson)
    {
        var rig = new ScheduledMessageRig();
        var property = await rig.SeedPropertyAsync(OrgA);
        var template = await rig.SeedTemplateAsync(OrgA, "Ciao {{guest_name}}! (TEST)");
        var routine = await rig.SeedRoutineAsync(OrgA, template, conditionJson: conditionJson);
        var row = await rig.SeedRowAsync(await rig.SeedBookingAsync(property), routine, template);

        var result = await DispatchAsync(rig, row.Id, ScheduledMessageDispatchMode.Sweep);

        Assert.Equal(ScheduledMessageDispatchOutcome.Cancelled, result.Outcome);
        Assert.Empty(rig.Sent);
        Assert.Equal(ScheduledMessageReasons.ConditionNotMet, (await rig.RowAsync(row.Id)).SkipReason);
    }

    [Fact]
    public async Task TheSweep_SendsWhatIsOverdueByMoreThanTheCatchUp_NeverWhatIsLateByMoreThanADay_AndEndsWhatIsBlockedAfterTheCheckOut()
    {
        var rig = new ScheduledMessageRig();
        var property = await rig.SeedPropertyAsync(OrgA);
        var template = await rig.SeedTemplateAsync(OrgA, "Ciao {{guest_name}}! (TEST)");
        var routine = await rig.SeedRoutineAsync(OrgA, template);
        var overdue = await rig.SeedRowAsync(await rig.SeedBookingAsync(property), routine, template, plannedAt: Now.AddMinutes(-20));
        var notYet = await rig.SeedRowAsync(await rig.SeedBookingAsync(property), routine, template, plannedAt: Now.AddMinutes(-10));
        var tooLate = await rig.SeedRowAsync(await rig.SeedBookingAsync(property), routine, template, plannedAt: Now.AddDays(-2));
        var pastStay = await rig.SeedBookingAsync(property, checkIn: Now.AddDays(-10));
        var blocked = await rig.SeedRowAsync(pastStay, routine, template, ScheduledMessageStatus.Blocked, Now.AddDays(-9), blockedReason: "variable_missing:check_in_method", updatedAt: Now.AddDays(-9));

        await using (var db = rig.NewDb())
            await rig.Dispatcher(db).SweepAsync(Now);

        Assert.Equal(ScheduledMessageStatus.Sent, (await rig.RowAsync(overdue.Id)).Status);
        Assert.Equal(ScheduledMessageStatus.Scheduled, (await rig.RowAsync(notYet.Id)).Status);
        var late = await rig.RowAsync(tooLate.Id);
        Assert.Equal(ScheduledMessageStatus.Expired, late.Status);
        Assert.Equal(ScheduledMessageReasons.Missed, late.SkipReason);
        var ended = await rig.RowAsync(blocked.Id);
        Assert.Equal(ScheduledMessageStatus.Expired, ended.Status);
        Assert.Equal(ScheduledMessageReasons.CheckOutReached, ended.SkipReason);
        Assert.Single(rig.Sent);
    }

    [Fact]
    public async Task AMessageThatAlreadyHasItsMessageInTheConversation_IsOnlyMarkedSent_NothingIsIssuedReleasedOrSentAgain()
    {
        var threadId = Guid.NewGuid();
        var rig = new ScheduledMessageRig { Channel = new MessageContactOptions(MessageContactChannel.Ota, MessageThreadKey.ForOta(threadId), null, false, false) };
        var (_, _, _, _, row) = await SeedAsync(rig, "Check-in: {{check_in_link}} (TEST)");
        await using (var db = rig.NewDb())
        {
            db.OtaMessages.Add(new OtaMessage { OrgId = OrgA, ThreadId = threadId, Direction = OtaMessageDirection.Outbound, Text = "x", IdempotencyKey = $"sm-{row.Id:N}", DeliveryState = OtaMessageDeliveryState.Sent });
            await db.SaveChangesAsync();
        }

        var result = await DispatchAsync(rig, row.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Sent, result.Outcome);
        Assert.Empty(rig.Sent);
        rig.CheckIn.Verify(c => c.IssueLinkAsync(It.IsAny<Guid>(), It.IsAny<Guid>()), Times.Never);
        Assert.Equal(ScheduledMessageStatus.Sent, (await rig.RowAsync(row.Id)).Status);
    }

    [Fact]
    public async Task AnOutageOfTheWayToTheGuest_UsesNoTry_HoweverLongItLasts_AndTheMessageGoesOutOnceWhenItEnds()
    {
        var rig = new ScheduledMessageRig { ChannelThrows = new OctorateServerException(500) };
        var (_, booking, _, _, row) = await SeedAsync(rig);

        for (var pass = 0; pass < ScheduledMessageRules.MaxSendAttempts + 3; pass++)
        {
            await using var db = rig.NewDb();
            Assert.Equal(1, await rig.Dispatcher(db).SweepAsync(Now.AddMinutes(pass * 20)));
        }

        var failing = await rig.RowAsync(row.Id);
        Assert.Equal(ScheduledMessageStatus.Failed, failing.Status);
        Assert.Equal(0, failing.Attempts);
        Assert.Equal("octorate_unavailable", failing.BlockedReason);
        Assert.Empty(rig.Sent);
        Assert.Empty(await rig.OpenTodosAsync(booking.Id));
        Assert.Empty(await rig.BellAsync());

        rig.ChannelThrows = null;
        await using (var db = rig.NewDb())
            Assert.Equal(1, await rig.Dispatcher(db).SweepAsync(Now.AddMinutes(200)));

        Assert.Single(rig.Sent);
        var sent = await rig.RowAsync(row.Id);
        Assert.Equal(ScheduledMessageStatus.Sent, sent.Status);
        Assert.Equal(1, sent.Attempts);
    }

    [Fact]
    public async Task AMessageThatFailedBeforeTheChannelWasReached_IsNotSentMoreThanADayLate()
    {
        var rig = new ScheduledMessageRig();
        var (_, _, _, _, row) = await SeedAsync(rig, rowStatus: ScheduledMessageStatus.Failed, plannedAt: Now.AddHours(-25));

        await using (var db = rig.NewDb())
            await rig.Dispatcher(db).SweepAsync(Now);

        Assert.Empty(rig.Sent);
        var ended = await rig.RowAsync(row.Id);
        Assert.Equal(ScheduledMessageStatus.Expired, ended.Status);
        Assert.Equal(ScheduledMessageReasons.Missed, ended.SkipReason);
    }

    private static async Task<(Task<ScheduledMessageDispatchResult> UnderWay, TaskCompletionSource Release)> StartASendAndHoldItAsync(ScheduledMessageRig rig, Guid id)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        rig.SendGate = async () =>
        {
            entered.TrySetResult();
            await release.Task;
        };
        var underWay = DispatchAsync(rig, id, ScheduledMessageDispatchMode.Routine);
        await entered.Task;
        return (underWay, release);
    }

    [Fact]
    public async Task WhileASendHoldsTheRow_EditAndSkipAreRefused_AndTheMessageGoesOutAsItWas()
    {
        var rig = new ScheduledMessageRig();
        var (_, _, _, _, row) = await SeedAsync(rig);
        var (underWay, release) = await StartASendAndHoldItAsync(rig, row.Id);
        var scope = new HostScope(OrgA);
        var clock = new FixedTimeProvider(ScheduledMessageRig.Now.AddSeconds(30));

        foreach (var attempt in new Func<ScheduledMessageService, Task>[]
                 {
                     service => service.EditAsync(scope, row.Id, "Cambiato (TEST)", ScheduledMessageRig.Owner),
                     service => service.SkipAsync(scope, row.Id, ScheduledMessageRig.Owner),
                 })
        {
            await using var db = rig.NewDb();
            var refused = await Assert.ThrowsAsync<DomainConflictException>(() => attempt(rig.Service(db, clock)));
            Assert.Equal(ScheduledMessageErrors.InProgress, refused.Code);
        }

        release.SetResult();
        var result = await underWay;

        Assert.Equal(ScheduledMessageDispatchOutcome.Sent, result.Outcome);
        var saved = await rig.RowAsync(row.Id);
        Assert.Equal(ScheduledMessageStatus.Sent, saved.Status);
        Assert.Null(saved.TextOverride);
        Assert.Null(saved.SkippedByUserId);
        Assert.Equal("Ciao Giulia, benvenuto a Casa Rosa (TEST)! (TEST)", Assert.Single(rig.Sent).Text);
        Assert.Empty(await rig.BellAsync());
    }

    /// <summary>
    /// A skip that lands when the claim has lapsed (the send under way took longer than the lease, so the host was not held off) is the host's decision and is not undone by the send that finishes later: the row
    /// stays skipped, with the time and the place of the send beside it, because the message did go out.
    /// </summary>
    [Fact]
    public async Task ASkipThatLandsWhenTheClaimHasLapsed_IsNotUndoneByTheSendThatFinishesLater()
    {
        var rig = new ScheduledMessageRig();
        var (_, _, _, _, row) = await SeedAsync(rig);
        var (underWay, release) = await StartASendAndHoldItAsync(rig, row.Id);
        var later = new FixedTimeProvider(ScheduledMessageRig.Now.Add(ScheduledMessageRules.ClaimLease).AddMinutes(1));

        await using (var db = rig.NewDb())
        {
            var skipped = await rig.Service(db, later).SkipAsync(new HostScope(OrgA), row.Id, ScheduledMessageRig.Owner);
            Assert.Equal(ScheduledMessageStatus.Skipped, skipped.Status);
        }

        release.SetResult();
        var result = await underWay;

        Assert.Equal(ScheduledMessageDispatchOutcome.Sent, result.Outcome);
        Assert.Equal(ScheduledMessageStatus.Skipped, result.Status);
        var saved = await rig.RowAsync(row.Id);
        Assert.Equal(ScheduledMessageStatus.Skipped, saved.Status);
        Assert.Equal(ScheduledMessageReasons.Person, saved.SkipReason);
        Assert.Equal(ScheduledMessageRig.Owner, saved.SkippedByUserId);
        Assert.Equal(Now, saved.SentAt);
        Assert.Equal(1, rig.Delivered);
    }

    /// <summary>
    /// PROOF TEST: privacy and audit rule (ADR-022-R11). The release log says a code reached a guest only for a message that went out. The code is taken first (the gate of the verification is asked, nothing
    /// is logged) and the line of the release is written after the send: two sends that fail leave no line, and the message that goes out in the end leaves ONE, not one for each retry.
    /// </summary>
    [Fact]
    public async Task TheReleaseOfTheCodeIsLoggedOnlyForAMessageThatWentOut_NotForAFailedOne_NorOncePerRetry()
    {
        var rig = new ScheduledMessageRig { AccessCode = "4321", SendThrows = new OctorateServerException(500) };
        var (property, _, _, _, row) = await SeedAsync(rig, "Il codice è {{access_code}} (TEST)");
        await AddPropertyAccessCodeAsync(rig, property);

        await DispatchAsync(rig, row.Id);
        await using (var db = rig.NewDb())
            await rig.Dispatcher(db).SweepAsync(Now.AddMinutes(20));

        Assert.Equal(2, rig.Taken.Count);
        Assert.Empty(rig.Released);
        Assert.Equal(0, rig.Delivered);
        Assert.Equal(2, (await rig.RowAsync(row.Id)).Attempts);

        rig.SendThrows = null;
        await using (var db = rig.NewDb())
            await rig.Dispatcher(db).SweepAsync(Now.AddMinutes(40));

        Assert.Equal(1, rig.Delivered);
        Assert.Equal(AccessCodeReleaseChannels.GuestArea, Assert.Single(rig.Released));
        Assert.Equal(ScheduledMessageStatus.Sent, (await rig.RowAsync(row.Id)).Status);
    }

    [Fact]
    public async Task ACodeIsTakenOnlyWhenNothingElseHoldsTheMessageBack()
    {
        var rig = new ScheduledMessageRig { AccessCode = "4321" };
        var (property, booking, _, _, row) = await SeedAsync(rig, "Il codice è {{access_code}}, il check-in {{check_in_link}} (TEST)");
        await AddPropertyAccessCodeAsync(rig, property);
        await AddCheckInSessionAsync(rig, booking, GuestCheckInSessionStatus.Completo);

        var result = await DispatchAsync(rig, row.Id);

        Assert.Equal(ScheduledMessageReasons.CheckInCompleted, result.Code);
        Assert.Empty(rig.Taken);
        Assert.Empty(rig.Released);
        Assert.Empty(rig.Sent);
    }

    private const string LinkBody = "Il check-in online: {{check_in_link}} (TEST)";

    private static async Task AddCheckInSessionAsync(
        ScheduledMessageRig rig,
        Booking booking,
        GuestCheckInSessionStatus status,
        DateTime? expiresAt = null,
        DateTime? operatorRequestedAt = null)
    {
        await using var db = rig.NewDb();
        db.GuestCheckInSessions.Add(new GuestCheckInSession
        {
            BookingId = booking.Id,
            OrgId = booking.OrgId,
            TokenHash = Guid.NewGuid().ToString("N"),
            ExpiresAt = expiresAt ?? Now.AddDays(7),
            Status = status,
            OperatorRequestedAt = operatorRequestedAt,
            CreatedAt = Now.AddHours(-2),
        });
        await db.SaveChangesAsync();
    }

    private static async Task AddOperatorRejectionAsync(ScheduledMessageRig rig, Booking booking)
    {
        await using var db = rig.NewDb();
        db.BiometricVerificationLogs.Add(new BiometricVerificationLog
        {
            OrgId = booking.OrgId,
            BookingId = booking.Id,
            GuestId = booking.GuestId,
            Outcome = BiometricOutcome.Reject,
            Method = VerificationMethod.Operator,
            Attempts = 1,
            ModelName = "operator",
            ModelVersion = "1",
            ThresholdsJson = "{}",
            CreatedAt = Now.AddMinutes(-30),
        });
        await db.SaveChangesAsync();
    }

    private static async Task AssertNoLinkWasIssuedAsync(ScheduledMessageRig rig, Guid rowId, string reason, ScheduledMessageStatus status)
    {
        rig.CheckIn.Verify(c => c.IssueLinkAsync(It.IsAny<Guid>(), It.IsAny<Guid>()), Times.Never);
        Assert.Empty(rig.Sent);
        var saved = await rig.RowAsync(rowId);
        Assert.Equal(status, saved.Status);
        Assert.Equal(reason, status == ScheduledMessageStatus.Skipped ? saved.SkipReason : saved.BlockedReason);
        Assert.Equal(0, saved.Attempts);
    }

    /// <summary>
    /// PROOF TEST: the check-in link never reopens a check-in that is done. <c>IssueLinkAsync</c> refuses nothing (it expires every open session of the booking and starts another), so the dispatch applies the
    /// rules the other automatic senders of a link apply: a guest who completed the check-in (the data were sent, or the Alloggiati Web communication is done) gets no link and no message that is made of one:
    /// the message is skipped with the reason, nobody is alerted (it is the normal course for a guest who checked in early), and no link was issued.
    /// </summary>
    [Theory]
    [InlineData(GuestCheckInSessionStatus.Completo)]
    [InlineData(GuestCheckInSessionStatus.AlloggiatiInviato)]
    public async Task ACheckInThatIsDone_GetsNoLink_TheMessageIsSkipped(GuestCheckInSessionStatus status)
    {
        var rig = new ScheduledMessageRig();
        var (_, booking, _, _, row) = await SeedAsync(rig, LinkBody);
        await AddCheckInSessionAsync(rig, booking, status);

        var result = await DispatchAsync(rig, row.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Skipped, result.Outcome);
        Assert.Equal(ScheduledMessageReasons.CheckInCompleted, result.Code);
        await AssertNoLinkWasIssuedAsync(rig, row.Id, ScheduledMessageReasons.CheckInCompleted, ScheduledMessageStatus.Skipped);
        Assert.Empty(await rig.BellAsync());
        Assert.Empty(await rig.OpenTodosAsync(booking.Id));
    }

    [Theory]
    [InlineData(AlloggiatiWebStatus.Inviato)]
    [InlineData(AlloggiatiWebStatus.InviatoManualmente)]
    public async Task ACommunicationAlreadySentToThePolice_GetsNoLink_TheMessageIsSkipped(AlloggiatiWebStatus status)
    {
        var rig = new ScheduledMessageRig();
        var (_, booking, _, _, row) = await SeedAsync(rig, LinkBody);
        await using (var db = rig.NewDb())
        {
            db.AlloggiatiWebReports.Add(new AlloggiatiWebReport { BookingId = booking.Id, GuestId = booking.GuestId, OrgId = booking.OrgId, Status = status, ReportedAt = new DateTime(2026, 11, 17, 0, 0, 0, DateTimeKind.Utc) });
            await db.SaveChangesAsync();
        }

        var result = await DispatchAsync(rig, row.Id);

        Assert.Equal(ScheduledMessageReasons.CheckInCompleted, result.Code);
        await AssertNoLinkWasIssuedAsync(rig, row.Id, ScheduledMessageReasons.CheckInCompleted, ScheduledMessageStatus.Skipped);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStayWhoseVerificationIsWithAnOperator_GetsNoLink_TheMessageIsSkipped(bool handOffStillOpen)
    {
        var rig = new ScheduledMessageRig();
        var (_, booking, _, _, row) = await SeedAsync(rig, LinkBody);
        if (handOffStillOpen)
            await AddCheckInSessionAsync(rig, booking, GuestCheckInSessionStatus.Scaduto, operatorRequestedAt: Now.AddMinutes(-20));
        else
            await AddOperatorRejectionAsync(rig, booking);

        var result = await DispatchAsync(rig, row.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Skipped, result.Outcome);
        Assert.Equal(ScheduledMessageReasons.CheckInWithOperator, result.Code);
        await AssertNoLinkWasIssuedAsync(rig, row.Id, ScheduledMessageReasons.CheckInWithOperator, ScheduledMessageStatus.Skipped);
    }

    [Fact]
    public async Task AStayThatTakesNoLink_ItIsOver_GetsNone_TheMessageIsSkipped()
    {
        var rig = new ScheduledMessageRig();
        var (_, _, _, _, row) = await SeedAsync(rig, LinkBody, status: BookingStatus.CheckedOut);

        var result = await DispatchAsync(rig, row.Id);

        Assert.Equal(ScheduledMessageReasons.CheckInNotOpen, result.Code);
        await AssertNoLinkWasIssuedAsync(rig, row.Id, ScheduledMessageReasons.CheckInNotOpen, ScheduledMessageStatus.Skipped);
    }

    [Fact]
    public async Task AGuestFillingTheCheckInIn_KeepsTheSession_TheMessageWaitsForItToEnd_AndTheHostMayReplaceItBySendingNow()
    {
        var rig = new ScheduledMessageRig();
        var (_, booking, _, _, row) = await SeedAsync(rig, LinkBody);
        await AddCheckInSessionAsync(rig, booking, GuestCheckInSessionStatus.InCompilazione, expiresAt: Now.AddMinutes(25));

        var waiting = await DispatchAsync(rig, row.Id);
        var again = await DispatchAsync(rig, row.Id, ScheduledMessageDispatchMode.Sweep, now: Now.AddMinutes(20));

        Assert.Equal(ScheduledMessageDispatchOutcome.Blocked, waiting.Outcome);
        Assert.Equal(ScheduledMessageReasons.CheckInInProgress, waiting.Code);
        Assert.Equal(ScheduledMessageDispatchOutcome.Blocked, again.Outcome);
        await AssertNoLinkWasIssuedAsync(rig, row.Id, ScheduledMessageReasons.CheckInInProgress, ScheduledMessageStatus.Blocked);
        Assert.Single(await rig.OpenTodosAsync(booking.Id));
        Assert.Equal(2, (await rig.BellAsync()).Count);

        var sent = await DispatchAsync(rig, row.Id, ScheduledMessageDispatchMode.Sweep, now: Now.AddMinutes(40));

        Assert.Equal(ScheduledMessageDispatchOutcome.Sent, sent.Outcome);
        rig.CheckIn.Verify(c => c.IssueLinkAsync(booking.Id, OrgA), Times.Once);
        var text = Assert.Single(rig.Sent).Text!;
        Assert.StartsWith("Il check-in online: https://", text, StringComparison.Ordinal);
        Assert.EndsWith("/checkin/token-1 (TEST)", text, StringComparison.Ordinal);
        Assert.Empty(await rig.OpenTodosAsync(booking.Id));

        var other = new ScheduledMessageRig();
        var (_, held, _, _, heldRow) = await SeedAsync(other, LinkBody);
        await AddCheckInSessionAsync(other, held, GuestCheckInSessionStatus.InCompilazione, expiresAt: Now.AddMinutes(25));

        var byHand = await DispatchAsync(other, heldRow.Id, ScheduledMessageDispatchMode.SendNow, ScheduledMessageRig.Owner);

        Assert.Equal(ScheduledMessageDispatchOutcome.Sent, byHand.Outcome);
        other.CheckIn.Verify(c => c.IssueLinkAsync(held.Id, OrgA), Times.Once);
    }

    [Fact]
    public async Task TheLinkIsIssuedLast_NeverForAMessageThatDoesNotGoOut()
    {
        var tooLong = new ScheduledMessageRig();
        var (_, _, _, _, longRow) = await SeedAsync(tooLong, new string('a', 1990) + " {{check_in_link}}");

        var refused = await DispatchAsync(tooLong, longRow.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Blocked, refused.Outcome);
        Assert.Equal("message_text_invalid", refused.Code);
        tooLong.CheckIn.Verify(c => c.IssueLinkAsync(It.IsAny<Guid>(), It.IsAny<Guid>()), Times.Never);
        Assert.Empty(tooLong.Sent);

        var notVerified = new ScheduledMessageRig { AccessCode = null };
        var (property, booking, _, _, codeRow) = await SeedAsync(notVerified, "Il codice è {{access_code}}, il check-in: {{check_in_link}} (TEST)");
        await AddPropertyAccessCodeAsync(notVerified, property);

        var held = await DispatchAsync(notVerified, codeRow.Id);

        Assert.Equal(ScheduledMessageReasons.IdNotVerified, held.Code);
        notVerified.CheckIn.Verify(c => c.IssueLinkAsync(It.IsAny<Guid>(), It.IsAny<Guid>()), Times.Never);
        Assert.Empty(notVerified.Sent);
        Assert.Single(await notVerified.OpenTodosAsync(booking.Id));
    }

    private static async Task<(Booking Booking, ScheduledMessage Row)> SeedCampaignAsync(ScheduledMessageRig rig, Property property, bool consent,
        BookingSource source = BookingSource.Direct,
        GuestContactConfirmation confirmation = GuestContactConfirmation.Confirmed)
    {
        var booking = await rig.SeedBookingAsync(property, source: source);
        await rig.SetMarketingConsentAsync(booking, consent);
        await rig.SetGuestEmailAsync(booking, $"guest.{Guid.NewGuid():N}@{CampaignServiceTests.GuestDomain}");
        if (consent)
            await rig.SeedMarketingEmailContactAsync(booking, confirmation);
        var template = await rig.SeedTemplateAsync(OrgA, "Un'offerta per te, {{guest_name}}! (TEST)", name: $"Offerta {Guid.NewGuid():N} (TEST)");
        var routine = await rig.SeedRoutineAsync(OrgA, template, actionsJson: $$$"""[{"type":"MessageToGuest","config":{"templateId":"{{{template.Id}}}","isCampaign":true}}]""");
        return (booking, await rig.SeedRowAsync(booking, routine, template));
    }

    [Theory]
    [InlineData(ScheduledMessageDispatchMode.Routine)]
    [InlineData(ScheduledMessageDispatchMode.Sweep)]
    [InlineData(ScheduledMessageDispatchMode.SendNow)]
    public async Task ACampaign_GoesOnlyToAGuestWhoGaveTheMarketingConsent_WhoeverAsksForTheSend(ScheduledMessageDispatchMode mode)
    {
        var rig = new ScheduledMessageRig();
        var property = await rig.SeedPropertyAsync(OrgA);
        var (_, withoutConsent) = await SeedCampaignAsync(rig, property, consent: false);
        var (_, withConsent) = await SeedCampaignAsync(rig, property, consent: true);
        var userId = mode == ScheduledMessageDispatchMode.SendNow ? ScheduledMessageRig.Owner : null;

        var refused = await DispatchAsync(rig, withoutConsent.Id, mode, userId);

        Assert.Equal(ScheduledMessageDispatchOutcome.Skipped, refused.Outcome);
        Assert.Equal(ScheduledMessageReasons.CampaignNeedsConsent, refused.Code);
        Assert.Empty(rig.Sent);
        var skipped = await rig.RowAsync(withoutConsent.Id);
        Assert.Equal(ScheduledMessageStatus.Skipped, skipped.Status);
        Assert.Equal(ScheduledMessageReasons.CampaignNeedsConsent, skipped.SkipReason);
        Assert.Null(skipped.SkippedByUserId);
        Assert.Equal(0, skipped.Attempts);
        Assert.Empty(await rig.BellAsync());
        Assert.Empty(rig.Push.Queued);

        var sent = await DispatchAsync(rig, withConsent.Id, mode, userId);

        Assert.Equal(ScheduledMessageDispatchOutcome.Sent, sent.Outcome);
        var message = Assert.Single(rig.Sent);
        Assert.Equal("Un'offerta per te, Giulia! (TEST)", message.Text);
        Assert.Equal(ScheduledMessageStatus.Sent, (await rig.RowAsync(withConsent.Id)).Status);
    }

    [Fact]
    public async Task ACampaign_IsNotSentBeforeTheGuestConfirmsTheEmailContact()
    {
        var rig = new ScheduledMessageRig();
        var property = await rig.SeedPropertyAsync(OrgA);
        var (_, row) = await SeedCampaignAsync(rig, property, consent: true, confirmation: GuestContactConfirmation.Unconfirmed);

        var refused = await DispatchAsync(rig, row.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Skipped, refused.Outcome);
        Assert.Equal(ScheduledMessageReasons.CampaignNeedsConsent, refused.Code);
        Assert.Empty(rig.Sent);
    }

    /// <summary>
    /// The case the review found: the routine fired and the engine BLOCKED the campaign (the guardrail), so the row stayed planned; the sweep then reaches it after the catch-up time. The consent that the
    /// guardrail read is read again, and the campaign for the guest who did not agree does not go; the guest who agreed later gets none either, because the row ended.
    /// </summary>
    [Fact]
    public async Task ACampaignTheEngineBlocked_IsNotSentBy_TheSweepThatReachesTheRowAfterTheCatchUp()
    {
        var rig = new ScheduledMessageRig();
        var property = await rig.SeedPropertyAsync(OrgA);
        var (booking, row) = await SeedCampaignAsync(rig, property, consent: false);

        await using (var db = rig.NewDb())
            Assert.Equal(1, await rig.Dispatcher(db).SweepAsync(Now));

        Assert.Empty(rig.Sent);
        Assert.Equal(ScheduledMessageStatus.Skipped, (await rig.RowAsync(row.Id)).Status);

        await rig.SetMarketingConsentAsync(booking, true);
        await using (var db = rig.NewDb())
            Assert.Equal(0, await rig.Dispatcher(db).SweepAsync(Now.AddMinutes(30)));

        Assert.Empty(rig.Sent);
    }

    public static TheoryData<string> OptOutKinds => ["keyed-suppression-list", "legacy-suppression-list", "crm-contact"];

    [Theory]
    [MemberData(nameof(OptOutKinds))]
    public async Task ACampaign_IsNotSentToAGuestWhoUnsubscribed_ButAServiceMessageStillIs(string optOut)
    {
        var rig = new ScheduledMessageRig();
        var property = await rig.SeedPropertyAsync(OrgA);
        var (booking, campaign) = await SeedCampaignAsync(rig, property, consent: true);
        await using (var db = rig.NewDb())
        {
            var guest = await db.Guests.SingleAsync(g => g.Id == booking.GuestId);
            switch (optOut)
            {
                case "keyed-suppression-list":
                    await new SuppressionService(db, rig.ContactIndex, NullLogger<SuppressionService>.Instance)
                        .AddToSuppressionListAsync(OrgA, guest.Email!.ToUpperInvariant(), "unsubscribe");
                    break;
                case "legacy-suppression-list":
                    db.SuppressionListEntries.Add(new SuppressionListEntry { OrgId = OrgA, EmailHash = SuppressionService.LegacyEmailHash(guest.Email!), Source = "unsubscribe" });
                    break;
                default:
                    db.GuestContacts.Add(new GuestContact { OrgId = OrgA, GuestId = guest.Id, Channel = GuestContactChannel.Email, Value = guest.Email!, ValueHash = new string('a', 64), IsSuppressed = true });
                    break;
            }

            await db.SaveChangesAsync();
        }

        var refused = await DispatchAsync(rig, campaign.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Skipped, refused.Outcome);
        Assert.Equal(ScheduledMessageReasons.CampaignNeedsConsent, refused.Code);
        Assert.Empty(rig.Sent);

        var template = await rig.SeedTemplateAsync(OrgA, "Ti aspettiamo, {{guest_name}} (TEST)", name: "Arrivo servizio (TEST)");
        var routine = await rig.SeedRoutineAsync(OrgA, template);
        var service = await rig.SeedRowAsync(booking, routine, template);

        var sent = await DispatchAsync(rig, service.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Sent, sent.Outcome);
        Assert.Equal(MessagePurpose.Service, Assert.Single(rig.Sent).Purpose);
    }

    public static TheoryData<string> GuestsWithoutAnOwnAddress => ["portal-booking", "no-email", "reserved-domain", "relay-domain"];

    [Theory]
    [MemberData(nameof(GuestsWithoutAnOwnAddress))]
    public async Task ACampaign_ForAGuestWithoutAnAddressOfTheirOwn_IsSkippedQuietly_AndNoChannelIsAsked(string guest)
    {
        var rig = new ScheduledMessageRig();
        rig.Crm.OtaForwardDomains.Add("guest.portal-relay.it");
        var property = await rig.SeedPropertyAsync(OrgA);
        var (booking, campaign) = await SeedCampaignAsync(rig, property, consent: true,
            source: guest == "portal-booking" ? BookingSource.BookingCom : BookingSource.Direct);
        switch (guest)
        {
            case "no-email":
                await rig.SetGuestEmailAsync(booking, string.Empty);
                break;
            case "reserved-domain":
                await rig.SetGuestEmailAsync(booking, "giulia@stay.example.com");
                break;
            case "relay-domain":
                await rig.SetGuestEmailAsync(booking, "x12345@guest.portal-relay.it");
                break;
        }

        var result = await DispatchAsync(rig, campaign.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Skipped, result.Outcome);
        Assert.Equal(ScheduledMessageReasons.CampaignNeedsEmail, result.Code);
        Assert.Empty(rig.Sent);
        Assert.Empty(rig.Contexts);
        rig.Replies.Verify(r => r.ChooseChannelAsync(It.IsAny<HostScope>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
        var row = await rig.RowAsync(campaign.Id);
        Assert.Equal(ScheduledMessageStatus.Skipped, row.Status);
        Assert.Equal(ScheduledMessageReasons.CampaignNeedsEmail, row.SkipReason);
        Assert.Equal(0, row.Attempts);
    }

    [Fact]
    public async Task ACampaign_WhenTheMarketingSettingsAllowNoEmail_IsSkipped()
    {
        var rig = new ScheduledMessageRig();
        var property = await rig.SeedPropertyAsync(OrgA);
        var (_, campaign) = await SeedCampaignAsync(rig, property, consent: true);
        await using (var db = rig.NewDb())
        {
            db.Set<MarketingStudioSettings>().Add(new MarketingStudioSettings { OrgId = OrgA, MonthlyEmailLimit = 0 });
            await db.SaveChangesAsync();
        }

        var result = await DispatchAsync(rig, campaign.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Skipped, result.Outcome);
        Assert.Equal(ScheduledMessageReasons.CampaignEmailOff, result.Code);
        Assert.Empty(rig.Sent);
        Assert.Empty(rig.Contexts);
    }

    public static TheoryData<string> GuestAreaStates => ["open", "closed"];

    [Theory]
    [MemberData(nameof(GuestAreaStates))]
    public async Task ACampaign_ForADirectGuestWithAnAddress_IsHandedOverAsACommercialEmail_WhateverTheStateOfTheChat(string chat)
    {
        var rig = new ScheduledMessageRig
        {
            Channel = chat == "open"
                ? null
                : new MessageContactOptions(MessageContactChannel.None, null, MessageContactOptions.ThreadClosedReason, true, false),
        };
        var property = await rig.SeedPropertyAsync(OrgA);
        var (_, campaign) = await SeedCampaignAsync(rig, property, consent: true);

        var result = await DispatchAsync(rig, campaign.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Sent, result.Outcome);
        Assert.Equal(MessagePurpose.Commercial, Assert.Single(rig.Sent).Purpose);
        rig.Replies.Verify(r => r.ChooseChannelAsync(It.IsAny<HostScope>(), It.IsAny<Guid>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task ACampaign_TheMessageLayerRefusesForWantOfAnEmail_IsSkippedQuietly()
    {
        var rig = new ScheduledMessageRig { SendThrows = new DomainRuleException(MessagePurposeRules.CampaignNeedsEmailCode, "MessageCampaignNeedsEmail") };
        var property = await rig.SeedPropertyAsync(OrgA);
        var (_, campaign) = await SeedCampaignAsync(rig, property, consent: true);

        var result = await DispatchAsync(rig, campaign.Id);

        Assert.Equal(ScheduledMessageDispatchOutcome.Skipped, result.Outcome);
        Assert.Equal(ScheduledMessageReasons.CampaignNeedsEmail, (await rig.RowAsync(campaign.Id)).SkipReason);
        Assert.Empty(rig.Contexts);
    }
}
