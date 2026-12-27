using Casazen.Core.Search;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>
/// The words people use for the things CasaZen speaks of, in the two languages: «appartamento», «alloggio» and «flat» are all a house. It only decides what is described to the model
/// and what is named: a word that is not here never makes a function impossible to use.
/// </summary>
internal static class BuilderWords
{
    // One idea for each line, the word that stands for it first. A star is for every ending.
    private const string Ideas =
        """
        casa case alloggio alloggi appartament* immobil* hous* home propert* apartment* flat villa
        prenotazione prenot* booking* reserv* soggiorn* stay*
        arrivo arriv* checkin entrat*
        partenza partenz* partono parte partit* departur* checkout uscit* leaving
        pulizia puli* clean* biancher* linen lenzuol*
        fornitore fornitor* supplier* marketplace idraulic* elettricist* manutenz* lavoro lavori intervent* job*
        pagamento pagament* paga pagare pagato paghi pago pay* paid bonific* versa*
        ospite ospit* guest* client*
        notte nott* night*
        offerta offr* offert* offer* propo*
        prezzo prezz* tariff* price* pricing cost* scont* euro spend* weekend
        incasso incass* guadagn* entrate income revenue* earn* fattur* invoic*
        foto photo* immagin* pictur*
        ricevuta ricevut* receipt*
        alloggiati schedin* polizi* questur* police
        istat region* ross1000 presenz* statistic*
        messaggio scriv* writ* messag* rispond* rispost* answer* reply avvis* notif* ricord* comunic* tell telefon* chiam*
        proprietario proprietar* owner*
        rendiconto rendicont* statement* estratt*
        guida guid* manual* istruzion*
        libero liber* free disponibil* availab* vuot* occupat* taken calendar*
        attivita activit* attivit* task* compit* todo
        documento document* identit* passaport*
        tassa tass* impost* tax taxes
        regola regol* impostazion* setting* limit* rule*
        adempimento adempiment* obbligh* legal* duties complian*
        collega collegh* colleag* collaborat* squadra staff dipendent* team
        manca manc* miss* incomplet*
        invio invi* mand* send* trasmett* submi*
        cambio cambi* chang* modific* spost* mov* adegu* alza* abbass* aument* ritocc*
        allungare allung* prolung* extend* extra*
        annullare annull* cancel* disdett* disdir*
        recensione recension* review*
        animale cane cani gatto animal* pet pets dog*
        nuovo nuov* aggiung* add crea* inserisc* registr*
        pubblicare pubblic* publish* portal* airbnb annunc* listing*
        sostituire sostitu* replac* altro another
        sollecito sollecit* remind*
        minimo minim* minimum
        buco buchi gap gaps orfan* orphan* isolat*
        occupazione occupaz* occupanc* riempi* vendendo vendut* selling sold
        chiuso chius* chiud* closed close closing
        lungo lung* long longer weekly monthly settimanal* mensil*
        campagna campagn* campaign* mailing promozion* promotion* promo
        destinatario destinatar* recipient* audienc* pubblico segment* grupp* group groups iscritt* raggiung* reach
        consenso consens* consent* disiscri* unsubscrib*
        social instagram facebook post storie stories
        pubblicita pubblicit* advert* ads sponsor*
        diretta dirette diretto diretti direct
        codice codic* code codes coupon voucher
        festa festiv* feste event* fier* fair holiday* natale christmas pasqua easter ferragosto capodanno ponte ponti stagion* season*
        commissione commission* fee fees
        obiettivo obiettiv* target goal
        domanda demand
        strategia strateg*
        """;

    /// <summary>Every function is about a house or a stay: alone, these ideas say nothing of what is wanted.</summary>
    public static readonly IReadOnlyList<string> OfEverything = ["casa", "prenotazione"];

    private static readonly HashSet<string> SayNothing = new(
        "ogni every each sera evening mattina morning dopo after prima before sempre always vedere fammi show dimmi dice says tutto tutte tutti one uno una due two with only alla alle allo agli dallo quanti quante quanta sopra sotto fino ancora anche nostro nostra vostro some more then them they their there please get let about passa passare".Split(' '),
        StringComparer.Ordinal);

    private static readonly Dictionary<string, string> Whole = new(StringComparer.Ordinal);

    private static readonly List<(string Beginning, string Idea)> Beginnings = [];

    static BuilderWords()
    {
        foreach (var line in Ideas.Split('\n', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries))
        {
            var words = line.Split(' ');
            foreach (var word in words)
            {
                if (word.EndsWith('*'))
                    Beginnings.Add((word[..^1], words[0]));
                else
                    Whole[word] = words[0];
            }
        }

        Beginnings.Sort((left, right) => right.Beginning.Length.CompareTo(left.Beginning.Length));
    }

    /// <summary>The same text with one word for each idea, ready for a search by words.</summary>
    public static string Plain(string? text) => string.Join(' ', SearchText.Fold(text).Split(' ').Where(word => !SayNothing.Contains(word)).Select(IdeaOf));

    private static string IdeaOf(string word)
    {
        if (Whole.TryGetValue(word, out var whole))
            return whole;
        foreach (var (beginning, idea) in Beginnings)
        {
            if (word.StartsWith(beginning, StringComparison.Ordinal))
                return idea;
        }

        return word;
    }
}
