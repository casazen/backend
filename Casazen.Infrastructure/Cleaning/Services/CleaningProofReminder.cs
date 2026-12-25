using Casazen.Core.Cleaning.Contracts;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Cleaning.Services;

public sealed class CleaningProofReminder(AppDbContext db, ServiceRequestNotifier notifier) : ICleaningProofReminder
{
    public async Task AskAsync(Guid orgId, Guid serviceRequestId, CancellationToken cancellationToken = default)
    {
        var request = await db.ServiceRequests.AsNoTracking()
            .Include(r => r.Property)
            .FirstOrDefaultAsync(r => r.Id == serviceRequestId && r.OrgId == orgId, cancellationToken)
            ?? throw new NotFoundException($"Service request {serviceRequestId} not found")
            {
                Code = ServiceRequestErrorCodes.NotFound,
                MessageKey = ServiceRequestErrorCodes.NotFoundMessageKey,
            };

        await notifier.NotifyOpenCleaningAsync(request, host: false, cancellationToken);
    }
}
