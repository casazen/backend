using System.Globalization;
using System.Net;
using Casazen.Core.Models;
using Casazen.Core.Services;
using Casazen.Web.DTOs.Legal;
using Casazen.Web.Mapping;
using Casazen.Web.Resources;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Localization;

namespace Casazen.Web.Controllers;

/// <summary>
/// Public legal documents (PL-14): version, date in force and the text provided by the product owner (D14), read by
/// the web pages <c>/legale/*</c> and the onboarding consents step. <c>lang</c> (<c>it</c> or <c>en</c>) picks the
/// text language, otherwise the request culture; Italian when no translation exists.
/// </summary>
[ApiController]
[Route("api/legal")]
[AllowAnonymous]
public class LegalController(ILegalDocumentService legalDocumentService, IStringLocalizer<SharedResources> localizer) : ControllerBase
{
    // Meta's crawler must read the privacy policy, and the web-app page renders its text with scripts: these are the same published texts as
    // a small, self-contained HTML document with no script.
    [HttpGet("privacy.html")]
    [ResponseCache(Duration = 3600, Location = ResponseCacheLocation.Any, VaryByHeader = "Accept-Language")]
    public IActionResult GetPrivacyHtml([FromQuery] string? lang) => Html(LegalDocumentKind.Privacy, "legal_html_privacy", lang);

    [HttpGet("tos.html")]
    [ResponseCache(Duration = 3600, Location = ResponseCacheLocation.Any, VaryByHeader = "Accept-Language")]
    public IActionResult GetTosHtml([FromQuery] string? lang) => Html(LegalDocumentKind.Tos, "legal_html_tos", lang);

    [HttpGet("dpa.html")]
    [ResponseCache(Duration = 3600, Location = ResponseCacheLocation.Any, VaryByHeader = "Accept-Language")]
    public IActionResult GetDpaHtml([FromQuery] string? lang) => Html(LegalDocumentKind.Dpa, "legal_html_dpa", lang);

    [HttpGet("subprocessors")]
    [ProducesResponseType(typeof(SubprocessorsDocumentDto), StatusCodes.Status200OK)]
    public ActionResult<SubprocessorsDocumentDto> GetSubprocessors() =>
        Ok(legalDocumentService.GetSubprocessors().ToDto());

    [HttpGet("dpa")]
    [ProducesResponseType(typeof(LegalDocumentDto), StatusCodes.Status200OK)]
    public ActionResult<LegalDocumentDto> GetDpa([FromQuery] string? lang) => Document(LegalDocumentKind.Dpa, lang);

    [HttpGet("tos")]
    [ProducesResponseType(typeof(LegalDocumentDto), StatusCodes.Status200OK)]
    public ActionResult<LegalDocumentDto> GetTos([FromQuery] string? lang) => Document(LegalDocumentKind.Tos, lang);

    [HttpGet("privacy")]
    [ProducesResponseType(typeof(LegalDocumentDto), StatusCodes.Status200OK)]
    public ActionResult<LegalDocumentDto> GetPrivacy([FromQuery] string? lang) =>
        Document(LegalDocumentKind.Privacy, lang);

    private IActionResult Html(LegalDocumentKind kind, string titleKey, string? lang)
    {
        var text = legalDocumentService.GetText(kind, lang);
        if (text is null) return NotFound();
        var meta = legalDocumentService.Get(kind);
        var previous = CultureInfo.CurrentUICulture;
        CultureInfo.CurrentUICulture = CultureInfo.GetCultureInfo(text.Language);
        try
        {
            var title = WebUtility.HtmlEncode(localizer[titleKey].Value);
            var version = localizer["legal_html_version", meta.Version].Value;
            if (meta.EffectiveAt is { } effective)
                version += " · " + localizer["legal_html_effective", effective.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)].Value;
            var document = $$"""
                <!DOCTYPE html>
                <html lang="{{text.Language}}">
                <head>
                <meta charset="utf-8">
                <meta name="viewport" content="width=device-width, initial-scale=1">
                <meta name="robots" content="index, follow">
                <title>{{title}} · CasaZen</title>
                <style>body{font-family:system-ui,sans-serif;line-height:1.55;margin:0;color:#1f2937}main{max-width:52rem;margin:0 auto;padding:2rem 1.25rem}td,th{border:1px solid #d1d5db;padding:.4rem;vertical-align:top}table{border-collapse:collapse}</style>
                </head>
                <body>
                <main>
                <h1>{{title}}</h1>
                <p>{{WebUtility.HtmlEncode(version)}}</p>
                {{text.Html}}
                </main>
                </body>
                </html>
                """;
            Response.Headers.ContentSecurityPolicy = "default-src 'none'; style-src 'unsafe-inline'; img-src https:";
            return Content(document, "text/html; charset=utf-8");
        }
        finally
        {
            CultureInfo.CurrentUICulture = previous;
        }
    }

    private ActionResult<LegalDocumentDto> Document(LegalDocumentKind kind, string? lang) =>
        Ok(legalDocumentService.Get(kind).ToDto(kind, legalDocumentService.GetText(kind, lang)));
}
