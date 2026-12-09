using System.Text.Json;
using Casazen.Core.Events;
using Casazen.Infrastructure.Octorate;
using Xunit;

namespace Casazen.Tests.Unit.Octorate;

public class OctorateWebhookNotificationTests
{
    [Fact]
    public void Read_AReservationDelivery_TakesTheEventOfTheEnvelope_TheAccommodationInsideTheContent_AndTheReservationOfTheReference()
    {
        var content = """{"channelId":233,"channelRefer":"KW6PE8","id":92151096,"product":267798,"refer":"KW6PE8","status":"CONFIRMED","totalGross":5994.00,"currency":"EUR","accommodation":{"id":"16997"}}""";
        var body = Delivery(content, reference: "92151096", type: "RESERVATION_CREATED");

        var notification = OctorateWebhookNotification.Read(body, "application/json", eventOfTheAddress: null);

        Assert.Equal(OctorateWebhookEvents.ReservationCreated, notification.EventName);
        Assert.Equal("16997", notification.AccommodationId);
        Assert.Equal("92151096", notification.ObjectId);
    }

    [Fact]
    public void Read_AContentNotification_NamesTheRoom_WhenItDoesNotNameTheAccommodation()
    {
        var content = """{"message":"Your listing needs photos to be activated.","octorateProduct":318059,"success":false}""";
        var body = Delivery(content, reference: "92151096", type: "CONTENT_NOTIFICATION");

        var notification = OctorateWebhookNotification.Read(body, "application/json", eventOfTheAddress: null);

        Assert.Equal(OctorateWebhookEvents.ContentNotification, notification.EventName);
        Assert.Null(notification.AccommodationId);
        Assert.Equal("318059", notification.ProductId);
    }

    [Fact]
    public void Read_TheTypeAndTheIdOfTheObject_NeverTakeThePlaceOfTheEnvelopes()
    {
        var content = """{"type":"RESERVATION_CANCELLED","objectId":"1","accommodation":{"id":"16997"}}""";
        var body = $$"""{"content":{{JsonSerializer.Serialize(content)}},"objectId":"7","type":"RESERVATION_CHANGE"}""";

        var notification = OctorateWebhookNotification.Read(body, "application/json", eventOfTheAddress: null);

        Assert.Equal(OctorateWebhookEvents.ReservationChange, notification.EventName);
        Assert.Equal("7", notification.ObjectId);
    }

    [Theory]
    [InlineData("""{"type":"RESERVATION_CREATED","content":"not json","reference":"1"}""")]
    [InlineData("""{"type":"RESERVATION_CREATED","content":"{ broken","reference":"1"}""")]
    public void Read_AContentThatIsNotAnObject_NamesNoAccommodation(string body)
    {
        var notification = OctorateWebhookNotification.Read(body, "application/json", eventOfTheAddress: null);

        Assert.Equal(OctorateWebhookEvents.ReservationCreated, notification.EventName);
        Assert.Null(notification.AccommodationId);
    }

    [Fact]
    public void Read_TheSandboxPing_IsStillRead()
    {
        var ping = """{"eventType":"RESERVATION_CHANGE","accommodationId":"585492","reservationId":"7001"}""";
        var body = $$"""{"ping":{{JsonSerializer.Serialize(ping)}}}""";

        var notification = OctorateWebhookNotification.Read(body, "application/json", eventOfTheAddress: null);

        Assert.Equal((OctorateWebhookEvents.ReservationChange, "585492", "7001"), (notification.EventName, notification.AccommodationId, notification.ObjectId));
    }

    private static string Delivery(string content, string reference, string type) =>
        $$"""
        {
          "content": {{JsonSerializer.Serialize(content)}},
          "id": 1,
          "reference": "{{reference}}",
          "retry": 13,
          "subscription": { "apiMember": 359, "createTime": "2020-03-17T14:34:18Z[UTC]", "endpoint": "https://example.test/hook", "id": 1, "type": "{{type}}" },
          "type": "{{type}}"
        }
        """;
}
