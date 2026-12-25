using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using Casazen.Core.Regulatory;
using Casazen.Infrastructure.External;

namespace Casazen.Infrastructure.Agents.Services;

/// <summary>The personal data and the secrets a prompt loses for good: what replaces them cannot be turned back, so not even an instruction hidden in a text gets them out.</summary>
internal static partial class AgentPromptPatterns
{
    public const string Email = "[email]";
    public const string Phone = "[tel]";
    public const string FiscalCode = "[cf]";
    public const string Iban = "[iban]";
    public const string Card = "[carta]";
    public const string Document = "[documento]";
    public const string Code = "[codice]";
    public const string Omitted = "[omesso]";

    private const int MinIbanDigits = 8;

    private static readonly (string Suffix, string Placeholder)[] SensitiveMembers =
    [
        ("email", Email), ("mail", Email), ("emailaddress", Email),
        ("phone", Phone), ("phonenumber", Phone), ("telephone", Phone), ("mobile", Phone), ("telefono", Phone), ("cellulare", Phone), ("whatsapp", Phone),
        ("iban", Iban), ("cardnumber", Card),
        ("fiscalcode", FiscalCode), ("taxcode", FiscalCode), ("codicefiscale", FiscalCode),
        ("documentnumber", Document), ("passportnumber", Document), ("identitynumber", Document), ("licensenumber", Document),
        ("accesscode", Code), ("doorcode", Code), ("lockcode", Code), ("gatecode", Code), ("keycode", Code), ("alarmcode", Code), ("entrycode", Code),
        ("accesspin", Code), ("doorpin", Code), ("password", Code), ("passcode", Code), ("passphrase", Code), ("secret", Code), ("token", Code), ("apikey", Code),
        ("codiceaccesso", Code), ("wifikey", Code),
        ("dateofbirth", Omitted), ("birthdate", Omitted), ("residencestreet", Omitted), ("homeaddress", Omitted),
    ];

    private static readonly HashSet<string> SensitiveWords = new(StringComparer.Ordinal) { "pin", "otp" };

    public static string? PlaceholderOfMember(string name)
    {
        var key = Compact(name);
        if (SensitiveWords.Contains(key))
            return Code;

        foreach (var (suffix, placeholder) in SensitiveMembers)
        {
            if (key.EndsWith(suffix, StringComparison.Ordinal))
                return placeholder;
        }

        return null;
    }

    public static string Compact(string name)
    {
        var key = new StringBuilder(name.Length);
        foreach (var character in name.Where(char.IsLetter))
            key.Append(char.ToLowerInvariant(character));
        return key.ToString();
    }

    public static string WithoutInvisible(string text) =>
        text.Any(IsInvisible) ? string.Concat(text.EnumerateRunes().Where(rune => !IsInvisible(rune)).Select(rune => rune.ToString())) : text;

    /// <summary>To be called before the text is split around its identifiers: an address may hold one, and the two halves left are no longer an address.</summary>
    public static string WithoutEmails(string text) => WrittenEmail().Replace(SpelledEmail().Replace(text, Email), Email);

    public static string Scrub(string text)
    {
        text = SecretInUrl().Replace(text, "$1" + Code);
        text = Link().Replace(text, link => SecretInPath().Replace(link.Value, "/" + Code));
        // Before the numbers: the first part of an address can look like an IBAN or a phone, and what is left of it still says whose it is.
        text = WithoutEmails(text);
        text = SpacedFiscalCode().Replace(text, FiscalCode);
        text = IbanLike().Replace(text, ReplaceIban);
        text = CardLike().Replace(text, match => PassesLuhn(match.Value) ? Card : match.Value);
        text = DocumentInContext().Replace(text, match => HideValue(match, Document));
        text = DocumentShape().Replace(text, Document);
        text = PasswordInContext().Replace(text, match => HideValue(match, Code));
        text = CodeInContext().Replace(text, match => HideValue(match, Code));
        text = CodeBeforeContext().Replace(text, match => HideValue(match, Code));
        text = MoreCodes().Replace(text, match => DigitsOfACode().Replace(match.Value, Code));
        // The scrubber of the platform knows the Italian numbers; most guests have another prefix.
        text = ForeignPhone().Replace(text, Phone);
        return PiiScrubber.Scrub(text);
    }

