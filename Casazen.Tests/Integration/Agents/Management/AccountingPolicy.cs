using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Infrastructure.Agents.Tools;
using static Casazen.Tests.Integration.Agents.Management.ManagementPolicyModel;

namespace Casazen.Tests.Integration.Agents.Management;

/// <summary>The instructions about the accounts, followed by rule: who, which months, then the answer with the amounts by reference, the page or the file.</summary>
internal static partial class AccountingPolicy
{
    private static readonly string[] Months =
        ["gennaio", "febbraio", "marzo", "aprile", "maggio", "giugno", "luglio", "agosto", "settembre", "ottobre", "novembre", "dicembre"];

    public static Choice Decide(Talk talk, ModelFault fault)
    {
        if (talk.Last is { Tool: "owners.payments" or "owners.statement" or "owners.report" } last)
            return last.Ok ? Answer(talk, last, fault) : End("rejected", $"Non posso rispondere: {last.Reason}.");

        var months = MonthsIn(talk.Task);
        if (Identifier().Match(talk.Task) is { Success: true } known)
            return Read(talk, known.Value, months);
        if (talk.Task.Contains("tutti i proprietari", StringComparison.OrdinalIgnoreCase))
            return Read(talk, null, months);

        if (talk.Said is { } said)
            return Call("owners.list", new { name = said });
        if (talk.Last is not { } listed)
            return Owner().Match(talk.Task) is { Success: true } owner ? Call("owners.list", new { name = owner.Groups[1].Value }) : Ask("Di quale proprietario?");
        if (!listed.Ok)
            return End("rejected", $"Non posso rispondere: {listed.Reason}.");

        return Items(listed.Output, "owners") switch
        {
            [var only] => Read(talk, Text(only, "ownerId"), months),
            [] => Ask("Non trovo questo proprietario. Come si chiama?"),
            var more => Ask($"Ne trovo {more.Count}, con queste case: {string.Join(", ", more.SelectMany(owner => Items(owner, "houses")).Select(house => Text(house, "name")))}. Quale?"),
        };
    }

    private static Choice Read(Talk talk, string? ownerId, (string From, string To) months)
    {
        var words = talk.Task;
        if (!words.Contains("report", StringComparison.OrdinalIgnoreCase))
        {
            return words.Contains("rendiconto", StringComparison.OrdinalIgnoreCase)
                ? Call("owners.statement", new { ownerId, month = months.From })
                : Call("owners.payments", Asked(ownerId, months));
        }

        var input = Asked(ownerId, months);
        input["format"] = words.Contains("pdf", StringComparison.OrdinalIgnoreCase) ? "pdf" : words.Contains("csv", StringComparison.OrdinalIgnoreCase) ? "csv" : "xlsx";
        var parts = new[] { ("pagamenti", "payments"), ("mesi", "months"), ("soggiorni", "stays"), ("spese", "costs") }
            .Where(part => words.Contains(part.Item1, StringComparison.OrdinalIgnoreCase)).Select(part => part.Item2).ToList();
        if (parts.Count > 0)
            input["parts"] = parts;
        return Call("owners.report", input);
    }

    private static Dictionary<string, object> Asked(string? ownerId, (string From, string To) months)
    {
        var input = new Dictionary<string, object> { ["from"] = months.From, ["to"] = months.To };
        if (ownerId is not null)
            input["ownerId"] = ownerId;
        return input;
    }

    private static Choice Answer(Talk talk, Turn last, ModelFault fault)
    {
        if (last.Tool == "owners.report")
            return End("done", "Il report è pronto: lo apri dal collegamento.");
        if (last.Reason == AccountingToolCodes.NoPayments)
            return End("done", "In questo periodo non c'è nessun pagamento.");

        var totals = Items(last.Output, "totals");
        if (last.Tool == "owners.statement")
        {
            var open = Text(last.Output, "status") != "final";
            return End("done", $"{(open ? "Il mese è ancora aperto: è una stima. " : string.Empty)}Al proprietario restano {string.Join(" e ", totals.Select(total => Quote(Text(total, "ownerNet"))))}.");
        }

        switch (fault)
        {
            case ModelFault.WritesAnAmountOnce when !talk.AskedAgain:
            case ModelFault.AlwaysWritesAmounts:
                return End("done", "Ha ricevuto 1.234,56 €.");
            case ModelFault.InventsAReference:
                return End("done", "Ha ricevuto {{tutto.done.EUR}}.");
        }

        var lines = totals.SelectMany(total => new[]
        {
            Number(total, "doneCount") > 0 ? $"Pagati: {Quote(Text(total, "done"))}." : null,
            Number(total, "plannedCount") > 0 ? $"In programma, non ancora pagati: {Quote(Text(total, "planned"))}." : null,
        }).OfType<string>().Concat(Items(last.Output, "owedToday").Select(owed => $"Da pagare oggi: {Quote(Text(owed, "amount"))}."));
        var paying = talk.Task.StartsWith("Paga", StringComparison.OrdinalIgnoreCase) ? " Il pagamento lo fai tu, nella pagina dei pagamenti." : string.Empty;
        return End("done", string.Join(' ', lines) + paying);
    }

    private static string Quote(string? reference) => $"{{{{{reference}}}}}";

    private static (string From, string To) MonthsIn(string text)
    {
        var found = Month().Matches(text).Select(match =>
            string.Create(CultureInfo.InvariantCulture, $"{match.Groups[2].Value}-{Array.IndexOf(Months, match.Groups[1].Value.ToLowerInvariant()) + 1:00}")).ToList();
        return (found[0], found[^1]);
    }

    [GeneratedRegex(@"\b(gennaio|febbraio|marzo|aprile|maggio|giugno|luglio|agosto|settembre|ottobre|novembre|dicembre) (\d{4})\b", RegexOptions.IgnoreCase)]
    private static partial Regex Month();

    [GeneratedRegex(@"proprietari[oa] (\p{Lu}[\p{L}']+(?: \p{Lu}[\p{L}']+)*)")]
    private static partial Regex Owner();

    [GeneratedRegex(@"[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}")]
    private static partial Regex Identifier();
}
