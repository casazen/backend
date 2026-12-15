using System.Globalization;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Mvc.Filters;

namespace Casazen.Web.Platform.Support;

/// <summary>Each action supplies its partition. An absent key leaves validation to the endpoint.</summary>
public abstract class PartitionRateLimitFilter(PerEmailRateLimiter limiter, ILogger logger) : IAsyncActionFilter
{
    protected abstract (string? Scope, string Key)? Partition(ActionExecutingContext context);

    public async Task OnActionExecutionAsync(ActionExecutingContext context, ActionExecutionDelegate next)
    {
        if (Partition(context) is not { } partition
            || limiter.TryAcquire(partition.Scope, partition.Key, out var retryAfter))
        {
            await next();
            return;
        }

        context.Result = RateLimitResponse.Reject(context.HttpContext, limiter, logger, retryAfter);
    }
}

internal static class RateLimitResponse
{
    internal static ObjectResult Reject(HttpContext httpContext, PerEmailRateLimiter limiter, ILogger logger, TimeSpan retryAfter)
    {
        logger.LogWarning(
            "Rate limit exceeded: policy {Policy} on {Method} {Route}. TraceId={TraceId}",
            limiter.PolicyName,
            httpContext.Request.Method,
            (httpContext.GetEndpoint() as RouteEndpoint)?.RoutePattern.RawText ?? "(no route)",
            ApiProblemDetails.GetTraceId(httpContext));

        return Create(httpContext, limiter.NamesTheWholeWindow ? limiter.Window : retryAfter);
    }

    /// <summary>
    /// The 429 of every limit of the booking (per IP, per address, per supplier and address, and the cap of unverified bookings of
    /// one address): <c>rate_limited</c> with <c>Retry-After</c>, so the four look alike and none says whether the address is known.
    /// </summary>
    internal static ObjectResult Create(HttpContext httpContext, TimeSpan retryAfter)
    {
        var retryAfterSeconds = Math.Max(1, (int)Math.Ceiling(retryAfter.TotalSeconds));
        httpContext.Response.Headers.RetryAfter = retryAfterSeconds.ToString(CultureInfo.InvariantCulture);

        var problem = ApiProblemDetails.Create(
            httpContext,
            StatusCodes.Status429TooManyRequests,
            ProblemCodes.RateLimited,
            "RateLimitedDetail",
            [retryAfterSeconds]);
        problem.Extensions["retryAfterSeconds"] = retryAfterSeconds;

        return new ObjectResult(problem)
        {
            StatusCode = StatusCodes.Status429TooManyRequests,
            ContentTypes = { ApiProblemDetails.ContentType },
        };
    }
}
