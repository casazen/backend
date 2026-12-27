using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Models;
using Casazen.Core.Search;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>What an answer says for the value that was asked. With neither the values nor a problem it is for the AI.</summary>
/// <param name="Values">The arguments it brings.</param>
/// <param name="Problem">Why it cannot be used, for the person.</param>
internal sealed record BuilderReading(JsonElement? Values = null, string? Problem = null)
{
    public static BuilderReading ForTheAi { get; } = new();

    /// <summary>The words can mean more than one of these.</summary>
    public IReadOnlyList<AgentRequestName> Among { get; init; } = [];
}

/// <summary>
/// Reads an answer by the kind of the value that was asked, without the AI. It takes one only when no word of it is left over: a change of mind, a doubt or a second request are for
/// the AI, and a value half understood would end in a booking.
/// </summary>
internal static partial class BuilderAnswerReader
{
    // A number after the arrival can be the day of the departure as well as the nights: up to a week nobody means the day.
    private const int NightsForSure = 7;
    private const int MostParts = 4;

    /// <param name="said">What the person wrote before this answer.</param>
    public static BuilderReading Read(AgentToolNeed need, string answer, DateOnly today, IReadOnlyList<AgentRequestName> houses, IReadOnlyList<string>? said = null)
    {
        var whole = Whole(need, answer, today, houses);
        return whole is { Values: null, Problem: null } && said is { Count: > 0 } ? InParts(need, answer, today, houses, said) : whole;
    }

    /// <summary>
    /// «Ginevra Quaranta, 2 adulti» to «quante persone?»: the part that answers is read when every other part only repeats what the person already wrote. A part that says something new
    /// is still for the AI.
    /// </summary>
    private static BuilderReading InParts(AgentToolNeed need, string answer, DateOnly today, IReadOnlyList<AgentRequestName> houses, IReadOnlyList<string> said)
    {
        var parts = BetweenParts().Split(answer).Select(part => part.Trim()).Where(part => part.Length > 0).ToArray();
        if (parts.Length is < 2 or > MostParts)
            return BuilderReading.ForTheAi;

        var read = parts.Select(part => (Words: BuilderAnswerWords.Of(part), Reading: Whole(need, part, today, houses))).ToList();
        if (read.Exists(part => part.Reading.Problem is not null) || read.Where(part => part.Reading.Values is not null).ToList() is not [var only])
            return BuilderReading.ForTheAi;

        var before = said.Select(BuilderAnswerWords.Of).ToList();
        return read.Where(part => part != only).All(part => IsIn(part.Words, before)) ? only.Reading : BuilderReading.ForTheAi;
    }

    private static bool IsIn(IReadOnlyList<string> words, List<IReadOnlyList<string>> before) =>
        words.Count > 0 && before.Exists(message => Enumerable.Range(0, Math.Max(0, message.Count - words.Count + 1)).Any(at => message.Skip(at).Take(words.Count).SequenceEqual(words)));

    private static BuilderReading Whole(AgentToolNeed need, string answer, DateOnly today, IReadOnlyList<AgentRequestName> houses)
    {
        var words = BuilderAnswerWords.Of(answer);
        if (words.Count == 0)
            return BuilderReading.ForTheAi;
        if (ChosenIn(need, answer, words) is { } chosen)
            return new BuilderReading(chosen.Input);

        return need.Kind switch
        {
            AgentToolNeedKind.House => House(need, answer, words, houses),
            AgentToolNeedKind.Day => Day(need, new BuilderDaysRead(answer, need.After ?? today.AddDays(-1), today)),
            AgentToolNeedKind.DayOrNumber => DayOrNumber(need, words, new BuilderDaysRead(answer, (need.After ?? today).AddDays(-1), today)),
            AgentToolNeedKind.People => People(need, words),
            AgentToolNeedKind.Numbers => Numbers(need, words),
            AgentToolNeedKind.Number => Number(need, answer, words),
            AgentToolNeedKind.Amount => Amount(need, answer, words),
            AgentToolNeedKind.PersonName => Name(need, answer, houses),
            AgentToolNeedKind.Email => Email(need, answer),
            AgentToolNeedKind.Phone => Phone(need, answer),
            _ => BuilderReading.ForTheAi,
        };
    }

