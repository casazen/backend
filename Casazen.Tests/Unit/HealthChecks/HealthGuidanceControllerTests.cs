using Casazen.Core.Entities.Enums;
using Casazen.Core.Exceptions;
using Casazen.Core.Services;
using Casazen.Web.Controllers;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Diagnostics.HealthChecks;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Casazen.Tests.Unit.HealthChecks;

public class HealthGuidanceControllerTests
{
    private readonly Mock<IAiProvider> _ai = new();

    private HealthGuidanceController Create(HealthStatus status = HealthStatus.Degraded)
    {
        var service = new Mock<HealthCheckService>();
        var report = new HealthReport(new Dictionary<string, HealthReportEntry>
        {
            ["email"] = new(status, "Email__ApiKey missing. Private details.", TimeSpan.Zero, null, null),
        }, TimeSpan.Zero);
        service.Setup(s => s.CheckHealthAsync(It.IsAny<Func<HealthCheckRegistration, bool>>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(report);
        return new(service.Object, _ai.Object, NullLogger<HealthGuidanceController>.Instance);
    }

    [Fact]
    public async Task Explain_NoActiveAlert_RequiresNoPaidCall()
    {
        var controller = Create(HealthStatus.Healthy);
        var resolved = await controller.Explain("email", default);
        var unknown = await controller.Explain("missing", default);
        Assert.Equal("resolved", resolved.Value?.Outcome);
        Assert.IsType<NotFoundResult>(unknown.Result);
        _ai.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData("stub", "notConfigured")]
    [InlineData("invalid", "unavailable")]
    [InlineData("network", "unavailable")]
    [InlineData("budget", "budgetExceeded")]
    public async Task Explain_NoUsableAnswer_DoesNotInventInstructions(string mode, string expected)
    {
        _ai.Setup(a => a.GenerateAsync(It.IsAny<AiRequest>(), It.IsAny<AiModelTier>(), It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .Returns(() => mode switch
            {
                "network" => throw new HttpRequestException("private"),
                "budget" => throw new AiBudgetExceededException(),
                _ => Task.FromResult(new AiGenerationResult("private", 3, 5, AiModelTier.Economy, false, mode != "stub")),
            });
        var result = await Create().Explain("email", default);
        Assert.Equal(new HealthGuidance(expected), result.Value);
    }

    [Theory]
    [InlineData("unstructured")]
    [InlineData("""{"summary":"Check","steps":["only one"],"verification":"Ok"}""")]
    [InlineData("""{"summary":"Check","steps":["first",null],"verification":"Ok"}""")]
    [InlineData("""{"summary":"Check","steps":["first","second"],"verification":"https://example.test"}""")]
    [InlineData("""{"summary":"<img>","steps":["first","second"],"verification":"Check"}""")]
    public void Parse_InvalidOutput_IsDiscarded(string content)
    {
        Assert.Null(HealthGuidance.Parse(content));
    }

    [Fact]
    public void Parse_ValidResult_KeepsOnlyGuidance()
    {
        var result = HealthGuidance.Parse("""
            <think>private</think>
            {"summary":"Check the sender","steps":["Check the account","Verify the domain"],"verification":"Refresh"}
            """);
        Assert.Equal("generated", result?.Outcome);
        Assert.Equal("Check the sender", result?.Summary);
        Assert.Equal(2, result?.Steps?.Length);
    }
}
