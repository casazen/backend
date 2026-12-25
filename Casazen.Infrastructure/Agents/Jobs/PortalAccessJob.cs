using Casazen.Core.Agents;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.External;
using Casazen.Infrastructure.Agents.Services.Portals;
using Hangfire;

namespace Casazen.Infrastructure.Agents.Jobs;

/// <summary>
/// The work on a site that nobody waits for in front of a page. No job is tried again by itself: another try is another access, and too many close the account. The arguments are
/// written in clear in the queue, so they name a connection or a message and never what is in it.
/// </summary>
public sealed class PortalAccessJob(
    PortalChecker checker,
    PortalStore store,
    PortalSignIn signIn,
    PortalFollowUp followUp,
    PortalCodes codes,
    PortalCodeChannels channels,
    IPortalCatalog catalog,
    IPortalMailReader mail,
    IBackgroundTenantScope tenant,
    IFeatureFlags featureFlags)
{
    private static readonly TimeSpan MailPatience = TimeSpan.FromMinutes(1);

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public async Task CheckAsync(Guid orgId, Guid connectionId, CancellationToken ct)
    {
        if (!Enter(orgId))
            return;

        using var credit = AiCreditScope.Enter(orgId);
        await checker.CheckAsync(orgId, connectionId, ct);
    }

    /// <summary>Signs in again, so that the site sends a new code.</summary>
    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public async Task SignInAsync(Guid orgId, Guid connectionId, CancellationToken ct)
    {
        if (!Enter(orgId))
            return;

        using var credit = AiCreditScope.Enter(orgId);
        await using (var turn = await store.TakeTurnAsync(orgId, connectionId, ct))
        {
            if (turn is null || await store.FindAsync(orgId, connectionId, ct) is not { Status: not (PortalConnectionStatus.Revoked or PortalConnectionStatus.Blocked) } connection
                || catalog.Find(connection.PortalKey) is not { } card)
            {
                return;
            }

            if ((await signIn.EnterAsync(connection, card, null, ct)).Visit is not { } visit)
                return;
            await signIn.LeaveAsync(visit, connection);
        }

        await followUp.EnteredAsync(orgId, connectionId, ct);
    }

    [AutomaticRetry(Attempts = 0, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public async Task TypeCodeAsync(Guid orgId, Guid connectionId, CancellationToken ct)
    {
        if (Enter(orgId))
            await codes.TypeArrivedAsync(orgId, connectionId, ct);
    }

    /// <summary>After the exit of the person whose identity a connection used is saved.</summary>
    [AutomaticRetry(Attempts = 2, OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public async Task HolderLeftAsync(Guid orgId, Guid connectionId, CancellationToken ct)
    {
        if (Enter(orgId))
            await followUp.HolderLeftAsync(orgId, connectionId, ct);
    }

    /// <summary>Reads a message that arrived at an address of CasaZen and, if it holds the code a connection waits for, types it.</summary>
    [AutomaticRetry(Attempts = 2, DelaysInSeconds = [3, 10], OnAttemptsExceeded = AttemptsExceededAction.Delete)]
    public async Task ReceiveMailAsync(string messageId, CancellationToken ct)
    {
        if (!featureFlags.IsOn(FeatureFlags.AgentBrowser) || await mail.ReadAsync(messageId, ct) is not { IsAuthentic: true } message)
            return;

        foreach (var id in message.Recipients.Select(channels.ConnectionOf).OfType<Guid>().Distinct())
        {
            if (await store.FindAnywhereAsync(id, ct) is not { } connection)
                continue;

            tenant.EnterOrg(connection.OrgId);
            // The access that asked for the code may still be on the page before: its turn ends when the page of the code is there.
            await using (await store.TakeTurnAsync(connection.OrgId, id, ct, MailPatience))
            {
            }

            if (await codes.ReceiveAsync(connection, PortalAccessKind.OtpEmail, message.Sender, message.SentAt, message.Text, ct))
                followUp.TypeCode(connection.OrgId, connection.Id);
            return;
        }
    }

    private bool Enter(Guid orgId)
    {
        tenant.EnterOrg(orgId);
        return featureFlags.IsOn(FeatureFlags.AgentBrowser);
    }
}