    private static AgentToolNeedChoice? ChosenIn(AgentToolNeed need, string answer, IReadOnlyList<string> words)
    {
        if (BuilderForm.ChoiceOf(need, answer) is { } chosen)
            return chosen;

        var said = BuilderAnswerWords.Without(words, BuilderAnswerWords.Fillers);
        if (need.Choices is [var only] && words.Any(BuilderAnswerWords.Agrees.Contains)
            && BuilderAnswerWords.Without(said, need.Kind == AgentToolNeedKind.Amount ? [BuilderAnswerWords.Agrees, BuilderAnswerWords.OfTheOffer] : [BuilderAnswerWords.Agrees]).Count == 0)
            return only;
        bool IsThe(string label) => said.SequenceEqual(BuilderAnswerWords.Without(BuilderAnswerWords.Of(label), BuilderAnswerWords.Fillers));
        return said.Count > 0 && need.Choices.Where(choice => IsThe(choice.Label) || choice.Labels.Any(IsThe) || said.All(choice.Words.Contains)).ToList() is [var meant] ? meant : null;
    }

    private static BuilderReading House(AgentToolNeed need, string answer, IReadOnlyList<string> words, IReadOnlyList<AgentRequestName> houses)
    {
        if (Guid.TryParse(answer, out var id))
            return houses.Any(house => house.Id == id.ToString("D")) ? new BuilderReading(Values((need.Argument, id))) : new BuilderReading(Problem: AgentBuilderTexts.Of("DataUnknownHouse"));

        var found = BuilderDirectory.Match(houses, answer) is { Count: > 0 } whole
            ? whole
            : BuilderDirectory.Match(houses, string.Join(' ', BuilderAnswerWords.Without(words, BuilderAnswerWords.Fillers)));
        if (found.Any(house => LeftBy(house, words)))
            return BuilderReading.ForTheAi;
        return found switch
        {
            [] => BuilderReading.ForTheAi,
            [var house] => new BuilderReading(need.Choices.FirstOrDefault(choice => BuilderForm.HouseOf(choice, need) == house.Id)?.Input ?? Values((need.Argument, house.Id))),
            _ => new BuilderReading(Problem: AgentBuilderTexts.Of("WhichHouse", answer)) { Among = found },
        };
    }

    private static bool LeftBy(AgentRequestName house, IReadOnlyList<string> words)
    {
        var label = BuilderAnswerWords.Of(house.Label);
        return BuilderAnswerWords.Without(words, BuilderAnswerWords.Fillers).Any(word => !label.Any(part => part.StartsWith(word, StringComparison.Ordinal)));
    }

    private static BuilderReading Day(AgentToolNeed need, BuilderDaysRead read) => read switch
    {
        { IsWrong: true } => new BuilderReading(Problem: AgentBuilderTexts.Of("DataInvalidDate")),
        { Left.Count: > 0 } => BuilderReading.ForTheAi,
        { Days: [var day] } => new BuilderReading(Values((need.Argument, day))),
        { Days: [var from, var to] } when to > from && need.OtherArguments is [var other, ..] => new BuilderReading(Values((need.Argument, from), (other, to))),
        _ => BuilderReading.ForTheAi,
    };

    private static BuilderReading DayOrNumber(AgentToolNeed need, IReadOnlyList<string> words, BuilderDaysRead read)
    {
        // «Dal 10 al 12» where the arrival is already the 10th says the departure.
        if (read is { IsWrong: false, Left.Count: 0, Days: [var from, var to] })
            return from == need.After ? new BuilderReading(Values((need.Argument, to))) : BuilderReading.ForTheAi;
        if (read.HasDate || read is { Days.Count: 1, IsOnlyANumber: false })
            return read.Days is [var day] && day <= need.After ? BuilderReading.ForTheAi : Day(need, read);

        var said = BuilderAnswerWords.Without(words, BuilderAnswerWords.Fillers);
        var inWeeks = said.Any(BuilderAnswerWords.Weeks.Contains);
        var inNights = said.Any(BuilderAnswerWords.Nights.Contains);
        var number = BuilderAnswerWords.Without(said, BuilderAnswerWords.Weeks, BuilderAnswerWords.Nights) switch
        {
            [var only] => BuilderAnswerWords.NumberOf(only),
            [] when inWeeks || inNights => words.Any(BuilderAnswerWords.Articles.Contains) ? 1 : null,
            _ => null,
        };
        if (number is not { } nights || (inWeeks && inNights) || need.OtherArguments is not [var other, ..])
            return BuilderReading.ForTheAi;

        var canBeTheDay = !inWeeks && !inNights && nights > NightsForSure && need.After is { } arrival && nights > arrival.Day;
        return canBeTheDay ? BuilderReading.ForTheAi : new BuilderReading(Values((other, inWeeks ? nights * 7 : nights)));
    }

