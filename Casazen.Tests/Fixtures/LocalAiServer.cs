using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;

namespace Casazen.Tests.Fixtures;

/// <summary>A real HTTP server on this machine in the place of an AI provider: it gives the answers of the test in order and remembers what it received.</summary>
internal sealed class LocalAiServer : IAsyncDisposable
{
    private readonly WebApplication _app;

    private LocalAiServer(WebApplication app) => _app = app;

    public List<(string Path, string Body, Dictionary<string, string> Headers)> Requests { get; } = [];

    public string Url => _app.Urls.First();

    public static async Task<LocalAiServer> StartAsync(params Func<HttpContext, Task>[] answers)
    {
        var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions());
        builder.WebHost.UseKestrelCore().UseUrls("http://127.0.0.1:0");
        var app = builder.Build();
        var server = new LocalAiServer(app);
        app.Run(async context =>
        {
            using var reader = new StreamReader(context.Request.Body);
            var body = await reader.ReadToEndAsync();
            server.Requests.Add((context.Request.Path, body, context.Request.Headers.ToDictionary(header => header.Key, header => header.Value.ToString(), StringComparer.OrdinalIgnoreCase)));
            await answers[server.Requests.Count - 1](context);
        });
        await app.StartAsync();
        return server;
    }

    public static Func<HttpContext, Task> Json(int status, string body, Action<HttpResponse>? headers = null) => async context =>
    {
        context.Response.StatusCode = status;
        context.Response.ContentType = "application/json";
        headers?.Invoke(context.Response);
        await context.Response.WriteAsync(body);
    };

    /// <summary>The headers and the start of a body arrive, the rest never does.</summary>
    public static Func<HttpContext, Task> HalfAnswer(string start) => async context =>
    {
        context.Response.ContentType = "application/json";
        await context.Response.WriteAsync(start);
        await context.Response.Body.FlushAsync();
        await Task.Delay(Timeout.InfiniteTimeSpan, context.RequestAborted).ContinueWith(_ => { }, TaskScheduler.Default);
    };

    public static HttpClient Client(TimeSpan? timeout = null) =>
        new(new SocketsHttpHandler { UseProxy = false }) { Timeout = timeout ?? TimeSpan.FromSeconds(30) };

    public ValueTask DisposeAsync() => _app.DisposeAsync();
}
