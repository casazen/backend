using System.Collections.Concurrent;
using System.Net;
using System.Xml.Linq;
using Casazen.Core.Agents.Portals;
using Casazen.Core.Entities;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;
using Casazen.Core.Services;
using Casazen.Tests.Unit.Regulatory;

namespace Casazen.Tests.Integration.Agents.Compliance;

public enum RegionMood
{
    Accepts,

    /// <summary>Takes the days without movements and refuses the ones with a guest.</summary>
    Refuses,

    RefusesTheCredentials,

    DoesNotAnswer,
}

/// <summary>The direct link of a region, for the structure codes the tests write: it counts the days it receives.</summary>
public sealed class RegionLink : HttpMessageHandler, IRoss1000DirectRoute
{
    private readonly ConcurrentQueue<(string Structure, string Day)> _received = new();

    /// <summary>From when each house sends straight to the region. The others do not.</summary>
    public ConcurrentDictionary<Guid, DateOnly> Since { get; } = new();

    public ConcurrentDictionary<string, RegionMood> Moods { get; } = new();

    public IReadOnlyList<string> DaysOf(string structure) => [.. _received.Where(sent => sent.Structure == structure).Select(sent => sent.Day)];

    public Task<DateOnly?> EffectiveFromAsync(Guid orgId, Guid propertyId, CancellationToken ct) =>
        Task.FromResult(Since.TryGetValue(propertyId, out var day) ? day : (DateOnly?)null);

    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
    {
        var sent = XDocument.Parse(await request.Content!.ReadAsStringAsync(cancellationToken));
        var (structure, day) = (sent.Descendants("codice").Single().Value, sent.Descendants("data").First().Value);
        _received.Enqueue((structure, day));

        var mood = Moods.GetValueOrDefault(structure);
        if (mood == RegionMood.DoesNotAnswer)
            throw new HttpRequestException("The region does not answer.");
        if (mood == RegionMood.RefusesTheCredentials)
            return new HttpResponseMessage(HttpStatusCode.Unauthorized);

        XNamespace soap = "http://schemas.xmlsoap.org/soap/envelope/";
        XNamespace service = "http://checkin.ws.service.turismo5.gies.it/";
        var records = new[] { ("arrivi", "arrivo"), ("partenze", "partenza") }.Select(kind => new XElement(kind.Item1, sent.Descendants(kind.Item1).Elements(kind.Item2).Select(record =>
            new XElement(kind.Item2, new XElement("idswh", record.Element("idswh")!.Value), new XElement("successo", mood == RegionMood.Accepts ? "true" : "false")))));
        var answer = new XElement(soap + "Envelope", new XElement(soap + "Body", new XElement(service + "inviaMovimentazioneListResponse", new XElement("return",
            new XElement("struttura", new XAttribute("codice", structure), new XElement("giorno", new XAttribute("data", day), records))))));
        return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(answer.ToString()) };
    }
}

/// <summary>What the site of a region does for one house. By default it takes the month and gives the right receipt.</summary>
public sealed class RegionSite
{
    private int _sends;

    private int _looks;

    public string Key { get; init; } = "regione-prova";

    /// <summary>Why the month cannot be sent there; null when it can.</summary>
    public string? Block { get; set; }

    public bool ReadsReceipts { get; set; } = true;

    public Func<IstatSiteWork, Task<IstatSiteAnswer>> OnSend { get; set; } = work => Task.FromResult(Answer(IstatSiteResult.Sent, PortalReasons.Submitted, ReceiptOf(work)));

    /// <summary>The receipt somebody can download later; null when there is none.</summary>
    public Func<IstatSiteWork, byte[]?> Later { get; set; } = _ => null;

    public int Sends => _sends;

    public int Looks => _looks;

    public static IstatSiteAnswer Answer(IstatSiteResult result, string reason, byte[]? receipt = null) => new(result, reason) { Receipt = receipt };