    private static BuilderReading People(AgentToolNeed need, IReadOnlyList<string> words)
    {
        int? adults = null, children = null, people = null, number = null;
        IReadOnlyList<int>? ages = null;
        for (var i = 0; i < words.Count && ages is null; i++)
        {
            var word = words[i];
            var isCouple = BuilderAnswerWords.Couples.Contains(word);
            if (BuilderAnswerWords.Children.Contains(word) && number is not null && children is null)
            {
                (children, number) = (number, null);
                ages = AgesIn(words.Skip(i + 1));
            }
            else if (isCouple && number is null or 1 && adults is null)
                (adults, number) = (2, null);
            else if (BuilderAnswerWords.Adults.Contains(word) && number is not null && adults is null)
                (adults, number) = (number, null);
            else if (BuilderAnswerWords.People.Contains(word) && number is not null && people is null)
                (people, number) = (number, null);
            else if (number is null && (BuilderAnswerWords.NumberOf(word) ?? (BuilderAnswerWords.None.Contains(word) ? 0 : null)) is { } said)
                number = said;
            else if (!BuilderAnswerWords.Fillers.Contains(word) && !BuilderAnswerWords.People.Contains(word))
                return BuilderReading.ForTheAi;
        }

        if (number is not null && adults is null && children is null && people is null)
            (people, number) = (number, null);
        if (number is not null || (people is not null && (adults ?? children) is not null && people != adults + (children ?? 0)))
            return BuilderReading.ForTheAi;
        if ((adults ?? people) is not > 0 || (children is not null && need.OtherArguments.Count == 0) || (ages is not null && (need.OtherArguments.Count < 2 || ages.Count != children)))
            return BuilderReading.ForTheAi;

        var values = new List<(string, object?)> { (need.Argument, adults ?? people) };
        if (children is not null)
            values.Add((need.OtherArguments[0], children));
        if (ages is not null)
            values.Add((need.OtherArguments[1], ages));
        return new BuilderReading(Values([.. values]));
    }

    private static List<int>? AgesIn(IEnumerable<string> words)
    {
        // «Uno ha 5 anni e uno 8»: that «uno» is a child and not an age.
        var said = BuilderAnswerWords.Without([.. words], BuilderAnswerWords.Fillers, BuilderAnswerWords.Articles, BuilderAnswerWords.Years).Select(BuilderAnswerWords.NumberOf).ToList();
        return said.Count > 0 && said.TrueForAll(age => age is not null) ? [.. said.OfType<int>()] : null;
    }

    private static BuilderReading Numbers(AgentToolNeed need, IReadOnlyList<string> words) => AgesIn(words) is { } numbers ? new BuilderReading(Values((need.Argument, numbers))) : BuilderReading.ForTheAi;

    private static BuilderReading Number(AgentToolNeed need, string answer, IReadOnlyList<string> words) =>
        !answer.AsSpan().ContainsAny("%+-*/.,") && BuilderAnswerWords.Without(words, BuilderAnswerWords.Fillers) is [var word] && BuilderAnswerWords.NumberOf(word) is { } number
            ? new BuilderReading(Values((need.Argument, number)))
            : BuilderReading.ForTheAi;

    private static BuilderReading Amount(AgentToolNeed need, string answer, IReadOnlyList<string> words)
    {
        if (need.Choices.Count > 0 && BuilderAnswerWords.Without(words, BuilderAnswerWords.Fillers, BuilderAnswerWords.None).Count == 0)
            return new BuilderReading(Problem: AgentBuilderTexts.Of("DataOtherAmount"));

        var found = AmountIn().Matches(answer);
        if (found is not [var written] || answer.AsSpan().ContainsAny("%+*"))
            return BuilderReading.ForTheAi;

        var around = BuilderAnswerWords.Of(answer.Remove(written.Index, written.Length).Replace("€", " eur ", StringComparison.Ordinal).Replace("$", " usd ", StringComparison.Ordinal).Replace("£", " gbp ", StringComparison.Ordinal));
        var currencies = around.Select(word => BuilderAnswerWords.Currencies.GetValueOrDefault(word)).OfType<string>().ToList();
        if (currencies.Exists(currency => !string.Equals(currency, need.Currency ?? AgentFlowLimits.DefaultCurrency, StringComparison.OrdinalIgnoreCase)))
            return BuilderReading.ForTheAi;
        if (BuilderAnswerWords.Without([.. around.Where(word => !BuilderAnswerWords.Currencies.ContainsKey(word))], BuilderAnswerWords.Fillers, BuilderAnswerWords.OfAPrice, BuilderAnswerWords.None, BuilderAnswerWords.Agrees).Count > 0)
            return BuilderReading.ForTheAi;

        return answer.AsSpan(0, written.Index).TrimEnd().EndsWith('-')
            ? new BuilderReading(Problem: AgentBuilderTexts.Of("DataInvalidAmount"))
            : new BuilderReading(Values((need.Argument, AmountOf(written.Value))));
    }

