using System.Net;
using System.Text;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Options;
using Casazen.Core.Services;
using Casazen.Infrastructure.Agents.External;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Infrastructure.Data;
using Casazen.Infrastructure.Features;
using Casazen.Infrastructure.Services;
using Casazen.Tests.Integration.Postgres;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration.Agents;

public class AgentModelPostgresTests
{
    [PostgresFact]
    public async Task DecideAsync_ChargesTheCreditOfTheOrgAndStopsBeforeTheProviderWhenItEnds()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var org = NewOrg(commercial: true);
        db.Orgs.Add(org);
        await db.SaveChangesAsync();
        var handler = new CountingHandler();
        var (model, credit) = Model(db, handler, monthlyTokens: 2_000);

        var first = await model.DecideAsync(Ask(org.Id, "Maria"), CancellationToken.None);
        var usedAfterFirst = (await credit.GetAsync(org.Id)).UsedTokens;
        await credit.TryReserveAsync(org.Id, credit.CurrentPeriod(), 1_500);
        var second = await model.DecideAsync(Ask(org.Id, "Maria"), CancellationToken.None);

        Assert.Equal((AgentModelReplyKind.Text, 100), (first.Kind, first.PromptTokens + first.CompletionTokens));
        Assert.Equal(100, usedAfterFirst);
        Assert.Equal(AgentModelReplyKind.OutOfCredit, second.Kind);
        Assert.Equal(1_600, (await credit.GetAsync(org.Id)).UsedTokens);
        Assert.Equal(1, handler.Calls);
    }

    [PostgresFact]
    public async Task FindAsync_ReturnsGuestsCompanionsOwnersAndSuppliersOfTheOrgOnly()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var org = NewOrg();
        var other = NewOrg();
        var supplier = NewOrg("Splendor");
        db.Orgs.AddRange(org, other, supplier);
        var guest = new Guest { OrgId = org.Id, FirstName = "José", LastName = "Lefèvre", Email = "jose@example.com" };
        db.Guests.AddRange(
            guest,
            new Guest { OrgId = org.Id, FirstName = "Carla", LastName = "Neri", Email = "carla@example.com" },
            new Guest { OrgId = other.Id, FirstName = "Jose", LastName = "Altrui", Email = "altrui@example.com" });
        db.PropertyOwners.AddRange(
            new PropertyOwner { OrgId = org.Id, FirstName = "Ada", LastName = "De Luca", Email = "ada@example.com" },
            new PropertyOwner { OrgId = other.Id, FirstName = "Eva", LastName = "De Luca", Email = "eva@example.com" });
        db.SupplierProfiles.Add(new SupplierProfile { OrgId = supplier.Id, LegalName = "Pulizie Splendor S.r.l.", Phone = "000", Email = "splendor@example.com" });
        db.TrustedSuppliers.Add(new TrustedSupplier { OrgId = org.Id, SupplierOrgId = supplier.Id, CreatedAt = DateTime.UtcNow, RemovedAt = DateTime.UtcNow });
        AddStay(db, org.Id, guest);
        await db.SaveChangesAsync();
        var directory = new AgentNameDirectory(db);

        var people = await directory.FindAsync(org.Id, ["jose", "booking", "com", "de luca", "bianchi"], CancellationToken.None);
        var elsewhere = await directory.FindAsync(other.Id, ["lefevre", "splendor", "bianchi"], CancellationToken.None);

        Assert.Equal(
            ["Guest José Lefèvre", "Guest Giulia Bianchi", "Owner Ada De Luca", "Supplier Pulizie Splendor S.r.l.", "Supplier Splendor"],
            people.Select(person => $"{person.Kind} {person.Name}"));
        Assert.Empty(elsewhere);
    }

    [PostgresFact]
    public async Task DecideAsync_NamesOfTheOrg_AreHiddenWithoutTheCallerSayingWhoTheyAre()
    {
        await using var database = await PostgresTestDatabase.CreateMigratedAsync();
        await using var db = database.CreateContext();
        var org = NewOrg();
        db.Orgs.Add(org);
        db.Guests.Add(new Guest { OrgId = org.Id, FirstName = "José", LastName = "Lefèvre", Email = "jose@example.com" });
        await db.SaveChangesAsync();
        var handler = new CountingHandler();
        var (model, _) = Model(db, handler, monthlyTokens: 1_000_000);

        await model.DecideAsync(Ask(org.Id, "Jose Lefevre arriva prima, avvisa chi pulisce"), CancellationToken.None);

        Assert.Contains("[ospite_1] arriva prima", handler.LastBody, StringComparison.Ordinal);
        Assert.DoesNotContain("Lefevre", handler.LastBody, StringComparison.OrdinalIgnoreCase);
    }

    private static (AgentModel Model, OrgAiCreditService Credit) Model(AppDbContext db, CountingHandler handler, long monthlyTokens)
    {
        var configuration = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string, string?>
        {
            ["Features:AiTokenCredit"] = "true",
            ["Billing:AiCredit:MonthlyTokens"] = monthlyTokens.ToString(System.Globalization.CultureInfo.InvariantCulture),
        }).Build();
        var credit = new OrgAiCreditService(db, configuration, TimeProvider.System);
        var guard = new OrgAiCreditBudgetGuard(
            new PlatformAiBudgetGuard(db, TimeProvider.System, NullLogger<PlatformAiBudgetGuard>.Instance), credit, db, new ConfigurationFeatureFlags(configuration));
        var options = new AiOptions { Provider = AiOptions.CompatibleProvider, ApiKey = "sk-test", Model = "postgres-model", OpenAiBaseUrl = "https://ai.example/v1" };
        var settings = new Mock<IAiRuntimeSettings>();
        settings.Setup(s => s.GetEffectiveAsync(It.IsAny<CancellationToken>())).ReturnsAsync(options);
        var clients = new Mock<IHttpClientFactory>();
        clients.Setup(c => c.CreateClient(It.IsAny<string>())).Returns(() => new HttpClient(handler, disposeHandler: false));
        return (
            new AgentModel(
                settings.Object, new AgentProviderConnector(clients.Object, NullLogger<AgentProviderConnector>.Instance), guard, new LoggedAgentTokenLedger(NullLogger<LoggedAgentTokenLedger>.Instance), new AgentNameDirectory(db), NullLogger<AgentModel>.Instance),
            credit);
    }

    private static AgentModelRequest Ask(Guid orgId, string text) =>
        new(orgId, "Sei un agente", [new AgentModelMessage(AgentModelRole.User, text)], [], null, AiModelTier.Economy, 200, AgentTokenPurposes.Agents);

    private static OrgEntity NewOrg(string name = "TEST", bool commercial = false) => new()
    {
        Slug = $"agents-{Guid.NewGuid():N}",
        Name = name,
        DisplayName = name,
        CommercialCatalog = CommercialCatalogs.Addons2026,
        CommercialSignupJson = commercial ? new CommercialSignup { PlanTier = "Pro", Addons = ["ai"] }.Serialize() : null,
        CommercialPaymentConfirmed = commercial,
        CommercialPaidAddonsJson = commercial ? """["ai"]""" : null,
        SubscriptionStatus = SubscriptionStatus.Active,
        PlanTier = PlanTier.Pro,
    };

    private static void AddStay(AppDbContext db, Guid orgId, Guest guest)
    {
        var property = new Property
        {
            OwnerId = "auth0|agents",
            OrgId = orgId,
            Name = "Casa TEST",
            Description = "Casa",
            Address = "Via di prova 1",
            City = "Firenze",
            PostalCode = "50100",
            MaxGuests = 4,
            NightlyRate = 100m,
            IsActive = true,
        };
        var checkIn = new DateTime(2026, 12, 27, 0, 0, 0, DateTimeKind.Utc);
        var booking = new Booking
        {
            PropertyId = property.Id,
            OrgId = orgId,
            GuestId = guest.Id,
            CheckInDate = checkIn,
            CheckOutDate = checkIn.AddDays(3),
            NumberOfGuests = 2,
            NumberOfAdults = 2,
            Status = BookingStatus.Confirmed,
            Source = BookingSource.Direct,
            PaymentOption = PaymentOption.Immediate,
            BasePrice = 300m,
            TotalPrice = 300m,
            FreeRefundDeadline = checkIn.AddDays(-7),
        };
        db.Properties.Add(property);
        db.Bookings.Add(booking);
        db.StayGuests.Add(new StayGuest { BookingId = booking.Id, OrgId = orgId, Position = 1, Type = StayGuestType.FamilyMember, FirstName = "Giulia", LastName = "Bianchi" });
    }

    private sealed class CountingHandler : HttpMessageHandler
    {
        public int Calls { get; private set; }

        public string LastBody { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            LastBody = await request.Content!.ReadAsStringAsync(cancellationToken);
            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(
                    """{"choices":[{"finish_reason":"stop","message":{"content":"ok"}}],"usage":{"prompt_tokens":90,"completion_tokens":10}}""", Encoding.UTF8, "application/json"),
            };
        }
    }
}
