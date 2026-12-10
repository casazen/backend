using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Events;
using Casazen.Infrastructure.Octorate;
using Casazen.Web.Controllers;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.Controllers;

public class OctorateWebhookControllerTests
{
    private const string Secret = "unit-test-webhook-secret-0123456789abcdef";
    private const string HmacKey = "casazen-test-webhook-key-0001";
    private const string Accommodation = "970168";

    private static readonly string Content = $$"""{"accommodation":{"id":"{{Accommodation}}"},"id":130876515,"status":"CONFIRMED"}""";

    private readonly DbContextOptions<AppDbContext> _options =
        new DbContextOptionsBuilder<AppDbContext>().UseInMemoryDatabase($"octorate-webhook-{Guid.NewGuid()}").Options;

    [Fact]
    public async Task Receive_WrongSignature_WhileTheCheckIsOff_IsStillRecorded()
    {
        await SeedConfirmedMappingAsync();

        var result = await ReceiveAsync(Delivery(Content, new string('0', 40)), signatureRequired: false);

        Assert.IsType<OkResult>(result);
        Assert.Equal(1, await RecordedEventsAsync());
    }

    [Fact]
    public async Task Receive_ValidSignature_WhileTheCheckIsOn_IsRecorded()
    {
        await SeedConfirmedMappingAsync();

        var result = await ReceiveAsync(Delivery(Content, Sign(Content)), signatureRequired: true);

        Assert.IsType<OkResult>(result);
        Assert.Equal(1, await RecordedEventsAsync());
    }

    [Theory]
    [InlineData("0000000000000000000000000000000000000000")]
    [InlineData(null)]
    public async Task Receive_WrongOrMissingSignature_WhileTheCheckIsOn_Is401_AndRecordsNothing(string? signature)
    {
        await SeedConfirmedMappingAsync();

        var result = await ReceiveAsync(Delivery(Content, signature), signatureRequired: true);

        var problem = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status401Unauthorized, problem.StatusCode);
        Assert.Contains("invalid_webhook_signature", JsonSerializer.Serialize(problem.Value));
        Assert.Equal(0, await RecordedEventsAsync());
    }

    [Fact]
    public async Task Receive_UnsignedPing_WhileTheCheckIsOn_IsAcknowledged()
    {
        await SeedConfirmedMappingAsync();

        var result = await ReceiveAsync("""{"ping":"subscription created"}""", signatureRequired: true);

        Assert.IsType<OkResult>(result);
        Assert.Equal(0, await RecordedEventsAsync());
    }

    [Fact]
    public async Task Receive_CheckOnWithoutAKey_Is500_AndRecordsNothing()
    {
        await SeedConfirmedMappingAsync();

        var result = await ReceiveAsync(Delivery(Content, Sign(Content)), signatureRequired: true, hmacKey: null);

        var problem = Assert.IsType<ObjectResult>(result);
        Assert.Equal(StatusCodes.Status500InternalServerError, problem.StatusCode);
        Assert.Equal(0, await RecordedEventsAsync());
    }

    private async Task<IActionResult> ReceiveAsync(string body, bool signatureRequired, string? hmacKey = HmacKey)
    {
        var configuration = new ConfigurationBuilder()
            .AddInMemoryCollection(new Dictionary<string, string?>
            {
                [OctorateWebhookVerifier.SecretKey] = Secret,
                [OctorateWebhookVerifier.HmacKeyKey] = hmacKey,
            })
            .Build();
        var flags = new Mock<IFeatureFlags>();
        flags.Setup(f => f.IsEnabled(FeatureFlags.OctorateWebhookHmac)).Returns(signatureRequired);

        var http = new DefaultHttpContext
        {
            RequestServices = new ServiceCollection().AddLogging().AddLocalization().BuildServiceProvider(),
        };
        http.Request.ContentType = "application/json";
        http.Request.Body = new MemoryStream(Encoding.UTF8.GetBytes(body));

        await using var db = new AppDbContext(_options);
        var controller = new OctorateWebhookController(
            new OctorateWebhookVerifier(configuration),
            flags.Object,
            db,
            new DomainEventRecorder(db, NullTenantContext.Instance, TimeProvider.System),
            TimeProvider.System,
            NullLogger<OctorateWebhookController>.Instance)
        {
            ControllerContext = new ControllerContext { HttpContext = http },
        };

        return await controller.Receive(Secret, CancellationToken.None);
    }

    private async Task SeedConfirmedMappingAsync()
    {
        await using var db = new AppDbContext(_options);
        var connection = new OctorateConnection
        {
            OrgId = Guid.NewGuid(),
            Environment = OctorateEnvironment.Test,
            Status = OctorateConnectionStatus.Connected,
        };
        db.OctorateConnections.Add(connection);
        db.OctorateListingMappings.Add(new OctorateListingMapping
        {
            OrgId = connection.OrgId,
            ConnectionId = connection.Id,
            OctorateAccommodationId = Accommodation,
            Status = OctorateMappingStatus.Confirmed,
        });
        await db.SaveChangesAsync();
    }

    private async Task<int> RecordedEventsAsync()
    {
        await using var db = new AppDbContext(_options);
        return await db.OutboxEvents
            .IgnoreQueryFilters()
            .CountAsync(e => e.EventType == DomainEventType.OctorateWebhookReceived);
    }

    private static string Sign(string content) =>
        Convert.ToHexString(HMACSHA1.HashData(Encoding.UTF8.GetBytes(HmacKey), Encoding.UTF8.GetBytes(content))).ToLowerInvariant();

    private static string Delivery(string content, string? signature)
    {
        var envelope = new Dictionary<string, object?>
        {
            ["content"] = content,
            ["id"] = "d0c1",
            ["reference"] = "130876515",
            ["retry"] = 0,
            ["subscription"] = "s1",
            ["type"] = "RESERVATION_CREATED",
        };
        if (signature is not null)
            envelope["hmac"] = signature;

        return JsonSerializer.Serialize(envelope);
    }
}
