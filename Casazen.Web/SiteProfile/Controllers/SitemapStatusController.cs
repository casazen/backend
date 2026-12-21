using Casazen.Web.Authorization;
using Casazen.Web.Seo;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Caching.Memory;

namespace Casazen.Web.SiteProfile.Controllers;

[ApiController]
public sealed class SitemapStatusController(IPublicSeoService seo, IMemoryCache cache, ILogger<SitemapStatusController> log) : ControllerBase
{
    private async Task<SitemapCounts?> ReadAsync(string name, CancellationToken ct)
    {
        try
        {
            return await cache.GetOrCreateAsync("seo:availability:" + name, async item =>
            {
                item.AbsoluteExpirationRelativeToNow = TimeSpan.FromMinutes(2);
                return (await (name == "book" ? seo.BookingInventoryAsync(ct) : seo.SupplierInventoryAsync(ct))).Counts;
            });
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            log.LogWarning("Sitemap {Name} could not be checked ({Type})", name, ex.GetType().Name);
            return null;
        }
    }

    [HttpGet("api/public/sitemap-status")]
    [AllowAnonymous]
    public async Task<IActionResult> Availability(CancellationToken ct)
    {
        static string Status(SitemapCounts? counts) => counts == null ? "retry" : counts.Emitted > 0 ? "available" : "empty";
        var book = Status(await ReadAsync("book", ct));
        var supplier = Status(await ReadAsync("supplier", ct));
        Response.Headers.CacheControl = book == "retry" || supplier == "retry" ? "no-store" : "public, max-age=60";
        return Ok(new { book, supplier });
    }

    [HttpGet("api/admin/seo/sitemaps")]
    [Authorize(Policy = CasazenPolicies.AdminOnly)]
    [ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
    public async Task<IActionResult> Diagnostics(CancellationToken ct) =>
        Ok(new { book = await ReadAsync("book", ct), supplier = await ReadAsync("supplier", ct) });
}
