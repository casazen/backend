using Casazen.Core.Entities;
using Casazen.Core.Regulatory;

namespace Casazen.Core.Services;

/// <summary>
/// Official Alloggiati Web code tables (comuni, stati, tipi documento, tipi alloggiato): import of the official file
/// (startup seed, scheduled download from the public Alloggiati portal, or admin upload), status, search for the forms
/// and resolution of the guests' codes (CO-12). Codes are never invented: only the official files are stored.
/// </summary>
public interface IAlloggiatiCodeTableService
{
    Task<IReadOnlyList<AlloggiatiCodeTableStatus>> GetStatusAsync(CancellationToken cancellationToken = default);

    Task<IReadOnlyList<AlloggiatiCodeEntryInfo>> SearchAsync(
        IReadOnlyList<AlloggiatiCodeTable> tables,
        string query,
        int limit,
        CancellationToken cancellationToken = default);

    Task<AlloggiatiCodeBook> LoadCodeBookAsync(IEnumerable<StayGuest> guests, CancellationToken cancellationToken = default);

    /// <summary>
    /// Replaces the codes of <paramref name="table"/> with the content of an official file (format in
    /// <c>docs/documentazione-tecnica.md#8-adempimenti-imposta-e-archivio</c>). All or nothing: any invalid line rejects the whole file.
    /// </summary>
    Task<AlloggiatiCodeImportResult> ImportAsync(
        AlloggiatiCodeTable table,
        Stream content,
        string fileName,
        string sourceVersion,
        string importedBy,
        CancellationToken cancellationToken = default,
        string? sourceUrl = null,
        string? authority = null,
        bool skipIfUnchanged = false);

    Task<IReadOnlyList<AlloggiatiCodeImportResult>> ImportSeedIfEmptyAsync(CancellationToken cancellationToken = default);
}

public sealed record AlloggiatiCodeTableStatus(
    AlloggiatiCodeTable Table,
    int RowCount,
    DateTime? ImportedAt,
    string? SourceVersion,
    string? SourceFileName);

public sealed record AlloggiatiCodeEntryInfo(
    AlloggiatiCodeTable Table,
    string Code,
    string Description,
    string? Province,
    string? CitizenshipLabel = null);

public sealed record AlloggiatiCodeImportLineError(int Line, string Error);

public sealed record AlloggiatiCodeImportResult(
    AlloggiatiCodeTable Table,
    int RowCount,
    Guid? ImportId,
    IReadOnlyList<AlloggiatiCodeImportLineError> Errors,
    bool Unchanged = false)
{
    public bool Success => Errors.Count == 0;
}

public static class AlloggiatiCodeImportErrors
{
    public const string EmptyFile = "empty_file";
    public const string FileTooLarge = "file_too_large";
    public const string UnreadableEncoding = "unreadable_encoding";
    public const string CodeColumnMissing = "code_column_missing";
    public const string DescriptionColumnMissing = "description_column_missing";
    public const string CodeMissing = "code_missing";
    public const string CodeInvalid = "code_invalid";
    public const string DescriptionMissing = "description_missing";
    public const string DescriptionTooLong = "description_too_long";
    public const string ProvinceInvalid = "province_invalid";
    public const string DuplicateCode = "duplicate_code";
    public const string NoRows = "no_rows";
    public const string SourceVersionMissing = "source_version_missing";
}
