using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core.Codex
{
    internal sealed class CodexProcess
    {
        private static readonly Version MinimumEphemeralVersion = new(0, 162, 0);
        private readonly IProcessRunner _runner;
        private readonly CodexOptions _options;

        public IGovernedCodexRunner? GovernedRunner => _runner as IGovernedCodexRunner;

        public CodexProcess(IProcessRunner runner, CodexOptions options)
        {
            _runner = runner;
            _options = options;
        }

        public async Task<CodexRpc> OpenAsync((string Directory, string? ProtectedHome) scope, CancellationToken token)
        {
            var arguments = new List<string> { "app-server" };
            if (_options.UseEmbeddedNativePermissions)
            {
                arguments.Add("-c");
                arguments.Add("approvals_reviewer=\"user\"");
            }

            if (_options.ApiKey is not null)
            {
                var home = _options.ApiKey.Home.DirectoryPath;
                if (!Path.IsPathRooted(home))
                {
                    throw new AgentBackendException("codex_api_key_home_invalid", "API key mode requires an isolated absolute home.");
                }

                if (scope.ProtectedHome is null)
                {
                    await VerifyVersionAsync(scope.Directory, token).ConfigureAwait(false);
                }

                arguments.Add("-c");
                arguments.Add("cli_auth_credentials_store=ephemeral");
            }

            var request = CreateRequest(arguments, scope.Directory);
            if (scope.ProtectedHome is not null)
            {
                var environment = new Dictionary<string, string?>(StringComparer.Ordinal);
                foreach (var entry in request.Environment)
                {
                    environment[entry.Key] = entry.Value;
                }

                environment["CODEX_HOME"] = scope.ProtectedHome;
                request = request.WithEnvironment(environment);
            }

            var process = await StartAsync(request, token, scope.ProtectedHome is not null).ConfigureAwait(false);
            return new CodexRpc(process);
        }

        private async Task VerifyVersionAsync(string directory, CancellationToken token)
        {
            var arguments = new[] { "--version" };
            var request = CreateRequest(arguments, directory);
            var process = await StartAsync(request, token).ConfigureAwait(false);
            await using (process.ConfigureAwait(false))
            {
                var stderr = process.StandardError.CopyToAsync(Stream.Null);
                CodexAwait.Observe(stderr);
                using var reader = new StreamReader(process.StandardOutput);
                var stdout = reader.ReadToEndAsync();
                await CodexAwait.WithCancellationAsync(stdout, token).ConfigureAwait(false);
                var output = await stdout.ConfigureAwait(false);
                var exitCode = await process.WaitForExitAsync(token).ConfigureAwait(false);
                if (exitCode != 0 || !SupportsEphemeralCredentials(output))
                {
                    throw new AgentBackendException(
                        "codex_api_key_version_unsupported",
                        "API key mode requires Codex CLI 0.162.0 or later with ephemeral credentials.");
                }
            }
        }

        private static bool SupportsEphemeralCredentials(string output)
        {
            const string prefix = "codex-cli ";
            var text = output.Trim();
            return text.StartsWith(prefix, StringComparison.Ordinal) &&
                Version.TryParse(text.Substring(prefix.Length), out var version) &&
                version >= MinimumEphemeralVersion;
        }

        private ProcessRequest CreateRequest(IReadOnlyList<string> arguments, string directory)
        {
            var request = new ProcessRequest(_options.Executable, arguments, directory);
            var variables = new Dictionary<string, string?>
            {
                ["CODEX_SANDBOX"] = null,
                ["CODEX_SANDBOX_NETWORK_DISABLED"] = null,
                ["CODEX_THREAD_ID"] = null
            };
            if (_options.ApiKey is not null)
            {
                variables["CODEX_HOME"] = _options.ApiKey.Home.DirectoryPath;
                variables["OPENAI_API_KEY"] = null;
                variables["CODEX_API_KEY"] = null;
                variables["OPENAI_BASE_URL"] = null;
            }

            if (_options.NativeHome is { } home)
            {
                if (!Path.IsPathFullyQualified(home))
                {
                    throw new AgentBackendException("codex_native_home_invalid", "The native Codex home must be absolute.");
                }

                variables["CODEX_HOME"] = home;
            }

            return request.WithEnvironment(variables);
        }

        private async ValueTask<IRunningProcess> StartAsync(ProcessRequest request, CancellationToken token, bool governed = false)
        {
            try
            {
                return governed
                    ? await ((IGovernedCodexRunner)_runner).StartGovernedAsync(request, token).ConfigureAwait(false)
                    : await _runner.StartAsync(request, token).ConfigureAwait(false);
            }
            catch (Exception exception) when (exception is Win32Exception or IOException or InvalidOperationException or UnauthorizedAccessException)
            {
                throw new AgentBackendException("codex_process_start_failed", "Could not start the Codex CLI.");
            }
        }
    }
}
