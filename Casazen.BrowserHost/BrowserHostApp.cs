using System.Security.Cryptography;
using System.Text;
using Casazen.Core.Agents.Models;
using Microsoft.Extensions.Options;

namespace Casazen.BrowserHost;

public static class BrowserHostApp
{
    // A saved session of a site, plus the policy.
    private const int MaxRequestBytes = 512 * 1024;

    private const int MaxHosts = 60;

    public static async Task<int> Main(string[] args)
    {
        if (args is [BrowserKeeper.Mode, .. var browser])
            return await BrowserKeeper.RunAsync(browser);

        var app = Build(args);
        if (app.Services.GetRequiredService<IOptions<BrowserHostOptions>>().Value.Problem(app.Environment.IsProduction()) is { } problem)
        {
            app.Logger.LogCritical("The browser service does not start: {Problem}", problem);
            return 1;
        }

        await app.RunAsync();
        return 0;
    }

    public static WebApplication Build(string[] args, Action<WebApplicationBuilder>? configure = null)
    {
        var builder = WebApplication.CreateSlimBuilder(args);
        builder.Services.Configure<BrowserHostOptions>(builder.Configuration.GetSection(BrowserHostOptions.Section));
        builder.Services.AddSingleton<BrowserSessions>();
        builder.Services.AddHostedService(services => services.GetRequiredService<BrowserSessions>());
        builder.WebHost.ConfigureKestrel(server => server.Limits.MaxRequestBodySize = MaxRequestBytes);
        // The framework would write the addresses of the sessions, which are keys to them.
        builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
        configure?.Invoke(builder);

        var app = builder.Build();
        app.MapGet(PortalBrowserProtocol.HealthPath, (BrowserSessions sessions, IOptions<BrowserHostOptions> options) =>
            File.Exists(options.Value.Executable) ? Results.Ok(new { status = "ok", sessions = sessions.Count }) : Results.StatusCode(StatusCodes.Status503ServiceUnavailable));

        var sessions = app.MapGroup(PortalBrowserProtocol.SessionsPath).AddEndpointFilter(RequireKeyAsync);
        sessions.MapPost("/", OpenAsync);
        sessions.MapPost("/{id}/actions", ActAsync);
        sessions.MapDelete("/{id}", async (string id, BrowserSessions open) =>
        {
            await open.CloseAsync(id);
            return Results.NoContent();
        });
        return app;
    }

    private static async ValueTask<object?> RequireKeyAsync(EndpointFilterInvocationContext context, EndpointFilterDelegate next)
    {
        var http = context.HttpContext;
        http.Response.Headers.CacheControl = "no-store";
        var key = http.RequestServices.GetRequiredService<IOptions<BrowserHostOptions>>().Value.Key;
        var given = SHA256.HashData(Encoding.UTF8.GetBytes(http.Request.Headers.Authorization.ToString()));
        return key.Length >= PortalBrowserProtocol.MinKeyLength && CryptographicOperations.FixedTimeEquals(given, SHA256.HashData(Encoding.UTF8.GetBytes($"Bearer {key}")))
            ? await next(context)
            : Results.Unauthorized();
    }

    private static async Task<IResult> OpenAsync(PortalBrowserSession request, BrowserSessions sessions, ILoggerFactory loggers, CancellationToken ct)
    {
        if (request.Hosts is not { Count: > 0 } || request.ResourceHosts is null || request.SecretHosts is null
            || request.Hosts.Count + request.ResourceHosts.Count > MaxHosts
            || !request.Hosts.All(IsPlainName)
            || !request.ResourceHosts.All(host => IsPlainName(host.StartsWith("*.", StringComparison.Ordinal) ? host[2..] : host))
            || !request.SecretHosts.All(request.Hosts.Contains))
        {
            return Results.Json(new PortalBrowserReply(false, PortalBrowserErrors.InvalidAction), statusCode: StatusCodes.Status400BadRequest);
        }

        try
        {
            return await sessions.OpenAsync(request, ct) is { } id
                ? Results.Ok(new PortalBrowserSessionId(id))
                : Results.Json(new PortalBrowserReply(false, PortalBrowserErrors.Busy), statusCode: StatusCodes.Status429TooManyRequests);
        }
        catch (Exception error) when (error is not OperationCanceledException)
        {
            // Never the message of a site or the saved session: only the kind of failure, and in words of this program why the browser did not start.
            loggers.CreateLogger(nameof(BrowserHostApp)).LogError(
                "The browser could not be opened: {Kind} {Reason}", error.GetType().Name, error is BrowserStartException ? error.Message : string.Empty);
            return Results.Json(new PortalBrowserReply(false, PortalBrowserErrors.BrowserFailed), statusCode: StatusCodes.Status503ServiceUnavailable);
        }
    }

    private static async Task<IResult> ActAsync(string id, PortalBrowserAction action, BrowserSessions sessions, CancellationToken ct)
    {
        if (sessions.Find(id) is not { } session)
            return Results.Json(new PortalBrowserReply(false, PortalBrowserErrors.SessionGone), statusCode: StatusCodes.Status404NotFound);

        try
        {
            return Results.Ok(await session.ActAsync(action, ct));
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Results.Ok(new PortalBrowserReply(false, PortalBrowserErrors.Timeout));
        }
    }

    private static bool IsPlainName(string? host) =>
        host is { Length: > 0 and <= 253 } && Uri.CheckHostName(host) == UriHostNameType.Dns && host.Contains('.') && host == host.ToLowerInvariant();
}
