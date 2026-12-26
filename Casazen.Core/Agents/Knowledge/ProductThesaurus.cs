namespace Casazen.Core.Agents.Knowledge;

/// <summary>
/// The words that mean the same thing for who rents houses, in the two languages. The guide says «flusso» and «imposta di soggiorno»: who asks says «automatismo», «automation» or
/// «tourist tax», and a search by words alone would find nothing.
/// </summary>
public static class ProductThesaurus
{
    private static readonly IReadOnlyList<Group> Groups =
    [
        .. """
        automatismo|automatismi|automazione|automazioni|automation|automations|flusso|flussi|flow|flows|workflow|workflows|routine|routines|lavoro affidato|lavori affidati
        prenotazione|prenotazioni|booking|bookings|reservation|reservations
        soggiorno|soggiorni|stay|stays
        ospite|ospiti|guest|guests
        casa|case|immobile|immobili|alloggio|alloggi|appartamento|appartamenti|house|houses|home|homes|property|properties|apartment|apartments
        annuncio|annunci|listing|listings
        proprietario|proprietari|owner|owners|landlord|landlords
        fornitore|fornitori|supplier|suppliers|vendor|vendors|addetto|addetti|cleaner|cleaners
        pulizia|pulizie|cleaning|cleanings|housekeeping|cleaner|cleaners
        prezzo|prezzi|tariffa|tariffe|price|prices|rate|rates|pricing
        pagamento|pagamenti|pagare|payment|payments|pay|paying
        bonifico|bonifici|bank transfer|bank transfers|payout|payouts
        saldo|saldi|balance|balances
        fattura|fatture|fatturazione|invoice|invoices|invoicing
        imposta di soggiorno|tassa di soggiorno|tassa turistica|tourist tax|city tax
        comunicare gli ospiti|schedina|schedine|alloggiati|questura|polizia|police|report the guests|report guests|guest registration|registrazione degli ospiti
        scadenza|scadenze|termine|termini|deadline|deadlines
        calendario|calendari|calendar|calendars|ical
        disponibilità|disponibile|disponibili|availability|available
        canale|canali|portale|portali|channel|channels|portal|portals
        messaggio|messaggi|message|messages
        recensione|recensioni|review|reviews
        documento|documenti|document|documents
        contratto|contratti|contract|contracts|lease|leases
        sconto|sconti|discount|discounts
        preventivo|preventivi|quote|quotes|quotation|quotations
        rendiconto|rendiconti|rendicontazione|statement|statements
        collaboratore|collaboratori|colleghi|colleague|colleagues|teammate|teammates|team|staff|squadra
        ruolo|ruoli|role|roles
        permesso|permessi|permission|permissions
        abbonamento|abbonamenti|subscription|subscriptions
        sito|siti|website|websites
        codice di accesso|codici di accesso|access code|access codes|door code
        guida della casa|house guide|guidebook|house manual
        foto|fotografia|fotografie|photo|photos|picture|pictures
        richiesta|richieste|request|requests
        manutenzione|manutenzioni|maintenance|riparazione|riparazioni|repair|repairs
        biancheria|lenzuola|linen|linens|laundry
        notifica|notifiche|avviso|avvisi|notification|notifications|alert|alerts
        promemoria|sollecito|solleciti|reminder|reminders
        modello|modelli|template|templates
        rimborso|rimborsi|refund|refunds
        cancellazione|cancellazioni|disdetta|disdette|annullamento|cancellation|cancellations
        arrivo|arrivi|arrival|arrivals
        partenza|partenze|departure|departures
        caparra|caparre|acconto|acconti|cauzione|cauzioni|deposit|deposits
        collegamento|collegamenti|collegare|collego|connection|connections|connect|integrazione|integrazioni|integration|integrations
        credito|crediti|credit|credits
        assistente|assistenti|assistant|assistants
        notte|notti|night|nights
        approvazione|approvazioni|conferma|conferme|approval|approvals|confirmation|confirmations
        limite|limiti|limit|limits|soglia|soglie|threshold|thresholds
        spesa|spese|expense|expenses|costo|costi|cost|costs
        responsabile|responsabili|risponde|responsible|accountable|answers
        """.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Select(Group.Of),
    ];

    /// <summary>The other ways to say what the question speaks of, as one text. Empty when it uses none of these words.</summary>
    public static string OtherWordsFor(string? question)
    {
        var said = ProductWords.Of(question);
        return said.Count == 0 ? string.Empty : string.Join(' ', Groups.Where(group => group.IsIn(said)).SelectMany(group => group.Terms).Distinct(StringComparer.Ordinal));
    }

    private sealed record Group(IReadOnlyList<string> Terms, IReadOnlyList<IReadOnlyList<string>> Roots)
    {
        public static Group Of(string line)
        {
            var terms = line.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            return new Group(terms, [.. terms.Select(ProductWords.Of).Where(roots => roots.Count > 0)]);
        }

        public bool IsIn(IReadOnlyList<string> said) =>
            Roots.Any(term => Enumerable.Range(0, Math.Max(0, said.Count - term.Count + 1)).Any(at => said.Skip(at).Take(term.Count).SequenceEqual(term, StringComparer.Ordinal)));
    }
}
