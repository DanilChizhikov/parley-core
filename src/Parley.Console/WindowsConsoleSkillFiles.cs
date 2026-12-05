using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using Parley.Core.Skills;

namespace Parley.ConsoleHost;

internal sealed class WindowsConsoleSkillFiles : ISkillFiles
{
    private const uint ReadAttributes = 0x80;
    private const uint TraverseDirectory = 0x20;
    private const uint ListDirectory = 1;
    private const uint GenericRead = 0x80000000;
    private const uint Synchronize = 0x100000;
    private const uint ShareReadWrite = 3;
    private const uint OpenExisting = 3;
    private const uint BackupSemantics = 0x02000000;
    private const uint OpenReparsePoint = 0x00200000;
    private const uint OpenNonDirectoryFile = 0x40;
    private const uint SynchronousIoNonAlert = 0x20;
    private const uint ObjectCaseInsensitive = 0x40;
    private const uint ObjectDoNotReparse = 0x1000;
    private const int DiskFile = 1;
    private const int DirectoryAttribute = 0x10;
    private const int DeviceAttribute = 0x40;
    private const int ReparseAttribute = 0x400;
    private const int AttributeTagInfo = 9;
    private const int FullDirectoryInfo = 14;
    private const int FileNotFound = 2;
    private const int PathNotFound = 3;
    private const int NoMoreFiles = 18;
    private const int DirectoryBufferSize = 64 * 1024;
    private const int DirectoryEntryAttributesOffset = 56;
    private const int DirectoryEntryNameLengthOffset = 60;
    private const int DirectoryEntryNameOffset = 68;
    private const string ExtendedPathPrefix = @"\\?\";
    private const string ExtendedUncPrefix = @"\\?\UNC\";

    public IReadOnlyList<string> ListDirectories(string root)
    {
        using var directory = OpenPath(root, directory: true);
        var paths = new List<string>();
        var buffer = Marshal.AllocHGlobal(DirectoryBufferSize);
        try
        {
            while (GetFileInformation(directory, FullDirectoryInfo, buffer, DirectoryBufferSize))
            {
                ReadDirectoryEntries(buffer, root, paths);
            }

            var error = Marshal.GetLastPInvokeError();
            if (error is not (NoMoreFiles or FileNotFound))
            {
                throw OpenError(root, error);
            }

            return paths;
        }
        finally
        {
            Marshal.FreeHGlobal(buffer);
        }
    }

