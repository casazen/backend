using Casazen.Core.Entities;
using Casazen.Core.Marketing;
using Casazen.Infrastructure.Email;

namespace Casazen.Infrastructure.Marketing;

// The reply address is the org's contact e-mail even when it is not published on the site, as for the host's messages to guests: without a
// published e-mail or phone it is the only contact a promotional e-mail offers. Every recipient sees it in the message headers, so the
// host is shown it before sending.
public sealed record CampaignSenderIdentity(MarketingSender Sender, string? FromName, string? ReplyTo)
{
    public static CampaignSenderIdentity Of(Org org)
    {
        ArgumentNullException.ThrowIfNull(org);
        var replyTo = GuestEmailBranding.CleanReplyTo(org.ContactEmail);
        return new CampaignSenderIdentity(
            MarketingSender.FromOrg(org, replyTo),
            GuestEmailBranding.CleanName(org.DisplayName) ?? GuestEmailBranding.CleanName(org.Name),
            replyTo);
    }
}
