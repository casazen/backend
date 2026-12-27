using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Models;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Events;

namespace Casazen.Infrastructure.Agents.Events;

/// <summary>What a flow can tell of an event: the start it stands for and the case it is about.</summary>
internal sealed record AgentEventFacts(DomainEventType Type, Guid EntityId, string? Start, int? OffsetHours, Guid? BookingId, Guid? PropertyId, Guid? ServiceRequestId)
{
    public static AgentEventFacts Of(DomainEventType type, Guid entityId, string payloadJson)
    {
        var payload = RoutinePayload.FromJson(payloadJson);
        Guid? Id(string name) => RoutinePayload.TryGetId(payload, name, out var id) ? id : null;

        string? start;
        int? offset = null;
        if (type == DomainEventType.TimeTrigger)
        {
            var known = TimeTrigger.TryReadPayload(payloadJson, out var trigger);
            start = known && RoutineEventMap.OfTimeTriggerKind(trigger!.Kind) is { } timed ? AgentVocabulary.NameOf(timed) : null;
            offset = trigger?.Offset;
        }
        else
        {
            start = RoutineEventMap.Of(type) is { } mapped ? AgentVocabulary.NameOf(mapped) : null;
        }

        return new AgentEventFacts(type, entityId, start, offset, Id("bookingId"), Id("propertyId"), Id("serviceRequestId"));
    }

    public AgentSubject? Subject() => SubjectOf(BookingId, ServiceRequestId, PropertyId);

    // The stay before the job of a supplier before the house: the narrowest case the event speaks of.
    public static AgentSubject? SubjectOf(Guid? bookingId, Guid? serviceRequestId, Guid? propertyId) =>
        bookingId is { } booking ? new AgentSubject(AgentSubjectTypes.Booking, booking) { ServiceRequestId = serviceRequestId }
        : serviceRequestId is { } request ? new AgentSubject(AgentSubjectTypes.ServiceRequest, request)
        : propertyId is { } property ? new AgentSubject(AgentSubjectTypes.Property, property)
        : null;

    public bool IsAbout(AgentRun run)
    {
        if (EntityId == run.SubjectId || (run.SubjectType == AgentSubjectTypes.ServiceRequest && ServiceRequestId == run.SubjectId))
            return true;
        if (run.BookingId is { } booking)
            return BookingId == booking || EntityId == booking;
        return run.SubjectType == AgentSubjectTypes.Property && PropertyId == run.PropertyId;
    }

    public bool Ends(AgentWait wait, AgentRun run) =>
        (wait.EventType is null || wait.EventType == Type.ToString()) && (wait.EventEntityId is { } entity ? entity == EntityId || entity == ServiceRequestId : IsAbout(run));
}
