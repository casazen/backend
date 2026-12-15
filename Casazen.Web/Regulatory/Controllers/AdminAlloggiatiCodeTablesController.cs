using Casazen.Core.Entities;
using Casazen.Core.Services;
using Casazen.Infrastructure.Services;
using Casazen.Web.Authorization;
using Casazen.Web.DTOs.Alloggiati;
using Casazen.Web.Infrastructure;
using Casazen.Web.Resources;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace Casazen.Web.Controllers;

/// <summary>
/// Import of the official Alloggiati Web code tables (CO-12). The admin downloads each table from the "Area Download
/// Tabelle" of the Alloggiati portal and uploads it here; the import replaces the whole table (all or nothing).
/// Context: <c>docs/documentazione-tecnica.md#8-adempimenti-imposta-e-archivio</c>.
/// </summary>
[ApiController]
[Route("api/admin/alloggiati/code-tables")]
[Authorize(Policy = CasazenPolicies.AdminOnly)]
public class AdminAlloggiatiCodeTablesController(
    IAlloggiatiCodeTableService codeTableService,
    IStringLocalizer<SharedResources> localizer,
    ILogger<AdminAlloggiatiCodeTablesController> logger) : ControllerBase
{
    /// <summary>Code of an import rejected because of the file content (422, with <c>lines</c>).</summary>
    public const string ImportInvalidCode = "alloggiati_code_import_invalid";

    public const string TableUnknownCode = "alloggiati_code_table_unknown";

    private const long MaxRequestBytes = AlloggiatiCodeTableService.MaxFileBytes + 64 * 1024;

    [HttpGet]
    public async Task<ActionResult<IEnumerable<AlloggiatiCodeTableStatusDto>>> GetStatus()
    {
        var status = await codeTableService.GetStatusAsync(HttpContext.RequestAborted);
        return Ok(status.Select(AlloggiatiCodeTableStatusDto.From));
    }

    [HttpPost("{table}")]
    [RequestSizeLimit(MaxRequestBytes)]
    [RequestFormLimits(MultipartBodyLengthLimit = MaxRequestBytes)]
    public async Task<IActionResult> Import(string table, IFormFile? file, [FromForm] string? sourceVersion)
    {
        if (int.TryParse(table, out _)
            || !Enum.TryParse<AlloggiatiCodeTable>(table, ignoreCase: true, out var codeTable)
            || !Enum.IsDefined(codeTable))
        {
            return this.ApiProblem(StatusCodes.Status404NotFound, TableUnknownCode, "AlloggiatiCodeTableUnknown");
        }

        if (file is null || file.Length == 0)
            ModelState.AddModelError("file", localizer["CheckInFieldRequired"]);
        if (string.IsNullOrWhiteSpace(sourceVersion))
            ModelState.AddModelError(nameof(sourceVersion), localizer["CheckInFieldRequired"]);
        if (!ModelState.IsValid)
            return ValidationProblem(ModelState);

        await using var stream = file!.OpenReadStream();
        var result = await codeTableService.ImportAsync(
            codeTable,
            stream,
            file.FileName,
            sourceVersion!,
            User.GetUserId() ?? "admin",
            HttpContext.RequestAborted);

        if (!result.Success)
        {
            var problem = ApiProblemDetails.Create(
                HttpContext, StatusCodes.Status422UnprocessableEntity, ImportInvalidCode, "AlloggiatiCodeImportInvalid", []);
            problem.Extensions["lines"] = result.Errors.Select(e => new { line = e.Line, error = e.Error }).ToList();
            return new ObjectResult(problem)
            {
                StatusCode = StatusCodes.Status422UnprocessableEntity,
                ContentTypes = { ApiProblemDetails.ContentType },
            };
        }

        logger.LogInformation("Alloggiati table {Table} imported by an admin: {RowCount} codes", codeTable, result.RowCount);
        return Ok(new { table = codeTable.ToString(), rowCount = result.RowCount, importId = result.ImportId });
    }
}
