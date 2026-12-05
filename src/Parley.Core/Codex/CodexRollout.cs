using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Codex
{
    internal sealed class CodexRollout
    {
        private readonly IStorageFileSystem _files;
        private readonly ToolPathBoundary _paths;

        public CodexRollout(IStorageFileSystem files, ToolPathBoundary paths)
        {
            _files = files;
            _paths = paths;
        }

        public async Task VerifyAsync(
            (string Home, string Path, string Id, string Directory) expected,
            JArray declarations,
            CancellationToken token)
        {
            var sessions = Path.Combine(expected.Home, "sessions");
            var parent = Path.GetDirectoryName(expected.Path)!;
            var canonicalParent = _paths.CanonicalDirectory(parent);
            if (!_paths.IsWithin(expected.Path, sessions) || canonicalParent != parent ||
                !Path.GetFileName(expected.Path).EndsWith("-" + expected.Id + ".jsonl", StringComparison.Ordinal) ||
                (_files.GetAttributes(expected.Path) & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            {
                throw Invalid();
            }

            var request = new FileOpenRequest(expected.Path, FileMode.Open, FileAccess.Read) { Share = FileShare.ReadWrite };
            using var stream = await _files.OpenAsync(request, token).ConfigureAwait(false);
            using var reader = new StreamReader(stream);
            var first = await ReadAsync(reader, token).ConfigureAwait(false);
            if (first is null)
            {
                throw Invalid();
            }

            var metadata = ToolJson.ParseObject(first);
            var payload = metadata["payload"] as JObject;
            if ((string?)metadata["type"] != "session_meta" || payload is null ||
                (string?)payload["id"] != expected.Id || !CodexGovernance.SameDirectory(_paths, payload["cwd"], expected.Directory) ||
                (string?)payload["cli_version"] != CodexGovernance.CliVersion ||
                ((string?)payload["history_mode"] ?? "legacy") != "legacy" ||
                !Matches(payload["dynamic_tools"], declarations))
            {
                throw Invalid();
            }

            string? text;
            while ((text = await ReadAsync(reader, token).ConfigureAwait(false)) is not null)
            {
                var line = ToolJson.ParseObject(text);
                var type = (string?)line["type"];
                var body = line["payload"] as JObject;
                var update = type switch
                {
                    "dynamic_tools_updated" => body,
                    "compacted" => body?["resume_metadata"]?["dynamic_tools"] as JObject,
                    _ => null
                };
                if (type == "session_meta" || (type == "dynamic_tools_updated" && update is null) ||
                    (update is not null && ((string?)update["thread_id"] != expected.Id || !Matches(update["tools"], declarations))))
                {
                    throw Invalid();
                }
            }
        }

        private static bool Matches(JToken? value, JArray declarations)
        {
            if (value is null || value.Type == JTokenType.Null)
            {
                return declarations.Count == 0;
            }

            return JToken.DeepEquals(value, declarations);
        }

        private static async Task<string?> ReadAsync(StreamReader reader, CancellationToken token)
        {
            var read = reader.ReadLineAsync();
            await CodexAwait.WithCancellationAsync(read, token).ConfigureAwait(false);
            return await read.ConfigureAwait(false);
        }

        private static InvalidDataException Invalid() => new("The governed Codex rollout does not match its session snapshot.");
    }
}
