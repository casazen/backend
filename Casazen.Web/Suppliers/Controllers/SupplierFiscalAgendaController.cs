using System.Globalization;
using System.Text;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Core.Suppliers;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Data;
using Casazen.Web.Authorization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Options;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/supplier/billing/fiscal-addon")]
[Authorize(Policy = CasazenPolicies.Supplier)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SupplierFiscalAgendaController(AppDbContext db, ISupplierOrgContextResolver supplier,
    IServiceRequestService requests, IOptions<SupplierPaymentsOptions> options, IFeatureFlags flags, TimeProvider clock) : ControllerBase
{
    public sealed record Deadline(Guid Id, string Title, DateOnly DueDate, int AmountCents, string Currency,
        string Status, bool Overdue, bool CanRemind, DateTime? LastReminderAt);
    public sealed record Schedule(int Year, int Month, Deadline[] Items);

    private async Task<Guid?> AuthorizedOrgAsync(CancellationToken ct)
    {
        if (await supplier.GetLinkedSupplierOrgIdAsync(ct) is not { } id) return null;
        var org = await db.Orgs.AsNoTracking().SingleOrDefaultAsync(o => o.Id == id, ct);
        return SupplierPlans.For(org).Business ? id : null;
    }

    private IQueryable<ServiceRequestPayment> Payments(Guid orgId) => db.ServiceRequestPayments.AsNoTracking()
        .Where(p => p.SupplierOrgId == orgId && p.ServiceRequest.SupplierOrgId == orgId)
        .IgnoreQueryFilters([AppDbContext.TenantQueryFilter]);

    private IQueryable<GuestSupplierOrder> Guests(Guid orgId) => db.GuestSupplierOrders.AsNoTracking()
        .Where(o => o.SupplierOrgId == orgId && o.StripeLive != o.StripeSandbox && o.StripePaymentIntentId != null);

    private bool CanRemind(ServiceRequestPayment p, DateTime now) =>
        flags.IsEnabled(FeatureFlags.SupplierOnlinePayments) && p.ServiceRequest.Status == ServiceRequestStatus.Completato &&
        p.ServiceRequest.PaymentMode == ServiceRequestPaymentMode.Online && !p.ServiceRequest.FinalAmountNeedsConfirmation &&
        p.PayerKind == ServicePayerKind.Host && p.CapturedAt == null && p.PaidAt == null &&
        ServicePaymentSchedule.IsOwed(p.Status) && p.RequestedAt != null && p.SentCount is > 0 and < ServicePaymentLimits.MaxPaymentEmails &&
        p.LastSentAt is { } sent && now - sent >= TimeSpan.FromHours(ServicePaymentLimits.MinHoursBetweenRequests);

    [HttpGet("deadlines")]
    public async Task<IActionResult> Deadlines([FromQuery] int year, [FromQuery] int month, CancellationToken ct)
    {
        if (await AuthorizedOrgAsync(ct) is not { } orgId) return Forbid();
        if (year is < 2000 or > 9998 || month is < 1 or > 12) return BadRequest();
        var period = new DateOnly(year, month, 1);
        var from = RomeCalendar.StartOfDayUtc(period);
        var end = RomeCalendar.StartOfDayUtc(period.AddMonths(1));
        var now = clock.GetUtcNow().UtcDateTime;
        var days = options.Value.LateAfterDays;
        var payments = await Payments(orgId).Include(p => p.ServiceRequest)
            .Where(p => p.Status != ServicePaymentStatus.Canceled && p.CreatedAt < end &&
                (p.CreatedAt >= from || p.RequestedAt >= from.AddDays(-days) || p.ReleaseAt >= from ||
                 p.ReleasedAt >= from || p.PaidAt >= from || p.CapturedAt >= from || p.LateAt >= from))
            .ToListAsync(ct);
        var rows = new List<Deadline>();
        foreach (var payment in payments)
        {
            var owed = ServicePaymentSchedule.IsOwed(payment.Status);
            var due = (owed ? payment.LateAt ?? ServicePaymentSchedule.LateSince(payment.RequestedAt, days)
                : payment.ReleasedAt ?? payment.ReleaseAt ?? payment.PaidAt ?? payment.CapturedAt) ?? payment.CreatedAt;
            if (due < from || due >= end) continue;
            rows.Add(new(payment.Id, payment.ServiceRequest.ServiceNameSnapshot ?? payment.ServiceRequest.Category,
                RomeCalendar.DateInRome(due), payment.AmountCents - payment.RefundedCents, payment.Currency,
                payment.Status.ToString(), owed && payment.RequestedAt.HasValue && due <= now,
                CanRemind(payment, now), payment.SentCount > 1 ? payment.LastSentAt : null));
        }
        var guests = await Guests(orgId).Where(o => o.BillingJson != null &&
            (o.StripeReleasedAt ?? o.CompletedAt ?? o.RequestedFor) >= from &&
            (o.StripeReleasedAt ?? o.CompletedAt ?? o.RequestedFor) < end)
            .Select(o => new
            {
                o.Id,
                o.ServiceName,
                o.State,
                o.Currency,
                Due = o.StripeReleasedAt ?? o.CompletedAt ?? o.RequestedFor,
                Amount = o.SupplierPriceCents + o.CommissionCents - o.RefundCents
            }).ToListAsync(ct);
        rows.AddRange(guests.Select(o => new Deadline(o.Id, o.ServiceName, RomeCalendar.DateInRome(o.Due), o.Amount, o.Currency,
            o.State.ToString(), false, false, null)));
        return Ok(new Schedule(year, month, rows.OrderBy(r => r.DueDate).ThenBy(r => r.Id).ToArray()));
    }

    [HttpPost("deadlines/{id:guid}/remind")]
    [FeatureGate(FeatureFlags.SupplierOnlinePayments)]
    public async Task<IActionResult> Remind(Guid id, CancellationToken ct)
    {
        if (await AuthorizedOrgAsync(ct) is not { } orgId) return Forbid();
        var payment = await Payments(orgId).Include(p => p.ServiceRequest).SingleOrDefaultAsync(p => p.Id == id, ct);
        if (payment == null) return NotFound();
        if (!CanRemind(payment, clock.GetUtcNow().UtcDateTime)) return Conflict(new { code = "payment_reminder_unavailable" });
        await requests.RequestPaymentAsync(payment.ServiceRequestId, orgId, ct);
        return Accepted();
    }

    [HttpGet("report")]
    public async Task<IActionResult> Report([FromQuery] int year, [FromQuery] int month, CancellationToken ct)
    {
        if (await AuthorizedOrgAsync(ct) is not { } orgId) return Forbid();
        if (year is < 2000 or > 9998 || month is < 1 or > 12) return BadRequest();
        var period = new DateOnly(year, month, 1);
        var from = RomeCalendar.StartOfDayUtc(period);
        var end = RomeCalendar.StartOfDayUtc(period.AddMonths(1));
        var csv = new StringBuilder("\uFEFFdata;tipo;numero;riferimento;valuta;totale;iva;stato_sdi\r\n");
        var it = CultureInfo.GetCultureInfo("it-IT");
        void Append(Guid id, string currency, string? json)
        {
            if (ServiceBilling.Read(json) is not { } state) return;
            foreach (var doc in state.Documents.Where(d => d.IssuedAt >= from && d.IssuedAt < end))
            {
                var sign = doc.Kind == "credit" ? -1 : 1;
                csv.Append(RomeCalendar.DateInRome(doc.IssuedAt).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))
                    .Append(';').Append(doc.Kind == "credit" ? "NC" : "FT").Append(';').Append(Cell(doc.Number))
                    .Append(';').Append(id).Append(';').Append(Cell(currency)).Append(';')
                    .Append((doc.AmountCents * sign / 100m).ToString("F2", it)).Append(';')
                    .Append((doc.VatCents * sign / 100m)?.ToString("F2", it)).Append(';').Append(Cell(doc.Status)).Append("\r\n");
            }
        }
        // Filter on document dates, since a credit may arrive months after the original payment.
        await foreach (var p in Payments(orgId).Where(p => p.BillingJson != null && p.CreatedAt < end)
            .Select(p => new { p.ServiceRequestId, p.Currency, p.BillingJson }).AsAsyncEnumerable().WithCancellation(ct))
            Append(p.ServiceRequestId, p.Currency, p.BillingJson);
        await foreach (var g in Guests(orgId).Where(g => g.BillingJson != null && g.CreatedAt < end)
            .Select(g => new { g.Id, g.Currency, g.BillingJson }).AsAsyncEnumerable().WithCancellation(ct))
            Append(g.Id, g.Currency, g.BillingJson);
        return File(Encoding.UTF8.GetBytes(csv.ToString()), "text/csv; charset=utf-8", $"fatture-{year:D4}-{month:D2}.csv");
    }

    private static string Cell(string? value)
    {
        var text = value?.Trim().Replace("\r", " ").Replace("\n", " ") ?? "";
        if (text.Length != 0 && "=+-@".Contains(text[0])) text = "'" + text;
        return "\"" + text.Replace("\"", "\"\"") + "\"";
    }
}
