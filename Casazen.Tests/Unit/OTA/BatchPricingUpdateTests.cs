using System.Net;
using System.Text.Json;
using Casazen.Infrastructure.OTA;
using Casazen.Infrastructure.OTA.Resilience;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Casazen.Tests.Unit.OTA;

public class BatchPricingUpdateTests
{
    [Fact]
    public void UpdatePricingBatchAsync_BatchMethodExistsOnAllAdapters()
    {
        var adapterType = typeof(Casazen.Infrastructure.OTA.IChannelAdapter);
        var method = adapterType.GetMethod("UpdatePricingBatchAsync");
        Assert.NotNull(method);
        Assert.True(method.ReturnType.Name.StartsWith("Task"), "Method should be async");
    }

    [Fact]
    public void UpdatePricingBatchAsync_ReturnsCorrectType()
    {
        var adapterType = typeof(Casazen.Infrastructure.OTA.IChannelAdapter);
        var method = adapterType.GetMethod("UpdatePricingBatchAsync");

        Assert.NotNull(method);
        var returnType = method.ReturnType;

        Assert.True(returnType.IsGenericType);
        var genericArg = returnType.GetGenericArguments()[0];
        Assert.True(genericArg.IsGenericType);
        Assert.Equal("Dictionary`2", genericArg.Name);
    }

    [Fact]
    public void UpdatePricingBatchAsync_MethodSignatureIsCorrect()
    {
        var adapterType = typeof(Casazen.Infrastructure.OTA.IChannelAdapter);
        var method = adapterType.GetMethod("UpdatePricingBatchAsync");

        Assert.NotNull(method);
        var parameters = method.GetParameters();

        Assert.Equal(2, parameters.Length);
        Assert.Equal("externalPropertyId", parameters[0].Name);
        Assert.Equal(typeof(string), parameters[0].ParameterType);
        Assert.Equal("pricesByDate", parameters[1].Name);
    }

    [Theory]
    [InlineData("Agoda", "api.agoda.com")]
    [InlineData("BookingCom", "api.booking.com")]
    [InlineData("Expedia", "api.expediagroup.com")]
    [InlineData("TripAdvisor", "api.tripadvisor.com")]
    [InlineData("Vrbo", "api.vrbo.com")]
    public async Task Partner_requests_preserve_credentials_and_isolate_failed_dates(string platform, string host)
    {
        var handler = new Responses(HttpStatusCode.OK, HttpStatusCode.BadRequest, HttpStatusCode.OK);
        using var client = new HttpClient(handler);
        var limiter = CreateLimiter();
        IChannelAdapter adapter = platform switch
        {
            "Agoda" => new AgodaAdapter(client, NullLogger<AgodaAdapter>.Instance, limiter),
            "BookingCom" => new BookingComAdapter(client, NullLogger<BookingComAdapter>.Instance, limiter),
            "Expedia" => new ExpediaAdapter(client, NullLogger<ExpediaAdapter>.Instance, limiter),
            "TripAdvisor" => new TripAdvisorAdapter(client, NullLogger<TripAdvisorAdapter>.Instance, limiter),
            "Vrbo" => new VrboAdapter(client, NullLogger<VrboAdapter>.Instance, limiter),
            _ => throw new ArgumentOutOfRangeException(nameof(platform))
        };

        Assert.Equal(platform, adapter.Platform);
        Assert.True(await adapter.ValidateCredentialsAsync("key"));
        Assert.Equal(("GET", $"https://{host}/v1/properties", "Bearer key", ""), handler.Calls.Single());

        var day = new DateOnly(2026, 2, 1);
        var results = await adapter.UpdatePricingBatchAsync("unit", new()
        {
            [day] = 0,
            [day.AddDays(1)] = 100,
            [day.AddDays(2)] = 123.456m
        });
        Assert.False(results[day]);
        Assert.False(results[day.AddDays(1)]);
        Assert.True(results[day.AddDays(2)]);
        Assert.Equal(3, handler.Calls.Count);
        var call = handler.Calls.Last();
        Assert.Equal("PUT", call.Method);
        Assert.Equal($"https://{host}/v1/properties/unit/pricing", call.Url);
        using var json = JsonDocument.Parse(call.Body);
        Assert.Equal("2026-02-03", json.RootElement.GetProperty("date").GetString());
        Assert.Equal(123.46m, json.RootElement.GetProperty("price").GetDecimal());
    }

    [Fact]
    public async Task Airbnb_requires_credentials_and_keeps_its_calendar_payload()
    {
        var handler = new Responses(HttpStatusCode.OK, HttpStatusCode.OK);
        using var client = new HttpClient(handler);
        var adapter = new AirbnbAdapter(client, NullLogger<AirbnbAdapter>.Instance, CreateLimiter());
        var date = new DateOnly(2026, 2, 1);
        var prices = new Dictionary<DateOnly, decimal> { [date] = 123.45m };

        Assert.False((await adapter.UpdatePricingBatchAsync("unit", prices))[date]);
        Assert.Empty(handler.Calls);
        Assert.True(await adapter.ValidateCredentialsAsync("key"));
        Assert.True((await adapter.UpdatePricingBatchAsync("unit", prices))[date]);
        var call = handler.Calls.Last();
        Assert.Equal("https://api.airbnb.com/v2/calendar/pricing", call.Url);
        Assert.Equal("Bearer key", call.Auth);
        using var json = JsonDocument.Parse(call.Body);
        Assert.Equal("unit", json.RootElement.GetProperty("listingId").GetString());
        Assert.Equal("EUR", json.RootElement.GetProperty("currency").GetString());
        Assert.Equal(123.45m, json.RootElement.GetProperty("price").GetDecimal());
        Assert.Equal(date.ToDateTime(TimeOnly.MinValue), json.RootElement.GetProperty("date").GetDateTime());
    }

    [Fact]
    public async Task Retry_releases_the_only_concurrent_permit()
    {
        var handler = new Responses(HttpStatusCode.ServiceUnavailable, HttpStatusCode.OK);
        using var client = new HttpClient(handler);
        var adapter = new AgodaAdapter(client, NullLogger<AgodaAdapter>.Instance, CreateLimiter());
        var date = new DateOnly(2026, 2, 1);
        var results = await adapter.UpdatePricingBatchAsync("unit", new() { [date] = 100 })
            .WaitAsync(TimeSpan.FromSeconds(8));

        Assert.True(results[date]);
        Assert.Equal(2, handler.Calls.Count);
    }

    private static OtaRateLimiter CreateLimiter() => new(new ConfigurationBuilder()
        .AddInMemoryCollection(new Dictionary<string, string?> { ["OTA:Resilience:Agoda:MaxConcurrentRequests"] = "1" })
        .Build(), NullLogger<OtaRateLimiter>.Instance);

    private sealed class Responses(params HttpStatusCode[] statuses) : HttpMessageHandler
    {
        public List<(string Method, string Url, string Auth, string Body)> Calls { get; } = [];

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken token)
        {
            Calls.Add((request.Method.Method, request.RequestUri!.AbsoluteUri, request.Headers.Authorization?.ToString() ?? "",
                request.Content is null ? "" : await request.Content.ReadAsStringAsync(token)));
            return new HttpResponseMessage(statuses[Calls.Count - 1]);
        }
    }
}
