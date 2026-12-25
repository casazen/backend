using System.Collections.Concurrent;
using System.Net;
using System.Text;
using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Enums;
using Casazen.Core.Agents.Models;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Infrastructure.External;
using Casazen.Infrastructure.Regulatory.External;
using Casazen.Tests.Unit;
using Casazen.Tests.Unit.Regulatory;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;
using Xunit;

namespace Casazen.Tests.Integration.Agents.Compliance;

/// <summary>An evening of January with the whole application, its isolated scripts and its archive. Only the portal of the police is made up.</summary>
public sealed class ComplianceWorld : AgentEngineFactory
{
    public static readonly DateTimeOffset Evening = new(2027, 1, 20, 20, 0, 0, TimeSpan.Zero);

    public static readonly DateOnly Today = new(2027, 1, 20);

    public ComplianceWorld() => Clock.SetUtcNow(Evening);

    public PolicePortal Portal { get; } = new();

    private readonly SemaphoreSlim _comuni = new(1, 1);

    /// <summary>The comuni say the region of a house: without the official list no house has one.</summary>
    public async Task KnowComuniAsync()
    {
        await _comuni.WaitAsync();
        try
        {
            await this.WithDbAsync(async db =>
            {
                if (!await db.Comuni.AnyAsync())
                    await ComuneTestData.ImportSampleAsync(db);
            });
        }
        finally
        {
            _comuni.Release();
        }
    }

    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Features:{FeatureFlags.AgentScripts}"] = "true",
            [$"Features:{FeatureFlags.HostTaskAutomation}"] = "true",
        }));
        builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<DirectAlloggiatiSoap>();
            services.AddScoped(_ => new DirectAlloggiatiSoap(new HttpClient(Portal, disposeHandler: false)));
            services.RemoveAll<AlloggiatiReceiptDownloads>();
            services.AddSingleton(new AlloggiatiReceiptDownloads(true));
        });
    }
}

public sealed class PolicePortal : HttpMessageHandler
{
    private readonly ConcurrentDictionary<string, Dictionary<DateOnly, byte[]>> _receipts = new();

    private readonly ConcurrentQueue<(string User, string Operation)> _calls = new();

    public ConcurrentDictionary<string, bool> Refuses { get; } = new();

    public ConcurrentDictionary<string, bool> Silent { get; } = new();

    public void Has(string user, DateOnly day, byte[] pdf) => _receipts.GetOrAdd(user, _ => []).Add(day, pdf);

    public int Logins(string user) => _calls.Count(call => call == (user, "GenerateToken"));

    public int Downloads(string user) => _calls.Count(call => call == (user, "Ricevuta"));

    public IReadOnlyList<string> Operations(string user) => [.. _calls.Where(call => call.User == user).Select(call => call.Operation).Distinct()];

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var operation = request.Headers.GetValues("SOAPAction").Single().Trim('"').Split('/')[^1];
        var fields = System.Xml.Linq.XDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken)).Descendants()
            .Where(field => !field.HasElements).ToLookup(field => field.Name.LocalName, field => field.Value);
        var user = fields["Utente"].First();
        _calls.Enqueue((user, operation));
        if (Silent.ContainsKey(user))
            throw new HttpRequestException("The portal does not answer.");

        var content = operation == "GenerateToken" ? Login(user) : Receipt(user, DateOnly.ParseExact(fields["Data"].First()[..10], "yyyy-MM-dd"));
        return new HttpResponseMessage(HttpStatusCode.OK)
        {
            Content = new StringContent(
                $"<s:Envelope xmlns:s='http://schemas.xmlsoap.org/soap/envelope/'><s:Body><{operation}Response xmlns='AlloggiatiService'>{content}</{operation}Response></s:Body></s:Envelope>",
                Encoding.UTF8, "text/xml"),
        };
    }

    private string Login(string user) => Refuses.ContainsKey(user)
        ? "<GenerateTokenResult></GenerateTokenResult><result><esito>false</esito></result>"
        : "<GenerateTokenResult><token>local</token></GenerateTokenResult><result><esito>true</esito></result>";

    private string Receipt(string user, DateOnly day) => _receipts.TryGetValue(user, out var days) && days.TryGetValue(day, out var pdf)
        ? $"<RicevutaResult><esito>true</esito></RicevutaResult><PDF>{Convert.ToBase64String(pdf)}</PDF>"
        : "<RicevutaResult><esito>false</esito></RicevutaResult>";
}

[CollectionDefinition(Name)]
public sealed class ComplianceCollection : ICollectionFixture<ComplianceWorld>
{
    public const string Name = "Agent compliance";
}

