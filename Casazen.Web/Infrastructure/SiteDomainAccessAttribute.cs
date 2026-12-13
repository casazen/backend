using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Casazen.Web.Infrastructure;

[AttributeUsage(AttributeTargets.Method, AllowMultiple = false)]
public sealed class SiteDomainAccessAttribute() : TypeFilterAttribute(typeof(SiteDomainAccessFilter))
{
}

public sealed class SiteDomainAccessFilter(AppDbContext db, IConfiguration configuration) : IAsyncResourceFilter
{
    public const string Module = "direct-booking";

    public async Task OnResourceExecutionAsync(ResourceExecutingContext context, ResourceExecutionDelegate next)
    {
        if (context.HttpContext.User.GetSiteConnection() is { } site)
        {
            // The plugin authenticates with its site credential, which identifies the owning workspace.
            var http = context.HttpContext;
            http.Features.Set(await CommercialModuleAccess.ResolveAsync(db, site.OrgId, configuration, http.RequestAborted));
            if (CommercialAccessFilter.Denied(http, Module) is { } denial)
            {
                context.Result = denial;
                return;
            }
        }

        await next();
    }
}
