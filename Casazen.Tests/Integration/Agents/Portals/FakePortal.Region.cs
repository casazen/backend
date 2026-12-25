using System.Collections.Concurrent;
using Casazen.Tests.Unit.Regulatory;
using Microsoft.AspNetCore.Http;

namespace Casazen.Tests.Integration.Agents.Portals;

/// <summary>What the made-up site takes and shows of the ISTAT report of a month: one filing for each house and month.</summary>
public sealed partial class FakePortal
{
    public sealed record RegionFiling(string Arrivals, string Departures, string Nights);

    /// <summary>By CIN and number of the month.</summary>
    public ConcurrentDictionary<(string Cin, string Month), RegionFiling> RegionFilings { get; } = new();

    public int RegionFilingsReceived { get; private set; }

    /// <summary>The receipt says these guests more than the ones that were sent.</summary>
    public int RegionReceiptAdds { get; set; }

    /// <summary>The form asks the same numbers with other words.</summary>
    public bool RegionFormChanged { get; set; }

    private void ResetRegion()
    {
        RegionFilings.Clear();
        (RegionFilingsReceived, RegionReceiptAdds, RegionFormChanged) = (0, 0, false);
    }

    private Task RegionAsync(HttpContext http, string path) => path switch
    {
        "/istat" when http.Request.Method == "GET" => RegionFormAsync(http),
        "/istat" => RegionFileAsync(http),
        "/istat/stato" => RegionStateAsync(http),
        _ => RegionReceiptAsync(http),
    };

    private Task RegionFormAsync(HttpContext http)
    {
        var arrivals = RegionFormChanged ? "Persone nuove" : "Arrivi";
        return PageAsync(http, "ISTAT", $"""
            {Menu}<h1>ISTAT del mese</h1>
            <form method="post" action="/istat">
              <label>Struttura <select name="struttura">{string.Concat(Houses.Select(house => $"<option value=\"{Escape(house.Cin)}\">{Escape(house.Name)}</option>"))}</select></label>
              <label>Mese <select name="mese">{Months}</select></label>
              <label>{arrivals} <input name="arrivi"></label>
              <label>Partenze <input name="partenze"></label>
              <label>Presenze <input name="presenze"></label>
              <button>Invia il mese</button>
            </form>
            """);
    }

    private async Task RegionFileAsync(HttpContext http)
    {
        var form = await http.Request.ReadFormAsync();
        RegionFilingsReceived++;
        if (RefusesFilings)
        {
            await PageAsync(http, "Errore", Menu + "<p role=\"alert\">Mese rifiutato: controlla i numeri</p>");
            return;
        }

        if (!LosesFilings)
            RegionFilings[(form["struttura"].ToString(), form["mese"].ToString())] = new RegionFiling(form["arrivi"].ToString(), form["partenze"].ToString(), form["presenze"].ToString());
        await PageAsync(http, "Inviato", Menu + "<p>Richiesta ricevuta</p>");
    }

    private Task RegionStateAsync(HttpContext http) => PageAsync(http, "ISTAT", Menu + (RegionFilings.ContainsKey(AskedOf(http))
        ? $"<p>Mese presentato</p><a href=\"/istat/ricevuta{http.Request.QueryString}\">Scarica la ricevuta</a>"
        : "<p>Nessun invio per questo mese</p>"));

    private async Task RegionReceiptAsync(HttpContext http)
    {
        var (cin, month) = AskedOf(http);
        var filing = RegionFilings[(cin, month)];
        http.Response.ContentType = "application/pdf";
        http.Response.Headers.ContentDisposition = "attachment; filename=\"ricevuta.pdf\"";
        await http.Response.Body.WriteAsync(AlloggiatiReceiptPdf.Lines(
            (60, 700, "DOCUMENTO DI TEST"),
            (60, 660, $"CIN: {cin}"),
            (60, 640, $"Periodo: {month}/{http.Request.Query["anno"]}"),
            (60, 600, $"Arrivi: {int.Parse(filing.Arrivals, System.Globalization.CultureInfo.InvariantCulture) + RegionReceiptAdds}"),
            (60, 580, $"Partenze: {filing.Departures}"),
            (60, 560, $"Presenze: {filing.Nights}")));
    }

    private static (string Cin, string Month) AskedOf(HttpContext http) => (http.Request.Query["casa"].ToString(), http.Request.Query["mese"].ToString());
}
