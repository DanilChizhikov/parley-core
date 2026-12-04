using Microsoft.Win32.SafeHandles;
using System.Runtime.InteropServices;
using Parley.Core.Skills;

namespace Parley.ConsoleHost;

internal sealed class ConsoleSkillFiles : ISkillFiles
{
    private const int DirectoryType = 0x4000;
    private const int RegularFileType = 0x8000;
    private const int TypeMask = 0xF000;
    private const int UnknownEntry = 0;
    private const int DirectoryEntryType = 4;
    private const int SymbolicLinkEntry = 10;
    private static readonly string[] MacSystemAliases = ["/tmp", "/var", "/etc"];
    private static readonly WindowsConsoleSkillFiles WindowsFiles = new();

    public IReadOnlyList<string> ListDirectories(string root)
    {
        if (OperatingSystem.IsWindows())
        {
            return WindowsFiles.ListDirectories(root);
        }

        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux() && !Directory.Exists(root))
        {
            throw new DirectoryNotFoundException(root);
        }

        using var handle = OpenDirectory(root);
        var descriptor = (int)handle.DangerousGetHandle();
        var directory = OpenDirectoryStream(descriptor);
        if (directory == IntPtr.Zero)
        {
            throw OpenError(root);
        }

        handle.SetHandleAsInvalid();
        try
        {
            var paths = new List<string>();
            int result;
            while ((result = ReadDirectory(directory, out var entry)) == 0)
            {
                if (entry.Type is not (UnknownEntry or DirectoryEntryType or SymbolicLinkEntry))
                {
                    continue;
                }

                var name = entry.NameLength < 0
                    ? Marshal.PtrToStringUTF8(entry.Name)!
                    : Marshal.PtrToStringUTF8(entry.Name, entry.NameLength)!;
                if (name is not ("." or ".."))
                {
                    var path = Path.Combine(root, name);
                    paths.Add(path);
                }
            }

            if (result != -1)
            {
                throw new IOException($"Cannot list skill directory: {root} (errno {result}).");
            }

            return paths;
        }
        finally
        {
            CloseDirectoryStream(directory);
        }
    }

    public ValueTask<Stream> OpenReadAsync(string file, CancellationToken cancellationToken)
    {
        if (OperatingSystem.IsWindows())
        {
            return WindowsFiles.OpenReadAsync(file, cancellationToken);
        }

        cancellationToken.ThrowIfCancellationRequested();
        var parent = Path.GetDirectoryName(file)!;
        using var directory = OpenDirectory(parent);
        var descriptor = (int)directory.DangerousGetHandle();
        var name = Path.GetFileName(file);
        var flags = Flags(directory: false);
        var handle = OpenChecked(descriptor, name, flags);
        try
        {
            EnsureType(handle, RegularFileType);
            cancellationToken.ThrowIfCancellationRequested();
            Stream stream = new FileStream(handle, FileAccess.Read);
            return ValueTask.FromResult(stream);
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static SafeFileHandle OpenDirectory(string path)
    {
        var flags = Flags(directory: true);
        var currentDirectory = OperatingSystem.IsMacOS() ? -2 : -100;
        var fullPath = ExpandSystemAliases(path);
        var parts = fullPath.Split('/', StringSplitOptions.RemoveEmptyEntries);
        var handle = OpenChecked(currentDirectory, "/", flags);
        try
        {
            for (var i = 0; i < parts.Length; i++)
            {
                var descriptor = (int)handle.DangerousGetHandle();
                var next = OpenChecked(descriptor, parts[i], flags);
                handle.Dispose();
                handle = next;
            }

            EnsureType(handle, DirectoryType);
            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static string ExpandSystemAliases(string path)
    {
        var fullPath = Path.GetFullPath(path);
        if (OperatingSystem.IsMacOS())
        {
            for (var i = 0; i < MacSystemAliases.Length; i++)
            {
                var alias = MacSystemAliases[i];
                if (fullPath == alias || fullPath.StartsWith(alias + "/", StringComparison.Ordinal))
                {
                    return "/private" + fullPath;
                }
            }
        }

        return fullPath;
    }

    private static int Flags(bool directory)
    {
        if (OperatingSystem.IsMacOS())
        {
            const int noFollowNonBlockingCloseOnExec = 0x100 | 0x4 | 0x1000000;
            return noFollowNonBlockingCloseOnExec | (directory ? 0x100000 : 0);
        }

        if (OperatingSystem.IsLinux())
        {
            const int nonBlockingCloseOnExec = 0x800 | 0x80000;
            return RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.X64 or Architecture.X86 => nonBlockingCloseOnExec | 0x20000 | (directory ? 0x10000 : 0),
                Architecture.Arm64 or Architecture.Arm => nonBlockingCloseOnExec | 0x8000 | (directory ? 0x4000 : 0),
                _ => throw new IOException("Safe skill file access is unavailable on this Linux architecture.")
            };
        }

        throw new IOException("Safe skill file access is unavailable on this platform.");
    }

    private static SafeFileHandle OpenChecked(int directory, string path, int flags)
    {
        var descriptor = OpenAt(directory, path, flags);
        if (descriptor < 0)
        {
            throw OpenError(path);
        }

        return new SafeFileHandle(descriptor, ownsHandle: true);
    }

    private static void EnsureType(SafeFileHandle handle, int type)
    {
        if (FileStatus(handle, out var status) != 0)
        {
            throw OpenError("skill file");
        }

        if ((status.Mode & TypeMask) != type)
        {
            throw new IOException("Skill entries must be directories or regular files of the expected type.");
        }
    }

    private static IOException OpenError(string path)
    {
        const int noSuchFile = 2;
        var errno = Marshal.GetLastPInvokeError();
        return errno == noSuchFile
            ? new FileNotFoundException("Skill path does not exist.", path)
            : new IOException($"Cannot open skill path: {path} (errno {errno}).");
    }

    [DllImport("libc", EntryPoint = "openat", SetLastError = true)]
    private static extern int OpenAt(int directory, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, int flags);

    [DllImport("libc", EntryPoint = "fdopendir", SetLastError = true)]
    private static extern IntPtr OpenDirectoryStream(int descriptor);

    [DllImport("libc", EntryPoint = "closedir")]
    private static extern int CloseDirectoryStream(IntPtr directory);

    [DllImport("System.Native", EntryPoint = "SystemNative_ReadDir")]
    private static extern int ReadDirectory(IntPtr directory, out DirectoryEntry entry);

    [DllImport("System.Native", EntryPoint = "SystemNative_FStat", SetLastError = true)]
    private static extern int FileStatus(SafeFileHandle handle, out NativeFileStatus status);

    [StructLayout(LayoutKind.Sequential)]
    private struct DirectoryEntry
    {
        public IntPtr Name;
        public int NameLength;
        public int Type;
    }

    [StructLayout(LayoutKind.Explicit, Size = 128)]
    private struct NativeFileStatus
    {
        [FieldOffset(4)]
        public int Mode;
    }
}