    // «1.200» and «1,200» are twelve hundred, «240.5» and «240,50» are not: three digits after the only separator are thousands.
    private static decimal AmountOf(string written)
    {
        var digits = string.Concat(written.Where(character => character is not ('\'' or '’')));
        var last = digits.LastIndexOfAny(['.', ',']);
        return last >= 0 && digits.Length - last - 1 is 1 or 2
            ? decimal.Parse($"{Digits(digits[..last])}.{digits[(last + 1)..]}", CultureInfo.InvariantCulture)
            : decimal.Parse(Digits(digits), CultureInfo.InvariantCulture);

        static string Digits(string text) => string.Concat(text.Where(char.IsAsciiDigit));
    }

    private static BuilderReading Name(AgentToolNeed need, string answer, IReadOnlyList<AgentRequestName> houses)
    {
        var name = BeforeAName().Replace(answer.Trim().TrimEnd('.', '!', ','), string.Empty);
        if (!WholeName().IsMatch(name) || name.Split(' ').Select(SearchText.Fold).Any(BuilderAnswerWords.NotNames.Contains) || BuilderDirectory.Match(houses, name).Count > 0)
            return BuilderReading.ForTheAi;

        return new BuilderReading(Values((need.Argument, name.Any(char.IsUpper) ? name : CultureInfo.CurrentCulture.TextInfo.ToTitleCase(name))));
    }

    private static BuilderReading Email(AgentToolNeed need, string answer)
    {
        var emails = BuilderRefs.Email().Matches(answer);
        if (emails is not [var email])
            return emails.Count == 0 && answer.Contains('@', StringComparison.Ordinal) ? new BuilderReading(Problem: AgentBuilderTexts.Of("DataInvalidEmail")) : BuilderReading.ForTheAi;

        var rest = answer.Remove(email.Index, email.Length);
        var phones = BuilderRefs.Phone().Matches(rest);
        if (phones is [var phone] && need.OtherArguments is [var other, ..])
            return IsAboutContacts(rest.Remove(phone.Index, phone.Length)) ? new BuilderReading(Values((need.Argument, email.Value), (other, phone.Value.Trim()))) : BuilderReading.ForTheAi;
        return IsAboutContacts(rest) ? new BuilderReading(Values((need.Argument, email.Value))) : BuilderReading.ForTheAi;
    }

    private static BuilderReading Phone(AgentToolNeed need, string answer) => BuilderRefs.Phone().Matches(answer) is [var phone]
        ? IsAboutContacts(answer.Remove(phone.Index, phone.Length)) ? new BuilderReading(Values((need.Argument, phone.Value.Trim()))) : BuilderReading.ForTheAi
        : answer.Any(char.IsAsciiDigit) && !answer.Any(char.IsLetter) ? new BuilderReading(Problem: AgentBuilderTexts.Of("DataInvalidPhone")) : BuilderReading.ForTheAi;

    private static bool IsAboutContacts(string words) => BuilderAnswerWords.Without(BuilderAnswerWords.Of(words), BuilderAnswerWords.Fillers, BuilderAnswerWords.OfAContact).Count == 0;

    private static JsonElement Values(params ReadOnlySpan<(string Name, object? Value)> values)
    {
        var members = new Dictionary<string, object?>(StringComparer.Ordinal);
        foreach (var (name, value) in values)
            members[name] = value;
        return AgentJson.ToElement(members);
    }

    // The comma of «89,50» and of «1,200» is inside an amount.
    [GeneratedRegex(@"(?<!\d)[,;]|[,;](?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex BetweenParts();

    [GeneratedRegex(@"(?<![\d.,])(?:\d{1,3}(?:[.'’]\d{3}){1,2}(?:,\d{1,2})?|\d{1,3}(?:,\d{3}){1,2}(?:\.\d{1,2})?|\d{1,9}(?:[.,]\d{1,2})?)(?![.,]?\d)", RegexOptions.CultureInvariant)]
    private static partial Regex AmountIn();

    [GeneratedRegex(@"^(?:(?:l['’]ospite|si chiama|a nome(?: di)?|il nome|nome|(?:il |la )?sig(?:nora|nore|nor|\.ra|\.)?|(?:his|her|their|the) name|the guest|it['’]s|is|è|mrs?\.?|ms\.?)[ :]+)+", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex BeforeAName();

    // One word alone can be anything: who has only one name costs a question to the AI.
    [GeneratedRegex(@"^\p{L}[\p{L}\p{M}'’.\-]*(?: \p{L}[\p{L}\p{M}'’.\-]*){1,4}$", RegexOptions.CultureInvariant)]
    private static partial Regex WholeName();
}
