using System.Text.Json;
using System.Xml.Linq;
using Xunit;

namespace Casazen.Tests.Unit.Architecture;

// The interpreter of the scripts lives in a process of its own: the application must never be able to load it.
public class AgentScriptIsolationArchitectureTests
{
    private const string ScriptHost = "Casazen.ScriptHost";

    private static readonly string Root = FindRoot();

    [Fact]
    public void Interpreter_IsReferencedOnlyByTheIsolatedProgram()
    {
        var projects = Directory.GetFiles(Root, "*.csproj", SearchOption.AllDirectories).Where(path => Packages(path).ContainsKey("Jint")).ToList();

        Assert.Equal([$"{ScriptHost}.csproj"], projects.Select(Path.GetFileName));
    }

    [Fact]
    public void Interpreter_IsNotAmongTheAssembliesOfTheApplication()
    {
        Assert.False(File.Exists(Path.Combine(AppContext.BaseDirectory, "Jint.dll")));
        Assert.False(File.Exists(Path.Combine(AppContext.BaseDirectory, $"{ScriptHost}.dll")));
        Assert.True(File.Exists(Path.Combine(AppContext.BaseDirectory, "agent-scripts", "Jint.dll")));
    }

    [Fact]
    public void IsolatedProgram_KnowsNothingOfTheApplication()
    {
        var project = Path.Combine(Root, ScriptHost, $"{ScriptHost}.csproj");

        Assert.Empty(XDocument.Load(project).Descendants("ProjectReference"));
        Assert.Equal(["Acornima", "Jint"], Packages(project).Keys.Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Parser_OfTheAnalysisIsTheOneOfTheInterpreter() => Assert.Equal(
        Packages(Path.Combine(Root, ScriptHost, $"{ScriptHost}.csproj"))["Acornima"],
        Packages(Path.Combine(Root, "Casazen.Infrastructure", "Casazen.Infrastructure.csproj"))["Acornima"]);

    // A dependency added to the program without adding its file to the copied ones would stop every script at start.
    [Fact]
    public void IsolatedProgram_IsCopiedWithAllItsAssemblies()
    {
        var folder = Path.Combine(AppContext.BaseDirectory, "agent-scripts");
        using var dependencies = JsonDocument.Parse(File.ReadAllText(Path.Combine(folder, $"{ScriptHost}.deps.json")));
        var assemblies = dependencies.RootElement.GetProperty("targets").EnumerateObject()
            .SelectMany(target => target.Value.EnumerateObject())
            .Where(library => library.Value.TryGetProperty("runtime", out _))
            .SelectMany(library => library.Value.GetProperty("runtime").EnumerateObject())
            .Select(file => Path.GetFileName(file.Name)).ToList();

        Assert.NotEmpty(assemblies);
        Assert.All(assemblies, assembly => Assert.True(File.Exists(Path.Combine(folder, assembly)), assembly));
    }

    private static Dictionary<string, string> Packages(string project) => XDocument.Load(project).Descendants("PackageReference")
        .ToDictionary(package => package.Attribute("Include")!.Value, package => package.Attribute("Version")!.Value, StringComparer.Ordinal);

    private static string FindRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Casazen.sln")))
            folder = folder.Parent;
        return folder?.FullName ?? throw new DirectoryNotFoundException("Casazen.sln");
    }
}