    public ValueTask<Stream> OpenReadAsync(string file, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var handle = OpenPath(file, directory: false);
        try
        {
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

    private static SafeFileHandle OpenPath(string path, bool directory)
    {
        var fullPath = Path.GetFullPath(path);
        var root = Path.GetPathRoot(fullPath)!;
        var nativeRoot = GetNativeRoot(root);
        var relativePath = fullPath[root.Length..];
        var parts = relativePath.Split('\\', StringSplitOptions.RemoveEmptyEntries);
        if (!directory && (parts.Length == 0 || Path.EndsInDirectorySeparator(fullPath)))
        {
            throw new IOException($"Skill path must name a file: {path}.");
        }

        var ancestors = new List<SafeFileHandle>(parts.Length);
        var handle = OpenRoot(nativeRoot, list: parts.Length == 0);
        try
        {
            for (var i = 0; i < parts.Length; i++)
            {
                var entry = i < parts.Length - 1 ? EntryKind.Ancestor : directory ? EntryKind.Directory : EntryKind.File;
                var next = OpenChild(handle, parts[i], entry);
                ancestors.Add(handle);
                handle = next;
            }

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
        finally
        {
            for (var i = ancestors.Count - 1; i >= 0; i--)
            {
                ancestors[i].Dispose();
            }
        }
    }

    private static string GetNativeRoot(string root)
    {
        var drive = root.StartsWith(ExtendedPathPrefix, StringComparison.Ordinal) ? root[ExtendedPathPrefix.Length..] : root;
        if (drive.Length == 3 && char.IsAsciiLetter(drive[0]) && drive[1] == ':' && drive[2] == '\\')
        {
            return ExtendedPathPrefix + drive;
        }

        var share = root.StartsWith(ExtendedUncPrefix, StringComparison.OrdinalIgnoreCase)
            ? root[ExtendedUncPrefix.Length..]
            : root.StartsWith(@"\\", StringComparison.Ordinal) ? root[2..] : string.Empty;
        share = share.TrimEnd('\\');
        var names = share.Split('\\');
        if (names.Length != 2 || !IsPathComponent(names[0]) || !IsPathComponent(names[1]) ||
            names[1].Equals("PIPE", StringComparison.OrdinalIgnoreCase) ||
            names[1].Equals("MAILSLOT", StringComparison.OrdinalIgnoreCase) ||
            names[1].Equals("IPC$", StringComparison.OrdinalIgnoreCase))
        {
            throw new IOException($"Skill path must use a filesystem volume or share: {root}.");
        }

        return ExtendedUncPrefix + share + '\\';
    }

    private static bool IsPathComponent(string name)
    {
        return name.Length > 0 && name[^1] is not ('.' or ' ') &&
            name.AsSpan().IndexOfAny("\\/:?*\0") < 0;
    }

    private static SafeFileHandle OpenRoot(string root, bool list)
    {
        var access = ReadAttributes | TraverseDirectory | (list ? ListDirectory : 0);
        var flags = BackupSemantics | OpenReparsePoint;
        var handle = CreateFile(root, access, ShareReadWrite, IntPtr.Zero, OpenExisting, flags, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            var error = Marshal.GetLastPInvokeError();
            handle.Dispose();
            throw OpenError(root, error);
        }

        return CheckEntry(handle, root, directory: true);
    }

    private static SafeFileHandle OpenChild(SafeFileHandle parent, string name, EntryKind entry)
    {
        if (!IsPathComponent(name) || name.Length > ushort.MaxValue / sizeof(char))
        {
            throw new IOException($"Invalid skill path component: {name}.");
        }

        var nativeNameSize = Marshal.SizeOf<UnicodeString>();
        var nativeName = Marshal.AllocHGlobal(nativeNameSize);
        try
        {
            var characters = GCHandle.Alloc(name, GCHandleType.Pinned);
            try
            {
                var nameSize = (ushort)(name.Length * sizeof(char));
                var unicodeName = new UnicodeString
                {
                    Length = nameSize,
                    MaximumLength = nameSize,
                    Buffer = characters.AddrOfPinnedObject()
                };
                Marshal.StructureToPtr(unicodeName, nativeName, fDeleteOld: false);
                var relative = new RelativeEntry(name, nativeName, entry);
                return OpenRelative(parent, relative);
            }
            finally
            {
                characters.Free();
            }
        }
        finally
        {
            Marshal.FreeHGlobal(nativeName);
        }
    }

    private static SafeFileHandle OpenRelative(SafeFileHandle parent, RelativeEntry entry)
    {
        var attributesSize = Marshal.SizeOf<ObjectAttributes>();
        var attributes = new ObjectAttributes
        {
            Length = attributesSize,
            RootDirectory = parent.DangerousGetHandle(),
            ObjectName = entry.NativeName,
            Attributes = ObjectCaseInsensitive | ObjectDoNotReparse
        };
        var directory = entry.Kind != EntryKind.File;
        var access = entry.Kind switch
        {
            EntryKind.Ancestor => ReadAttributes | TraverseDirectory | Synchronize,
            EntryKind.Directory => ReadAttributes | TraverseDirectory | ListDirectory | Synchronize,
            _ => GenericRead | Synchronize
        };
        var options = OpenReparsePoint | SynchronousIoNonAlert | (directory ? 0 : OpenNonDirectoryFile);
        var status = NtOpenFile(out var handle, access, ref attributes, out _, ShareReadWrite, options);
        GC.KeepAlive(parent);
        if (status < 0)
        {
            handle.Dispose();
            var error = RtlNtStatusToDosError(status);
            throw OpenError(entry.Name, error);
        }

        return CheckEntry(handle, entry.Name, directory);
    }

    private static SafeFileHandle CheckEntry(SafeFileHandle handle, string path, bool directory)
    {
        try
        {
            var infoSize = Marshal.SizeOf<FileAttributeTagInfo>();
            if (!GetFileAttributes(handle, AttributeTagInfo, out var info, infoSize))
            {
                var error = Marshal.GetLastPInvokeError();
                throw OpenError(path, error);
            }

            var isDirectory = (info.Attributes & DirectoryAttribute) != 0;
            if (GetFileType(handle) != DiskFile || isDirectory != directory ||
                (info.Attributes & (DeviceAttribute | ReparseAttribute)) != 0)
            {
                throw new IOException($"Skill path must be a directory or regular file of the expected type: {path}.");
            }

            return handle;
        }
        catch
        {
            handle.Dispose();
            throw;
        }
    }

    private static void ReadDirectoryEntries(IntPtr buffer, string root, List<string> paths)
    {
        var offset = 0;
        int nextOffset;
        do
        {
            var entry = IntPtr.Add(buffer, offset);
            nextOffset = Marshal.ReadInt32(entry);
            var remaining = DirectoryBufferSize - offset;
            var entrySize = nextOffset == 0 ? remaining : nextOffset;
            if (entrySize < DirectoryEntryNameOffset || entrySize > remaining ||
                (nextOffset != 0 && ((nextOffset & 7) != 0 || remaining - entrySize < DirectoryEntryNameOffset)))
            {
                throw new IOException($"Invalid skill directory data: {root}.");
            }

            var attributes = Marshal.ReadInt32(entry, DirectoryEntryAttributesOffset);
            if ((attributes & (DirectoryAttribute | ReparseAttribute)) != 0)
            {
                var nameBytes = Marshal.ReadInt32(entry, DirectoryEntryNameLengthOffset);
                if (nameBytes <= 0 || (nameBytes & 1) != 0 || nameBytes > entrySize - DirectoryEntryNameOffset)
                {
                    throw new IOException($"Invalid skill directory entry: {root}.");
                }

                var nameLength = nameBytes / sizeof(char);
                var namePointer = IntPtr.Add(entry, DirectoryEntryNameOffset);
                var name = Marshal.PtrToStringUni(namePointer, nameLength)!;
                if (IsPathComponent(name))
                {
                    var path = Path.Combine(root, name);
                    paths.Add(path);
                }
            }

            offset += nextOffset;
        }
        while (nextOffset != 0);
    }

    private static IOException OpenError(string path, int error)
    {
        return error switch
        {
            FileNotFound => new FileNotFoundException("Skill path does not exist.", path),
            PathNotFound => new DirectoryNotFoundException(path),
            _ => new IOException($"Cannot access skill path: {path} (Win32 error {error}).")
        };
    }

    [DllImport("kernel32.dll", EntryPoint = "CreateFileW", ExactSpelling = true, CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFile(string path, uint access, uint share, IntPtr security, uint creation, uint flags, IntPtr template);

    [DllImport("kernel32.dll", ExactSpelling = true)]
    private static extern int GetFileType(SafeFileHandle file);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileAttributes(SafeFileHandle file, int infoClass, out FileAttributeTagInfo info, int size);

    [DllImport("kernel32.dll", EntryPoint = "GetFileInformationByHandleEx", ExactSpelling = true, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetFileInformation(SafeFileHandle file, int infoClass, IntPtr buffer, int size);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int NtOpenFile(out SafeFileHandle file, uint access, ref ObjectAttributes attributes,
        out IoStatusBlock ioStatus, uint share, uint options);

    [DllImport("ntdll.dll", ExactSpelling = true)]
    private static extern int RtlNtStatusToDosError(int status);

    private enum EntryKind : byte
    {
        None = 0,
        Ancestor = 1,
        Directory = 2,
        File = 3,
    }

    private readonly record struct RelativeEntry(string Name, IntPtr NativeName, EntryKind Kind);

    [StructLayout(LayoutKind.Sequential)]
    private struct UnicodeString
    {
        public ushort Length;
        public ushort MaximumLength;
        public IntPtr Buffer;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ObjectAttributes
    {
        public int Length;
        public IntPtr RootDirectory;
        public IntPtr ObjectName;
        public uint Attributes;
        public IntPtr SecurityDescriptor;
        public IntPtr SecurityQualityOfService;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IoStatusBlock
    {
        public IntPtr Status;
        public UIntPtr Information;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileAttributeTagInfo
    {
        public int Attributes;
        public uint ReparseTag;
    }
}
