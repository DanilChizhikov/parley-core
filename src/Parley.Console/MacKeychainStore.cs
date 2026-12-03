using System.Runtime.InteropServices;
using System.Text;
using Parley.Core;

namespace Parley.ConsoleHost;

internal sealed class MacKeychainStore : ISecretStore
{
    private const string Security = "/System/Library/Frameworks/Security.framework/Security";
    private const string CoreFoundation = "/System/Library/Frameworks/CoreFoundation.framework/CoreFoundation";
    private const int NotFound = -25300;
    private const int Duplicate = -25299;

    private static readonly uint ServiceLength = (uint)Encoding.UTF8.GetByteCount(OsSecretStore.Service);

    public ValueTask<string?> GetAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var accountLength = AccountLength(key);
        var status = FindPassword(IntPtr.Zero, ServiceLength, OsSecretStore.Service, accountLength, key, out var length,
            out var data, IntPtr.Zero);
        if (status == NotFound)
        {
            return ValueTask.FromResult<string?>(null);
        }

        EnsureSuccess(status);
        try
        {
            var value = length == 0 ? string.Empty : Marshal.PtrToStringUTF8(data, checked((int)length));
            return ValueTask.FromResult<string?>(value);
        }
        finally
        {
            if (data != IntPtr.Zero)
            {
                SecKeychainItemFreeContent(IntPtr.Zero, data);
            }
        }
    }

    public ValueTask SetAsync(string key, string value, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var accountLength = AccountLength(key);
        var bytes = Encoding.UTF8.GetBytes(value);
        try
        {
            var length = (uint)bytes.Length;
            var status = SecKeychainAddGenericPassword(IntPtr.Zero, ServiceLength, OsSecretStore.Service, accountLength,
                key, length, bytes, IntPtr.Zero);
            if (status == Duplicate)
            {
                var existing = FindExisting(key, accountLength, out var item);
                EnsureSuccess(existing);
                try
                {
                    status = SecKeychainItemModifyAttributesAndData(item, IntPtr.Zero, length, bytes);
                }
                finally
                {
                    CFRelease(item);
                }
            }

            EnsureSuccess(status);
            return ValueTask.CompletedTask;
        }
        finally
        {
            Array.Clear(bytes);
        }
    }

    public ValueTask DeleteAsync(string key, CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        var accountLength = AccountLength(key);
        var status = FindExisting(key, accountLength, out var item);
        if (status == NotFound)
        {
            return ValueTask.CompletedTask;
        }

        EnsureSuccess(status);
        try
        {
            var removed = SecKeychainItemDelete(item);
            if (removed != NotFound)
            {
                EnsureSuccess(removed);
            }

            return ValueTask.CompletedTask;
        }
        finally
        {
            CFRelease(item);
        }
    }

    private static int FindExisting(string key, uint accountLength, out IntPtr item) =>
        FindItem(IntPtr.Zero, ServiceLength, OsSecretStore.Service, accountLength, key, IntPtr.Zero, IntPtr.Zero, out item);

    private static uint AccountLength(string key)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(key);
        return (uint)Encoding.UTF8.GetByteCount(key);
    }

    private static void EnsureSuccess(int status)
    {
        if (status != 0)
        {
            throw new InvalidOperationException($"The macOS Keychain operation failed with OSStatus {status}.");
        }
    }

    [DllImport(Security, EntryPoint = "SecKeychainFindGenericPassword")]
    private static extern int FindPassword(IntPtr keychain, uint serviceLength, [MarshalAs(UnmanagedType.LPUTF8Str)] string service,
        uint accountLength, [MarshalAs(UnmanagedType.LPUTF8Str)] string account, out uint length, out IntPtr data, IntPtr item);

    [DllImport(Security, EntryPoint = "SecKeychainFindGenericPassword")]
    private static extern int FindItem(IntPtr keychain, uint serviceLength, [MarshalAs(UnmanagedType.LPUTF8Str)] string service,
        uint accountLength, [MarshalAs(UnmanagedType.LPUTF8Str)] string account, IntPtr length, IntPtr data, out IntPtr item);

    [DllImport(Security)]
    private static extern int SecKeychainAddGenericPassword(IntPtr keychain, uint serviceLength,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string service, uint accountLength,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string account, uint length, byte[] data, IntPtr item);

    [DllImport(Security)]
    private static extern int SecKeychainItemModifyAttributesAndData(IntPtr item, IntPtr attributes, uint length, byte[] data);

    [DllImport(Security)]
    private static extern int SecKeychainItemFreeContent(IntPtr attributes, IntPtr data);

    [DllImport(Security)]
    private static extern int SecKeychainItemDelete(IntPtr item);

    [DllImport(CoreFoundation)]
    private static extern void CFRelease(IntPtr item);
}
