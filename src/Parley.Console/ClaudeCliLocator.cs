namespace Parley.ConsoleHost;

internal static class ClaudeCliLocator
{
    internal static string? Find(string? explicitPath)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            var fullPath = Path.GetFullPath(explicitPath);
            return File.Exists(fullPath) ? fullPath : null;
        }

        var home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var fileName = OperatingSystem.IsWindows() ? "claude.exe" : "claude";
        var path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
        var directories = path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        for (var i = 0; i < directories.Length; i++)
        {
            var directory = directories[i].Trim('"');
            if (Path.IsPathFullyQualified(directory))
            {
                var candidate = Path.Combine(directory, fileName);
                if (File.Exists(candidate))
                {
                    return candidate;
                }
            }
        }

        var candidates = CommonInstallations(home, fileName);
        for (var i = 0; i < candidates.Length; i++)
        {
            if (File.Exists(candidates[i]))
            {
                return candidates[i];
            }
        }

        return null;
    }

    private static string[] CommonInstallations(string home, string fileName)
    {
        var local = Path.Combine(home, ".local", "bin", fileName);
        var claude = Path.Combine(home, ".claude", "local", fileName);
        if (OperatingSystem.IsWindows())
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            return [local, claude, Path.Combine(appData, "Programs", "claude", fileName),
                Path.Combine(appData, "AnthropicClaude", fileName)];
        }

        return [local, claude, "/opt/homebrew/bin/claude", "/usr/local/bin/claude", "/usr/bin/claude",
            Path.Combine(home, ".npm-global", "bin", fileName), Path.Combine(home, ".yarn", "bin", fileName),
            Path.Combine(home, "node_modules", ".bin", fileName)];
    }
}
