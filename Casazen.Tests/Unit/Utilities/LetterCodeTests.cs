using System.Globalization;
using Casazen.Core.Utilities;
using Casazen.Infrastructure.Agents.Services;
using Xunit;

namespace Casazen.Tests.Unit.Utilities;

public class LetterCodeTests
{
    [Fact]
    public void Of_IsTheSameForTheSameText()
    {
        Assert.Equal(LetterCode.Of("a", 16), LetterCode.Of("a", 16));
        Assert.NotEqual(LetterCode.Of("a", 16), LetterCode.Of("b", 16));
        Assert.Matches("^[a-p]{16}$", LetterCode.Of("a", 16));
    }

    [Fact]
    public void Of_ComesBackWholeFromAPrompt()
    {
        var codes = Enumerable.Range(0, 2_000).Select(number => LetterCode.Of(number.ToString(CultureInfo.InvariantCulture), 32)).ToList();
        var text = string.Join('\n', codes.Select(code => $"{{{{{code[..6]}.2027-01.2027-03.done.EUR}}}} {code[..16]}-{code[16..]}"));

        Assert.Equal(text, new AgentPromptShield().Protect(text));
    }
}
