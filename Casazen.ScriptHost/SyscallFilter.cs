using System.Runtime.InteropServices;

namespace Casazen.ScriptHost;

// A seccomp program that allows only what a running .NET runtime needs once everything is loaded: memory, threads, clocks and the pipes it
// already has. Opening files, sockets, other processes and every system call added in future kernels fail with EPERM.
internal static class SyscallFilter
{
    private const uint AuditArchX64 = 0xC000003E;
    private const uint X32Bit = 0x40000000;

    private const uint Allow = 0x7FFF0000;
    private const uint DenyPermission = 0x00050000 | 1;
    private const uint DenyNotImplemented = 0x00050000 | 38;
    private const uint KillProcess = 0x80000000;

    private const ushort LoadWord = 0x20;
    private const ushort JumpIfEqual = 0x15;
    private const ushort JumpIfAtLeast = 0x35;
    private const ushort JumpIfAnyBit = 0x45;
    private const ushort Return = 0x06;

    private const uint NumberOffset = 0;
    private const uint ArchitectureOffset = 4;
    private const uint FirstArgumentOffset = 16;
    private const uint ThirdArgumentOffset = 32;

    private const uint CloneThread = 0x00010000;
    private const uint SetThreadName = 15;
    private const uint SetMappingName = 0x53564D41;

    private static readonly uint[] AllowedCalls =
    [
        0,   // read
        1,   // write
        3,   // close
        5,   // fstat
        7,   // poll
        8,   // lseek
        9,   // mmap
        10,  // mprotect
        11,  // munmap
        12,  // brk
        13,  // rt_sigaction
        14,  // rt_sigprocmask
        15,  // rt_sigreturn
        17,  // pread64
        19,  // readv
        20,  // writev
        24,  // sched_yield
        25,  // mremap
        28,  // madvise
        35,  // nanosleep
        39,  // getpid
        60,  // exit
        63,  // uname
        96,  // gettimeofday
        97,  // getrlimit
        98,  // getrusage
        99,  // sysinfo
        100, // times
        131, // sigaltstack
        186, // gettid
        202, // futex
        203, // sched_setaffinity
        204, // sched_getaffinity
        218, // set_tid_address
        219, // restart_syscall
        228, // clock_gettime
        229, // clock_getres
        230, // clock_nanosleep
        231, // exit_group
        237, // mbind
        239, // get_mempolicy
        271, // ppoll
        273, // set_robust_list
        293, // pipe2: every runtime thread owns one
        309, // getcpu
        318, // getrandom
        324, // membarrier
        334, // rseq
    ];

    public static Instruction[] Build(uint processId)
    {
        var program = new List<Instruction>
        {
            new(LoadWord, 0, 0, ArchitectureOffset),
            new(JumpIfEqual, 1, 0, AuditArchX64),
            new(Return, 0, 0, KillProcess),
            new(LoadWord, 0, 0, NumberOffset),
            new(JumpIfAtLeast, 0, 1, X32Bit),
            new(Return, 0, 0, KillProcess),
        };
        foreach (var call in AllowedCalls)
        {
            program.Add(new(JumpIfEqual, 0, 1, call));
            program.Add(new(Return, 0, 0, Allow));
        }

        // clone3 hides its flags behind a pointer the filter cannot read: the C library then falls back to clone, which shows them.
        program.Add(new(JumpIfEqual, 0, 1, 435));
        program.Add(new(Return, 0, 0, DenyNotImplemented));
        AllowWhen(program, 56, FirstArgumentOffset, new(JumpIfAnyBit, 0, 1, CloneThread));
        AllowWhen(program, 157, FirstArgumentOffset, new(JumpIfEqual, 0, 1, SetThreadName));
        AllowWhen(program, 157, FirstArgumentOffset, new(JumpIfEqual, 0, 1, SetMappingName));
        AllowWhen(program, 234, FirstArgumentOffset, new(JumpIfEqual, 0, 1, processId));
        // prlimit64 may read the limits, never set them.
        AllowWhen(program, 302, ThirdArgumentOffset, new(JumpIfEqual, 0, 1, 0));
        program.Add(new(Return, 0, 0, DenyPermission));
        return [.. program];
    }

    private static void AllowWhen(List<Instruction> program, uint call, uint argumentOffset, Instruction test)
    {
        program.Add(new(JumpIfEqual, 0, 4, call));
        program.Add(new(LoadWord, 0, 0, argumentOffset));
        program.Add(test);
        program.Add(new(Return, 0, 0, Allow));
        program.Add(new(LoadWord, 0, 0, NumberOffset));
    }

    [StructLayout(LayoutKind.Sequential)]
    public readonly record struct Instruction(ushort Code, byte JumpTrue, byte JumpFalse, uint Value);
}
