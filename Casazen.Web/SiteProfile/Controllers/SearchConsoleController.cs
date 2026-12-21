using Casazen.Core.SiteProfile.Contracts;
using Casazen.Web.Authorization;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;

namespace Casazen.Web.SiteProfile.Controllers;

[ApiController]
[Route("api/admin/seo/search-console")]
[Authorize(Policy = CasazenPolicies.AdminOnly)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class SearchConsoleController(ISearchConsoleReport report) : ControllerBase
{
    [HttpGet]
    [ProducesResponseType(typeof(SearchReport), StatusCodes.Status200OK)]
    public async Task<ActionResult<SearchReport>> GetAsync(CancellationToken cancellationToken) =>
        Ok(await report.ReadAsync(cancellationToken));
}
