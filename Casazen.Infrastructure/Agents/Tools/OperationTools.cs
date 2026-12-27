using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.ServiceRequests;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;

namespace Casazen.Infrastructure.Agents.Tools;

public enum SupplierRequestState
{
    Waiting,
    Accepted,
    InProgress,
    Completed,
    Paid,
    Refused,
    Cancelled,
}

internal static class SupplierRequestStates
{
    public static SupplierRequestState Of(ServiceRequestStatus status) => status switch
    {
        ServiceRequestStatus.Richiesto => SupplierRequestState.Waiting,
        ServiceRequestStatus.PresoInCarico => SupplierRequestState.Accepted,
        ServiceRequestStatus.InCorso => SupplierRequestState.InProgress,
        ServiceRequestStatus.Completato => SupplierRequestState.Completed,
        ServiceRequestStatus.Pagato => SupplierRequestState.Paid,
        ServiceRequestStatus.Rifiutato => SupplierRequestState.Refused,
        ServiceRequestStatus.Annullato => SupplierRequestState.Cancelled,
        _ => throw new ArgumentOutOfRangeException(nameof(status), status, "A state of a request the agents have no word for."),
    };

    public static ServiceRequestStatus ToStatus(SupplierRequestState state) => Enum.GetValues<ServiceRequestStatus>().First(status => Of(status) == state);
}

public sealed record SupplierRequestsInput(SupplierRequestState? State, Guid? PropertyId, Guid? BookingId, string? Category, DateOnly? From, DateOnly? To, int? Limit);

public sealed class SupplierRequestsTool(IHostServiceRequestReader requests, AgentToolReach reach, CleaningDesk desk) : AgentTool<SupplierRequestsInput>
{
    private const int DefaultLimit = 20;

    public override AgentToolDescriptor Descriptor { get; } = new(
        "supplier.requests", 1, AgentToolEffect.Read, "property.read", null,
        """
        {
          "type": "object",
          "properties": {
            "state": { "type": "string", "enum": ["waiting", "accepted", "inProgress", "completed", "paid", "refused", "cancelled"] },
            "propertyId": { "type": "string", "format": "uuid" },
            "bookingId": { "type": "string", "format": "uuid" },
            "category": { "type": "string", "maxLength": 60 },
            "from": { "type": "string", "format": "date" },
            "to": { "type": "string", "format": "date" },
            "limit": { "type": "integer", "minimum": 1, "maximum": 50 }
          },
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "The jobs asked of the suppliers, of any kind: state, hours, price, last reminder. The suppliers are identifiers, never names.")
    {
        Gives = "{total, requests: [{serviceRequestId, supplierId, propertyId?, bookingId?, category, state: waiting|accepted|inProgress|completed|paid|refused|cancelled, start?, end?, price?, currency, askedAt, remindedAt?}]}",
    };

    protected override async Task<AgentToolResult> ExecuteAsync(SupplierRequestsInput input, AgentToolCall call, CancellationToken ct)
    {
        var limit = input.Limit ?? DefaultLimit;
        if (input.Category is { } category && !ServiceCategories.All.Contains(category, StringComparer.Ordinal))
            return Refused(AgentReasons.ToolInputInvalid, new { categories = ServiceCategories.All });

        var past = await desk.MomentOfRequestsAsync(call.OrgId, input.BookingId, LookOf(call), ct);
        var status = input.State is { } state ? SupplierRequestStates.ToStatus(state) : (ServiceRequestStatus?)null;
        var houses = await reach.OfAsync(call, ct);
        var found = new List<ServiceRequest>();
        var total = 0;
        foreach (var house in houses.Ask(input.PropertyId))
        {
            var query = new HostServiceRequestQuery(
                Status: status, PropertyId: house, BookingId: input.BookingId, Category: input.Category, From: input.From, To: input.To, PageSize: limit);
            if (past is { } moment)
            {
                var then = await requests.ListAtAsync(houses.Host, query, moment, ct);
                found.AddRange(then);
                total += then.Count;
                continue;
            }

            var page = await requests.ListAsync(houses.Host, query, ct);
            found.AddRange(page.Items);
            total += page.Total;
        }

        return Done(new
        {
            total,
            requests = found.OrderByDescending(request => request.CreatedAt).ThenBy(request => request.Id).Take(limit).Select(request => new
            {
                serviceRequestId = request.Id,
                supplierId = request.SupplierOrgId,
                propertyId = request.PropertyId,
                bookingId = request.BookingId,
                category = request.Category,
                state = SupplierRequestStates.Of(request.Status),
                start = HouseTime.Of(request.ScheduledStartUtc, request.Property?.Timezone),
                end = HouseTime.Of(request.ScheduledEndUtc, request.Property?.Timezone),
                price = (request.FinalAmountCents ?? ServiceRequestPricing.ReferenceAmount(request.QuotedAmountCents, request.EstimatedAmountCents)) / 100m,
                currency = request.Currency,
                askedAt = request.CreatedAt,
                remindedAt = request.LastRemindedAt,
            }).ToList(),
        });
    }
}

public sealed record ActivitiesListInput(Guid? PropertyId, bool? IncludeDone, int? Limit);

public sealed class ActivitiesListTool(IInternalActivityService activities, AgentToolReach reach) : AgentTool<ActivitiesListInput>
{
    private const int DefaultLimit = 30;

    public override AgentToolDescriptor Descriptor { get; } = new(
        "activities.list", 1, AgentToolEffect.Read, "property.read", null,
        """
        {
          "type": "object",
          "properties": {
            "propertyId": { "type": "string", "format": "uuid" },
            "includeDone": { "type": "boolean" },
            "limit": { "type": "integer", "minimum": 1, "maximum": 50 }
          },
          "additionalProperties": false
        }
        """,
        AgentConfirmation.Never,
        "The things to do of the team: kind, house, when, how urgent, done or not. The notes and the people are left out.")
    {
        Gives = "{total, activities: [{activityId, kind, propertyId?, bookingId?, assigned, scheduledAt?, deadline?, urgency, done}]}",
    };

    protected override async Task<AgentToolResult> ExecuteAsync(ActivitiesListInput input, AgentToolCall call, CancellationToken ct)
    {
        var houses = await reach.OfAsync(call, ct);
        var found = (await activities.GetActivitiesAsync(houses.Host, input.PropertyId, null, ct))
            .Where(activity => houses.Contains(activity.PropertyId) && activity.Status != InternalActivity.StatusCancelled)
            .Where(activity => input.IncludeDone == true || (activity.CompletedAt is null && activity.Status != InternalActivity.StatusCompleted))
            .OrderBy(activity => activity.Deadline ?? activity.ScheduledAt)
            .ThenBy(activity => activity.Id)
            .ToList();
        return Done(new
        {
            total = found.Count,
            activities = found.Take(input.Limit ?? DefaultLimit).Select(activity => new
            {
                activityId = activity.Id,
                kind = activity.ActivityType,
                propertyId = activity.PropertyId,
                bookingId = activity.BookingId,
                assigned = !string.IsNullOrWhiteSpace(activity.StaffUserId),
                scheduledAt = activity.ScheduledAt,
                deadline = activity.Deadline,
                urgency = activity.Urgency,
                done = activity.CompletedAt is not null,
            }).ToList(),
        });
    }
}