    private static bool IsInvisible(char character) =>
        char.IsSurrogate(character) || (character is not ('\n' or '\r' or '\t') && CharUnicodeInfo.GetUnicodeCategory(character) is UnicodeCategory.Format or UnicodeCategory.Control);

    private static bool IsInvisible(Rune rune) =>
        rune.Value is not ('\n' or '\r' or '\t') && Rune.GetUnicodeCategory(rune) is UnicodeCategory.Format or UnicodeCategory.Control or UnicodeCategory.PrivateUse;

    private static string HideValue(Match match, string placeholder)
    {
        var value = match.Groups["value"];
        var start = value.Index - match.Index;
        return string.Concat(match.Value.AsSpan(0, start), placeholder, match.Value.AsSpan(start + value.Length));
    }

    private static string ReplaceIban(Match match)
    {
        var text = match.Value;
        for (var end = text.Length; end >= 15; end--)
        {
            if ((end == text.Length || text[end] == ' ') && PassesIbanCheck(text[..end]))
                return Iban + text[end..];
        }

        // A mistyped IBAN is still someone's account; a CIN has a similar shape and is public.
        return text.Count(char.IsDigit) >= MinIbanDigits && !CinFormat.IsValid(text) ? Iban : text;
    }

    private static bool PassesIbanCheck(string value)
    {
        var compact = value.Replace(" ", string.Empty, StringComparison.Ordinal).ToUpperInvariant();
        if (compact.Length is < 15 or > 34)
            return false;

        var remainder = 0;
        foreach (var character in string.Concat(compact.AsSpan(4), compact.AsSpan(0, 4)))
        {
            remainder = char.IsDigit(character)
                ? (remainder * 10 + (character - '0')) % 97
                : (remainder * 100 + (character - 'A' + 10)) % 97;
        }

        return remainder == 1;
    }

    private static bool PassesLuhn(string value)
    {
        var sum = 0;
        var twice = false;
        foreach (var digit in value.Where(char.IsDigit).Reverse().Select(character => character - '0'))
        {
            var term = twice ? digit * 2 : digit;
            sum += term > 9 ? term - 9 : term;
            twice = !twice;
        }

        return sum % 10 == 0;
    }

    private const string CodeFillers =
        @"(?:[ \t'’]+(?:e'|di|d|del|della|dello|dell|delle|degli|dei|nel|nella|per|la|il|lo|the|of|to|for|your|tuo|is|è|sarà|da|entrare|aprire|enter|open|porta|portone|cancello|cancelletto|casa|appartamento|accesso|ingresso|entrata|serratura|cassetta|sicurezza|verifica|chiavi|smart|lock|door|gate|access|entry|box|key|keybox|lockbox|pin|code|number|numero|front|wi-?fi)(?!\p{L})\.?)*";

    private const string CodeValue = @"(?:\d{1,4}(?:[ .\-]\d{1,4}){1,5}|[#*]?(?=[A-Za-z\-]*\d)[A-Za-z0-9][A-Za-z0-9#*\-]{2,15})";

    [GeneratedRegex(@"(?<![\p{L}\p{N}])[A-Z]{2}\d{2}(?: ?[A-Z0-9]{4}){2,7}(?: ?[A-Z0-9]{1,3})?(?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex IbanLike();

    [GeneratedRegex(@"(?<!\d)(?:\d[ -]?){12,18}\d(?!\d)", RegexOptions.CultureInvariant)]
    private static partial Regex CardLike();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])(?:[A-Z]{2} ?\d{7}[A-Z]?|[A-Z]{2}\d{5}[A-Z]{2})(?![\p{L}\p{N}])", RegexOptions.CultureInvariant)]
    private static partial Regex DocumentShape();

