using System.Text;
using System.Xml;
using System.Xml.Linq;
using System.Xml.Schema;
using Casazen.Core.Entities;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;

namespace Casazen.Infrastructure.Services;

// Legacy Stripe rows lack the immutable buyer and seller snapshot of PlatformFiscalAutomation.
// Bind the accountant's XML to CasaZen, the billed workspace and its Stripe invoice before sending.
internal static class PlatformInvoiceXml
{
    private const int MaxBytes = 1_048_576;

    public static string? IssuerVat(string? value)
    {
        var vat = value?.Trim().ToUpperInvariant();
        if (vat?.StartsWith("IT", StringComparison.Ordinal) == true)
            vat = vat[2..];
        return vat is { Length: 11 } && vat.All(char.IsAsciiDigit) ? vat : null;
    }

    public static SdiDocumentSubmission Validate(PlatformInvoice invoice, string vat, string xml)
    {
        var root = ReadInvoice(xml);
        var header = root.Element("FatturaElettronicaHeader")!;
        var issuer = header.Element("CedentePrestatore")!.Element("DatiAnagrafici")!;
        var issuerVat = issuer.Element("IdFiscaleIVA")!;
        var name = (string?)issuer.Element("Anagrafica")!.Element("Denominazione");
        var body = root.Element("FatturaElettronicaBody")!;
        var details = body.Element("DatiGenerali")!.Element("DatiGeneraliDocumento")!;
        var summaries = body.Element("DatiBeniServizi")!.Elements("DatiRiepilogo").ToList();

        if ((string?)issuerVat.Element("IdPaese") != "IT"
            || (string?)issuerVat.Element("IdCodice") != vat
            || string.IsNullOrWhiteSpace(name)
            || !RecipientMatches(header, invoice)
            || (string?)details.Element("TipoDocumento") != "TD01"
            || (string?)details.Element("Numero") != invoice.StripeInvoiceNumber
            || (string?)details.Element("Divisa") != invoice.Currency?.ToUpperInvariant()
            || (decimal?)details.Element("ImportoTotaleDocumento") != invoice.TotalAmount
            || summaries.Sum(row => (decimal)row.Element("ImponibileImporto")!) != invoice.AmountExVat
            || summaries.Sum(row => (decimal)row.Element("Imposta")!) != invoice.VatAmount
            || (invoice.VatRatePercent is { } rate && summaries.Any(row => (decimal?)row.Element("AliquotaIVA") != rate)))
        {
            throw new DomainRuleException("platform_invoice_sdi_xml_mismatch", "PlatformInvoiceSdiXmlMismatch");
        }

        // Legacy rows have no issuer profile. The adapter signs and names the file. The invoice id remains the
        // provider idempotency key even after a timeout or a retry on another instance.
        return new SdiDocumentSubmission(invoice.OrgId, invoice.Id, Guid.Empty, vat, name, SdiFileNames.Of("IT", vat, invoice.Id), xml);
    }

    private static bool RecipientMatches(XElement header, PlatformInvoice invoice)
    {
        var customer = header.Element("CessionarioCommittente")!;
        var identity = customer.Element("DatiAnagrafici")!;
        var vat = identity.Element("IdFiscaleIVA");
        var fiscalCode = (string?)identity.Element("CodiceFiscale");
        var org = invoice.Org;
        var country = invoice.CustomerCountry;
        if (string.IsNullOrWhiteSpace(country) || country != (string?)customer.Element("Sede")!.Element("Nazione"))
            return false;

        // Never route a document by name alone. All billing identifiers on file must match.
        if (string.IsNullOrWhiteSpace(org.VatId) && string.IsNullOrWhiteSpace(org.BillingFiscalCode))
            return false;
        if (!string.IsNullOrWhiteSpace(org.VatId))
        {
            var code = (string?)vat?.Element("IdCodice");
            var prefix = (string?)vat?.Element("IdPaese");
            if (code is null || (org.VatId != prefix + code && !(org.VatId == code && country == prefix)))
                return false;
        }
        if (!string.IsNullOrWhiteSpace(org.BillingFiscalCode) && fiscalCode != org.BillingFiscalCode)
            return false;

        var route = header.Element("DatiTrasmissione")!;
        var destination = FatturaPaXmlBuilder.DestinationCode(country, org.BillingSdiRecipientCode);
        var pec = destination == FatturaPaXmlBuilder.NoChannelCode ? org.BillingPecEmail : null;
        return destination == (string?)route.Element("CodiceDestinatario")
            && string.Equals(pec, (string?)route.Element("PECDestinatario"), StringComparison.OrdinalIgnoreCase);
    }

    private static XElement ReadInvoice(string xml)
    {
        if (string.IsNullOrWhiteSpace(xml) || Encoding.UTF8.GetByteCount(xml) > MaxBytes)
            throw Invalid();

        // Fail on the first invalid element. Never return/log parser diagnostics that may contain billing data.
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            ValidationType = ValidationType.Schema,
            ValidationFlags = XmlSchemaValidationFlags.None,
            Schemas = new FatturaPaSchemaProvider().GetSchemas(),
        };
        try
        {
            using var input = new StringReader(xml);
            using var reader = XmlReader.Create(input, settings);
            var document = XDocument.Load(reader);
            var root = document.Root;
            if (root is null
                || root.Name != XName.Get("FatturaElettronica", FatturaPaSchemaProvider.FatturaPaNamespace)
                || (string?)root.Attribute("versione") != FatturaPaXmlBuilder.TransmissionFormat
                || root.Elements("FatturaElettronicaBody").Count() != 1
                || root.Element(XName.Get("Signature", "http://www.w3.org/2000/09/xmldsig#")) is not null
                || (document.Declaration?.Encoding is { } encoding && !encoding.Equals("utf-8", StringComparison.OrdinalIgnoreCase)))
                throw Invalid();

            return root;
        }
        catch (Exception ex) when (ex is XmlException or XmlSchemaException)
        {
            throw Invalid();
        }
    }

    private static DomainRuleException Invalid() => new("platform_invoice_sdi_xml_invalid", "PlatformInvoiceSdiXmlInvalid");
}
