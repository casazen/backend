using Casazen.Core.Assistant;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Messages.Contracts;
using Casazen.Core.Services;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

public sealed class ThresholdAutoSendGate(AppDbContext db, IFeatureFlags featureFlags, IGuestConversationDesk? conversations = null) : IAutoSendGate
{
    public async Task<AutoSendVerdict> EvaluateAsync(AutoSendContext context, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(context);

        if (!featureFlags.IsEnabled(FeatureFlags.AssistantAutoSend))
            return AutoSendVerdict.Refused(AutoSendVerdict.NotEnabledCode);

        // The draft stays for a person: only one of the two writes to the guest by itself.
        if (!context.Simulation && conversations is not null && await conversations.IsFollowedByAgentAsync(context.OrgId, context.PropertyId, await BookingOfAsync(context, ct), ct))
            return AutoSendVerdict.Refused(AutoSendVerdict.AgentAnswersCode);

        var timezone = await db.Properties.AsNoTracking()
            .Where(p => p.OrgId == context.OrgId && p.Id == context.PropertyId)
            .Select(p => p.Timezone)
            .FirstOrDefaultAsync(ct);
        var zone = timezone is { Length: > 0 } && TimezoneHelper.IsValidTimezone(timezone) ? timezone : "Europe/Rome";
        var local = TimeOnly.FromDateTime(TimezoneHelper.ConvertUtcToLocal(context.AtUtc, zone));
        return AutoSendRules.Evaluate(context, featureEnabled: true, local);
    }

    private async Task<Guid?> BookingOfAsync(AutoSendContext context, CancellationToken ct) =>
        !MessageThreadKey.TryParse(context.ThreadKey, out var thread) ? null
        : thread.Source == MessageThreadSource.Direct ? thread.Id
        : thread.Source == MessageThreadSource.Ota ? await db.OtaMessageThreads.AsNoTracking().Where(t => t.OrgId == context.OrgId && t.Id == thread.Id).Select(t => t.BookingId).FirstOrDefaultAsync(ct)
        : null;
}
