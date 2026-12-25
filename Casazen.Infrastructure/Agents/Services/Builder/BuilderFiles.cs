using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Text.Json;
using System.Xml;
using System.Xml.Linq;
using Casazen.Core.Agents.Contracts;
using Casazen.Core.Agents.Entities;
using Casazen.Core.Agents.Models;
using Casazen.Core.Agents.Options;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Microsoft.Extensions.Options;

namespace Casazen.Infrastructure.Agents.Services.Builder;

/// <summary>
/// What a file says about the request. The file is read here and thrown away: the conversation keeps only a list of names and values, read by a call that has no function at hand.
/// </summary>
public sealed class BuilderFiles(IContractTextReader documents, IUntrustedReader reader, IOptions<AgentBuilderOptions> options)
{
    private const int MaxNameLength = 120;
    private const int MaxParts = 60;
    private const long MaxPartBytes = 5 * 1024 * 1024;
    private static readonly TimeSpan OcrTime = TimeSpan.FromSeconds(90);
    private static readonly XNamespace Sheet = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
    private static readonly XNamespace Word = "http://schemas.openxmlformats.org/wordprocessingml/2006/main";

    /// <returns><c>null</c> when nothing useful was found in it.</returns>
    public async Task<AgentRequestFile?> ReadAsync(Guid orgId, AgentRequestUpload file, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(file);
        if (file.Content.Length == 0)
            throw new DomainRuleException("agent_request_file_empty", "AgentRequestFileEmpty");
        if (file.Content.Length > options.Value.MaxFileBytes)
            throw new DomainPayloadTooLargeException("agent_request_file_too_large", "AgentRequestFileTooLarge", options.Value.MaxFileBytes / (1024 * 1024));

        string text;
        try
        {
            text = await TextOfAsync(file, ct);
        }
        catch (Exception ex) when (ex is InvalidDataException or XmlException or OcrUnavailableException or ContractTextUnavailableException or DecoderFallbackException)
        {
            return null;
        }

        return string.IsNullOrWhiteSpace(text) || await reader.ReadAsync(orgId, text, BuilderSchemas.File, AgentTokenPurposes.Agents, ct) is not { } content
            ? null
            : new AgentRequestFile(NameOf(file.FileName), content);
    }

    // The kind is decided by the bytes: the name and the type a browser declares are only what somebody wrote.
    private Task<string> TextOfAsync(AgentRequestUpload file, CancellationToken ct)
    {
        var bytes = file.Content;
        if (StartsWith(bytes, "%PDF"u8))
            return PdfAsync(bytes, ct);
        if (StartsWith(bytes, [0xFF, 0xD8, 0xFF]))
            return ImageAsync(bytes, "jpg", ct);
        if (StartsWith(bytes, [0x89, 0x50, 0x4E, 0x47]))
            return ImageAsync(bytes, "png", ct);
        if (StartsWith(bytes, "PK"u8))
            return Task.FromResult(OfficeText(bytes));
        if (Path.GetExtension(file.FileName).ToUpperInvariant() is ".CSV" or ".TXT" && Array.IndexOf(bytes, (byte)0) < 0)
            return Task.FromResult(new UTF8Encoding(false, throwOnInvalidBytes: true).GetString(bytes).TrimStart('\uFEFF'));

        throw new DomainUnsupportedMediaTypeException("agent_request_file_type", "AgentRequestFileType");
    }

    private async Task<string> PdfAsync(byte[] bytes, CancellationToken ct) =>
        (await documents.ReadDigitalAsync(bytes, ct) ?? await documents.ReadAsync(bytes, ct)).Text;

    private static Task<string> ImageAsync(byte[] bytes, string extension, CancellationToken ct) => LocalOcr.WithWorkspaceAsync("casazen-builder", OcrTime, async (directory, token) =>
    {
        var picture = Path.Combine(directory, $"picture.{extension}");
        var output = Path.Combine(directory, "text");
        await File.WriteAllBytesAsync(picture, bytes, token);
        await LocalOcr.RunAsync("tesseract", [picture, output, "-l", "ita+eng"], token);
        return await LocalOcr.ReadTextAsync($"{output}.txt", token);
    }, ct);

    private static string OfficeText(byte[] bytes)
    {
        using var archive = new ZipArchive(new MemoryStream(bytes), ZipArchiveMode.Read);
        if (archive.GetEntry("word/document.xml") is { } document)
            return string.Join('\n', Read(document).Descendants(Word + "p").Select(paragraph => string.Concat(paragraph.Descendants(Word + "t").Select(run => run.Value))));

        var sheets = archive.Entries.Where(entry => entry.FullName.StartsWith("xl/worksheets/sheet", StringComparison.Ordinal)).Take(MaxParts).ToList();
        if (sheets.Count == 0)
            throw new DomainUnsupportedMediaTypeException("agent_request_file_type", "AgentRequestFileType");

        var shared = archive.GetEntry("xl/sharedStrings.xml") is { } strings
            ? Read(strings).Descendants(Sheet + "si").Select(item => string.Concat(item.Descendants(Sheet + "t").Select(part => part.Value))).ToList()
            : [];
        return string.Join("\n\n", sheets.Select(sheet => string.Join('\n', Read(sheet).Descendants(Sheet + "row").Select(row => string.Join('\t', row.Elements(Sheet + "c").Select(cell => Cell(cell, shared)))))));
    }

    private static string Cell(XElement cell, List<string> shared)
    {
        var value = cell.Element(Sheet + "v")?.Value ?? string.Concat(cell.Descendants(Sheet + "t").Select(part => part.Value));
        return (string?)cell.Attribute("t") == "s" && int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var index) && index < shared.Count ? shared[index] : value;
    }

    // A small archive can open into gigabytes, and a document type can read files of the server: neither passes.
    private static XDocument Read(ZipArchiveEntry entry)
    {
        if (entry.Length > MaxPartBytes)
            throw new InvalidDataException("A part of the document is too large.");

        using var stream = entry.Open();
        using var reader = XmlReader.Create(stream, new XmlReaderSettings { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null, MaxCharactersInDocument = MaxPartBytes });
        return XDocument.Load(reader);
    }

    private static string NameOf(string fileName)
    {
        var name = Path.GetFileName(fileName.Replace('\\', '/')).Trim();
        return name.Length == 0 ? "file" : name.Length <= MaxNameLength ? name : name[^MaxNameLength..];
    }

    private static bool StartsWith(byte[] bytes, ReadOnlySpan<byte> start) => bytes.AsSpan().StartsWith(start);
}
