using System;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Codex
{
    internal sealed record CodexEmbeddedNativePolicy(string ApprovalPolicy, string? RestrictedDirectory)
    {
        public bool ApprovalsDisabled => ApprovalPolicy == "never";

        public static CodexEmbeddedNativePolicy Select(JObject configResponse, JObject threadResponse, string directory)
        {
            if (configResponse["config"] is not JObject config || threadResponse["thread"] is not JObject thread)
                throw Unsupported();

            var configuredSandbox = SandboxLevel(config["sandbox_mode"]);
            var configuredPermissions = SandboxLevel(config["default_permissions"]);
            var sandbox = threadResponse["sandbox"];
            var activeSandbox = SandboxLevel(sandbox is JObject active ? active["type"] : sandbox);
            if (activeSandbox is null ||
                configuredSandbox < activeSandbox || configuredPermissions < activeSandbox)
                throw Unsupported();

            VerifyEffectiveDirectory(thread["cwd"], threadResponse["cwd"], directory);

            var configuredApproval = ReadApproval(config["approval_policy"]);
            var activeApproval = ReadApproval(threadResponse["approvalPolicy"]) ?? throw Unsupported();
            var approval = SelectApproval(configuredApproval, activeApproval);
            return new CodexEmbeddedNativePolicy(approval, activeSandbox == 2 ? directory : null);
        }

        public JObject TurnParameters(string threadId, JArray input)
        {
            var parameters = new JObject
            {
                ["threadId"] = threadId,
                ["input"] = input,
                ["approvalPolicy"] = ApprovalPolicy,
                ["approvalsReviewer"] = "user"
            };
            if (RestrictedDirectory is { } directory)
            {
                parameters["sandboxPolicy"] = new JObject
                {
                    ["type"] = "workspaceWrite",
                    ["writableRoots"] = new JArray(directory),
                    ["networkAccess"] = false,
                    ["excludeTmpdirEnvVar"] = true,
                    ["excludeSlashTmp"] = true
                };
            }

            return parameters;
        }

        private static int? SandboxLevel(JToken? value)
        {
            if (value is null || value.Type == JTokenType.Null)
                return null;

            if (value.Type != JTokenType.String)
                throw Unsupported();

            return (string?)value switch
            {
                "readOnly" or "read-only" or ":read-only" => 0,
                "workspaceWrite" or "workspace-write" or ":workspace-write" => 1,
                "dangerFullAccess" or "danger-full-access" or ":danger-full-access" => 2,
                _ => throw Unsupported()
            };
        }

        private static string? ReadApproval(JToken? value)
        {
            if (value is null || value.Type == JTokenType.Null)
                return null;

            if (value.Type != JTokenType.String)
                throw Unsupported();

            return (string?)value switch
            {
                "never" or "on-request" or "on-failure" or "untrusted" => (string?)value,
                _ => throw Unsupported()
            };
        }

        private static void VerifyEffectiveDirectory(JToken? nested, JToken? outer, string directory)
        {
            if (nested is null && outer is null)
                throw Unsupported();

            if ((nested is not null && !MatchesDirectory(nested, directory)) ||
                (outer is not null && !MatchesDirectory(outer, directory)))
                throw Unsupported();
        }

        private static bool MatchesDirectory(JToken value, string directory) =>
            value.Type == JTokenType.String && string.Equals((string?)value, directory, StringComparison.Ordinal);

        private static string SelectApproval(string? configured, string active)
        {
            if (configured == "never" || active == "never")
                return "never";

            if (configured is not null && configured != active)
                throw Unsupported();

            return active;
        }

        private static AgentBackendException Unsupported() =>
            new("codex_embedded_native_policy_unsupported", "Codex native permissions could not be preserved safely.");
    }
}
