namespace Casazen.Core.Documents;

/// <summary>
/// The single PDF renderer of the application (LT-09, A7-14): contracts, RLI and IMU prefill, fiscal reports.
/// A4 pages with margins, automatic line wrapping and pagination, "Pagina N di M" footer, simple tables, fonts
/// embedded from the application (full Latin, Greek and Cyrillic coverage) so the output never depends on the fonts of
/// the host. Context: <c>docs/documentazione-tecnica.md#11-affitti-lunghi-e-inquilini</c>.
/// </summary>
public interface IPdfDocumentRenderer
{
    byte[] Render(PdfDocumentContent content);
}
