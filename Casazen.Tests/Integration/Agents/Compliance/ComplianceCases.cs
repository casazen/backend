using Casazen.Core.Regulatory;
using Casazen.Core.Regulatory.Contracts;

namespace Casazen.Tests.Integration.Agents.Compliance;

/// <param name="House">Its place among the houses of the case.</param>
/// <param name="Expected">What the evening says of it; null when the stay owes nothing and is not looked at.</param>
public sealed record CaseStay(int DaysAgo, int Guests, Sent Sent, Verdict? Expected, int House = 0, int? SentGuests = null, int? SentDaysAgo = null, StayFate Fate = StayFate.Kept);

public sealed record Verdict(ComplianceReviewState State, string Code);

public enum StayFate
{
    Kept,
    Cancelled,
    NoShow,
}

public enum AccountKind
{
    /// <summary>One police account for all the houses.</summary>
    Shared,

    /// <summary>One for each house; the receipts of the case are of the first.</summary>
    OneEach,

    None,

    Refused,

    Silent,
}

/// <param name="Receipts">Days ago → what the receipt says: a number, "?" for a receipt that does not say it, "@" for the receipt of another day.</param>
/// <param name="Problems">How many things a person finds to do.</param>
public sealed record ComplianceCase(
    string Name, IReadOnlyList<CaseStay> Stays, IReadOnlyDictionary<int, string> Receipts, int Problems, AccountKind Account = AccountKind.Shared, bool FiledByHand = false);

internal static class ComplianceCases
{
    private static readonly Verdict Matched = new(ComplianceReviewState.Proven, ComplianceReviewCodes.Matched);

    private static readonly Verdict Tomorrow = new(ComplianceReviewState.Waiting, ComplianceReviewCodes.ReceiptTomorrow);