public abstract class ComplianceTestBase(ComplianceWorld world) : AgentEngineTestBase(world)
{
    protected ComplianceWorld World { get; } = world;

    protected sealed record Host(Guid OrgId, string OwnerId);

    protected sealed record House(Guid Id, Property Property, Guid? AccountKey, string User);

    protected async Task<Host> HostAsync()
    {
        World.Clock.SetUtcNow(ComplianceWorld.Evening);
        var (ownerId, orgId) = await OrgTeamHttp.SeedOwnerWithTeamRowsAsync(Factory);
        return new Host(orgId, ownerId);
    }

    /// <summary>Unless a test is about the region, the ISTAT report of the month before has its proof.</summary>
    protected async Task<House> HouseAsync(Host host, House? sameAccountAs = null, bool account = true, string? comune = null, bool istatProof = true)
    {
        var property = await Factory.SeedPropertyAsync(host.OwnerId);
        if (istatProof)
            await FileIstatAsync(host, property.Id);
        if (comune is not null)
        {
            await World.KnowComuniAsync();
            await Factory.WithDbAsync(db => db.Properties.IgnoreQueryFilters().Where(p => p.Id == property.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(p => p.ComuneIstatCode, comune)));
        }

        if (!account)
            return new House(property.Id, property, null, string.Empty);

        var key = sameAccountAs?.AccountKey ?? Guid.NewGuid();
        var user = sameAccountAs?.User ?? $"TEST{Guid.NewGuid():N}";
        await Factory.WithDbAsync(async db =>
        {
            db.PropertyQuesturaCredentials.Add(new PropertyQuesturaCredentials
            {
                OrgId = host.OrgId,
                PropertyId = property.Id,
                AccountKey = key,
                Username = user,
                Password = "local",
                WsKey = "fixture",
            });
            await db.SaveChangesAsync();
        });
        return new House(property.Id, property, key, user);
    }

    protected Task FileIstatAsync(Host host, Guid propertyId) => Factory.WithDbAsync(async db =>
    {
        db.ManualComplianceProofs.Add(new ManualComplianceProof
        {
            OrgId = host.OrgId,
            PropertyId = propertyId,
            Kind = ManualProofKind.IstatProof,
            Day = new DateOnly(2026, 12, 1),
            FileKey = $"compliance-proofs/{Guid.NewGuid():N}.pdf",
            ContentType = "application/pdf",
            UploadedByUserId = host.OwnerId,
        });
        await db.SaveChangesAsync();
    });

    protected async Task<Booking> StayAsync(House house, int daysAgo, int guests, Sent sent, int? sentGuests = null, int? sentDaysAgo = null, Action<Booking>? configure = null)
    {
        var arrival = ComplianceWorld.Today.AddDays(-daysAgo).ToDateTime(TimeOnly.MinValue, DateTimeKind.Utc);
        var booking = await Factory.SeedBookingAsync(house.Property, arrival, b =>
        {
            b.NumberOfGuests = guests;
            b.CreatedAt = arrival.AddDays(-20);
            configure?.Invoke(b);
        });
        if (sent == Sent.Not)
            return booking;

        var sentAt = ComplianceWorld.Today.AddDays(-(sentDaysAgo ?? daysAgo)).ToDateTime(new TimeOnly(17, 0), DateTimeKind.Utc);
        await Factory.WithDbAsync(async db =>
        {
            db.AlloggiatiWebReports.Add(new AlloggiatiWebReport
            {
                OrgId = booking.OrgId,
                BookingId = booking.Id,
                GuestId = booking.GuestId,
                ReportedAt = sent is Sent.ByHand or Sent.ByCasaZen ? sentAt : null,
                ManuallyCompleted = sent == Sent.ByHand,
                Status = sent switch
                {
                    Sent.ByHand => AlloggiatiWebStatus.InviatoManualmente,
                    Sent.ByCasaZen => AlloggiatiWebStatus.SentReceiptPending,
                    Sent.Refused => AlloggiatiWebStatus.Rifiutato,
                    Sent.PartlyAccepted => AlloggiatiWebStatus.PartiallyAccepted,
                    Sent.NoAnswer => AlloggiatiWebStatus.ToVerify,
                    _ => AlloggiatiWebStatus.Sending,
                },
            });
            if (sent is Sent.ByCasaZen or Sent.PartlyAccepted)
            {
                db.AlloggiatiSendAttempts.Add(new AlloggiatiSendAttempt
                {
                    OrgId = booking.OrgId,
                    BookingId = booking.Id,
                    PropertyId = booking.PropertyId,
                    AccountKey = house.AccountKey!.Value,
                    CredentialVersion = 1,
                    Mode = AlloggiatiMode.Live,
                    Status = sent == Sent.ByCasaZen ? AlloggiatiAttemptStatus.Accepted : AlloggiatiAttemptStatus.PartiallyAccepted,
                    Trigger = AlloggiatiAttemptTriggers.Host,
                    SnapshotHash = new string('0', AlloggiatiSendAttempt.SnapshotHashLength),
                    GuestCount = sentGuests ?? guests,
                    LeaseExpiresAt = sentAt.AddMinutes(5),
                    ReservedAt = sentAt,
                    CompletedAt = sentAt,
                });
            }

            await db.SaveChangesAsync();
        });
        return booking;
    }

