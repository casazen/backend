using System.Text.RegularExpressions;
using Xunit;

namespace Casazen.Tests.Unit.Architecture;

/// <summary>
/// The code of the CRM and of the marketing says why, never which planning item it came from, and points to no runbook path: the runbooks
/// live outside the repository and a path in the code goes stale the day they move.
/// </summary>
public class CrmCommentCodesArchitectureTests
{
    private static readonly Regex CrmFile = new(
        "(Crm|Marketing|Campaign|Suppression|Unsubscribe|Welcome|GuestMatching|GuestMergeCandidate|GuestContact|GuestSegment)[A-Za-z.]*\\.cs$",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly Regex PlanningCode = new(
        @"\b(E[0-9]{2}/F[0-9]{2}|NF-[0-9]+|CRM-[0-9]+|PO-[0-9]+|AC-NF[0-9]+|ADR-[0-9]+|Q1-[0-9]+|DEB-[0-9]+)|docs/runbooks/",
        RegexOptions.CultureInvariant);

    [Fact]
    public void CrmAndMarketingSources_CarryNoPlanningCodeAndNoRunbookPath()
    {
        var root = FindRepositoryRoot();
        var files = new[] { "Casazen.Core", "Casazen.Infrastructure", "Casazen.Web" }
            .SelectMany(project => Directory.EnumerateFiles(Path.Combine(root, project), "*.cs", SearchOption.AllDirectories))
            .Select(path => (Path: path, Relative: Path.GetRelativePath(root, path).Replace(Path.DirectorySeparatorChar, '/')))
            .Where(file => !IsExcluded(file.Relative) && CrmFile.IsMatch(Path.GetFileName(file.Path)))
            .ToList();

        Assert.Contains(files, f => f.Relative.EndsWith("/CrmController.cs", StringComparison.Ordinal));
        Assert.Contains(files, f => f.Relative.EndsWith("/CampaignService.cs", StringComparison.Ordinal));
        Assert.Contains(files, f => f.Relative.EndsWith("/PublicMarketingController.cs", StringComparison.Ordinal));

        var offending = files
            .SelectMany(file => File.ReadLines(file.Path).Select((line, index) => (file.Relative, Line: index + 1, Text: line)))
            .Where(line => PlanningCode.IsMatch(line.Text))
            .Select(line => $"{line.Relative}:{line.Line}: {line.Text.Trim()}")
            .ToList();

        Assert.True(offending.Count == 0, "Say why instead of naming the planning item or the runbook path:\n" + string.Join("\n", offending));
    }

    private static bool IsExcluded(string relativePath) =>
        relativePath.Contains("/bin/", StringComparison.Ordinal)
        || relativePath.Contains("/obj/", StringComparison.Ordinal)
        || relativePath.Contains("/Migrations/", StringComparison.Ordinal);

    private static string FindRepositoryRoot()
    {
        var directory = new DirectoryInfo(AppContext.BaseDirectory);
        while (directory is not null && !File.Exists(Path.Combine(directory.FullName, "Casazen.sln")))
            directory = directory.Parent;

        return directory?.FullName ?? throw new InvalidOperationException("Casazen.sln not found above the test output folder.");
    }
}
