using Casazen.Core.Agents.Contracts;

namespace Casazen.Infrastructure.Agents.Services;

internal static class AgentCaseMembers
{
    // A script, an agent and a webhook are told the case in the same words: what one reads as the job of the supplier, the others do too.
    public static object Of(AgentSubject subject)
    {
        ArgumentNullException.ThrowIfNull(subject);

        return new
        {
            type = subject.Type,
            id = subject.Id,
            propertyId = subject.PropertyId,
            bookingId = subject.BookingId,
            serviceRequestId = subject.ServiceRequestId ?? (subject.Type == AgentSubjectTypes.ServiceRequest ? subject.Id : (Guid?)null),
        };
    }
}
