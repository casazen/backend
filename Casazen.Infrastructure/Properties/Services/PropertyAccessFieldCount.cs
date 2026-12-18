using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Properties.Services;

internal static class PropertyAccessFieldCount
{
    public static async Task<int> CountAsync(AppDbContext db, Guid propertyId, CancellationToken ct) =>
        await db.PropertyAccessCodes.CountAsync(c => c.PropertyId == propertyId, ct);
}
