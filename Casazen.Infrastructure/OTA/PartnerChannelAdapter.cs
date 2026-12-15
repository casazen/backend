using Casazen.Infrastructure.OTA.Resilience;
using Microsoft.Extensions.Logging;
using System.Net.Http.Json;

namespace Casazen.Infrastructure.OTA;

public abstract class PartnerChannelAdapter(
    string platform, string baseUrl, HttpClient httpClient, ILogger logger, OtaRateLimiter rateLimiter) : IChannelAdapter
{
    public string Platform => platform;

    public async Task<bool> ValidateCredentialsAsync(string apiKey, string? apiSecret = null)
    {
        using var permit = await rateLimiter.AcquireAsync(Platform);
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, $"{baseUrl}/properties");
            request.Headers.Add("Authorization", $"Bearer {apiKey}");
            using var response = await httpClient.SendAsync(request);
            return response.IsSuccessStatusCode;
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Platform} validation failed", Platform);
            return false;
        }
    }

    // TODO: Implement the partner-specific calls. These three operations retain their existing placeholder behavior.
    public async Task<List<OtaBookingModel>> GetBookingsAsync(string externalPropertyId, DateTime startDate, DateTime endDate)
    {
        using var permit = await rateLimiter.AcquireAsync(Platform);
        logger.LogInformation("Fetching {Platform} bookings for {PropertyId}", Platform, externalPropertyId);
        return [];
    }

    public Task<bool> UpdateAvailabilityAsync(string externalPropertyId, DateTime date, bool isAvailable) =>
        AcknowledgeAsync("availability");

    public Task<bool> UpdatePricingAsync(string externalPropertyId, DateTime date, decimal price) =>
        AcknowledgeAsync("pricing");

    private async Task<bool> AcknowledgeAsync(string operation)
    {
        using var permit = await rateLimiter.AcquireAsync(Platform);
        logger.LogInformation("Updating {Platform} {Operation}", Platform, operation);
        return true;
    }

    public Task<Dictionary<DateOnly, bool>> UpdatePricingBatchAsync(string externalPropertyId, Dictionary<DateOnly, decimal> pricesByDate) =>
        new OtaPricingBatch(Platform, rateLimiter, logger).RunAsync(pricesByDate,
            (date, price) => httpClient.PutAsJsonAsync($"{baseUrl}/properties/{externalPropertyId}/pricing",
                new { date, price = decimal.Round(price, 2) }));
}

public class AgodaAdapter(HttpClient httpClient, ILogger<AgodaAdapter> logger, OtaRateLimiter rateLimiter)
    : PartnerChannelAdapter("Agoda", "https://api.agoda.com/v1", httpClient, logger, rateLimiter);

public class BookingComAdapter(HttpClient httpClient, ILogger<BookingComAdapter> logger, OtaRateLimiter rateLimiter)
    : PartnerChannelAdapter("BookingCom", "https://api.booking.com/v1", httpClient, logger, rateLimiter);

public class ExpediaAdapter(HttpClient httpClient, ILogger<ExpediaAdapter> logger, OtaRateLimiter rateLimiter)
    : PartnerChannelAdapter("Expedia", "https://api.expediagroup.com/v1", httpClient, logger, rateLimiter);

public class TripAdvisorAdapter(HttpClient httpClient, ILogger<TripAdvisorAdapter> logger, OtaRateLimiter rateLimiter)
    : PartnerChannelAdapter("TripAdvisor", "https://api.tripadvisor.com/v1", httpClient, logger, rateLimiter);

public class VrboAdapter(HttpClient httpClient, ILogger<VrboAdapter> logger, OtaRateLimiter rateLimiter)
    : PartnerChannelAdapter("Vrbo", "https://api.vrbo.com/v1", httpClient, logger, rateLimiter);
