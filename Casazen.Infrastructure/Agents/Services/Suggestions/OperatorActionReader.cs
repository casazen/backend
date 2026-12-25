using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.ChangeTracking;

namespace Casazen.Infrastructure.Agents.Services.Suggestions;

/// <summary>Reads the actions of the catalogue in the changes about to be saved. What it returns has codes and identifiers only.</summary>
internal sealed class OperatorActionReader(AppDbContext db, Guid orgId, string userId, DateTime now)
{
    // Several answers in the same conversation are one action.
    private static readonly TimeSpan Conversation = TimeSpan.FromHours(12);

    private readonly DateOnly _today = RomeCalendar.DateInRome(now);

    public static List<EntityEntry> Relevant(AppDbContext db) =>
    [
        .. db.ChangeTracker.Entries().Where(entry => entry.State is EntityState.Added or EntityState.Modified or EntityState.Deleted
            && entry.Entity is GuestMessage or OtaMessage or ServiceRequest or PropertyDayRule or CalendarBlock or ManualComplianceProof or SwissComplianceReceipt or TouristTaxRemittance or ApprovalQueueItem),
    ];

    public static Guid IdOf(EntityEntry message) => message.Entity switch
    {
        GuestMessage direct => direct.Id,
        OtaMessage portal => portal.Id,
        _ => Guid.Empty,
    };

    /// <summary>The template of a message, when it has just been written on it.</summary>
    public static string? TemplateOf(EntityEntry message) =>
        message.Property(nameof(GuestMessage.TemplateId)) is { IsModified: true, CurrentValue: Guid template } ? ChoiceOf(template) : null;

    public async Task<IReadOnlyList<OperatorActionDraft>> ReadAsync(IReadOnlyList<EntityEntry> changes, CancellationToken ct)
    {
        var drafts = new List<OperatorActionDraft?>();
        foreach (var change in changes.Where(IsOurs))
        {
            switch (change.Entity)
            {
                case GuestMessage { Sender: GuestMessageSender.Host, Origin: MessageOrigin.Person } message when change.State == EntityState.Added && message.AuthorUserId == userId:
                    drafts.Add(await DirectMessageAsync(message, ct));
                    break;
                case OtaMessage { Direction: OtaMessageDirection.Outbound, Origin: MessageOrigin.Person } message when change.State == EntityState.Added && message.SentByUserId == userId:
                    drafts.Add(await PortalMessageAsync(message, ct));
                    break;
                case ServiceRequest request:
                    drafts.AddRange(await RequestAsync(change, request, ct));
                    break;
                case CalendarBlock { Source: CalendarBlockSource.Manual, ManualReason: { } reason and not CalendarBlockReason.ModeChange } block when change.State == EntityState.Added:
                    var start = RomeCalendar.DateInRome(block.StartUtc);
                    drafts.Add(new OperatorActionDraft(
                        OperatorActionCodes.CalendarBlock, AgentSubjectTypes.Property, block.PropertyId, OperatorActionMoments.OfNight(_today, start),
                        OperatorActionConditions.Join([OperatorActionConditions.ReasonPrefix + Camel(reason), OperatorActionConditions.DayOf(start.DayOfWeek)])));
                    break;
                case ManualComplianceProof proof when change.State == EntityState.Added:
                    drafts.Add(Receipt(proof.PropertyId, Camel(proof.Kind)));
                    break;
                case SwissComplianceReceipt receipt when change.State == EntityState.Added:
                    drafts.Add(Receipt(receipt.PropertyId, "swiss"));
                    break;
                case TouristTaxRemittance { ReceiptStorageKey: not null } when change.State == EntityState.Added || (change.State == EntityState.Modified && change.Property(nameof(TouristTaxRemittance.ReceiptStorageKey)).IsModified):
                    drafts.Add(Receipt(null, "touristTaxPayment"));
                    break;
                case ApprovalQueueItem { Status: ApprovalStatus.Approved } item
                    when change.State == EntityState.Modified && change.Property(nameof(ApprovalQueueItem.Status)).IsModified && item.ApprovedByUserId == userId && item.ItemType != ApprovalItemTypes.AgentAction:
                    drafts.Add(new OperatorActionDraft(
                        OperatorActionCodes.DraftApprove, AgentSubjectTypes.Organization, item.PropertyId, null,
                        OperatorActionConditions.Join([
                            OperatorActionConditions.ItemPrefix + item.ItemType,
                            item.SituationCode is { } situation ? OperatorActionConditions.SituationPrefix + situation : null,
                            item.EditedContentText is null ? OperatorActionConditions.ChoiceAsWritten : OperatorActionConditions.ChoiceEdited,
                        ])));
                    break;
            }
        }

        drafts.AddRange(Prices(changes));

        // Ten nights changed at once, or a request with its reserves, are one action.
        return [.. drafts.OfType<OperatorActionDraft>().DistinctBy(draft => (draft.Code, draft.PropertyId, draft.Moment, draft.Conditions))];
    }

