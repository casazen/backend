using System.Reflection;
using System.Text.Json;
using Casazen.Core.Agents;
using Casazen.Core.Agents.Options;
using Casazen.Core.Features;
using Microsoft.Extensions.Configuration;
using Xunit;

namespace Casazen.Tests.Unit.Platform.Configuration;

public class AgentConfigurationExamplesTests
{
    private static readonly string[] Examples = ["railway.test.variables.example.json", "railway.prod.variables.example.json"];

    public static TheoryData<string, object> Sections => new()
    {
        { AgentEngineOptions.SectionName, new AgentEngineOptions() },
        { AgentBuilderOptions.SectionName, new AgentBuilderOptions() },
        { AgentMemoryOptions.SectionName, new AgentMemoryOptions() },
        { AutomationSuggestionOptions.SectionName, new AutomationSuggestionOptions() },
        { AgentScriptOptions.SectionName, new AgentScriptOptions() },
        { PortalOptions.SectionName, new PortalOptions() },
        { AgentImprovementOptions.SectionName, new AgentImprovementOptions() },
        { AgentMcpOptions.SectionName, new AgentMcpOptions() },
        { AgentObservabilityOptions.SectionName, new AgentObservabilityOptions() },
        { AgentEvaluationOptions.SectionName, new AgentEvaluationOptions() },
    };

    public static TheoryData<string> Variables =>
    [
        "AgentPortals__SecretKey", "AgentPortals__PreviousSecretKey", "AgentPortals__AllowUnverified", "AgentPortals__Browser__Url", "AgentPortals__Browser__Key",
        "AgentPortals__Mailbox__Domain", "AgentPortals__Mailbox__WebhookSecret", "AgentPortals__Mailbox__ApiKey", "AgentPortals__Sms__AuthToken", "AgentPortals__Sms__WebhookUrl",
        "AgentMcp__ResourceUrl", "AgentObservability__TraceUrlTemplate", "AgentEvaluations__Enabled", "AgentEvaluations__RunOnStart",
        "OTEL_SDK_DISABLED", "OTEL_EXPORTER_OTLP_ENDPOINT", "OTEL_EXPORTER_OTLP_HEADERS", "OTEL_RESOURCE_ATTRIBUTES",
    ];

    [Theory]
    [MemberData(nameof(Sections))]
    public void AppSettings_ShowEveryOptionOfTheAgents_WithTheValueOfTheCode(string section, object defaults)
    {
        var file = PathOf("Casazen.Web", "appsettings.json");
        var read = Activator.CreateInstance(defaults.GetType())!;
        new ConfigurationBuilder().AddJsonFile(file, optional: false).Build().GetSection(section).Bind(read);
        using var shown = JsonDocument.Parse(File.ReadAllText(file));

        AssertShown(section, section.Split(':').Aggregate(shown.RootElement, (part, name) => part.GetProperty(name)), defaults, read);
    }

    [Theory]
    [MemberData(nameof(Variables))]
    public void Examples_NameTheVariableAndGiveNoValue(string variable)
    {
        foreach (var file in Examples)
        {
            using var example = JsonDocument.Parse(File.ReadAllText(PathOf("secrets", file)));
            Assert.Contains(example.RootElement.GetProperty(variable).GetString(), new[] { "", "false" });
        }
    }

    [Fact]
    public void Examples_DeclareEveryFlagOfTheAgents_OffInProduction()
    {
        var flags = typeof(FeatureFlags).GetFields(BindingFlags.Public | BindingFlags.Static)
            .Where(field => field is { IsLiteral: true, FieldType: var type } && type == typeof(string))
            .Select(field => (string)field.GetRawConstantValue()!)
            .Where(AgentFeatures.IsAgentFlag)
            .ToList();
        var settings = new ConfigurationBuilder().AddJsonFile(PathOf("Casazen.Web", "appsettings.json"), optional: false).Build();

        Assert.True(flags.Count >= 11, "The flags of the agents were not found.");
        Assert.All(flags, flag => Assert.False(settings.GetValue<bool?>($"Features:{flag}") ?? throw new InvalidOperationException($"Features:{flag} is missing from appsettings.json")));
        // The test environment turns on what is released; production waits for the owner.
        foreach (var (file, allowed) in new (string, string[])[] { (Examples[0], ["true", "false"]), (Examples[1], ["false"]) })
        {
            using var example = JsonDocument.Parse(File.ReadAllText(PathOf("secrets", file)));
            Assert.All(flags, flag => Assert.Contains(example.RootElement.GetProperty($"Features__{flag}").GetString(), allowed));
        }
    }

    private static void AssertShown(string path, JsonElement shown, object defaults, object read) =>
        Assert.All(defaults.GetType().GetProperties(BindingFlags.Public | BindingFlags.Instance).Where(property => property.CanWrite), property =>
        {
            var name = $"{path}:{property.Name}";
            Assert.True(shown.TryGetProperty(property.Name, out var value), $"{name} is missing from appsettings.json");
            var (expected, actual) = (property.GetValue(defaults), property.GetValue(read));
            if (property.PropertyType is { IsClass: true } type && type.Namespace == typeof(AgentEngineOptions).Namespace)
                AssertShown(name, value, expected!, actual!);
            else
                Assert.Equal(EmptyAsNothing(expected), EmptyAsNothing(actual));
        });

    private static object? EmptyAsNothing(object? value) => value is "" ? null : value;

    private static string PathOf(params string[] parts)
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Casazen.sln")))
            directory = directory.Parent;
        return Path.Combine([directory?.FullName ?? throw new InvalidOperationException("Casazen.sln not found above the test output folder."), .. parts]);
    }
}
