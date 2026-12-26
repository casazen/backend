using Casazen.Core.Agents.Contracts;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>The piece of a script that stopped it: a code of a reason alone leaves the model to guess which of its lines is wrong.</summary>
internal static class BuilderScriptPlace
{
    private const int Longest = 80;

    public static string? Of(string code, AgentScriptPosition? position)
    {
        ArgumentNullException.ThrowIfNull(code);

        var lines = code.Split('\n');
        if (position is not { Line: > 0, Column: >= 0 } || position.Line > lines.Length)
            return null;

        var line = lines[position.Line - 1];
        var piece = (position.Column < line.Length ? line[position.Column..] : line).Trim();
        return piece.Length == 0 ? null : piece.Length > Longest ? piece[..Longest] : piece;
    }
}
