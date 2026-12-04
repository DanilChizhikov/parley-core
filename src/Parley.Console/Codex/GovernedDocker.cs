using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using Parley.Core;

namespace Parley.ConsoleHost;

internal sealed class GovernedDocker
{
    internal const string SocketVariable = "PARLEY_CODEX_DOCKER_SOCKET";
    private const string RuntimeLabel = "io.parley.codex.runtime";
    private static readonly string[] ExecutablePaths =
    [
        "/usr/bin/docker", "/opt/homebrew/bin/docker", "/usr/local/bin/docker"
    ];

    private readonly string _userHome;
    private readonly string _executable;
    private string? _socket;
    private readonly string _identity;

    public GovernedDocker(string userHome)
    {
        if (!OperatingSystem.IsLinux() && !OperatingSystem.IsMacOS())
        {
            throw new AgentBackendException("codex_container_platform_unsupported", "Governed Codex requires a local Linux container engine on Linux or macOS.");
        }

        _userHome = userHome;
        _executable = Array.Find(ExecutablePaths, File.Exists) ??
            throw new AgentBackendException("codex_docker_unavailable", "The local Docker CLI is required for governed Codex.");
        var uid = UserId();
        if (uid == 0)
        {
            throw new AgentBackendException("codex_container_root_unsupported", "Run governed Codex from a non-root host account.");
        }

        _identity = FormattableString.Invariant($"{uid}:{GroupId()}");
    }

    public async Task ConnectAsync(CancellationToken token)
    {
        var selected = Environment.GetEnvironmentVariable(SocketVariable);
        if (selected is not null && (!Path.IsPathFullyQualified(selected) || selected.Contains('\n')))
        {
            throw new AgentBackendException("codex_docker_socket_invalid", "The governed Docker socket must be an absolute local path.");
        }

        string[] args = ["context", "inspect", "--format", "{{.Endpoints.docker.Host}}"];
        var endpoint = selected is null ? await ExecuteAsync(args, token) : "unix://" + selected;
        if (!endpoint.StartsWith("unix:///", StringComparison.Ordinal) || endpoint.Contains('\n'))
        {
            throw new AgentBackendException("codex_docker_remote_unsupported", "Select a local Unix Docker context for governed Codex.");
        }

        _socket = endpoint;
    }

    public async Task<string> BuildAsync(string workspace, CancellationToken token)
    {
        var receipt = Path.Combine(workspace, "image.id");
        var assets = Path.Combine(AppContext.BaseDirectory, "Codex", "GovernedRuntime");
        var configuration = Path.Combine(workspace, "docker");
        Directory.CreateDirectory(configuration);
        var configurationFile = Path.Combine(configuration, "config.json");
        string[] pluginDirectories =
        [
            "/opt/homebrew/lib/docker/cli-plugins", "/Applications/Docker.app/Contents/Resources/cli-plugins",
            Path.Combine(_userHome, ".docker", "cli-plugins")
        ];
        var configurationJson = JsonSerializer.Serialize(new { cliPluginsExtraDirs = pluginDirectories });
        await File.WriteAllTextAsync(configurationFile, configurationJson, token);
        string[] args = ["--config", configuration, "build", "--tag", "parley-codex-runtime:0.169.1", "--iidfile", receipt, assets];
        await ExecuteAsync(args, token);
        var result = await File.ReadAllTextAsync(receipt, token);
        var image = result.Trim();
        if (!image.StartsWith("sha256:", StringComparison.Ordinal) || !IsId(image[7..]))
        {
            throw Unavailable();
        }

        return image;
    }

    public async Task<string> CreateAsync(GovernedContainerSpec spec, CancellationToken token)
    {
        var uid = UserId();
        var gid = GroupId();
        var home = FormattableString.Invariant($"{spec.Home}:rw,noexec,nosuid,nodev,size=268435456,mode=0700,uid={uid},gid={gid}");
        var project = $"{spec.Directory}:ro,noexec,nosuid,nodev,size=65536,mode=0555";
        var rollouts = $"type=bind,src={spec.Rollouts},dst={spec.Rollouts},bind-recursive=disabled";
        string[] args =
        [
            "create", "--name", spec.Name, "--label", RuntimeLabel + "=" + spec.Name, "--interactive",
            "--network", "none", "--read-only", "--user", _identity, "--cap-drop", "ALL",
            "--security-opt", "no-new-privileges", "--ipc", "none", "--log-driver", "none",
            "--cgroupns", "private", "--pids-limit", "128", "--memory", "1g", "--cpus", "2",
            "--ulimit", "core=0", "--tmpfs", home, "--tmpfs", "/tmp:rw,noexec,nosuid,nodev,size=67108864",
            "--tmpfs", project, "--mount", rollouts, "--workdir", spec.Directory,
            "--env", "CODEX_HOME=" + spec.Home, spec.Image
        ];
        token.ThrowIfCancellationRequested();
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var result = await ExecuteAsync(args, deadline.Token);
        return IsId(result) ? result : throw Unavailable();
    }

