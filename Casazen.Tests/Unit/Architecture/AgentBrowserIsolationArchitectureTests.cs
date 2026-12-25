using System.Xml.Linq;
using Casazen.Core.Agents.Entities;
using Casazen.Infrastructure.Agents.Services;
using Casazen.Web.Agents.Controllers;
using Xunit;

namespace Casazen.Tests.Unit.Architecture;

// The pages of other people's sites open in a service of its own: the application must never hold a browser, nor the service anything of the application.
public class AgentBrowserIsolationArchitectureTests
{
    private const string BrowserHost = "Casazen.BrowserHost";

    private static readonly string Root = FindRoot();

    [Fact]
    public void Service_KnowsNothingOfTheApplication()
    {
        var project = XDocument.Load(Path.Combine(Root, BrowserHost, $"{BrowserHost}.csproj"));

        Assert.Empty(project.Descendants("ProjectReference"));
        Assert.Empty(project.Descendants("PackageReference"));
        Assert.Equal(
            ["ExternalUrlPolicy.cs", "PortalBrowserProtocol.cs"],
            project.Descendants("Compile").Select(source => source.Attribute("Link")!.Value).Order(StringComparer.Ordinal));
    }

    [Fact]
    public void Application_NeverLoadsTheService()
    {
        var users = Directory.GetFiles(Root, "*.csproj", SearchOption.AllDirectories)
            .Where(path => XDocument.Load(path).Descendants("ProjectReference").Any(reference => reference.Attribute("Include")!.Value.Contains(BrowserHost, StringComparison.Ordinal)))
            .Select(Path.GetFileNameWithoutExtension);
        var assemblies = new[] { typeof(PortalConnection).Assembly, typeof(AgentRunEngine).Assembly, typeof(AgentPortalsController).Assembly };

        Assert.Equal(["Casazen.Tests"], users);
        Assert.All(assemblies, assembly => Assert.DoesNotContain(assembly.GetReferencedAssemblies(), name =>
            name.Name == BrowserHost || name.Name!.Contains("Playwright", StringComparison.OrdinalIgnoreCase) || name.Name.Contains("Puppeteer", StringComparison.OrdinalIgnoreCase)));
    }

    private static string FindRoot()
    {
        var folder = new DirectoryInfo(AppContext.BaseDirectory);
        while (folder is not null && !File.Exists(Path.Combine(folder.FullName, "Casazen.sln")))
            folder = folder.Parent;
        return folder?.FullName ?? throw new DirectoryNotFoundException("Casazen.sln");
    }
}
