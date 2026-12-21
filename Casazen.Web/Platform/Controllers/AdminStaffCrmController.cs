using System.Security.Claims;
using System.Text.Json;
using Casazen.Infrastructure.Data;
using Casazen.Web.Authorization;
using Casazen.Web.StaffCrm;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace Casazen.Web.Controllers;

[ApiController]
[Authorize(Policy = CasazenPolicies.AdminOnly)]
[Route("api/admin/staff-crm")]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class AdminStaffCrmController(AppDbContext db, StaffCrmStore store) : ControllerBase
{
    private string Actor => User.FindFirstValue(ClaimTypes.NameIdentifier) ?? User.FindFirstValue("sub") ?? "staff";

    [HttpGet]
    public async Task<IActionResult> List(CancellationToken ct)
    {
        var history = await db.Database.SqlQueryRaw<string>("""
            SELECT json_build_object('id',id,'prospect',prospect,'batch',batch,'channel',channel,
                'state',state,'date',changed,'subject',payload->>'subject')::text
            FROM staff_outreach ORDER BY created DESC LIMIT 2000
            """).ToListAsync(ct);
        return Ok(new
        {
            prospects = await store.ListAsync(ct),
            history = history.Select(x => JsonSerializer.Deserialize<JsonElement>(x)),
            email = store.Ready("email"),
            whatsapp = store.Ready("whatsapp"),
            store.TemplateText,
            store.Language,
            store.Template
        });
    }

    [HttpPost("import")]
    [RequestSizeLimit(5_000_000)]
    public async Task<IActionResult> Import(Prospect[] records, CancellationToken ct)
    {
        if (records.Length is < 1 or > 1000 || records.Any(p => p is null || !p.Valid()))
            return BadRequest();
        return Ok(new { added = await store.ImportAsync(records, ct) });
    }

    [HttpPost("save")]
    public async Task<IActionResult> Save(Prospect record, CancellationToken ct)
    {
        if (!record.Valid()) return BadRequest();
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var previous = await store.ReadAsync(record.Id, ct);
        if (previous == null || previous.Revision != record.Revision) return Conflict();
        var updated = record.ForUpdate(previous);
        var data = JsonSerializer.Serialize(updated, Prospect.Json);
        try
        {
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"UPDATE staff_prospects SET profile={data}::jsonb WHERE id={record.Id}", ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.UniqueViolation)
        {
            return Conflict();
        }
        var audit = JsonSerializer.Serialize(new
        {
            subject = updated.Blocked ? "Non contattare" : updated.Stage,
            updated.EmailProof,
            updated.WhatsappProof,
            updated.CallProof,
            updated.Notes,
            updated.Next
        }, Prospect.Json);
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO staff_outreach(id, prospect, batch, channel, payload, actor, state)
            VALUES ({Guid.NewGuid()}, {record.Id}, {Guid.NewGuid()}, 'crm', {audit}::jsonb, {Actor}, 'saved')
            """, ct);
        await tx.CommitAsync(ct);
        return Ok(updated);
    }

    [HttpPost("send")]
    public async Task<IActionResult> Send(Campaign campaign, CancellationToken ct)
    {
        if (campaign.Batch == Guid.Empty || campaign.Recipients.Count is < 1 or > 500 ||
            !store.Ready(campaign.Channel) || campaign.Body.Length > 6000 ||
            (campaign.Channel == "email" && (string.IsNullOrWhiteSpace(campaign.Body) ||
             string.IsNullOrWhiteSpace(campaign.Subject) || campaign.Subject.Length > 180 || campaign.Subject.Any(char.IsControl))) ||
            (campaign.Channel == "whatsapp" && campaign.Body != store.TemplateText))
            return BadRequest();

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var ids = campaign.Recipients.Keys.ToArray();
        var rows = await db.Database.SqlQuery<string>($"""
            SELECT profile::text FROM staff_prospects WHERE id = ANY({ids}) ORDER BY id FOR UPDATE
            """).ToListAsync(ct);
        if (rows.Count != ids.Length) return Conflict();

        var deliveries = new Dictionary<string, Delivery>();
        var wa = campaign.Channel == "whatsapp";
        foreach (var row in rows)
        {
            var p = JsonSerializer.Deserialize<Prospect>(row, Prospect.Json)!;
            if (p.Revision != campaign.Recipients[p.Id] || !p.Eligible(campaign.Channel)) return Conflict();
            if (wa && string.IsNullOrWhiteSpace(p.Area)) return BadRequest();
            deliveries.Add(p.Id, new Delivery(p.Address(campaign.Channel), wa ? store.Template : p.Render(campaign.Subject),
                p.Render(campaign.Body), wa ? store.Template : "", wa ? store.Language : "", p.Name, p.Area, p.Revision));
        }
        var data = JsonSerializer.Serialize(deliveries, Prospect.Json);
        var added = await db.Database.ExecuteSqlInterpolatedAsync($"""
            INSERT INTO staff_outreach(id, prospect, batch, channel, payload, actor)
            SELECT gen_random_uuid(), key, {campaign.Batch}, {campaign.Channel}, value, {Actor}
            FROM jsonb_each({data}::jsonb)
            ON CONFLICT (batch, prospect) DO NOTHING
            """, ct);
        await tx.CommitAsync(ct);
        return Ok(new { added });
    }

    [HttpPost("cancel/{batch:guid}")]
    public async Task<IActionResult> Cancel(Guid batch, CancellationToken ct)
    {
        var count = await db.Database.ExecuteSqlInterpolatedAsync(
            $"UPDATE staff_outreach SET state='cancelled', changed=now() WHERE batch={batch} AND state='queued'", ct);
        return Ok(new { count });
    }
}
