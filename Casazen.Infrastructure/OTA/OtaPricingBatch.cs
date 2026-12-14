using Casazen.Infrastructure.OTA.Resilience;
using Microsoft.Extensions.Logging;
using System.Net;

namespace Casazen.Infrastructure.OTA;

internal sealed class OtaPricingBatch(string platform, OtaRateLimiter limiter, ILogger logger)
{
    private const int MaxRetries = 3;

    internal async Task<Dictionary<DateOnly, bool>> RunAsync(
        Dictionary<DateOnly, decimal>? prices,
        Func<DateOnly, decimal, Task<HttpResponseMessage>> send)
    {
        var results = new Dictionary<DateOnly, bool>();
        if (prices is null) return results;

        foreach (var (date, price) in prices)
        {
            results[date] = price > 0 && await SendAsync(date, price, send);
        }
        return results;
    }

    private async Task<bool> SendAsync(DateOnly date, decimal price, Func<DateOnly, decimal, Task<HttpResponseMessage>> send)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                // Release the permit before backoff. A recursive retry can block on its own permit.
                using var permit = await limiter.AcquireAsync(platform);
                using var response = await send(date, price);
                if (response.IsSuccessStatusCode) return true;

                if (attempt == MaxRetries || (response.StatusCode != HttpStatusCode.RequestTimeout && (int)response.StatusCode < 500))
                {
                    logger.LogWarning("{Platform} pricing failed for {Date} with {Status}", platform, date, response.StatusCode);
                    return false;
                }
            }
            catch (HttpRequestException ex) when (attempt < MaxRetries)
            {
                logger.LogWarning(ex, "{Platform} pricing request failed for {Date}, retrying", platform, date);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "{Platform} pricing failed for {Date}", platform, date);
                return false;
            }

            await Task.Delay(TimeSpan.FromSeconds(1 << attempt));
        }
    }
}