    private bool IsOurs(EntityEntry change) => change.Entity switch
    {
        ServiceRequest request => request.OrgId == orgId,
        ITenantOwned owned => owned.OrgId == orgId,
        _ => false,
    };

    private async Task<OperatorActionDraft?> DirectMessageAsync(GuestMessage message, CancellationToken ct)
    {
        var thread = db.ChangeTracker.Entries<GuestThread>().Select(entry => entry.Entity).FirstOrDefault(thread => thread.Id == message.ThreadId)
                     ?? await db.GuestThreads.AsNoTracking().FirstOrDefaultAsync(thread => thread.Id == message.ThreadId, ct);
        var since = now - Conversation;
        return thread is null || await db.GuestMessages.AsNoTracking().AnyAsync(other => other.ThreadId == message.ThreadId && other.AuthorUserId == userId && other.CreatedAt > since, ct)
            ? null
            : await MessageAsync(message.Id, thread.BookingId, thread.PropertyId, message.TemplateId, ct);
    }

    private async Task<OperatorActionDraft?> PortalMessageAsync(OtaMessage message, CancellationToken ct)
    {
        var thread = db.ChangeTracker.Entries<OtaMessageThread>().Select(entry => entry.Entity).FirstOrDefault(thread => thread.Id == message.ThreadId)
                     ?? await db.OtaMessageThreads.AsNoTracking().FirstOrDefaultAsync(thread => thread.Id == message.ThreadId, ct);
        var since = now - Conversation;
        return thread?.BookingId is null
               || await db.OtaMessages.AsNoTracking().AnyAsync(other => other.ThreadId == message.ThreadId && other.SentByUserId == userId && other.Direction == OtaMessageDirection.Outbound && other.CreatedAt > since, ct)
            ? null
            : await MessageAsync(message.Id, thread.BookingId.Value, thread.PropertyId, message.TemplateId, ct);
    }

    private async Task<OperatorActionDraft?> MessageAsync(Guid messageId, Guid bookingId, Guid? propertyId, Guid? templateId, CancellationToken ct)
    {
        var stay = await StayAsync(bookingId, ct);
        return stay is null
            ? null
            : new OperatorActionDraft(
                OperatorActionCodes.MessageSend, AgentSubjectTypes.Booking, propertyId ?? stay.PropertyId, stay.Moment(_today),
                OperatorActionConditions.Join([
                    stay.IsLate && _today <= stay.Arrival ? OperatorActionConditions.LateArrival : null,
                    templateId is { } template ? ChoiceOf(template) : OperatorActionConditions.ChoiceByHand,
                ]),
                messageId);
    }