    [GeneratedRegex(
        @"(?<![\p{L}\p{N}])(?:passaporto|passport|carta d['’ ]identit[àa]|documento|patente|identity card|id card|driving licen[cs]e|document)(?:[ \t]+(?:n|no|nr|num|numero|number|di|è|is|the)\b[.°]?)*[ \t]*[:#=]?[ \t]*(?<value>(?=[A-Za-z]*\d)[A-Za-z0-9]{6,14})(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex DocumentInContext();

    [GeneratedRegex(
        @"(?<![\p{L}\p{N}])(?:codice|codici|code|codes|pin|passcode|combinazione|combination|keybox|lockbox|keypad|tastierino|otp)" + CodeFillers + @"[ \t]*[:=]?[\s""'«“]{0,4}(?<value>" + CodeValue + @")(?![\p{L}\p{N}])",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodeInContext();

    [GeneratedRegex(
        @"(?<![\p{L}\p{N}])(?<value>[#*]?\d{3,10}[#*]?)(?=[ \t]+(?:è|e'|is)[ \t]+(?:(?:il|the|your|tuo)[ \t]+)*(?:door[ \t]+|access[ \t]+|gate[ \t]+)?(?:codice|code|pin)\b)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex CodeBeforeContext();

    [GeneratedRegex(
        @"(?<![\p{L}\p{N}])(?:password|passwd|pwd|pass(?=[ \t]*[:=])|chiave)(?:[ \t]+(?:del|della|di|dell|for|the|of|wi-?fi|rete|network)\b['’]?)*(?:[ \t]*(?:[:=]|(?<![\p{L}])(?:è|is)(?![\p{L}]))[ \t]*(?<value>[^\s""',;]{4,64})|[ \t]+(?<value>(?=[^\s""',;]*\d)[^\s""',;]{4,64}))",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex PasswordInContext();

    [GeneratedRegex(@"\[codice\](?:[ \t]*(?:,|/|(?<!\p{L})(?:e|o|poi|and|or|then)(?!\p{L}))[ \t]*[#*]?\d{3,10}[#*]?(?![\p{L}\p{N}]))+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex MoreCodes();

    [GeneratedRegex(@"[#*]?\d{3,10}[#*]?", RegexOptions.CultureInvariant)]
    private static partial Regex DigitsOfACode();

    [GeneratedRegex(
        @"(?<![\p{L}\p{N}])(?:\+|00)\d{1,3}[\s.\-/]?(?:\(\d{1,5}\)[\s.\-/]?)?\d(?:[ \t.\-/]?\d){5,13}(?!\d)|\(\d{3}\)[ \t]?\d{3}[ \t\-.]\d{4}(?!\d)|(?<!\d)(?:3\d{2}|0\d{1,3})/\d{5,8}(?!\d)",
        RegexOptions.CultureInvariant)]
    private static partial Regex ForeignPhone();

    [GeneratedRegex(@"(?<![\p{L}\p{N}])[A-Z]{3} ?[A-Z]{3} ?\d{2} ?[A-Z] ?\d{2} ?[A-Z] ?\d{3} ?[A-Z](?![\p{L}\p{N}])", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpacedFiscalCode();

    [GeneratedRegex(@"[\p{L}\p{N}._%+\-]{1,64}@[\p{L}\p{N}\-]{1,64}(?:\.[\p{L}\p{N}\-]{2,64})+", RegexOptions.CultureInvariant)]
    private static partial Regex WrittenEmail();

    [GeneratedRegex(@"[A-Za-z0-9._%+\-]{1,64} ?[\(\[] ?(?:at|chiocciola) ?[\)\]] ?[A-Za-z0-9\-]{1,64}(?:(?:\.| ?[\(\[] ?(?:dot|punto) ?[\)\]] ?)[A-Za-z0-9\-]{2,64})+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SpelledEmail();

    [GeneratedRegex(@"https?://[^\s""'<>]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex Link();

    // A personal link opens with a random piece of its path: long, with digits, and either without hyphens or in mixed case, which the readable addresses are not.
    [GeneratedRegex(@"/(?:(?=[A-Za-z_]*\d)[A-Za-z0-9_]{16,}|(?=[^/]*[a-z])(?=[^/]*[A-Z])(?=[^/]*\d)[A-Za-z0-9_\-]{16,})(?=[/?#.,;:!)\]]|$)", RegexOptions.CultureInvariant)]
    private static partial Regex SecretInPath();

    [GeneratedRegex(@"([?&#](?:access_token|token|key|code|secret|sig|signature|otp)=)[^&\s""'<>\[]+", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)]
    private static partial Regex SecretInUrl();
}
