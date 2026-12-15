using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Suppliers;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Infrastructure.Services;

/// <summary>
/// The platform budget plus, for the AI add-on features (<see cref="AiCreditScope"/>), the monthly credit of the org (DEC-GEN-90). The credit is taken first and
/// given back when the platform budget refuses the call, so a refused call costs the org nothing. Orgs outside the commercial offer have no credit to use up.
/// </summary>
public sealed class OrgAiCreditBudgetGuard(
    PlatformAiBudgetGuard platform,
    IOrgAiCredit credit,
    AppDbContext db,
    IFeatureFlags featureFlags) : IAiBudgetGuard
{
    public async Task<AiBudgetReservation> ReserveAsync(long estimatedTokens, CancellationToken cancellationToken = default)
    {
        var creditReservation = await ReserveCreditAsync(estimatedTokens, cancellationToken);
        try
        {
            return await platform.ReserveAsync(estimatedTokens, cancellationToken) with { Credit = creditReservation };
        }
        catch when (creditReservation is not null)
        {
            await credit.SettleAsync(creditReservation.OrgId, creditReservation.Period, -creditReservation.ReservedTokens, CancellationToken.None);
            throw;
        }
    }

    public async Task SettleAsync(AiBudgetReservation reservation, long usedTokens, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(reservation);
        await platform.SettleAsync(reservation, usedTokens, cancellationToken);
        if (reservation.Credit is { } reserved)
            await credit.SettleAsync(reserved.OrgId, reserved.Period, Math.Max(0, usedTokens) - reserved.ReservedTokens, cancellationToken);
    }

    private async Task<AiCreditReservation?> ReserveCreditAsync(long tokens, CancellationToken cancellationToken)
    {
        if (AiCreditScope.Current is not { } orgId)
            return null;
        // Linked supplier workspaces can predate commercial signup. Recheck the paid module
        // immediately before reserving, even if a concurrent cancellation just took effect.
        var org = await db.Orgs.IgnoreQueryFilters().AsNoTracking()
            .SingleOrDefaultAsync(o => o.Id == orgId, cancellationToken);
        if (org is null)
            throw new AiCreditExhaustedException();
        var enabled = featureFlags.IsEnabled(FeatureFlags.AiTokenCredit);
        if (org.OrgType == OrgType.Supplier)
        {
            if (!enabled || !SupplierPlans.For(org).Ai)
                throw new AiCreditExhaustedException();
        }
        else if (org.CommercialCatalog >= CommercialCatalogs.Base31 && !enabled)
            throw new AiCreditExhaustedException();
        else if (!enabled || (org.CommercialSignupJson is null && org.CommercialCatalog < CommercialCatalogs.Base31))
            return null;
        var period = credit.CurrentPeriod();
        if (!await credit.TryReserveAsync(orgId, period, tokens, cancellationToken))
            throw new AiCreditExhaustedException();
        return new AiCreditReservation(orgId, period, tokens);
    }
}
