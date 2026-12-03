using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Claude
{
    public sealed class ClaudeAuthCommands
    {
        private readonly IProcessRunner _runner;
        private readonly IClaudeInteractiveHost _interactive;
        private readonly ClaudeOptions _options;

        public ClaudeAuthCommands(IProcessRunner runner, IClaudeInteractiveHost interactive, ClaudeOptions options)
        {
            _runner = runner;
            _interactive = interactive;
            _options = options;
        }

        public Task<int> RunInteractiveAsync(ClaudeAuthAction action, string directory, CancellationToken token)
        {
            var profile = _options.Authentication ?? new ClaudeAuthProfile();
            var arguments = action switch
            {
                ClaudeAuthAction.Login => Login(profile),
                ClaudeAuthAction.Logout => new List<string> { "auth", "logout" },
                ClaudeAuthAction.SetupToken => new List<string> { "setup-token" },
                _ => throw new ArgumentOutOfRangeException(nameof(action))
            };
            var request = new ProcessRequest(_options.Executable, arguments, directory);
            var variables = ClaudeAuthentication.ForInteractive(profile);
            request = request.WithEnvironment(variables);
            return _interactive.RunAsync(request, token);
        }

        public async Task<ClaudeAuthStatus> GetStatusAsync(string directory, ISecretStore? secrets, CancellationToken token)
        {
            var profile = _options.Authentication ?? new ClaudeAuthProfile();
            var auth = await ClaudeAuthentication.BuildAsync(profile, secrets, token).ConfigureAwait(false);
            var arguments = new[] { "auth", "status", "--json" };
            var request = new ProcessRequest(_options.Executable, arguments, directory);
            request = request.WithEnvironment(auth.Variables);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(token);
            timeout.CancelAfter(TimeSpan.FromSeconds(15));
            await using var process = await _runner.StartAsync(request, timeout.Token).ConfigureAwait(false);
            await process.StandardInput.DisposeAsync().ConfigureAwait(false);
            using var output = new StreamReader(process.StandardOutput);
            var read = output.ReadToEndAsync();
            var drain = process.StandardError.CopyToAsync(Stream.Null);
            try
            {
                await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
                var text = await read.ConfigureAwait(false);
                await drain.ConfigureAwait(false);
                return ParseStatus(text);
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                await process.TerminateAsync(CancellationToken.None).ConfigureAwait(false);
                await Task.WhenAll(read, drain).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                throw new AgentBackendException("claude_auth_timeout", "Claude authentication status timed out.");
            }
        }

        private static List<string> Login(ClaudeAuthProfile profile)
        {
            var arguments = new List<string> { "auth", "login" };
            switch (profile.Method)
            {
                case ClaudeAuthMethod.Subscription:
                    arguments.Add("--claudeai");
                    break;
                case ClaudeAuthMethod.Console:
                    arguments.Add("--console");
                    break;
                case ClaudeAuthMethod.Sso:
                    arguments.Add("--sso");
                    break;
                case ClaudeAuthMethod.CliDefault:
                    break;
                default:
                    throw new AgentBackendException("claude_auth_config", "This profile has no interactive login.");
            }

            if (!string.IsNullOrWhiteSpace(profile.LoginEmail))
            {
                arguments.Add("--email");
                arguments.Add(profile.LoginEmail!);
            }

            return arguments;
        }

        private static ClaudeAuthStatus ParseStatus(string text)
        {
            var start = text.IndexOf('{');
            if (start >= 0)
            {
                try
                {
                    var json = text.Substring(start);
                    var status = JObject.Parse(json);
                    var loggedIn = (bool?)status["loggedIn"] == true;
                    var method = (string?)status["authMethod"];
                    var provider = (string?)status["apiProvider"];
                    return new ClaudeAuthStatus(loggedIn, method, provider);
                }
                catch (JsonException)
                {
                }
            }

            throw new AgentBackendException("claude_auth_status_failed", "Claude did not report its authentication status.");
        }
    }
}
