using Casazen.Core.Agents.Contracts;

namespace Casazen.Core.Agents.Models;

public static class AgentCaseMembers
{
    // A script, an agent and a webhook are told the case in the same words, and who learns a way from a case reads it in them: what one reads as the job of the supplier, the others do too.
    public static object Of(AgentSubject subject)
    {
        ArgumentNullException.ThrowIfNull(subject);

        return new
        {
            type = subject.Type,
            id = subject.Id,
            propertyId = subject.PropertyId,
            bookingId = subject.BookingId,
            serviceRequestId = subject.Job(),
        };
    }
}
