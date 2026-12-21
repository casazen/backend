using Casazen.Infrastructure.Data;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;

namespace Casazen.Web.Controllers;

[ApiController]
[AllowAnonymous]
[Route("api/staff-optout/{token:guid}")]
[ResponseCache(NoStore = true)]
public sealed class StaffOptOutController(AppDbContext db) : ControllerBase
{
    // Link previews and security scanners must not change subscription state.
    [HttpGet]
    public ContentResult Confirm() => Content("""
        <!doctype html><html lang="it"><meta charset="utf-8"><title>CasaZen</title>
        <h1>CasaZen</h1><form method="post"><button>Non contattarmi più / Unsubscribe</button></form></html>
        """, "text/html");

    [HttpPost]
    public async Task<IActionResult> Stop(Guid token, CancellationToken ct)
    {
        await db.Database.ExecuteSqlInterpolatedAsync($"""
            UPDATE staff_prospects SET profile = profile || jsonb_build_object(
                'blocked', true, 'emailProof', '', 'whatsappProof', '', 'callProof', '',
                'revision', (profile->>'revision')::int + 1)
            WHERE unsubscribe={token} AND NOT (profile->>'blocked')::boolean
            """, ct);
        return Content("CasaZen · Richiesta registrata / Request recorded.");
    }
}