    /// <summary>DOCUMENTO DI TEST: the receipt of a made-up region.</summary>
    public static byte[] ReceiptOf(IstatSiteWork work, int more = 0, DateOnly? month = null) => AlloggiatiReceiptPdf.Lines(
        (60, 700, "DOCUMENTO DI TEST"),
        (60, 660, $"Periodo: {month ?? work.Month:MM/yyyy}"),
        (60, 640, $"CIN: {CinOf(work.PropertyId)}"),
        (60, 600, $"Arrivi: {work.Totals.Arrivals + more}"),
        (60, 580, $"Partenze: {work.Totals.Departures}"),
        (60, 560, $"Presenze: {work.Totals.Nights + more}"));

    public static string CinOf(Guid house) => $"IT037006C2TEST{house.ToString("N")[..4].ToUpperInvariant()}";

    internal Task<IstatSiteAnswer> SendAsync(IstatSiteWork work)
    {
        Interlocked.Increment(ref _sends);
        return OnSend(work);
    }

    internal IstatSiteAnswer Look(IstatSiteWork work)
    {
        Interlocked.Increment(ref _looks);
        return Later(work) is { } file ? Answer(IstatSiteResult.AlreadyThere, PortalReasons.ReadDone, file) : Answer(IstatSiteResult.NotDone, PortalReasons.ReadDone);
    }
}

/// <summary>The houses the test wrote about answer as it says; the others go to the real cards.</summary>
public sealed class RegionSites(ConcurrentDictionary<Guid, RegionSite> houses, IIstatSite real) : IIstatSite
{
    public Task<IstatSiteCheck> CheckAsync(IstatSiteWork work, string? regionIstatCode, CancellationToken ct) => houses.TryGetValue(work.PropertyId, out var site)
        ? Task.FromResult(new IstatSiteCheck(site.Block, site.Key, "Sito della Regione di prova", "Site of the test region", site.ReadsReceipts))
        : real.CheckAsync(work, regionIstatCode, ct);

    public Task<IstatSiteAnswer> SendAsync(IstatSiteWork work, string portalKey, CancellationToken ct) =>
        houses.TryGetValue(work.PropertyId, out var site) ? site.SendAsync(work) : real.SendAsync(work, portalKey, ct);

    public Task<IstatSiteAnswer> FindReceiptAsync(IstatSiteWork work, string portalKey, CancellationToken ct) =>
        houses.TryGetValue(work.PropertyId, out var site) ? Task.FromResult(site.Look(work)) : real.FindReceiptAsync(work, portalKey, ct);
}

/// <summary>A stay that is over, with everything the ISTAT report wants to know of it.</summary>
public static class IstatStays
{
    public const int Nights = 3;

    public static void Complete(Booking booking, DateOnly arrival, int guests, bool registered = true)
    {
        booking.Status = BookingStatus.CheckedOut;
        booking.NumberOfGuests = guests;
        booking.ArrivedAt = arrival.ToDateTime(new TimeOnly(14, 0), DateTimeKind.Utc);
        booking.CheckedOutAt = arrival.AddDays(Nights).ToDateTime(new TimeOnly(8, 0), DateTimeKind.Utc);
        for (var position = 0; registered && position < guests; position++)
        {
            booking.StayGuests.Add(new StayGuest
            {
                OrgId = booking.OrgId,
                Position = position,
                Type = guests == 1 ? StayGuestType.SingleGuest : position == 0 ? StayGuestType.HeadOfFamily : StayGuestType.FamilyMember,
                FirstName = "Sofia",
                LastName = "TestSurname",
                DateOfBirth = new DateTime(1990, 2, 4, 0, 0, 0, DateTimeKind.Utc),
                Gender = Gender.Female,
                CitizenshipCode = "100000100",
                ResidenceInItaly = true,
                ResidenceComuneCode = "403015146",
            });
        }
    }
}
