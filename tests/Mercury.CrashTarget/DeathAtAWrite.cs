using System.Runtime.InteropServices;

namespace Canyala.Mercury.CrashTarget;

/// <summary>
/// Lets this process die at its first write to one part of a file it has mapped: that part is made read-only. The
/// death comes inside the writing instruction, so nothing of the program runs after it, and the writes before it stay
/// in the file, as after a kill.
/// </summary>
internal static unsafe class DeathAtAWrite
{
    /// <summary>The part is one page of the operating system, <see cref="Environment.SystemPageSize"/> long.</summary>
    public static void To(byte* part)
    {
        if (OperatingSystem.IsWindows())
        {
            _ = SetErrorMode(NoCrashDialog);
            if (!VirtualProtect(part, (nuint)Environment.SystemPageSize, WindowsReadOnly, out _))
                throw new InvalidOperationException($"VirtualProtect: error {Marshal.GetLastPInvokeError()}");
            return;
        }

        // The signal of such a write ends the process at once, by _exit: no crash report is made of it.
        var libc = NativeLibrary.Load(OperatingSystem.IsMacOS() ? "libSystem.dylib" : "libc.so.6");
        var exit = NativeLibrary.GetExport(libc, "_exit");
        _ = Signal(SegmentationFault, exit);
        _ = Signal(OperatingSystem.IsMacOS() ? MacBusError : LinuxBusError, exit);
        if (Protect(part, (nuint)Environment.SystemPageSize, UnixReadOnly) != 0)
            throw new InvalidOperationException($"mprotect: errno {Marshal.GetLastPInvokeError()}");
    }

    private const int UnixReadOnly = 1, SegmentationFault = 11, LinuxBusError = 7, MacBusError = 10;
    private const uint WindowsReadOnly = 2, NoCrashDialog = 1 | 2;

    [DllImport("libc", EntryPoint = "mprotect", SetLastError = true)]
    private static extern int Protect(void* address, nuint length, int protection);

    [DllImport("libc", EntryPoint = "signal")]
    private static extern nint Signal(int signal, nint handler);

    [DllImport("kernel32", SetLastError = true)]
    private static extern bool VirtualProtect(void* address, nuint length, uint protection, out uint before);

    [DllImport("kernel32")]
    private static extern uint SetErrorMode(uint mode);
}
