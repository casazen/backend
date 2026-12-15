namespace Casazen.Tests;

internal static class WebSourceFolders
{
    internal static string[] ForRole(string root, string role)
    {
        var folders = Directory.EnumerateDirectories(Path.Combine(root, "Casazen.Web"))
            .Select(area => Path.Combine(area, role))
            .Where(Directory.Exists)
            .ToArray();

        // A missing directory must fail the architecture checks instead of scanning zero files.
        if (folders.Length == 0)
            throw new DirectoryNotFoundException($"No Casazen.Web area contains {role}.");

        return folders;
    }
}
