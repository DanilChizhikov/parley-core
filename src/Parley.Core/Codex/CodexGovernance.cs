using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Codex
{
    internal sealed class CodexGovernance
    {
        internal const string Capability = "codex-governed-v1";
        internal const string CliVersion = "0.169.1";
        private readonly SessionAccess _access;
        private readonly JObject _policy;
        private readonly ToolPathBoundary _paths;
        private JObject? _saved;
        private string? _pendingThreadId;

        public string Home { get; }

        public JArray DynamicTools { get; }

        public string? ThreadId => (string?)_saved?["threadId"];

        private CodexGovernance(SessionToolPolicy policy, string home, PermissionMode mode)
        {
            _access = policy.Access;
            _paths = policy.Paths;
            Home = home;
            var tools = policy.AdvertisedTools(mode).OrderBy(tool => tool.Name, StringComparer.Ordinal).ToArray();
            var catalog = new JArray();
            DynamicTools = new JArray();
            for (var i = 0; i < tools.Length; i++)
            {
                var tool = tools[i];
                var declaration = DeclareTool(tool);
                var paths = tool.PathArguments.OrderBy(path => path, StringComparer.Ordinal);
                DynamicTools.Add(declaration);
                catalog.Add(new JObject
                {
                    ["declaration"] = declaration.DeepClone(),
                    ["effect"] = tool.Effect.ToString(),
                    ["requiresUnityGrant"] = tool.RequiresUnityGrant,
                    ["pathArguments"] = new JArray(paths)
                });
            }

            _policy = new JObject
            {
                ["version"] = 1,
                ["sessionId"] = _access.Metadata.Id.ToString("D"),
                ["cwd"] = _access.Metadata.WorkingDirectory,
                ["home"] = Home,
                ["cliVersion"] = CliVersion,
                ["historyMode"] = "legacy",
                ["unityGranted"] = policy.UnityGranted,
                ["tools"] = catalog
            };
        }

        internal static bool IsMarked(SessionMetadata metadata) =>
            metadata.Capabilities.Features.Contains(Capability, StringComparer.Ordinal);

        internal static JObject DeclareTool(ToolDefinition tool)
        {
            var schema = ToolJson.ParseObject(tool.ParametersJson);
            return new JObject
            {
                ["type"] = "function",
                ["name"] = tool.Name,
                ["description"] = tool.Description,
                ["inputSchema"] = schema
            };
        }

        public static async Task<CodexGovernance> OpenAsync(
            TurnRequest request, IGovernedCodexRunner runner, CancellationToken token)
        {
            var policy = request.ToolPolicy!;
            var metadata = policy.Access.Metadata;
            if (!IsMarked(metadata))
            {
                throw new AgentBackendException("codex_governed_marker_required", "Create a session with the governed Codex capability.");
            }

            var home = await runner.GetProtectedHomeAsync(metadata, token).ConfigureAwait(false);
            if (!Path.IsPathFullyQualified(home))
            {
                throw Invalid();
            }

            var paths = policy.Paths;
            var canonicalHome = paths.CanonicalDirectory(home);
            var cwd = paths.CanonicalDirectory(metadata.WorkingDirectory);
            if (paths.IsWithin(cwd, canonicalHome) || paths.IsWithin(canonicalHome, cwd))
            {
                throw Invalid();
            }

            var governance = new CodexGovernance(policy, canonicalHome, request.Mode);
            await governance.LoadAsync(request.Session.BackendSessionId, token).ConfigureAwait(false);
            return governance;
        }

        public void VerifyInitialization(JObject response)
        {
            var userAgent = response["userAgent"]?.Type == JTokenType.String ? (string?)response["userAgent"] : null;
            var client = userAgent?.Split(' ')[0];
            var separator = client?.IndexOf('/') ?? -1;
            var version = separator < 0 ? null : client!.Substring(separator + 1);
            if (version != CliVersion || !JToken.DeepEquals(response["codexHome"], new JValue(Home)))
            {
                throw Invalid();
            }
        }

        public async Task<BackendSessionStarted> VerifyThreadAsync(JObject response, CancellationToken token)
        {
            var thread = response["thread"] as JObject;
            var id = (string?)thread?["id"];
            var path = (string?)thread?["path"];
            var cwd = (string?)_policy["cwd"];
            var sandbox = new JObject { ["type"] = "readOnly", ["networkAccess"] = false };
            if (!IsRolloutPath(id, path) ||
                !SameDirectory(_paths, thread?["cwd"], cwd!) || !SameDirectory(_paths, response["cwd"], cwd!) ||
                !JToken.DeepEquals(thread?["sessionId"], new JValue(id)) ||
                !JToken.DeepEquals(thread?["ephemeral"], new JValue(false)) ||
                !JToken.DeepEquals(thread?["historyMode"], _policy["historyMode"]) ||
                !JToken.DeepEquals(thread?["cliVersion"], _policy["cliVersion"]) ||
                !ValidEnvironments(thread?["environments"], cwd!) ||
                !JToken.DeepEquals(response["approvalPolicy"], new JValue("never")) ||
                !JToken.DeepEquals(response["approvalsReviewer"], new JValue("user")) ||
                !JToken.DeepEquals(response["sandbox"], sandbox))
            {
                throw Invalid();
            }

            var snapshot = Snapshot(id!, path!);
            if (_saved is not null)
            {
                if (!JToken.DeepEquals(_saved, snapshot))
                {
                    throw Invalid();
                }

                await VerifyRolloutAsync(token).ConfigureAwait(false);
            }
            else if (id == _pendingThreadId || RolloutExists(path!))
            {
                throw Invalid();
            }

            var serialized = snapshot.ToString(Formatting.None);
            return new BackendSessionStarted(id!) { GovernedSnapshot = serialized, IsPending = _saved is null };
        }

        private bool IsRolloutPath(string? id, string? path) =>
            Guid.TryParseExact(id, "D", out _) && path is not null && Path.IsPathFullyQualified(path) &&
            string.Equals(path, _access.FileSystem.GetFullPath(path), StringComparison.Ordinal) &&
            _paths.IsWithin(path, Path.Combine(Home, "sessions")) &&
            Path.GetFileName(path).EndsWith("-" + id + ".jsonl", StringComparison.Ordinal);

        private bool ValidEnvironments(JToken? environments, string cwd)
        {
            if (environments is not JArray list)
            {
                return false;
            }

            if (list.Count == 0)
            {
                return true;
            }

            return _saved is not null && list.Count == 1 && list[0] is JObject environment &&
                (string?)environment["environmentId"] == "local" && SameDirectory(_paths, environment["cwd"], cwd) &&
                environment["runtimeWorkspaceRoots"] is JArray { Count: 1 } roots && SameDirectory(_paths, roots[0], cwd);
        }

        internal static bool SameDirectory(ToolPathBoundary paths, JToken? value, string expected)
        {
            if (value?.Type != JTokenType.String || !Path.IsPathFullyQualified((string)value!))
            {
                return false;
            }

            try
            {
                var directory = paths.CanonicalDirectory((string)value!);
                var canonicalExpected = paths.CanonicalDirectory(expected);
                return string.Equals(directory, canonicalExpected, StringComparison.Ordinal);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                return false;
            }
        }

        private async Task LoadAsync(string? requested, CancellationToken token)
        {
            (SessionRecord Record, string Path)? pending = null;
            try
            {
                await foreach (var entry in _access.ReadHistoryAsync(cancellationToken: token).ConfigureAwait(false))
                {
                    var record = entry.Record;
                    if (record.Kind is not ("backend_session_started" or "backend_session_pending"))
                    {
                        if (_saved is null && record.Kind == "turn_finished" && record.Status == nameof(TurnStatus.Completed))
                        {
                            throw Invalid();
                        }

                        continue;
                    }

                    if (record.GovernedSnapshot is null)
                    {
                        throw Invalid();
                    }

                    var snapshot = ToolJson.ParseObject(record.GovernedSnapshot);
                    var id = (string?)snapshot["threadId"];
                    var path = (string?)snapshot["rollout"];
                    if (!IsRolloutPath(id, path) || id != record.BackendSessionId ||
                        !JToken.DeepEquals(snapshot, Snapshot(id!, path!)) ||
                        (_saved is not null && !JToken.DeepEquals(_saved, snapshot)))
                    {
                        throw Invalid();
                    }

                    if (record.Kind == "backend_session_pending")
                    {
                        if (_saved is not null || pending?.Record.BackendSessionId == id)
                        {
                            throw Invalid();
                        }

                        pending = (record, path!);
                        continue;
                    }

                    if (pending is { Record: var candidate } && (candidate.TurnId != record.TurnId ||
                        candidate.GovernedSnapshot != record.GovernedSnapshot))
                    {
                        throw Invalid();
                    }

                    pending = null;
                    _saved = snapshot;
                }
            }
            catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException)
            {
                throw Invalid();
            }

            if (requested is not null && requested != ThreadId)
            {
                throw Invalid();
            }

            if (_saved is not null)
            {
                await VerifyRolloutAsync(token).ConfigureAwait(false);
            }
            else if (pending is { } candidate)
            {
                if (RolloutExists(candidate.Path))
                {
                    throw Invalid();
                }

                _pendingThreadId = candidate.Record.BackendSessionId;
            }
        }

        private async Task VerifyRolloutAsync(CancellationToken token)
        {
            var path = (string)_saved!["rollout"]!;
            var id = ThreadId!;
            var cwd = (string)_policy["cwd"]!;
            try
            {
                var rollout = new CodexRollout(_access.FileSystem, _paths);
                var expected = (Home, path, id, cwd);
                await rollout.VerifyAsync(expected, DynamicTools, token).ConfigureAwait(false);
            }
            catch (Exception error) when (error is IOException or InvalidDataException or JsonException or UnauthorizedAccessException or ArgumentException)
            {
                throw Invalid();
            }
        }

        private JObject Snapshot(string id, string path) => new(_policy)
        {
            ["threadId"] = id,
            ["rollout"] = path
        };

        private bool RolloutExists(string path)
        {
            try
            {
                _access.FileSystem.GetAttributes(path);
                return true;
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
                return false;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                throw Invalid();
            }
        }

        private static AgentBackendException Invalid() =>
            new("codex_governed_state_invalid", "Codex could not verify the governed thread state and tool catalog.");
    }
}
