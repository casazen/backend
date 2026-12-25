using System.Reflection;

namespace Casazen.ScriptHost;

internal static class RuntimeWarmUp
{
    // The sandbox forbids opening any file, including the assemblies the runtime would otherwise load on first use.
    public static void LoadEverything()
    {
        var pending = new Queue<Assembly>([typeof(RuntimeWarmUp).Assembly]);
        var seen = new HashSet<string>(StringComparer.Ordinal);
        while (pending.TryDequeue(out var assembly))
        {
            foreach (var reference in assembly.GetReferencedAssemblies())
            {
                if (!seen.Add(reference.FullName))
                    continue;
                try
                {
                    pending.Enqueue(Assembly.Load(reference));
                }
                catch (FileNotFoundException)
                {
                    // Facades name platform assemblies that this operating system does not ship.
                }
            }
        }
    }
}
