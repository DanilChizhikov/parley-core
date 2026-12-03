using Parley.Core;

namespace Parley.ConsoleHost;

internal static class OsSecretStore
{
    internal const string Service = "DTech.Parley";

    internal static ISecretStore Create(IProcessRunner runner)
    {
        if (OperatingSystem.IsWindows())
        {
            return new WindowsCredentialStore();
        }

        if (OperatingSystem.IsMacOS() || OperatingSystem.IsLinux())
        {
            return new KeychainCommandStore(runner, OperatingSystem.IsMacOS());
        }

        throw new PlatformNotSupportedException("This host has no OS secret store.");
    }
}