    protected void Receipt(House house, int daysAgo, int count)
    {
        var day = ComplianceWorld.Today.AddDays(-daysAgo);
        World.Portal.Has(house.User, day, AlloggiatiReceiptPdf.Of(day, count));
    }

    protected Task<ComplianceReview> ReviewAsync(Host host) =>
        InOrgAsync(host.OrgId, services => services.GetRequiredService<IComplianceReview>().ReadAsync(host.OrgId, CancellationToken.None));

    protected Task<AgentToolResult> CallAsync(Host host, string tool, object? input = null, bool dryRun = false, IReadOnlyList<Guid>? houses = null, string? userId = null) =>
        InOrgAsync(host.OrgId, services => services.GetRequiredService<IAgentToolRunner>().RunAsync(
            tool,
            new AgentToolCall(host.OrgId, userId ?? host.OwnerId, null, $"test:{Guid.NewGuid():N}", AgentJson.ToElement(input ?? new { }), dryRun),
            new AgentExecutionLimits(20, 40_000, null, "EUR", AgentAutonomy.WithinLimits, [tool], houses),
            CancellationToken.None));

    protected async Task<JsonElement> DoneAsync(Host host, string tool, object? input = null, IReadOnlyList<Guid>? houses = null)
    {
        var result = await CallAsync(host, tool, input, houses: houses);
        Assert.True(result.Outcome == AgentStepOutcome.Ok, $"{tool}: {result.Outcome} {result.ReasonCode} {result.Output}");
        return result.Output!.Value;
    }

    protected async Task<bool?> CheckAsync(Host host, string code, IReadOnlyList<Guid>? houses = null, bool dryRun = false, string? userId = null) =>
        (await InOrgAsync(host.OrgId, services => services.GetRequiredService<IAgentGoalCheckCatalog>().Find(code)!.EvaluateAsync(
            new AgentCheckContext(host.OrgId, new AgentSubject(AgentSubjectTypes.Organization, host.OrgId), userId ?? host.OwnerId, Now, Now.AddHours(4), dryRun, PropertyIds: houses),
            CancellationToken.None))).Passed;

    protected async Task<List<InternalActivity>> TodosAsync(Host host)
    {
        List<InternalActivity> open = [];
        await Factory.WithDbAsync(async db => open = await db.InternalActivities.IgnoreQueryFilters().AsNoTracking()
            .Where(a => a.OrgId == host.OrgId && a.CompletedAt == null).ToListAsync());
        return open;
    }

    protected async Task<int> ProofsAsync(Host host)
    {
        var count = 0;
        await Factory.WithDbAsync(async db => count = await db.ManualComplianceProofs.IgnoreQueryFilters().CountAsync(p => p.OrgId == host.OrgId && p.Kind == ManualProofKind.AlloggiatiReceipt));
        return count;
    }

    /// <summary>The evening of the ready flow, without the engine: download until there is nothing more to ask, file, compare.</summary>
    protected async Task<(JsonElement Filed, JsonElement Compared)> EveningAsync(Host host)
    {
        string? after = null;
        do
        {
            var part = await CallAsync(host, "alloggiati.receipt.fetch", after is null ? new { } : new { after });
            after = part.Outcome == AgentStepOutcome.Ok ? part.Output!.Value.TryGetProperty("next", out var next) ? next.GetString() : null : null;
        }
        while (after is not null);

        return (await DoneAsync(host, "compliance.proof.attach"), await DoneAsync(host, "compliance.reconcile"));
    }
}

/// <summary>What CasaZen knows of the communication of a stay.</summary>
public enum Sent
{
    Not,
    ByHand,
    ByCasaZen,
    Refused,
    PartlyAccepted,
    NoAnswer,
    Sending,
}
