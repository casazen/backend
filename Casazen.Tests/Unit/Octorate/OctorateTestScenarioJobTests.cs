using System.Net;
using System.Text.Json;
using Casazen.Core.Authorization;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Multitenancy;
using Casazen.Core.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Jobs;
using Casazen.Infrastructure.Octorate;
using Casazen.Tests.Unit.Marketplace;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Newtonsoft.Json;
using Xunit;

namespace Casazen.Tests.Unit.Octorate;

public sealed class OctorateTestScenarioJobTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;
    private static readonly OctorateBookingTarget Target = new("432090", "970341", "970340");

    [Theory]
    [InlineData(false, "Staging", OctorateEnvironment.Test)]
    [InlineData(true, "Production", OctorateEnvironment.Test)]
    [InlineData(true, "Staging", OctorateEnvironment.Production)]
    public async Task Run_ScenariosOffOrOutsideOctorateTest_AsksOctorateNothing(bool scenariosOn, string hostEnvironment, OctorateEnvironment connection)
    {
        await using var db = Database();
        var property = AddLinked(db, connection);
        await db.SaveChangesAsync();
        var api = new Mock<IOctorateApiClient>(MockBehavior.Strict);
        var targets = new Mock<IOctorateBookingTargets>(MockBehavior.Strict);

        await Job(db, api, targets, scenariosOn, hostEnvironment).RunAsync(Reservation(property), Ct);

        api.VerifyNoOtherCalls();
        targets.VerifyNoOtherCalls();
    }

    [Fact]
    public async Task Run_ChannelReservation_CreatesItOnThePortalChannelWithThePortalReference()
    {
        await using var db = Database();
        var property = AddLinked(db, OctorateEnvironment.Test);
        await db.SaveChangesAsync();
        var api = new Mock<IOctorateApiClient>(MockBehavior.Strict);
        OctorateReservationCreate? sent = null;
        api.Setup(c => c.CreateReservationAsync(Target, It.IsAny<OctorateReservationCreate>(), Ct))
            .Callback<OctorateBookingTarget, OctorateReservationCreate, CancellationToken>((_, create, _) => sent = create)
            .ReturnsAsync(new OctorateReservation { Id = "130300001", Refer = "BDC-TEST-1" });
        api.Setup(c => c.GetReservationAsync(Target, "130300001", Ct))
            .ReturnsAsync(new OctorateReservation { Id = "130300001", Refer = "BDC-TEST-1", ChannelId = "142" });
        var targets = new Mock<IOctorateBookingTargets>();
        targets.Setup(t => t.LookupAsync(property.Id, Ct)).ReturnsAsync(OctorateTargetLookup.Of(Target));

        await Job(db, api, targets, scenariosOn: true, "Staging").RunAsync(Reservation(property), Ct);

        Assert.NotNull(sent);
        Assert.Equal((142, "4455667788", "BDC-TEST-1"), (sent!.ChannelId, sent.ChannelReference, sent.ExternalReference));
        Assert.Equal((new DateOnly(2027, 3, 10), new DateOnly(2027, 3, 12), 180m), (sent.CheckIn, sent.CheckOut, sent.RoomGross));
        api.Verify(c => c.CreateReservationAsync(Target, It.IsAny<OctorateReservationCreate>(), Ct), Times.Once);
    }

    [Fact]
    public async Task Run_HostDayRulesToClear_ClearsThePriceAndTheMinimumStayOfTheNightsThroughTheCalendarOfCasaZen()
    {
        await using var db = Database();
        var property = AddLinked(db, OctorateEnvironment.Test);
        await db.SaveChangesAsync();
        var targets = new Mock<IOctorateBookingTargets>();
        targets.Setup(t => t.LookupAsync(property.Id, Ct)).ReturnsAsync(OctorateTargetLookup.Of(Target));
        var calendarChanges = new Mock<ICalendarChangeService>();
        CalendarChangeRequest? sent = null;
        calendarChanges
            .Setup(c => c.ApplyAsync(new HostScope(property.OrgId, null, null, null), It.IsAny<CalendarChangeRequest>(), null, Ct))
            .Callback<HostScope, CalendarChangeRequest, string?, CancellationToken>((_, request, _, _) => sent = request)
            .ReturnsAsync(new CalendarChangeApplyResult(Guid.NewGuid(), CalendarChangeState.Queued, 2, 0, 0));
        var scenario = new OctorateTestScenario
        {
            Action = OctorateTestAction.HostDayRules,
            OrgId = property.OrgId,
            PropertyId = property.Id,
            From = new DateOnly(2027, 3, 20),
            To = new DateOnly(2027, 3, 21),
            ClearRules = true,
        };

        await Job(db, new Mock<IOctorateApiClient>(MockBehavior.Strict), targets, scenariosOn: true, "Staging", calendarChanges).RunAsync(scenario, Ct);

        Assert.NotNull(sent);
        Assert.Equal([property.Id], sent!.PropertyIds);
        Assert.Equal((new DateOnly(2027, 3, 20), new DateOnly(2027, 3, 21)), (sent.From, sent.To));
        Assert.Equal((FieldPatchKind.Clear, FieldPatchKind.Clear, FieldPatchKind.Keep), (sent.Patch.Price.Kind, sent.Patch.MinNights.Kind, sent.Patch.MaxNights.Kind));
    }

    [Fact]
    public async Task Run_CalendarValues_WritesTheRoomWithTheStructureNamedInTheScope_AsThePushOfTheCalendarDoes()
    {
        await using var db = Database();
        var property = AddLinked(db, OctorateEnvironment.Test);
        await db.SaveChangesAsync();
        var scope = new OctorateOrgScope(NullTenantContext.Instance);
        var api = new Mock<IOctorateApiClient>(MockBehavior.Strict);
        string? addressed = null;
        IReadOnlyList<OctorateCalendarUpdate>? sent = null;
        api.Setup(c => c.UpdateCalendarAsync(It.IsAny<IReadOnlyList<OctorateCalendarUpdate>>(), Ct))
            .Callback<IReadOnlyList<OctorateCalendarUpdate>, CancellationToken>((updates, _) => (addressed, sent) = (scope.AddressedAccommodationId, updates))
            .ReturnsAsync(new OctorateCalendarUpdateResult(["9001"]));
        var targets = new Mock<IOctorateBookingTargets>();
        targets.Setup(t => t.LookupAsync(property.Id, Ct)).ReturnsAsync(OctorateTargetLookup.Of(Target));
        var scenario = new OctorateTestScenario
        {
            Action = OctorateTestAction.CalendarValues,
            OrgId = property.OrgId,
            PropertyId = property.Id,
            From = new DateOnly(2027, 5, 12),
            To = new DateOnly(2027, 5, 13),
            Amount = 111m,
            MinStay = 2,
        };

        await Job(db, api, targets, scenariosOn: true, "Staging", scope: scope).RunAsync(scenario, Ct);

        Assert.Equal(Target.AccommodationId, addressed);
        Assert.Null(scope.AddressedAccommodationId);
        var update = Assert.Single(sent!);
        Assert.Equal((Target.ProductId, new DateOnly(2027, 5, 12), new DateOnly(2027, 5, 13)), (update.RoomId, update.From, update.To));
        Assert.Equal((111m, 2), (update.Values.Price, update.Values.MinStay));
    }

    [Fact]
    public async Task CreateReservation_OnAPortalChannel_SendsThatChannelAndItsReference()
    {
        var h = new OctorateConnectionClientHarness();
        h.Answer(HttpStatusCode.OK, """{ "id": 130300001, "refer": "BDC-TEST-1", "status": "CONFIRMED" }""");

        using (h.Scope.Use(Guid.NewGuid()))
        {
            await h.Client.CreateReservationAsync(
                Target,
                new OctorateReservationCreate
                {
                    ExternalReference = "BDC-TEST-1",
                    CheckIn = new DateOnly(2027, 3, 10),
                    CheckOut = new DateOnly(2027, 3, 12),
                    Guests = 2,
                    Children = 0,
                    RoomGross = 180m,
                    BookerFirstName = "Test",
                    BookerLastName = "Scenario",
                    ChannelId = 142,
                    ChannelReference = "4455667788",
                },
                Ct);
        }

        var request = Assert.Single(h.Requests);
        using var document = JsonDocument.Parse(request.Body);
        var body = document.RootElement;
        Assert.Equal(142, body.GetProperty("channelId").GetInt32());
        Assert.Equal("4455667788", body.GetProperty("channelRefer").GetString());
        Assert.Equal("BDC-TEST-1", body.GetProperty("refer").GetString());
    }

    [Fact]
    public async Task GetRaw_ARefusal_IsReturnedAsOctorateAnsweredIt_WithTheRequestId_NeverThrown()
    {
        var h = new OctorateConnectionClientHarness();
        h.Handler.Answers.Enqueue(() =>
        {
            var response = new HttpResponseMessage(HttpStatusCode.Forbidden) { Content = new StringContent("""{"error":"Access denied"}""") };
            response.Headers.Add("request-id", "7c9e6679-7425-40de-944b-e07fc1f90ae7");
            return response;
        });

        OctorateRawAnswer answer;
        using (h.Scope.Use(Guid.NewGuid()))
            answer = await h.Client.GetRawAsync("/rest/v1/chat/20318/threads", null, Ct);

        Assert.Equal((403, "7c9e6679-7425-40de-944b-e07fc1f90ae7", false), (answer.StatusCode, answer.RequestId, answer.StructureToken));
        Assert.Equal("""{"error":"Access denied"}""", answer.Body);
        Assert.Equal($"{OctorateConnectionClientHarness.BaseAddress}/rest/v1/chat/20318/threads", answer.Url.ToString());
        Assert.Equal(HttpMethod.Get, Assert.Single(h.Requests).Method);
    }

    [Fact]
    public async Task GetRaw_OnlyAPathOfTheOctorateApi_IsRead()
    {
        var h = new OctorateConnectionClientHarness();

        using (h.Scope.Use(Guid.NewGuid()))
            await Assert.ThrowsAsync<ArgumentException>(() => h.Client.GetRawAsync("https://elsewhere.example.com/x", null, Ct));

        Assert.Empty(h.Requests);
    }

    [Fact]
    public void Redacted_HidesTokensContactsAndWhatAGuestWrote_AndKeepsTheShapeAndTheCodes()
    {
        const string body = """
            {"environment":"SANDBOX","quotaLimit":200,"applicationName":"CasaZen","access_token":"eyJabc.def",
             "reseller":{"resellerName":"Reseller","resellerEmail":"someone@example.com"},
             "permissions":{"reservation":"READ_WRITE","cardDetail":"NONE"},
             "threads":[{"id":5,"guestName":"Mario","lastMessage":{"text":"Arrivo alle 18"},"phone":"+39 333 0000000"}],
             "note":"write to other@example.com"}
            """;

        var redacted = OctorateTestScenarioJob.Redacted(body);

        Assert.DoesNotContain("eyJabc", redacted);
        Assert.DoesNotContain("@example.com", redacted);
        Assert.DoesNotContain("Mario", redacted);
        Assert.DoesNotContain("Arrivo", redacted);
        Assert.DoesNotContain("333", redacted);
        Assert.Contains("\"environment\":\"SANDBOX\"", redacted);
        Assert.Contains("\"quotaLimit\":200", redacted);
        Assert.Contains("\"reservation\":\"READ_WRITE\"", redacted);
        Assert.Contains("\"applicationName\":\"CasaZen\"", redacted);
        Assert.Equal("not json at all…", OctorateTestScenarioJob.Redacted("not json at all, really", maxLength: 15));
    }

    [Fact]
    public void Redacted_KeepsTheReasonOfAnOctorateError_ButNotAnEmailInIt_NorAChatMessage()
    {
        var error = OctorateTestScenarioJob.Redacted("""{"message":"No grant CHAT for user someone@example.com","nested":[],"type":"ApiSecurityException"}""");
        var chat = OctorateTestScenarioJob.Redacted("""{"message":"Arrivo alle 18","type":"GuestMessage"}""");

        Assert.Contains("No grant CHAT for user ***", error);
        Assert.Contains("\"type\":\"ApiSecurityException\"", error);
        Assert.DoesNotContain("@example.com", error);
        Assert.DoesNotContain("Arrivo", chat);
    }

    [Fact]
    public void Scenario_AsWrittenInAHangfireJob_ReadsBackWithEveryValue()
    {
        const string json = """
            {"Action":1,"OrgId":"ad979b3b-e739-49d6-84a4-c2c1e4f8f1e8","PropertyId":"6f2b1c3d-4e5f-4a6b-8c7d-9e0f1a2b3c4d","ChannelId":142,
             "Reference":"BDC-TEST-1","ChannelReference":"4455667788","From":"2027-03-10","To":"2027-03-12","Guests":2,"Amount":180.0}
            """;

        var scenario = JsonConvert.DeserializeObject<OctorateTestScenario>(json)!;

        Assert.Equal(OctorateTestAction.ChannelReservation, scenario.Action);
        Assert.Equal((142, "BDC-TEST-1", "4455667788"), (scenario.ChannelId, scenario.Reference, scenario.ChannelReference));
        Assert.Equal((new DateOnly(2027, 3, 10), new DateOnly(2027, 3, 12)), (scenario.From, scenario.To));
        Assert.Equal((2, 180m), (scenario.Guests, scenario.Amount));
    }

    private static OctorateTestScenario Reservation(Property property) => new()
    {
        Action = OctorateTestAction.ChannelReservation,
        OrgId = property.OrgId,
        PropertyId = property.Id,
        ChannelId = 142,
        Reference = "BDC-TEST-1",
        ChannelReference = "4455667788",
        From = new DateOnly(2027, 3, 10),
        To = new DateOnly(2027, 3, 12),
        Guests = 2,
        Amount = 180m,
    };

    private static Property AddLinked(AppDbContext db, OctorateEnvironment environment)
    {
        var property = new Property { OrgId = Guid.NewGuid(), Name = "FLORIDA", Address = "Via Test 1", IsActive = true };
        var connection = new OctorateConnection
        {
            OrgId = property.OrgId,
            Environment = environment,
            UsesMasterAccount = true,
            Status = OctorateConnectionStatus.Connected,
        };
        db.AddRange(property, connection, new OctorateListingMapping
        {
            OrgId = property.OrgId,
            ConnectionId = connection.Id,
            PropertyId = property.Id,
            OctorateAccommodationId = Target.AccommodationId,
            OctorateProductId = Target.ProductId,
            Status = OctorateMappingStatus.Confirmed,
        });
        return property;
    }

    private static OctorateTestScenarioJob Job(
        AppDbContext db,
        Mock<IOctorateApiClient> api,
        Mock<IOctorateBookingTargets> targets,
        bool scenariosOn,
        string hostEnvironment,
        Mock<ICalendarChangeService>? calendarChanges = null,
        OctorateOrgScope? scope = null)
    {
        var flags = new Mock<IFeatureFlags>();
        flags.Setup(f => f.IsEnabled(FeatureFlags.OctorateConnector)).Returns(true);
        flags.Setup(f => f.IsEnabled(FeatureFlags.OctorateTestScenarios)).Returns(scenariosOn);
        return new OctorateTestScenarioJob(
            db,
            api.Object,
            scope ?? new OctorateOrgScope(NullTenantContext.Instance),
            targets.Object,
            Mock.Of<IBackgroundTenantScope>(),
            Mock.Of<IPropertyPhotoService>(),
            Mock.Of<ICalendarBlockService>(),
            calendarChanges?.Object ?? Mock.Of<ICalendarChangeService>(),
            Mock.Of<IHttpClientFactory>(),
            flags.Object,
            Mock.Of<IHostEnvironment>(h => h.EnvironmentName == hostEnvironment),
            NullLogger<OctorateTestScenarioJob>.Instance);
    }

    private static AppDbContext Database() => new(new DbContextOptionsBuilder<AppDbContext>()
        .UseInMemoryDatabase(Guid.NewGuid().ToString("N")).Options);
}
