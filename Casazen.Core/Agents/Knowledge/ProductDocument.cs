using System.Text;
using System.Text.RegularExpressions;

namespace Casazen.Core.Agents.Knowledge;

/// <summary>
/// A document in Markdown cut into pieces short enough to answer one question: a paragraph or an item that begins with its name in bold, a row of a table, the rest of a section. A
/// table right after a named paragraph is a part of it.
/// </summary>
public static partial class ProductDocument
{
    public static IReadOnlyList<ProductDocumentSection> Read(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);

        var sections = new List<ProductDocumentSection>();
        var title = string.Empty;
        var blocks = new List<ProductDocumentPiece>();
        foreach (var block in BlankLines().Split(markdown.ReplaceLineEndings("\n")).Select(block => block.Trim('\n')).Where(block => block.Length > 0))
        {
            if (Heading().Match(block) is { Success: true } heading)
            {
                Close();
                title = Number().Replace(heading.Groups["title"].Value.Trim(), string.Empty);
                blocks = [];
                var rest = block[heading.Length..].Trim('\n');
                if (rest.Length > 0)
                    blocks.AddRange(PiecesOf(rest));
            }
            else if (block.StartsWith('|') && blocks is [.., { Lead: not null } owner])
            {
                blocks[^1] = owner with { Markdown = string.Join(' ', RowsOf(block).Select(row => $"{row.Lead}: {row.Markdown}").Prepend(owner.Markdown)) };
            }
            else
            {
                blocks.AddRange(PiecesOf(block));
            }
        }

        Close();
        return sections;

        void Close()
        {
            if (title.Length > 0)
                sections.Add(new ProductDocumentSection(title, blocks));
        }
    }

    private static IEnumerable<ProductDocumentPiece> PiecesOf(string block)
    {
        if (block.StartsWith('|'))
            return RowsOf(block);

        var items = Item().Split(block).Where(item => item.Trim().Length > 0).ToList();
        return items.Select(item => LeadOf(item.ReplaceLineEndings(" ").Trim()));
    }

    // The first row is the head of the table, the second one only its line.
    private static IEnumerable<ProductDocumentPiece> RowsOf(string table) =>
        table.Split('\n').Skip(2)
            .Select(row => row.Trim().Trim('|').Split('|', StringSplitOptions.TrimEntries))
            .Where(cells => cells.Length > 1)
            .Select(cells => new ProductDocumentPiece(Plain(cells[0]), string.Join(' ', cells[1..].Select(cell => cell is [.., '.'] ? cell : cell + "."))));

    private static ProductDocumentPiece LeadOf(string text) =>
        Lead().Match(text) is { Success: true } lead
            ? new ProductDocumentPiece(Plain(lead.Groups["lead"].Value).TrimEnd('.', ':'), text[lead.Length..].Trim())
            : new ProductDocumentPiece(null, text);

    /// <summary>The words without the marks of the document, and without the sentences that are only a reference to another one.</summary>
    public static string Plain(string markdown)
    {
        ArgumentNullException.ThrowIfNull(markdown);
        var text = OnlyLinks().Replace(markdown, string.Empty);
        text = Link().Replace(text, match => match.Groups["words"].Value);
        return Spaces().Replace(text.Replace("**", string.Empty, StringComparison.Ordinal).Replace("`", string.Empty, StringComparison.Ordinal), " ").Trim();
    }

    public static string SlugOf(string title)
    {
        ArgumentNullException.ThrowIfNull(title);
        var slug = new StringBuilder();
        foreach (var letter in title.Normalize(NormalizationForm.FormD))
        {
            if (char.IsAsciiLetterOrDigit(letter))
                slug.Append(char.ToLowerInvariant(letter));
            else if ((char.IsWhiteSpace(letter) || letter is '’' or '\'' or '-' or '›') && slug is not { Length: 0 } && slug[^1] != '-')
                slug.Append('-');
        }

        return slug.ToString().Trim('-');
    }

    [GeneratedRegex(@"\n[ \t]*\n")]
    private static partial Regex BlankLines();

    [GeneratedRegex(@"\A#{1,6}[ \t]+(?<title>[^\n]+)")]
    private static partial Regex Heading();

    [GeneratedRegex(@"\A\d+(?:\.\d+)*\.?[ \t]+")]
    private static partial Regex Number();

    [GeneratedRegex(@"(?:\A|\n)[ \t]*(?:[-*]|\d+\.)[ \t]+")]
    private static partial Regex Item();

    [GeneratedRegex(@"\A\*\*(?<lead>[^*]+[.:])\*\*[ \t]*")]
    private static partial Regex Lead();

    [GeneratedRegex(@"\[(?<words>[^\]]+)\]\([^)]+\)")]
    private static partial Regex Link();

    [GeneratedRegex(@"(?<=\A|[.!?][ \t])(?:\[[^\]]+\]\([^)]+\)(?:[ \t]*·[ \t]*)?)+\.?[ \t]*\z")]
    private static partial Regex OnlyLinks();

    [GeneratedRegex(@"\s{2,}")]
    private static partial Regex Spaces();
}

public sealed record ProductDocumentSection(string Title, IReadOnlyList<ProductDocumentPiece> Pieces);

/// <param name="Lead">The name the piece begins with, when it has one.</param>
/// <param name="Markdown">The rest, as it is written in the document.</param>
public sealed record ProductDocumentPiece(string? Lead, string Markdown);
