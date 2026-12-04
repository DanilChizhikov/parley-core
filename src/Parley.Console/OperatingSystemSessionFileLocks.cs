using System.ComponentModel;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Parley.Core;

namespace Parley.ConsoleHost;

internal sealed class OperatingSystemSessionFileLocks : ISessionFileLocks
{
    private const int WindowsSharingViolation = unchecked((int)0x80070020);
    private const int ReadWrite = 0x0002;
    private const int MacCloseOnExec = 0x1000000;
    private const int LinuxCloseOnExec = 0x80000;
    private const int NoSuchFile = 2;
    private const int ExclusiveNonblocking = 2 | 4;

    public IDisposable? TryAcquire(string path) => TryAcquireFile(path);

    internal SafeFileHandle? TryAcquireFile(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                return File.OpenHandle(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            }
            catch (IOException error) when (error.HResult == WindowsSharingViolation)
            {
                return null;
            }
        }

        if (OperatingSystem.IsMacOS())
        {
            return TryAcquireUnix(path, MacCloseOnExec, 35);
        }

        if (OperatingSystem.IsLinux())
        {
            return TryAcquireUnix(path, LinuxCloseOnExec, 11);
        }

        throw new PlatformNotSupportedException("Session locking requires Windows, macOS or Linux.");
    }

    private static SafeFileHandle? TryAcquireUnix(string path, int flags, int wouldBlock)
    {
        var openFlags = flags | ReadWrite;
        var descriptor = Open(path, openFlags);
        if (descriptor < 0 && Marshal.GetLastPInvokeError() == NoSuchFile)
        {
            CreateFile(path);
            descriptor = Open(path, openFlags);
        }

        if (descriptor < 0)
        {
            throw LockError(path);
        }

        var handle = new SafeFileHandle(descriptor, true);
        if (Flock(handle, ExclusiveNonblocking) == 0)
        {
            return handle;
        }

        var error = Marshal.GetLastPInvokeError();
        handle.Dispose();
        if (error == wouldBlock)
        {
            return null;
        }

        throw LockError(path, error);
    }

    private static void CreateFile(string path)
    {
        try
        {
            using var file = File.OpenHandle(path, FileMode.CreateNew, FileAccess.Write, FileShare.ReadWrite);
        }
        catch (IOException) when (File.Exists(path))
        {
        }
    }

    private static IOException LockError(string path, int? error = null)
    {
        var cause = new Win32Exception(error ?? Marshal.GetLastPInvokeError());
        return new IOException($"Could not lock '{path}'.", cause);
    }

    [DllImport("libc", EntryPoint = "open", SetLastError = true)]
    private static extern int Open([MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "flock", SetLastError = true)]
    private static extern int Flock(SafeFileHandle descriptor, int operation);
}
