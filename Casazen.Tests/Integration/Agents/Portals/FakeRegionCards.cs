using System.Text.Json;
using System.Text.Json.Nodes;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Portals;

namespace Casazen.Tests.Integration.Agents.Portals;

/// <summary>The same made-up site as the one of a region: the access is the usual one, and it takes the ISTAT report of a month.</summary>
public sealed class FakeRegionCards : IPortalCardSource
{
    public const string Key = "regione-prova";

    /// <summary>The number ISTAT gives to the region of the houses of the tests.</summary>
    public const string Region = "08";

    private const string Operations = """
        [
          {
            "key": "istat-month-submit",
            "kind": "submit",
            "name": { "it": "Invio ISTAT del mese", "en": "ISTAT report of the month" },
            "period": "month",
            "perHouse": true,
            "inputs": { "arrivals": { "type": "number" }, "departures": { "type": "number" }, "nights": { "type": "number" } },
            "steps": [
              { "do": "open", "url": "http://portale.test/istat", "expect": [{ "by": "label", "value": "Mese" }] },
              { "do": "select", "about": "the house", "target": [{ "by": "label", "value": "Struttura" }], "value": "{house.name}" },
              { "do": "select", "about": "the month", "target": [{ "by": "label", "value": "Mese" }], "value": "{period.monthName}" },
              { "do": "fill", "about": "the arrivals", "target": [{ "by": "label", "value": "Arrivi" }], "value": "{input.arrivals}", "timeoutSeconds": 2 },
              { "do": "fill", "about": "the departures", "target": [{ "by": "label", "value": "Partenze" }], "value": "{input.departures}", "timeoutSeconds": 2 },
              { "do": "fill", "about": "the presences", "target": [{ "by": "label", "value": "Presenze" }], "value": "{input.nights}", "timeoutSeconds": 2 },
              { "do": "click", "about": "the button that sends", "target": [{ "by": "role", "value": "button", "name": "Invia il mese" }], "expect": [{ "by": "text", "value": "richiesta ricevuta" }], "final": true, "timeoutSeconds": 5 }
            ],
            "rejected": [{ "by": "text", "value": "mese rifiutato" }],
            "proof": {
              "steps": [{ "do": "open", "url": "http://portale.test/istat/stato?casa={house.cin}&mese={period.month}&anno={period.year}" }],
              "done": [{ "by": "text", "value": "mese presentato" }],
              "missing": [{ "by": "text", "value": "nessun invio" }],
              "receipt": { "do": "download", "about": "the link of the receipt", "target": [{ "by": "role", "value": "link", "name": "Scarica la ricevuta" }], "as": "receipt", "fileTypes": ["pdf"] }
            }
          },
          {
            "key": "istat-month-receipt",
            "kind": "read",
            "name": { "it": "Ricevuta ISTAT del mese", "en": "ISTAT receipt of the month" },
            "period": "month",
            "perHouse": true,
            "steps": [
              { "do": "open", "url": "http://portale.test/istat/stato?casa={house.cin}&mese={period.month}&anno={period.year}" },
              { "do": "download", "about": "the link of the receipt", "target": [{ "by": "role", "value": "link", "name": "Scarica la ricevuta" }], "as": "receipt", "fileTypes": ["pdf"], "timeoutSeconds": 2 }
            ]
          }
        ]
        """;

    public IEnumerable<PortalCard> Cards
    {
        get
        {
            var card = JsonNode.Parse(FakePortalCards.Card)!.AsObject();
            card["key"] = Key;
            card["name"] = JsonNode.Parse("""{ "it": "Regione di prova", "en": "Test region" }""");
            card["regions"] = new JsonArray(Region);
            card["operations"] = JsonNode.Parse(Operations);
            return [card.Deserialize<PortalCard>(AgentJson.Strict)!];
        }
    }

    public IEnumerable<SpidProviderCard> SpidProviders => [];
}
