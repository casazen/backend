using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Portals;
using Casazen.Infrastructure.Agents.External;
using Microsoft.Extensions.Logging;

namespace Casazen.Infrastructure.Agents.Services.Portals;

/// <summary>The text messages that arrive at the numbers of the clients. A message is read in memory: what stays is the code, encrypted, until it is typed.</summary>
public sealed class PortalSmsInbox(PortalStore store, PortalCodes codes, PortalCodeChannels channels, PortalFollowUp followUp, ILogger<PortalSmsInbox> logger)
{
    private const int Attempts = 4;

    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(500);

    public async Task ReceiveAsync(PortalSms message, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(message);

        if (channels.OrgOf(message.Recipient) is not { } orgId)
        {
            logger.LogWarning("A text message arrived at a number that belongs to no organization: it is ignored");
            return;
        }

        // The provider wants its answer in a few seconds, and the message can be a moment faster than the page that waits for it.
        for (var attempt = 0; attempt < Attempts; attempt++)
        {
            if (attempt > 0)
                await Task.Delay(Pause, ct);

            var waiting = await codes.WaitingAsync(orgId, PortalAccessKind.OtpSms, message.Sender, ct);
            if (waiting.Count > 1)
            {
                // Two pages wait for the same sender: the wrong guess would be a refused code.
                logger.LogWarning("A code arrived for org {OrgId} while {Count} connections wait for one: a person has to type it", orgId, waiting.Count);
                return;
            }

            if (waiting.Count == 0)
                continue;
            if (await codes.ReceiveAsync(waiting[0], PortalAccessKind.OtpSms, message.Sender, store.Now, message.Text, ct))
                followUp.TypeCode(orgId, waiting[0].Id);
            return;
        }
    }
}
