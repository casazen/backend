using System.Globalization;
using System.Runtime.InteropServices;

namespace Casazen.ScriptHost;

// Everything here works without privileges on a plain container. Any step that fails, or a probe that is not refused, stops the process before
// the script is even parsed.
internal static class ProcessSandbox
{
    public const string Name = "linux-seccomp";

    private const int NobodyId = 65534;
    private const int PermissionDenied = 1;

    private const int LimitCpu = 0;
    private const int LimitFileSize = 1;
    private const int LimitData = 2;
    private const int LimitCore = 4;
    private const int LimitOpenFiles = 7;

    private const int GetDescriptorFlags = 1;
    private const int CloseOnExecute = 1;

    private const int SetDumpable = 4;
    private const int SetNoNewPrivileges = 38;

    private const long OpenAtCall = 257;
    private const long SocketCall = 41;
    private const long ExecuteCall = 59;
    private const long KillCall = 62;
    private const long SeccompCall = 317;

    public static void Enter(ScriptJob job)
    {
        if (!OperatingSystem.IsLinux() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
            throw new PlatformNotSupportedException();

        CloseInheritedFiles();
        PreferForMemoryKill();
        LimitResources(job);
        DropIdentity();
        Require(prctl(SetDumpable, 0, 0, 0, 0));
        Require(prctl(SetNoNewPrivileges, 1, 0, 0, 0));
        InstallFilter();
        VerifyRefused(syscall(OpenAtCall, -100, "/proc/self/status", 0, 0));
        VerifyRefused(syscall(SocketCall, 2, 1, 0));
        VerifyRefused(syscall(ExecuteCall, "/bin/true", 0, 0));
        VerifyRefused(syscall(KillCall, Environment.ProcessId, 0, 0));
    }

    // A file or a connection the application left open to its children stays usable without opening anything. The runtime marks all of its own as
    // closed on execute: what is not marked came through the start of this process.
    private static void CloseInheritedFiles()
    {
        foreach (var descriptor in Directory.GetFileSystemEntries("/proc/self/fd").Select(path => int.Parse(Path.GetFileName(path), CultureInfo.InvariantCulture)))
        {
            if (descriptor > 2 && fcntl(descriptor, GetDescriptorFlags) is >= 0 and var flags && (flags & CloseOnExecute) == 0)
                Require(close(descriptor));
        }
    }

    // When the container runs out of memory the kernel should pick this process, not the application. Only a preference: isolation does not depend on it.
    private static void PreferForMemoryKill()
    {
        try
        {
            File.WriteAllText("/proc/self/oom_score_adj", "1000");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void LimitResources(ScriptJob job)
    {
        SetLimit(LimitCpu, (ulong)(job.TimeoutMs / 1000 + 10));
        SetLimit(LimitFileSize, 0);
        SetLimit(LimitData, (ulong)(job.MemoryMb + 256) * 1024 * 1024);
        SetLimit(LimitCore, 0);
        SetLimit(LimitOpenFiles, 256);
    }

    private static void SetLimit(int resource, ulong value)
    {
        var limit = new ResourceLimit { Soft = value, Hard = value };
        Require(setrlimit(resource, ref limit));
    }

    private static void DropIdentity()
    {
        if (geteuid() != 0)
            return;
        Require(setgroups(0, 0));
        Require(setresgid(NobodyId, NobodyId, NobodyId));
        Require(setresuid(NobodyId, NobodyId, NobodyId));
    }

    private static void InstallFilter()
    {
        var instructions = SyscallFilter.Build((uint)Environment.ProcessId);
        var size = Marshal.SizeOf<SyscallFilter.Instruction>();
        var memory = Marshal.AllocHGlobal(size * instructions.Length);
        try
        {
            for (var index = 0; index < instructions.Length; index++)
                Marshal.StructureToPtr(instructions[index], memory + index * size, false);
            var program = new FilterProgram { Length = (ushort)instructions.Length, Instructions = memory };
            // Mode 1 installs a filter, flag 1 extends it to the threads the runtime has already started.
            if (syscall(SeccompCall, 1, 1, ref program) != 0)
                throw new InvalidOperationException();
        }
        finally
        {
            Marshal.FreeHGlobal(memory);
        }
    }

    private static void VerifyRefused(long result)
    {
        if (result != -1 || Marshal.GetLastPInvokeError() != PermissionDenied)
            throw new InvalidOperationException();
    }

    private static void Require(int result)
    {
        if (result != 0)
            throw new InvalidOperationException();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ResourceLimit
    {
        public ulong Soft;
        public ulong Hard;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FilterProgram
    {
        public ushort Length;
        public nint Instructions;
    }

#pragma warning disable IDE1006 // Names of the C library.
    [DllImport("libc", SetLastError = true)]
    private static extern int fcntl(int descriptor, int command);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int descriptor);

    [DllImport("libc", SetLastError = true)]
    private static extern int prctl(int option, nuint argument2, nuint argument3, nuint argument4, nuint argument5);

    [DllImport("libc", SetLastError = true)]
    private static extern int setrlimit(int resource, ref ResourceLimit limit);

    [DllImport("libc")]
    private static extern uint geteuid();

    [DllImport("libc", SetLastError = true)]
    private static extern int setgroups(nuint count, nint groups);

    [DllImport("libc", SetLastError = true)]
    private static extern int setresgid(int real, int effective, int saved);

    [DllImport("libc", SetLastError = true)]
    private static extern int setresuid(int real, int effective, int saved);

    [DllImport("libc", SetLastError = true)]
    private static extern long syscall(long number, long argument1, [MarshalAs(UnmanagedType.LPStr)] string path, long argument3, long argument4);

    [DllImport("libc", SetLastError = true)]
    private static extern long syscall(long number, [MarshalAs(UnmanagedType.LPStr)] string path, nint argument2, nint argument3);

    [DllImport("libc", SetLastError = true)]
    private static extern long syscall(long number, long argument1, long argument2, long argument3);

    [DllImport("libc", SetLastError = true)]
    private static extern long syscall(long number, long operation, long flags, ref FilterProgram program);
#pragma warning restore IDE1006
}
