using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;

namespace DiscordBot.Worker;

// Assign only this launcher's child. Closing the handle also terminates helper descendants on host loss.
internal static class MediaJob
{
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern SafeFileHandle CreateJobObjectW(nint _attributes, nint _name);
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool SetInformationJobObject(SafeFileHandle _job, int _kind, byte[] _limits, int _size);
    [DllImport("kernel32.dll", SetLastError = true, ExactSpelling = true)]
    private static extern bool AssignProcessToJobObject(SafeFileHandle _job, SafeProcessHandle _process);

    internal static SafeFileHandle? Own(Process _process)
    {
        if (!OperatingSystem.IsWindows() || _process.HasExited) { return null; }
        var job = CreateJobObjectW(0, 0);
        // JOBOBJECT_EXTENDED_LIMIT_INFORMATION, BasicLimitInformation.LimitFlags
        var limits = new byte[Environment.Is64BitProcess ? 144 : 112];
        BitConverter.TryWriteBytes(limits.AsSpan(16), 0x2000);
        if (job.IsInvalid || !SetInformationJobObject(job, 9, limits, limits.Length) || !AssignProcessToJobObject(job, _process.SafeHandle))
        {
            int error = Marshal.GetLastWin32Error();
            job.Dispose();
            if (_process.HasExited) { return null; }
            throw new Win32Exception(error);
        }
        return job;
    }
}
