using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Platform;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Messages.Services;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Casazen.Tests.Unit;
using Casazen.Tests.Unit.Messages;
using Casazen.Tests.Unit.Services;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Casazen.Tests.Integration.Messages;

public sealed class AnsweredConversationsPostgresTests
{
    private static readonly OutsideDelivery Trial = new(false);

    [PostgresFact]
    public async Task ReplyTheChannelRefused_StillWaitsInProduction_AndIsAnsweredWhereNothingIsDelivered()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var world = await MessageHubTestKit.SeedAsync(db);
        var threadId = world.GrantedRequest.Id;
        Assert.True(await WaitsAsync(db, world, threadId, Trial));

        db.OtaMessages.Add(Outbound(world.GrantedRequest, MessageOrigin.Automation, OtaMessageDeliveryState.Error));
        await db.SaveChangesAsync();
        Assert.True(await WaitsAsync(db, world, threadId, Trial));

        db.OtaMessages.Add(Outbound(world.GrantedRequest, MessageOrigin.Assistant, OtaMessageDeliveryState.Error));
        await db.SaveChangesAsync();
        Assert.False(await WaitsAsync(db, world, threadId, Trial));
        Assert.True(await WaitsAsync(db, world, threadId, OutsideDelivery.Default));
    }

    [PostgresFact]
    public async Task ConversationOfAStayLongOver_NoLongerWaits_UnlessTheGuestWroteAfterwards()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var world = await MessageHubTestKit.SeedAsync(db);
        var threadId = world.GrantedReservation.Id;
        await db.OtaMessageThreads.Where(t => t.Id == threadId).ExecuteUpdateAsync(set => set
            .SetProperty(t => t.LastMessageDirection, OtaMessageDirection.Inbound)
            .SetProperty(t => t.LastMessageAt, MessageHubTestKit.Ago(60 * 24 * 20)));
        await db.Bookings.Where(b => b.Id == world.GrantedChannelBooking.Id).ExecuteUpdateAsync(set => set
            .SetProperty(b => b.CheckInDate, MessageHubTestKit.Ago(60 * 24 * 18))
            .SetProperty(b => b.CheckOutDate, MessageHubTestKit.Ago(60 * 24 * 15)));
        Assert.False(await WaitsAsync(db, world, threadId, OutsideDelivery.Default));

        await db.OtaMessageThreads.Where(t => t.Id == threadId).ExecuteUpdateAsync(set => set.SetProperty(t => t.LastMessageAt, MessageHubTestKit.Ago(60)));
        Assert.True(await WaitsAsync(db, world, threadId, OutsideDelivery.Default));
    }

    [PostgresTheory]
    [InlineData(MessageOrigin.Person, true, true)]
    [InlineData(MessageOrigin.Assistant, false, true)]
    [InlineData(MessageOrigin.Assistant, true, false)]
    [InlineData(MessageOrigin.Automation, false, false)]
    public async Task ReplyTodo_IsClosedByAnAnswer_ButNotByTheAssistantWhenItLeftTheMessageToAPerson(MessageOrigin origin, bool escalated, bool closed)
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var world = await MessageHubTestKit.SeedAsync(db);
        var direct = await db.GuestThreads.SingleAsync(t => t.BookingId == world.GrantedDirectBooking.Id);
        var onDirect = await TodoAsync(db, world, InternalActivity.BookingEntityType, world.GrantedDirectBooking.Id, escalated);
        var onChannel = await TodoAsync(db, world, nameof(OtaMessageThread), world.GrantedRequest.Id, escalated);
        await ReconcileAsync(db, world, OutsideDelivery.Default);
        Assert.Equal(2, await OpenAsync(db, onDirect, onChannel));

        db.GuestMessages.Add(new GuestMessage
        {
            OrgId = direct.OrgId,
            ThreadId = direct.Id,
            Sender = GuestMessageSender.Host,
            Origin = origin,
            Text = "Risposta (TEST)",
            CreatedAt = MessageHubTestKit.Ago(5),
        });
        db.OtaMessages.Add(Outbound(world.GrantedRequest, origin, OtaMessageDeliveryState.Sent));
        await db.SaveChangesAsync();
        await ReconcileAsync(db, world, OutsideDelivery.Default);

        Assert.Equal(closed ? 0 : 2, await OpenAsync(db, onDirect, onChannel));
    }

    [PostgresFact]
    public async Task ReplyTodo_WithARefusedReply_IsClosedOnlyWhereNothingIsDelivered()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var world = await MessageHubTestKit.SeedAsync(db);
        var todo = await TodoAsync(db, world, nameof(OtaMessageThread), world.GrantedRequest.Id, escalated: false);
        db.OtaMessages.Add(Outbound(world.GrantedRequest, MessageOrigin.Assistant, OtaMessageDeliveryState.Error));
        await db.SaveChangesAsync();

        await ReconcileAsync(db, world, OutsideDelivery.Default);
        Assert.Equal(1, await OpenAsync(db, todo));

        await ReconcileAsync(db, world, Trial);
        Assert.Equal(0, await OpenAsync(db, todo));
    }

    private static async Task<bool> WaitsAsync(AppDbContext db, MessageHubWorld world, Guid threadId, OutsideDelivery delivery)
    {
        var hub = MessageHubTestKit.Service(db, delivery: delivery);
        var page = await hub.ListAsync(world.Scope.OrgWide, new MessageHubFilter { NeedsReply = true, IncludeOta = true }, 1, 50);
        var listed = page.Items.Any(i => i.Key == MessageThreadKey.ForOta(threadId));
        var detail = await hub.GetThreadAsync(world.Scope.OrgWide, MessageThreadKey.ForOta(threadId), includeAmounts: false);
        Assert.Equal(listed, detail.NeedsReply);
        return listed;
    }

    private static OtaMessage Outbound(OtaMessageThread thread, MessageOrigin origin, OtaMessageDeliveryState state) => new()
    {
        OrgId = thread.OrgId,
        ThreadId = thread.Id,
        Direction = OtaMessageDirection.Outbound,
        Text = "Risposta (TEST)",
        SentAt = MessageHubTestKit.Ago(5),
        CreatedAt = MessageHubTestKit.Ago(5),
        DeliveryState = state,
        Origin = origin,
    };

    private static async Task<Guid> TodoAsync(AppDbContext db, MessageHubWorld world, string entityType, Guid entityId, bool escalated)
    {
        var todo = new InternalActivity
        {
            OrgId = world.Scope.OrgId,
            PropertyId = world.Scope.Granted.Id,
            ActivityType = nameof(ActivityType.MessageToReply),
            Action = ActivityAction.ReplyToMessage,
            EntityType = entityType,
            EntityId = entityId,
            CreatedAt = MessageHubTestKit.Ago(10),
        };
        db.InternalActivities.Add(todo);
        db.AssistantDecisionLogs.Add(new AssistantDecisionLog
        {
            OrgId = todo.OrgId,
            PropertyId = todo.PropertyId,
            ThreadKey = $"test:{entityId}",
            InboundMessageId = Guid.NewGuid(),
            Decision = escalated ? AssistantDecision.Escalated : AssistantDecision.AutoSent,
            ActivityId = todo.Id,
            CreatedAt = todo.CreatedAt,
        });
        await db.SaveChangesAsync();
        return todo.Id;
    }

    private static async Task ReconcileAsync(AppDbContext db, MessageHubWorld world, OutsideDelivery delivery)
    {
        var clock = new FixedTimeProvider(MessageHubTestKit.Now);
        await new AnsweredMessageTodoReconciler(db, new InternalActivityService(db, NullLogger<InternalActivityService>.Instance, clock), clock, delivery)
            .ReconcileAsync(world.Scope.OrgWide, CancellationToken.None);
    }

    private static Task<int> OpenAsync(AppDbContext db, params Guid[] ids) =>
        db.InternalActivities.AsNoTracking().CountAsync(a => ids.Contains(a.Id) && a.CompletedAt == null);
}
