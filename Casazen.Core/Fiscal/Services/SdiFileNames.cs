using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace Casazen.Core.Services;

/// <summary>
/// The name of the file of an electronic invoice for the SDI (E17/F01/US02/T01): <c>{country}{transmitter id}_{progressive}.xml</c>, as the technical specifications of
/// the SDI give it (the country code and the fiscal id of the transmitter, an underscore, a progressive of at most five letters and digits, the extension). The SDI refuses
/// a name that is not of this form (code 00001) and a name it already received (00002), so the progressive of a document is stable (the same document, the same name) and
/// tells two documents apart.
/// </summary>
/// <remarks>
/// The provider of the channel may name the file itself (it is the one that holds the accredited channel and its progressives): the adapter says whether it uses this name
/// (<c>docs/documentazione-tecnica.md#9-pagamenti-fiscalità-e-abbonamenti</c>). The progressive is five characters of base 36 taken from the id of the document: 60 million values, so two documents of one
/// transmitter share one only by chance.
/// </remarks>
public static partial class SdiFileNames
{
    public const int ProgressiveLength = 5;

    private const string Alphabet = "0123456789ABCDEFGHIJKLMNOPQRSTUVWXYZ";

    public static string Progressive(Guid documentId)
    {
        Span<byte> bytes = stackalloc byte[16];
        documentId.TryWriteBytes(bytes);
        var value = BitConverter.ToUInt64(bytes[8..]);

        var characters = new char[ProgressiveLength];
        for (var index = ProgressiveLength - 1; index >= 0; index--)
        {
            characters[index] = Alphabet[(int)(value % (ulong)Alphabet.Length)];
            value /= (ulong)Alphabet.Length;
        }

        return new string(characters);
    }

    public static string Of(string countryCode, string transmitterId, Guid documentId)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(countryCode);
        ArgumentException.ThrowIfNullOrWhiteSpace(transmitterId);

        return TryName(countryCode, transmitterId, documentId)
            ?? throw new ArgumentException("The transmitter does not make a valid name of file.", nameof(transmitterId));
    }

    /// <summary>Manual exports and delegated submissions use the transmitter frozen in the issued XML.</summary>
    public static string? FromXml(string xml, Guid documentId)
    {
        try
        {
            using var reader = XmlReader.Create(new StringReader(xml), new XmlReaderSettings
            {
                DtdProcessing = DtdProcessing.Prohibit,
                XmlResolver = null,
                MaxCharactersInDocument = 4 * 1024 * 1024,
            });
            var transmitter = XDocument.Load(reader).Descendants().FirstOrDefault(e => e.Name.LocalName == "IdTrasmittente");
            var country = transmitter?.Elements().FirstOrDefault(e => e.Name.LocalName == "IdPaese")?.Value.Trim();
            var code = transmitter?.Elements().FirstOrDefault(e => e.Name.LocalName == "IdCodice")?.Value.Trim();
            if (string.IsNullOrEmpty(country) || string.IsNullOrEmpty(code))
                return null;
            return TryName(country, code, documentId);
        }
        catch (XmlException)
        {
            return null;
        }
    }

    private static string? TryName(string countryCode, string transmitterId, Guid documentId)
    {
        var name = $"{countryCode.Trim().ToUpperInvariant()}{transmitterId.Trim().ToUpperInvariant()}_{Progressive(documentId)}.xml";
        return IsValid(name) ? name : null;
    }

    public static bool IsValid(string? fileName) => fileName is not null && Pattern().IsMatch(fileName);

    [GeneratedRegex(@"^[A-Z]{2}[A-Za-z0-9]{1,28}_[A-Za-z0-9]{1,5}\.xml$", RegexOptions.CultureInvariant)]
    private static partial Regex Pattern();
}