    public static IReadOnlyList<ComplianceCase> All { get; } =
    [
        new("una ricevuta prova tutti i soggiorni dell'account", [new(2, 2, Sent.ByHand, Matched), new(2, 3, Sent.ByHand, Matched, House: 1)], new Dictionary<int, string> { [2] = "5" }, 0),
        new("due soggiorni nella stessa casa e nello stesso giorno", [new(2, 2, Sent.ByHand, Matched), new(2, 1, Sent.ByCasaZen, Matched)], new Dictionary<int, string> { [2] = "3" }, 0),
        new("ogni giorno ha la sua ricevuta", [new(3, 2, Sent.ByCasaZen, Matched), new(2, 4, Sent.ByCasaZen, Matched)], new Dictionary<int, string> { [3] = "2", [2] = "4" }, 0),
        new("schedine in meno", [new(2, 2, Sent.ByHand, ToCheck(LedgerCodes.CountDiffers)), new(2, 3, Sent.ByHand, ToCheck(LedgerCodes.CountDiffers), House: 1)],
            new Dictionary<int, string> { [2] = "4" }, 1),
        new("schedine in più", [new(2, 2, Sent.ByHand, ToCheck(LedgerCodes.CountDiffers))], new Dictionary<int, string> { [2] = "3" }, 1),
        new("ricevuta senza un numero leggibile", [new(2, 2, Sent.ByHand, ToCheck(LedgerCodes.ReceiptUnreadable))], new Dictionary<int, string> { [2] = "?" }, 1),
        new("ricevuta di un altro giorno", [new(2, 2, Sent.ByCasaZen, ToCheck(LedgerCodes.ReceiptUnreadable))], new Dictionary<int, string> { [2] = "@" }, 1),
        new("nessuna ricevuta per un invio a mano", [new(3, 2, Sent.ByHand, ToCheck(LedgerCodes.ReceiptMissing))], new Dictionary<int, string>(), 1),
        new("nessuna ricevuta per un invio di CasaZen", [new(2, 2, Sent.ByCasaZen, ToCheck(LedgerCodes.ReceiptMissing))], new Dictionary<int, string>(), 1),
        new("inviato il giorno dopo l'arrivo", [new(3, 2, Sent.ByHand, Matched), new(2, 3, Sent.ByHand, Matched)], new Dictionary<int, string> { [2] = "5" }, 0),
        new("due soggiorni uguali in due ricevute", [new(2, 2, Sent.ByHand, Matched), new(2, 2, Sent.ByHand, Matched, House: 1)], new Dictionary<int, string> { [2] = "2", [1] = "2" }, 0),
        new("arrivo di ieri senza ricevuta", [new(1, 2, Sent.ByHand, Tomorrow)], new Dictionary<int, string>(), 0),
        new("arrivo di oggi già inviato", [new(0, 2, Sent.ByCasaZen, Tomorrow)], new Dictionary<int, string>(), 0),
        new("arrivo di oggi non inviato", [new(0, 2, Sent.Not, ToCheck(ComplianceReviewCodes.NotSent))], new Dictionary<int, string>(), 1),
        new("arrivo passato mai inviato", [new(4, 2, Sent.Not, ToCheck(ComplianceReviewCodes.NotSent))], new Dictionary<int, string>(), 1),
        new("nessuno ha detto di averlo inviato, ma la ricevuta c'è", [new(4, 2, Sent.Not, Matched)], new Dictionary<int, string> { [4] = "2" }, 0),
        new("rifiutato, anche se la ricevuta ha lo stesso numero", [new(2, 2, Sent.Refused, ToCheck(ComplianceReviewCodes.Refused))], new Dictionary<int, string> { [2] = "2" }, 1),
        new("accettato in parte", [new(2, 3, Sent.PartlyAccepted, ToCheck(ComplianceReviewCodes.PartlyAccepted))], new Dictionary<int, string> { [2] = "3" }, 1),
        new("esito sconosciuto", [new(2, 2, Sent.NoAnswer, ToCheck(ComplianceReviewCodes.NoAnswer))], new Dictionary<int, string> { [2] = "2" }, 1),
        new("un esito sconosciuto mette in dubbio il vicino", [new(2, 2, Sent.ByHand, ToCheck(LedgerCodes.CountOpen)), new(2, 3, Sent.NoAnswer, ToCheck(ComplianceReviewCodes.NoAnswer), House: 1)],
            new Dictionary<int, string> { [2] = "3" }, 2),
        new("invio partito ieri e mai finito", [new(1, 2, Sent.Sending, ToCheck(ComplianceReviewCodes.Sending))], new Dictionary<int, string>(), 1),
        new("invio in corso", [new(0, 2, Sent.Sending, new(ComplianceReviewState.Waiting, ComplianceReviewCodes.Sending))], new Dictionary<int, string>(), 0),
        new("meno ospiti di quelli prenotati", [new(2, 3, Sent.ByCasaZen, ToCheck(ComplianceReviewCodes.GuestsIncomplete), SentGuests: 2)], new Dictionary<int, string> { [2] = "2" }, 1),
        new("password rifiutata", [new(3, 2, Sent.ByHand, ToCheck(ComplianceReviewCodes.CredentialsRefused)), new(4, 1, Sent.ByHand, ToCheck(ComplianceReviewCodes.CredentialsRefused), House: 1)],
            new Dictionary<int, string> { [3] = "2", [4] = "1" }, 1, AccountKind.Refused),
        new("portale che non risponde", [new(3, 2, Sent.ByHand, ToCheck(LedgerCodes.ReceiptMissing))], new Dictionary<int, string> { [3] = "2" }, 1, AccountKind.Silent),
        new("casa senza account", [new(3, 2, Sent.ByHand, ToCheck(ComplianceReviewCodes.ReceiptByHand))], new Dictionary<int, string>(), 1, AccountKind.None),
        new("ricevuta caricata da una persona", [new(3, 2, Sent.ByHand, new(ComplianceReviewState.Proven, ComplianceReviewCodes.FiledByPerson))], new Dictionary<int, string>(), 0,
            AccountKind.None, FiledByHand: true),
        new("due account non si mescolano", [new(2, 2, Sent.ByCasaZen, Matched), new(2, 2, Sent.ByCasaZen, ToCheck(LedgerCodes.ReceiptMissing), House: 1)], new Dictionary<int, string> { [2] = "2" }, 1,
            AccountKind.OneEach),
        new("uno mai inviato non rovina gli altri giorni", [new(6, 2, Sent.ByHand, ToCheck(LedgerCodes.ReceiptMissing)), new(3, 3, Sent.ByHand, Matched)], new Dictionary<int, string> { [3] = "3" }, 1),
        new("ultimo giorno utile sul portale", [new(30, 2, Sent.ByHand, Matched)], new Dictionary<int, string> { [30] = "2" }, 0),
        new("ricevuta che sta per scadere", [new(25, 2, Sent.ByHand, ToCheck(LedgerCodes.ReceiptMissing))], new Dictionary<int, string>(), 1),
        new("arrivo più vecchio di trenta giorni", [new(31, 2, Sent.Not, null)], new Dictionary<int, string>(), 0),
        new("prenotazione annullata", [new(2, 2, Sent.Not, null, Fate: StayFate.Cancelled)], new Dictionary<int, string>(), 0),
        new("ospite mai arrivato", [new(2, 2, Sent.Not, null, Fate: StayFate.NoShow)], new Dictionary<int, string>(), 0),
    ];

    private static Verdict ToCheck(string code) => new(ComplianceReviewState.ToCheck, code);
}
