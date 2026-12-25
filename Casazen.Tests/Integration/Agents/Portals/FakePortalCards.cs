using System.Text.Json;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Portals;

namespace Casazen.Tests.Integration.Agents.Portals;

/// <summary>The card of the made-up site, written as the real ones are: a text read with the same strict reader.</summary>
public sealed class FakePortalCards : IPortalCardSource
{
    public const string Key = "portale-prova";

    public const string Read = "movimenti";

    public const string File = "elenco";

    public const string Program = "programma";

    public const string Submit = "imposta";

    public const string Provider = "identita-prova";

    public const string CodeSender = "codici@portale.test";

    internal const string Card = """
        {
          "key": "portale-prova",
          "status": "verified",
          "name": { "it": "Portale di prova", "en": "Test portal" },
          "office": { "it": "Ufficio di prova", "en": "Test office" },
          "officeEmail": "ufficio@example.com",
          "access": ["password", "otpApp", "otpEmail", "otpSms", "assisted", "spidAutomatic"],
          "hosts": ["portale.test"],
          "secretHosts": ["portale.test"],
          "sessionMinutes": 20,
          "login": {
            "url": "http://portale.test/accesso",
            "signedIn": [{ "by": "role", "value": "link", "name": "Esci" }],
            "rejected": [{ "by": "text", "value": "nome utente o password errati" }],
            "locked": [{ "by": "text", "value": "utenza bloccata" }],
            "steps": [
              { "do": "fill", "about": "the user name", "target": [{ "by": "label", "value": "Nome utente" }], "secret": "userName", "timeoutSeconds": 2 },
              { "do": "fill", "about": "the password", "target": [{ "by": "label", "value": "Password" }], "secret": "password", "timeoutSeconds": 2 },
              { "do": "click", "about": "the button that signs in", "target": [{ "by": "role", "value": "button", "name": "Accedi" }], "timeoutSeconds": 2 }
            ],
            "code": {
              "asked": [{ "by": "text", "value": "inserisci il codice" }],
              "rejected": [{ "by": "text", "value": "codice errato" }],
              "digits": 6,
              "senders": ["codici@portale.test", "PORTALE"],
              "steps": [
                { "do": "fill", "about": "the code", "target": [{ "by": "label", "value": "Codice" }], "secret": "code", "timeoutSeconds": 2 },
                { "do": "click", "about": "the button that goes on", "target": [{ "by": "role", "value": "button", "name": "Continua" }], "timeoutSeconds": 2 }
              ]
            },
            "spid": [{ "do": "click", "about": "the link that signs in with SPID", "target": [{ "by": "role", "value": "link", "name": "Entra con SPID" }] }]
          },
          "houses": {
            "table": "houses",
            "steps": [
              { "do": "click", "about": "the menu entry with the list of the houses", "target": [{ "by": "role", "value": "link", "name": "Strutture" }], "expect": [{ "by": "role", "value": "table" }], "timeoutSeconds": 3 },
              { "do": "table", "about": "the table of the houses", "target": [{ "by": "role", "value": "table" }], "as": "houses" }
            ]
          },
          "operations": [
            {
              "key": "movimenti",
              "kind": "read",
              "name": { "it": "Presenze inviate", "en": "Presences sent" },
              "period": "month",
              "dueDay": 10,
              "perHouse": true,
              "steps": [
                { "do": "click", "about": "the menu entry with the movements", "target": [{ "by": "role", "value": "link", "name": "Movimenti" }], "expect": [{ "by": "label", "value": "Mese" }], "timeoutSeconds": 3 },
                { "do": "select", "about": "the house", "target": [{ "by": "label", "value": "Struttura" }], "value": "{house.name}" },
                { "do": "select", "about": "the month", "target": [{ "by": "label", "value": "Mese" }], "value": "{period.monthName}" },
                { "do": "click", "about": "the button that searches", "target": [{ "by": "role", "value": "button", "name": "Cerca" }], "expect": [{ "by": "role", "value": "table" }] },
                { "do": "table", "about": "the table of the movements", "target": [{ "by": "role", "value": "table" }], "as": "movements" }
              ]
            },
            {
              "key": "elenco",
              "kind": "read",
              "name": { "it": "Elenco delle presenze", "en": "List of the presences" },
              "steps": [
                { "do": "open", "url": "http://portale.test/movimenti", "expect": [{ "by": "label", "value": "Mese" }] },
                { "do": "download", "about": "the link that downloads the list", "target": [{ "by": "role", "value": "link", "name": "Scarica elenco" }], "as": "list", "fileTypes": ["csv"] }
              ]
            },
            {
              "key": "programma",
              "kind": "read",
              "name": { "it": "File sbagliato", "en": "Wrong file" },
              "steps": [
                { "do": "open", "url": "http://portale.test/movimenti", "expect": [{ "by": "label", "value": "Mese" }] },
                { "do": "download", "about": "the link that downloads a program", "target": [{ "by": "role", "value": "link", "name": "Scarica programma" }], "as": "list", "fileTypes": ["csv"] }
              ]
            },
            {
              "key": "imposta",
              "kind": "submit",
              "name": { "it": "Imposta di soggiorno", "en": "Tourist tax" },
              "period": "month",
              "dueDay": 16,
              "inputs": { "amount": { "type": "number" } },
              "steps": [
                { "do": "click", "about": "the menu entry of the tourist tax", "target": [{ "by": "role", "value": "link", "name": "Imposta di soggiorno" }], "expect": [{ "by": "label", "value": "Importo" }] },
                { "do": "select", "about": "the month", "target": [{ "by": "label", "value": "Mese" }], "value": "{period.monthName}" },
                { "do": "fill", "about": "the amount", "target": [{ "by": "label", "value": "Importo" }], "value": "{input.amount}" },
                { "do": "click", "about": "the button that sends", "target": [{ "by": "role", "value": "button", "name": "Invia la dichiarazione" }], "expect": [{ "by": "text", "value": "richiesta ricevuta" }], "final": true, "timeoutSeconds": 5 }
              ],
              "rejected": [{ "by": "text", "value": "dichiarazione rifiutata" }],
              "proof": {
                "steps": [{ "do": "open", "url": "http://portale.test/imposta/stato?mese={period.month}" }],
                "done": [{ "by": "text", "value": "dichiarazione presentata" }],
                "missing": [{ "by": "text", "value": "nessuna dichiarazione" }],
                "receipt": { "do": "download", "about": "the link of the receipt", "target": [{ "by": "role", "value": "link", "name": "Scarica la ricevuta" }], "as": "receipt", "fileTypes": ["pdf"] }
              }
            }
          ]
        }
        """;

