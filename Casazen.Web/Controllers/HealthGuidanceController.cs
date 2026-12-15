using System.Globalization;
using System.Text.Json;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Casazen.Web.Authorization;
using Casazen.Web.Extensions;
using Casazen.Web.HealthChecks;
using Casazen.Web.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Diagnostics.HealthChecks;

namespace Casazen.Web.Controllers;

[ApiController]
[Route("api/admin/health")]
[Authorize(Policy = CasazenPolicies.AdminOnly)]
[FeatureGate(FeatureFlags.StaffConsole)]
[ResponseCache(NoStore = true, Location = ResponseCacheLocation.None)]
public sealed class HealthGuidanceController(
    HealthCheckService checks, IAiProvider ai, ILogger<HealthGuidanceController> logger) : ControllerBase
{
    [HttpPost("{name}/guidance")]
    [AiRateLimit]
    public async Task<ActionResult<HealthGuidance>> Explain(string name, CancellationToken ct)
    {
        // Re-read just this service. A client cannot supply a diagnosis or send a prompt to the provider.
        var report = await checks.CheckHealthAsync(
            entry => entry.Name == name && entry.Tags.Contains(HealthCheckExtensions.ReadyTag), ct);
        if (!report.Entries.TryGetValue(name, out var entry)) return NotFound();
        if (entry.Status == HealthStatus.Healthy) return new HealthGuidance("resolved");
        if (HealthGuidanceContext.For(name, entry) is not { } context) return NotFound();

        var english = CultureInfo.CurrentUICulture.TwoLetterISOLanguageName == "en";
        var request = new AiRequest($"{name} ({HealthResponseWriter.ToText(entry.Status)}). {context}", [], $$"""
            You assist a CasaZen platform administrator. Write in {{(english ? "English" : "Italian")}}.
            Explain the current health check using only the supplied facts. Say what is affected and why.
            Give two to five concrete steps, in order, naming the responsible person and the right settings or deployment area.
            If the cause is uncertain, suggest checks instead of asserting it. Never invent configuration keys, screens or values.
            Do not request or reveal credentials, personal data or logs. Never suggest bypassing safeguards, destructive actions,
            purchases, sending invoices, shell commands or changes to a live environment. Never claim to have performed a fix.
            End with what to expect after using {{(english ? "Check again" : "Verifica di nuovo")}} in the dialog.
            Return one JSON object only: {"summary":"...","steps":["...","..."],"verification":"..."}.
            Use short plain text sentences, no headings, numbering, URLs, markup or code.
            """, Temperature: 0.1, MaxCompletionTokens: 1100);
        try
        {
            var result = await ai.GenerateAsync(request, AiModelTier.Economy, $"health-guidance-{name}-{(english ? "en" : "it")}", ct);
            if (!result.ProviderConfigured) return new HealthGuidance("notConfigured");
            if (HealthGuidance.Parse(result.Content) is { } guidance) return guidance;
            logger.LogWarning("Invalid AI guidance for {Check}", name);
        }
        catch (AiBudgetExceededException)
        {
            return new HealthGuidance("budgetExceeded");
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning("AI guidance unavailable for {Check} ({ErrorType})", name, ex.GetType().Name);
        }
        return new HealthGuidance("unavailable");
    }
}

public sealed record HealthGuidance(string Outcome, string? Summary = null, string[]? Steps = null, string? Verification = null)
{
    private sealed record Answer(string? Summary, string[]? Steps, string? Verification);

    public static HealthGuidance? Parse(string? content)
    {
        if (string.IsNullOrWhiteSpace(content) || content.Length > 12000) return null;
        var json = AiAnswerText.JsonObjectsLastFirst(content).FirstOrDefault();
        if (json is null) return null;
        try
        {
            var answer = JsonSerializer.Deserialize<Answer>(json, JsonSerializerOptions.Web);
            if (answer?.Steps is not { Length: >= 2 and <= 5 }
                || !Safe(answer.Summary) || !Safe(answer.Verification) || !answer.Steps.All(Safe)) return null;
            return new("generated", answer.Summary, answer.Steps, answer.Verification);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool Safe(string? value) =>
        !string.IsNullOrWhiteSpace(value) && value.Length <= 550 && !value.Any(char.IsControl)
        && value.IndexOfAny(['<', '>', '`']) < 0 && !value.Contains("://", StringComparison.Ordinal)
        && !value.Contains("www.", StringComparison.OrdinalIgnoreCase);
}
