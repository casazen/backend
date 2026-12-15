using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Casazen.Core.Entities.Enums;
using Casazen.Core.Features;
using Casazen.Core.Services;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.Configuration;
using Moq;
using Xunit;

namespace Casazen.Tests.Integration;

public sealed class HealthGuidanceFactory : AiProviderMockFactory
{
    protected override void ConfigureWebHost(IWebHostBuilder builder)
    {
        base.ConfigureWebHost(builder);
        builder.ConfigureAppConfiguration((_, config) => config.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [$"Features:{FeatureFlags.StaffConsole}"] = "true",
            ["Email:ApiKey"] = "",
        }));
    }
}

public class HealthGuidanceIntegrationTests(HealthGuidanceFactory enabled, CasazenWebApplicationFactory disabled)
    : IClassFixture<HealthGuidanceFactory>, IClassFixture<CasazenWebApplicationFactory>
{
    private const string Path = "/api/admin/health/email/guidance";

    [Fact]
    public async Task Guidance_FlagOff_IsHiddenFromAdmins()
    {
        using var admin = disabled.CreateAuthenticatedClient("auth0|platform-admin", "Admin");
        Assert.Equal(HttpStatusCode.NotFound, (await admin.PostAsync(Path, null)).StatusCode);
    }

    [Fact]
    public async Task Guidance_WithoutPlatformAdmin_RejectsRequestBeforeCallingProvider()
    {
        using var anonymous = enabled.CreateClient();
        using var owner = enabled.CreateAuthenticatedClient("auth0|workspace-owner", "PropertyOwner");
        enabled.AiProviderMock.Invocations.Clear();

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.PostAsync(Path, null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await owner.PostAsync(Path, null)).StatusCode);
        Assert.Empty(enabled.AiProviderMock.Invocations);
    }

    [Fact]
    public async Task Guidance_DegradedEmail_ReturnsEnglishAdviceWithoutForwardingClientInput()
    {
        using var admin = enabled.CreateAuthenticatedClient("auth0|platform-admin", "Admin");
        admin.DefaultRequestHeaders.AcceptLanguage.ParseAdd("en");
        admin.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue(TestAuthHandler.SchemeName, "private-test-token");
        var advice = new
        {
            summary = "Email delivery needs attention.",
            steps = new[] { "Review the email provider configuration.", "Check the verified sender domain." },
            verification = "Run the email check again and confirm it is healthy.",
        };
        enabled.AiProviderMock.Invocations.Clear();
        enabled.AiProviderMock.Setup(p => p.GenerateAsync(It.IsAny<AiRequest>(), It.IsAny<AiModelTier>(),
                It.IsAny<string>(), It.IsAny<CancellationToken>()))
            .ReturnsAsync(new AiGenerationResult(JsonSerializer.Serialize(advice), 30, 20, AiModelTier.Economy, false));

        using var response = await admin.PostAsync(Path + "?prompt=untrusted-client-text", null);

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var result = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("generated", result.GetProperty("outcome").GetString());
        Assert.Equal(advice.summary, result.GetProperty("summary").GetString());
        Assert.Equal(advice.steps, result.GetProperty("steps").Deserialize<string[]>());
        Assert.Equal(advice.verification, result.GetProperty("verification").GetString());
        var prompt = Assert.IsType<AiRequest>(Assert.Single(enabled.AiProviderMock.Invocations).Arguments[0]).ToTextPrompt();
        Assert.Contains("English", prompt);
        Assert.Contains("email", prompt, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("private-test-token", prompt);
        Assert.DoesNotContain("untrusted-client-text", prompt);
    }
}
