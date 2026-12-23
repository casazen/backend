using System.Net;
using System.Text.Json;
using Casazen.Core.Services;
using Casazen.Core.Exceptions;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.External;
using Casazen.Web.StaffCrm;
using Hangfire;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.BackgroundJobs;

public sealed class StaffOutreachJob(AppDbContext db, StaffCrmStore store, IEmailService email,
    IWhatsAppSender whatsapp, ILogger<StaffOutreachJob> logger, ISupplierService suppliers)
{
    // Commit the claim before calling a provider. Never automatically replay an ambiguous delivery.
    [DisableConcurrentExecution(JobLockTimeouts.DefaultSeconds)]
    public async Task ExecuteAsync(CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync("""
            UPDATE staff_outreach SET state='unknown', changed=now()
            WHERE state='sending' AND changed < now() - interval '15 minutes'
            """, ct);
        var ids = await db.Database.SqlQueryRaw<Guid>("""
            SELECT id FROM staff_outreach WHERE state='queued' ORDER BY created, id LIMIT 40
            """).ToListAsync(ct);
        foreach (var id in ids)
        {
            var claims = await db.Database.SqlQuery<string>($"""
                UPDATE staff_outreach AS o SET state='sending', changed=now()
                FROM staff_prospects AS p
                WHERE o.id={id} AND o.state='queued' AND o.prospect=p.id
                RETURNING json_build_object('channel', o.channel, 'profile', p.profile,
                    'token', p.unsubscribe, 'delivery', o.payload)::text
                """).ToListAsync(ct);
            if (claims.Count == 0) continue;
            var state = "unknown";
            try
            {
                var claim = JsonSerializer.Deserialize<Claim>(claims[0], Prospect.Json)!;
                state = await DeliverAsync(id, claim, ct);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Staff CRM delivery {Id} uncertain ({Type})", id, ex.GetType().Name);
            }
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE staff_outreach SET state={state}, changed=now() WHERE id={id}", ct);
            await Task.Delay(750, ct);
        }
    }

    private sealed record Claim(string Channel, Prospect Profile, Guid Token, Delivery Delivery);

    private async Task<string> DeliverAsync(Guid id, Claim claim, CancellationToken ct)
    {
        var p = claim.Profile;
        var d = claim.Delivery;
        if (!store.Ready(claim.Channel) || !p.Eligible(claim.Channel) ||
            p.Address(claim.Channel) != d.To || p.Revision != d.Revision)
            return "excluded";

        if (claim.Channel == "invite")
        {
            try
            {
                var invite = await suppliers.CreateInviteAsync(p.Email, p.ComuneCode, [p.Segment], d.Body, ct);
                await db.Database.ExecuteSqlInterpolatedAsync($"""
                    UPDATE staff_outreach SET payload=payload || jsonb_build_object('inviteId', {invite.InviteId})
                    WHERE id={id}
                    """, ct);
                return "created";
            }
            catch (DomainConflictException) { return "duplicate"; }
            catch (DomainRuleException) { return "failed"; }
        }

        if (claim.Channel == "whatsapp")
        {
            if (store.Template != d.Template || store.Language != d.Language || p.Render(store.TemplateText) != d.Body)
                return "excluded";
            var result = await whatsapp.SendTemplateAsync(d.To, d.Template, d.Language,
                [new(d.Company), new(d.Area)], ct);
            return result.Sent ? "accepted" : "unknown";
        }

        var url = $"{store.ApiRoot}/api/staff-optout/{claim.Token:D}";
        var html = "<div style=\"white-space:pre-wrap\">" + WebUtility.HtmlEncode(d.Body) +
            $"</div><hr><a href=\"{WebUtility.HtmlEncode(url)}\">CasaZen · Disiscriviti / Unsubscribe</a>";
        var response = await email.SendEmailWithHeadersAsync(d.To, d.Subject, html,
            new Dictionary<string, string>
            {
                ["List-Unsubscribe"] = $"<{url}>",
                ["List-Unsubscribe-Post"] = "List-Unsubscribe=One-Click"
            });
        return response.Success ? "accepted" : response.IsTransient ? "unknown" : "failed";
    }
}
