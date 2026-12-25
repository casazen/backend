using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.RegularExpressions;

namespace Casazen.BrowserHost;

/// <summary>The processes of this machine, as the system tells them. Whoever is asked to go away cannot refuse.</summary>
internal static class ProcessTree
{
    private const int KillSignal = 9;

    private static readonly TimeSpan Pause = TimeSpan.FromMilliseconds(50);

    /// <summary>
    /// Ends everything born from <paramref name="ancestor"/>, also in another group or session. An orphan is still among them only if the ancestor collects the orphans.
    /// </summary>
    public static Task EndDescendantsAsync(int ancestor) => EndAsync(
        living =>
        {
            var born = WithDescendants(living, [ancestor]);
            born.Remove(ancestor);
            return born;
        },
        TimeSpan.MaxValue);

    /// <summary>Ends the processes whose command matches, with what was born from them. False when something is still there after <paramref name="limit"/>.</summary>
    public static Task<bool> EndAsync(Regex command, TimeSpan limit) => EndAsync(
        living =>
        {
            var found = WithDescendants(living, living.Keys.Where(id => command.IsMatch(CommandOf(id))));
            found.Remove(Environment.ProcessId);
            return found;
        },
        limit);

    private static async Task<bool> EndAsync(Func<Dictionary<int, int>, HashSet<int>> find, TimeSpan limit)
    {
        var watch = Stopwatch.StartNew();
        // One look can miss a process whose parent ends in that instant: only two in a row that find nothing count.
        for (var empty = 0; empty < 2; await Task.Delay(Pause))
        {
            var found = find(Living());
            empty = found.Count == 0 ? empty + 1 : 0;
            if (found.Count > 0 && watch.Elapsed > limit)
                return false;
            End(found);
        }

        return true;
    }

    private static void End(IEnumerable<int> processes)
    {
        foreach (var id in processes)
            _ = kill(id, KillSignal);
    }

    private static HashSet<int> WithDescendants(Dictionary<int, int> living, IEnumerable<int> ancestors)
    {
        var children = living.ToLookup(process => process.Value, process => process.Key);
        var found = new HashSet<int>();
        var queue = new Queue<int>(ancestors);
        while (queue.TryDequeue(out var id))
        {
            if (!found.Add(id))
                continue;
            foreach (var child in children[id])
                queue.Enqueue(child);
        }

        return found;
    }

    /// <summary>Each process with its parent. Those already over, that only wait for somebody to take note, do not count.</summary>
    private static Dictionary<int, int> Living()
    {
        var living = new Dictionary<int, int>();
        foreach (var folder in Directory.EnumerateDirectories("/proc"))
        {
            if (!int.TryParse(Path.GetFileName(folder), NumberStyles.None, CultureInfo.InvariantCulture, out var id))
                continue;

            // «id (name) state parent …», and the name can hold anything.
            var status = TextOf($"{folder}/stat");
            if (status[(status.LastIndexOf(')') + 1)..].Split(' ', StringSplitOptions.RemoveEmptyEntries) is [not ("Z" or "X"), var parent, ..])
                living[id] = int.Parse(parent, CultureInfo.InvariantCulture);
        }

        return living;
    }

    private static string CommandOf(int id) => TextOf($"/proc/{id}/cmdline");

    private static string TextOf(string file)
    {
        try
        {
            return File.ReadAllText(file);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // It ended while it was being looked at.
            return string.Empty;
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int kill(int process, int signal);
}
