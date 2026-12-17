using Casazen.Core.Assistant;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed class ThresholdAutoSendGate(AppDbContext db, IFeatureFlags featureFlags) : IAutoSendGate
{
    public async Task<AutoSendVerdict> EvaluateAsync(AutoSendContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!featureFlags.IsEnabled(FeatureFlags.AssistantAutoSend))
            return AutoSendVerdict.Refused(AutoSendVerdict.NotEnabledCode);

        var timezone = await db.Properties.AsNoTracking()
            .Where(p => p.OrgId == context.OrgId && p.Id == context.PropertyId)
            .Select(p => p.Timezone)
            .FirstOrDefaultAsync(ct);
        var zone = timezone is { Length: > 0 } && TimezoneHelper.IsValidTimezone(timezone) ? timezone : "Europe/Rome";
        var local = TimeOnly.FromDateTime(TimezoneHelper.ConvertUtcToLocal(context.AtUtc, zone));
        return AutoSendRules.Evaluate(context, featureEnabled: true, local);
    }
}