    private const string ProviderCard = """
        {
          "key": "identita-prova",
          "name": "Identità Prova",
          "status": "verified",
          "hosts": ["identita.test"],
          "choice": [{ "by": "role", "value": "link", "name": "Identità Prova" }],
          "automatic": {
            "asked": [{ "by": "label", "value": "Email" }],
            "steps": [
              { "do": "fill", "about": "the email of the person", "target": [{ "by": "label", "value": "Email" }], "secret": "userName" },
              { "do": "fill", "about": "the password of the person", "target": [{ "by": "label", "value": "Password" }], "secret": "password" },
              { "do": "click", "about": "the button that signs in", "target": [{ "by": "role", "value": "button", "name": "Entra" }] }
            ],
            "rejected": [{ "by": "text", "value": "credenziali non corrette" }],
            "appAsked": [{ "by": "text", "value": "approva la richiesta sulla app" }],
            "releaseAsked": [{ "by": "role", "value": "button", "name": "Acconsento" }],
            "release": [{ "do": "click", "about": "the button that agrees", "target": [{ "by": "role", "value": "button", "name": "Acconsento" }] }],
            "code": {
              "asked": [{ "by": "text", "value": "inserisci il codice" }],
              "rejected": [{ "by": "text", "value": "codice errato" }],
              "digits": 6,
              "senders": ["IDENTITA"],
              "steps": [
                { "do": "fill", "about": "the code", "target": [{ "by": "label", "value": "Codice" }], "secret": "code" },
                { "do": "click", "about": "the button that goes on", "target": [{ "by": "role", "value": "button", "name": "Continua" }] }
              ]
            }
          }
        }
        """;

    public IEnumerable<PortalCard> Cards => [JsonSerializer.Deserialize<PortalCard>(Card, AgentJson.Strict)!];

    public IEnumerable<SpidProviderCard> SpidProviders => [JsonSerializer.Deserialize<SpidProviderCard>(ProviderCard, AgentJson.Strict)!];
}
