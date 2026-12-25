using System.Security.Claims;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authentication.JwtBearer;
using Microsoft.IdentityModel.Tokens;

namespace Casazen.Web.Agents.Mcp;

/// <summary>
/// The tokens of the connected assistants: given by the same sign-in service of the app, for this server only. From the token come the person and the scopes and nothing else;
/// the organization, the role and the houses are read from the database at every call.
/// </summary>
public static class AgentMcpAuthentication
{
    public const string Scheme = "AgentMcp";
    public const string ClientClaim = "azp";

    private const string SubjectClaim = "sub";
    private const string ProgramSuffix = "@clients";

    public static IServiceCollection AddAgentMcpAuthentication(this IServiceCollection services)
    {
        ArgumentNullException.ThrowIfNull(services);

        services.AddAuthentication().AddJwtBearer(Scheme, _ => { });
        services.AddOptions<JwtBearerOptions>(Scheme).Configure<AgentMcpSetup>(Configure);

        // The rest of the application finds the person already: tenant, blocked accounts and limits work as for the app. A token of the app is not even looked at here.
        services.PostConfigure<JwtBearerOptions>(JwtBearerDefaults.AuthenticationScheme, options => options.ForwardDefaultSelector = SchemeOf);
        return services;
    }

    public static string? SchemeOf(HttpContext context)
    {
        ArgumentNullException.ThrowIfNull(context);
        return context.Request.Path.StartsWithSegments(AgentMcpResource.Path) ? Scheme : null;
    }

    private static void Configure(JwtBearerOptions options, AgentMcpSetup setup)
    {
        if (setup.Resource is not { } resource)
            return;

        options.Authority = resource.SignInUrl;
        options.MapInboundClaims = false;
        options.SaveToken = false;
        options.TokenValidationParameters = new TokenValidationParameters
        {
            ValidIssuer = resource.SignInUrl,
            ValidAudience = resource.Url,
            ValidAlgorithms = [SecurityAlgorithms.RsaSha256, SecurityAlgorithms.RsaSsaPssSha256],
            ValidTypes = ["at+jwt", "JWT"],
            NameClaimType = SubjectClaim,
        };
        options.Events = new JwtBearerEvents
        {
            OnTokenValidated = KeepOnlyThePerson,
            OnAuthenticationFailed = context =>
            {
                Logger(context.HttpContext).LogWarning("The token of a connected assistant was refused: {Reason}", context.Exception.GetType().Name);
                return Task.CompletedTask;
            },
            OnChallenge = context =>
            {
                context.HandleResponse();
                return RefuseAsync(context.Response, StatusCodes.Status401Unauthorized, resource.Challenge(context.AuthenticateFailure is null ? null : "invalid_token"));
            },
            OnForbidden = context =>
                // Asking again to the sign-in helps only when the scope is missing: a person without the permission would go round in circles.
                AgentMcpScopes.MayRead(context.HttpContext.User) ? Task.CompletedTask : RefuseAsync(context.Response, StatusCodes.Status403Forbidden, resource.Challenge("insufficient_scope")),
        };
    }

    private static Task KeepOnlyThePerson(TokenValidatedContext context)
    {
        var subject = context.Principal?.FindFirst(SubjectClaim)?.Value;
        if (string.IsNullOrWhiteSpace(subject) || subject.EndsWith(ProgramSuffix, StringComparison.Ordinal) || DemoWorkspaces.IsLocal(subject))
        {
            context.Fail("The token does not belong to a person.");
            return Task.CompletedTask;
        }

        var claims = context.Principal!.Claims.Where(claim => claim.Type is SubjectClaim or AgentMcpScopes.ClaimType or ClientClaim).Select(claim => new Claim(claim.Type, claim.Value));
        context.Principal = new ClaimsPrincipal(new ClaimsIdentity(claims, Scheme, SubjectClaim, null));
        return Task.CompletedTask;
    }

    private static Task RefuseAsync(HttpResponse response, int status, string challenge)
    {
        response.StatusCode = status;
        response.Headers.WWWAuthenticate = challenge;
        return Task.CompletedTask;
    }

    private static ILogger Logger(HttpContext context) => context.RequestServices.GetRequiredService<ILoggerFactory>().CreateLogger(typeof(AgentMcpAuthentication));
}
