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

        if (OperatingSystem.IsMacOS())
        {
            return new MacKeychainStore();
        }

        if (OperatingSystem.IsLinux())
        {
            var executable = FindSecretTool();
            return new LinuxSecretToolStore(runner, executable);
        }

        throw new PlatformNotSupportedException("This host has no OS secret store.");
    }

    private static string? FindSecretTool()
    {
        if (File.Exists("/.flatpak-info"))
        {
            return null;
        }

        string[] candidates = ["/usr/bin/secret-tool", "/bin/secret-tool"];
        for (var i = 0; i < candidates.Length; i++)
        {
            if (File.Exists(candidates[i]))
            {
                return candidates[i];
            }
        }

        return null;
    }
}
