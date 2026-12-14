using System;
using System.Collections.Generic;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Claude
{
    internal sealed class ClaudeAuthentication
    {
        private static readonly string[] CredentialVariables =
        {
            "CLAUDECODE", "ANTHROPIC_API_KEY", "ANTHROPIC_AUTH_TOKEN", "ANTHROPIC_BASE_URL",
            "ANTHROPIC_CUSTOM_HEADERS", "ANTHROPIC_PROFILE", "CLAUDE_CODE_OAUTH_TOKEN",
            "CLAUDE_CODE_USE_BEDROCK", "CLAUDE_CODE_USE_VERTEX", "CLAUDE_CODE_USE_FOUNDRY", "CLAUDE_CODE_USE_MANTLE",
            "AWS_ACCESS_KEY_ID", "AWS_SECRET_ACCESS_KEY", "AWS_SESSION_TOKEN", "AWS_BEARER_TOKEN_BEDROCK",
            "ANTHROPIC_AWS_API_KEY", "ANTHROPIC_FOUNDRY_API_KEY", "ANTHROPIC_FOUNDRY_AUTH_TOKEN",
            "ANTHROPIC_BEDROCK_BASE_URL", "ANTHROPIC_FOUNDRY_RESOURCE", "ANTHROPIC_FOUNDRY_BASE_URL",
            "CLOUD_ML_REGION", "ANTHROPIC_VERTEX_PROJECT_ID", "CLAUDE_CONFIG_DIR"
        };

        private static readonly string[] CliSettingKeys =
        {
            "apiKeyHelper", "awsAuthRefresh", "awsCredentialExport", "forceLoginMethod", "forceLoginOrgUUID"
        };

        private static readonly string[] CliEnvironmentPrefixes =
        {
            "ANTHROPIC_", "CLAUDE_CODE_USE_", "AWS_", "GOOGLE_", "CLOUD_ML_"
        };

        private static readonly string[] CliEnvironmentNames =
        {
            "CLAUDE_CODE_ENABLE_GATEWAY_MODEL_DISCOVERY", "CLAUDE_CODE_OAUTH_TOKEN"
        };

        internal Dictionary<string, string?> Variables { get; } = new Dictionary<string, string?>(StringComparer.Ordinal);

        internal JObject Settings { get; } = new JObject();

        private ClaudeAuthentication(ClaudeAuthProfile profile)
        {
            for (var i = 0; i < CredentialVariables.Length; i++)
            {
                Variables[CredentialVariables[i]] = null;
            }

            Optional("CLAUDE_CONFIG_DIR", profile.ConfigDirectory);
        }

        internal static Dictionary<string, string?> ForInteractive(ClaudeAuthProfile profile)
        {
            var auth = new ClaudeAuthentication(profile);
            return auth.Variables;
        }

        internal static async Task<ClaudeAuthentication> BuildAsync(
            ClaudeAuthProfile profile,
            ISecretStore? secrets,
            CancellationToken token)
        {
            var auth = new ClaudeAuthentication(profile);
            var lookup = new SecretLookup(secrets, profile.SecretPrefix, token);
            switch (profile.Method)
            {
                case ClaudeAuthMethod.CliDefault:
                    auth.ImportCliSettings(profile.ConfigDirectory);
                    break;
                case ClaudeAuthMethod.Subscription:
                case ClaudeAuthMethod.Console:
                case ClaudeAuthMethod.Sso:
                    break;
                case ClaudeAuthMethod.OAuthToken:
                    var oauth = await lookup.ReadAsync("oauthToken").ConfigureAwait(false);
                    auth.Require("CLAUDE_CODE_OAUTH_TOKEN", oauth);
                    break;
                case ClaudeAuthMethod.ApiKey:
                    var key = await lookup.ReadAsync("apiKey").ConfigureAwait(false);
                    auth.Require("ANTHROPIC_API_KEY", key);
                    break;
                case ClaudeAuthMethod.Gateway:
                    auth.Require("ANTHROPIC_BASE_URL", profile.BaseUrl);
                    var gateway = await lookup.ReadAsync("authToken").ConfigureAwait(false);
                    auth.Optional("ANTHROPIC_AUTH_TOKEN", gateway);
                    var headers = await lookup.ReadAsync("customHeaders").ConfigureAwait(false);
                    auth.Optional("ANTHROPIC_CUSTOM_HEADERS", headers);
                    break;
                case ClaudeAuthMethod.ApiKeyHelper:
                    auth.Settings["apiKeyHelper"] = Required(profile.ApiKeyHelper, "API key helper");
                    break;
                case ClaudeAuthMethod.Bedrock:
                    await auth.ConfigureBedrockAsync(profile, lookup).ConfigureAwait(false);
                    break;
                case ClaudeAuthMethod.Vertex:
                    auth.Variables["CLAUDE_CODE_USE_VERTEX"] = "1";
                    auth.Require("CLOUD_ML_REGION", profile.VertexRegion);
                    auth.Require("ANTHROPIC_VERTEX_PROJECT_ID", profile.VertexProjectId);
                    auth.Optional("GOOGLE_APPLICATION_CREDENTIALS", profile.GoogleCredentialsPath);
                    break;
                case ClaudeAuthMethod.Foundry:
                    await auth.ConfigureFoundryAsync(profile, lookup).ConfigureAwait(false);
                    break;
                case ClaudeAuthMethod.AnthropicProfile:
                    auth.Require("ANTHROPIC_PROFILE", profile.AnthropicProfile);
                    break;
                default:
                    throw new AgentBackendException("claude_auth_config", "Unknown Claude authentication method.");
            }

            return auth;
        }

        // The CLI runs with --setting-sources "", so carry over only the sign-in and model choices of the user's settings.
        private void ImportCliSettings(string? configDirectory)
        {
            var user = ReadCliSettings(configDirectory);
            if (user is null)
            {
                return;
            }

            for (var i = 0; i < CliSettingKeys.Length; i++)
            {
                var key = CliSettingKeys[i];
                if (user[key] is JValue { Type: JTokenType.String } value)
                {
                    Settings[key] = value.DeepClone();
                }
            }

            if (user["availableModels"] is JArray models)
            {
                Settings["availableModels"] = models.DeepClone();
            }

            if (user["env"] is JObject environment)
            {
                var imported = new JObject();
                foreach (var variable in environment.Properties())
                {
                    if (variable.Value.Type == JTokenType.String && IsCliEnvironment(variable.Name))
                    {
                        imported[variable.Name] = variable.Value.DeepClone();
                    }
                }

                if (imported.Count > 0)
                {
                    Settings["env"] = imported;
                }
            }
        }

        private static JObject? ReadCliSettings(string? configDirectory)
        {
            var directory = string.IsNullOrWhiteSpace(configDirectory)
                ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude")
                : configDirectory!;
            try
            {
                var path = Path.Combine(directory, "settings.json");
                return File.Exists(path) ? JObject.Parse(File.ReadAllText(path)) : null;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or ArgumentException)
            {
                return null;
            }
        }

        private static bool IsCliEnvironment(string name)
        {
            if (Array.IndexOf(CliEnvironmentNames, name) >= 0)
            {
                return true;
            }

            for (var i = 0; i < CliEnvironmentPrefixes.Length; i++)
            {
                if (name.StartsWith(CliEnvironmentPrefixes[i], StringComparison.Ordinal))
                {
                    return true;
                }
            }

            return false;
        }

        private async Task ConfigureBedrockAsync(ClaudeAuthProfile profile, SecretLookup lookup)
        {
            Variables["CLAUDE_CODE_USE_BEDROCK"] = "1";
            Require("AWS_REGION", profile.AwsRegion);
            Optional("ANTHROPIC_BEDROCK_BASE_URL", profile.BedrockBaseUrl);
            switch (profile.BedrockCredentials)
            {
                case ClaudeBedrockCredentials.DefaultChain:
                    break;
                case ClaudeBedrockCredentials.Profile:
                    Require("AWS_PROFILE", profile.AwsProfile);
                    break;
                case ClaudeBedrockCredentials.AccessKeys:
                    var keyId = await lookup.ReadAsync("awsAccessKeyId").ConfigureAwait(false);
                    Require("AWS_ACCESS_KEY_ID", keyId);
                    var key = await lookup.ReadAsync("awsSecretAccessKey").ConfigureAwait(false);
                    Require("AWS_SECRET_ACCESS_KEY", key);
                    var session = await lookup.ReadAsync("awsSessionToken").ConfigureAwait(false);
                    Optional("AWS_SESSION_TOKEN", session);
                    break;
                case ClaudeBedrockCredentials.BearerToken:
                    var bearer = await lookup.ReadAsync("bedrockBearerToken").ConfigureAwait(false);
                    Require("AWS_BEARER_TOKEN_BEDROCK", bearer);
                    break;
                default:
                    throw new AgentBackendException("claude_auth_config", "Unknown Bedrock credential source.");
            }
        }

        private async Task ConfigureFoundryAsync(ClaudeAuthProfile profile, SecretLookup lookup)
        {
            if (string.IsNullOrWhiteSpace(profile.FoundryResource) && string.IsNullOrWhiteSpace(profile.FoundryBaseUrl))
            {
                throw new AgentBackendException("claude_auth_config", "Foundry requires a resource name or base URL.");
            }

            Variables["CLAUDE_CODE_USE_FOUNDRY"] = "1";
            Optional("ANTHROPIC_FOUNDRY_RESOURCE", profile.FoundryResource);
            Optional("ANTHROPIC_FOUNDRY_BASE_URL", profile.FoundryBaseUrl);
            if (!profile.FoundryUseEntraId)
            {
                var key = await lookup.ReadAsync("foundryApiKey").ConfigureAwait(false);
                Require("ANTHROPIC_FOUNDRY_API_KEY", key);
            }
        }

        private void Optional(string name, string? value)
        {
            if (!string.IsNullOrWhiteSpace(value))
            {
                Variables[name] = value;
            }
        }

        private void Require(string name, string? value) => Variables[name] = Required(value, name);

        private static string Required(string? value, string name)
        {
            if (string.IsNullOrWhiteSpace(value))
            {
                throw new AgentBackendException("claude_auth_config", $"Claude authentication requires {name}.");
            }

            return value!;
        }

        private sealed record SecretLookup(ISecretStore? Store, string? Prefix, CancellationToken Token)
        {
            internal async ValueTask<string?> ReadAsync(string field)
            {
                if (string.IsNullOrWhiteSpace(Prefix))
                {
                    return null;
                }

                if (Store is null)
                {
                    throw new AgentBackendException("claude_auth_config", "The host must supply an OS secret store.");
                }

                var key = $"{Prefix}/{field}";
                return await Store.GetAsync(key, Token).ConfigureAwait(false);
            }
        }
    }
}