    private async Task<IReadOnlyList<OperatorActionDraft>> RequestAsync(EntityEntry change, ServiceRequest request, CancellationToken ct)
    {
        var category = OperatorActionConditions.CategoryPrefix + request.Category;
        OperatorActionDraft Chosen() => new(
            OperatorActionCodes.SupplierChoose, AgentSubjectTypes.ServiceRequest, request.PropertyId, null,
            OperatorActionConditions.Join([
                category,
                request.ScheduledStartUtc is { } start ? OperatorActionConditions.DayOf(RomeCalendar.DateInRome(start).DayOfWeek) : null,
                $"{OperatorActionConditions.ChoiceSupplier}{request.SupplierOrgId:N}",
            ]));

        async Task<string?> MomentAsync() => request.BookingId is { } booking && await StayAsync(booking, ct) is { } stay ? stay.Moment(_today) : null;

        if (change.State == EntityState.Added)
        {
            if (request.Source != ServiceRequestSource.Host || request.GroupRole == ServiceRequestGroupRole.Backup)
                return [];

            var code = request.Category == ServiceCategories.Cleaning ? OperatorActionCodes.CleaningRequest : OperatorActionCodes.ServiceRequest;
            return [new OperatorActionDraft(code, AgentSubjectTypes.ServiceRequest, request.PropertyId, await MomentAsync(), OperatorActionConditions.Join([category])), Chosen()];
        }

        if (change.State != EntityState.Modified)
            return [];
        if (change.Property(nameof(ServiceRequest.ReassignedAt)).IsModified && request.ReassignedByUserId == userId)
            return [Chosen()];
        return change.Property(nameof(ServiceRequest.LastRemindedAt)) is { IsModified: true, CurrentValue: not null }
            ? [new OperatorActionDraft(OperatorActionCodes.SupplierRemind, AgentSubjectTypes.ServiceRequest, request.PropertyId, await MomentAsync(), OperatorActionConditions.Join([category]))]
            : [];
    }

    private IEnumerable<OperatorActionDraft> Prices(IEnumerable<EntityEntry> changes)
    {
        var rules = changes
            .Where(change => IsOurs(change) && change.Entity is PropertyDayRule rule && (rule.UpdatedByUserId is null || rule.UpdatedByUserId == userId))
            .Where(change => change.State == EntityState.Added ? ((PropertyDayRule)change.Entity).Price is not null : change.State == EntityState.Modified && change.Property(nameof(PropertyDayRule.Price)).IsModified)
            .Select(change => (Rule: (PropertyDayRule)change.Entity, Before: change.State == EntityState.Modified ? change.Property(nameof(PropertyDayRule.Price)).OriginalValue as decimal? : null));
        foreach (var house in rules.GroupBy(change => change.Rule.PropertyId))
        {
            var nights = house.Select(change => change.Rule.StayDate).ToList();
            var directions = house.Select(change => change is { Before: { } before, Rule.Price: { } after } && before != after ? Math.Sign(after - before) : 0).Distinct().ToList();
            yield return new OperatorActionDraft(
                OperatorActionCodes.PriceChange, AgentSubjectTypes.Property, house.Key, OperatorActionMoments.OfNight(_today, nights.Min()),
                OperatorActionConditions.Join([
                    nights.TrueForAll(IsWeekend) ? OperatorActionConditions.WeekendNights : nights.Exists(IsWeekend) ? null : OperatorActionConditions.WeekNights,
                    directions switch { [1] => OperatorActionConditions.ChoiceUp, [-1] => OperatorActionConditions.ChoiceDown, _ => null },
                ]));
        }
    }

    private static bool IsWeekend(DateOnly night) => night.DayOfWeek is DayOfWeek.Friday or DayOfWeek.Saturday;

    private static OperatorActionDraft Receipt(Guid? propertyId, string kind) =>
        new(OperatorActionCodes.ReceiptUpload, propertyId is null ? AgentSubjectTypes.Organization : AgentSubjectTypes.Property, propertyId, null, OperatorActionConditions.Join([OperatorActionConditions.ProofPrefix + kind]));

    private static string ChoiceOf(Guid template) => $"{OperatorActionConditions.ChoiceTemplate}{template:N}";

    private static string Camel<TEnum>(TEnum value)
        where TEnum : struct, Enum
    {
        var name = value.ToString();
        return char.ToLowerInvariant(name[0]) + name[1..];
    }

    private async Task<StayOfAction?> StayAsync(Guid bookingId, CancellationToken ct) =>
        await db.Bookings.AsNoTracking()
            .Where(booking => booking.Id == bookingId && booking.OrgId == orgId)
            .Select(booking => new StayOfAction(booking.PropertyId, DateOnly.FromDateTime(booking.CheckInDate), DateOnly.FromDateTime(booking.CheckOutDate), booking.ExpectedArrivalTime))
            .FirstOrDefaultAsync(ct);

    private sealed record StayOfAction(Guid PropertyId, DateOnly Arrival, DateOnly Departure, string? ExpectedArrival)
    {
        public bool IsLate => GuestStayContext.IsLate(ExpectedArrival);

        public string Moment(DateOnly today) => OperatorActionMoments.OfStay(today, Arrival, Departure);
    }
}