    public IRunningProcess Attach(string id)
    {
        string[] args = ["start", "--attach", "--interactive", id];
        return Start(args);
    }

    public IRunningProcess LaunchAppServer(string id)
    {
        string[] args = ["exec", "--interactive", id, "/opt/parley/codex", "app-server", "--stdio", "--strict-config"];
        return Start(args);
    }

    public async Task ReapAsync(string name, string? id)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = deadline.Token;
        if (id is null)
        {
            id = await FindAsync(name, token);
        }

        if (id is null)
        {
            return;
        }

        string[] args = ["container", "rm", "--force", id];
        try
        {
            await ExecuteAsync(args, token);
        }
        catch (AgentBackendException)
        {
            string[] inspect = ["container", "ls", "--all", "--no-trunc", "--quiet", "--filter", "id=" + id];
            var remaining = await ExecuteAsync(inspect, token);
            if (remaining.Length != 0)
            {
                throw;
            }
        }
    }

    private async Task<string?> FindAsync(string name, CancellationToken token)
    {
        string[] args =
        [
            "container", "ls", "--all", "--no-trunc", "--filter", "name=^/" + name + "$",
            "--format", "{{.ID}}|{{.Label \"" + RuntimeLabel + "\"}}"
        ];
        var result = await ExecuteAsync(args, token);
        if (result.Length == 0)
        {
            return null;
        }

        var parts = result.Split('|');
        if (parts.Length != 2 || !IsId(parts[0]) || parts[1] != name)
        {
            throw new AgentBackendException("codex_container_identity_invalid", "The Docker runtime identity could not be verified.");
        }

        return parts[0];
    }

    private async Task<string> ExecuteAsync(string[] args, CancellationToken token)
    {
        token.ThrowIfCancellationRequested();
        await using var process = Start(args);
        using var reader = new StreamReader(process.StandardOutput);
        var stderr = process.StandardError.CopyToAsync(Stream.Null, token);
        try
        {
            var output = await reader.ReadToEndAsync(token);
            var exitCode = await process.WaitForExitAsync(token);
            return exitCode == 0 ? output.Trim() : throw Unavailable();
        }
        finally
        {
            await stderr.ConfigureAwait(ConfigureAwaitOptions.SuppressThrowing);
        }
    }

    private IRunningProcess Start(string[] args)
    {
        var info = new ProcessStartInfo(_executable)
        {
            UseShellExecute = false,
            WorkingDirectory = AppContext.BaseDirectory,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        info.Environment.Clear();
        info.Environment["HOME"] = _userHome;
        info.Environment["PATH"] = "/usr/bin:/bin:/usr/local/bin:/opt/homebrew/bin";
        info.Environment["DOCKER_BUILDKIT"] = "1";
        if (_socket is not null)
        {
            info.ArgumentList.Add("--host");
            info.ArgumentList.Add(_socket);
        }

        for (var i = 0; i < args.Length; i++)
        {
            info.ArgumentList.Add(args[i]);
        }

        var process = Process.Start(info) ?? throw Unavailable();
        return new ConsoleRunningProcess(process);
    }

    private static bool IsId(string value) =>
        value.Length == 64 && Regex.IsMatch(value, "^[0-9a-f]{64}$", RegexOptions.CultureInvariant);

    private static AgentBackendException Unavailable() =>
        new("codex_docker_unavailable", "The local Docker engine could not prepare or remove the governed Codex container.");

    [DllImport("libc", EntryPoint = "geteuid")]
    private static extern uint UserId();

    [DllImport("libc", EntryPoint = "getegid")]
    private static extern uint GroupId();
}

internal sealed record GovernedContainerSpec(string Name, string Image, string Home, string Rollouts, string Directory);
