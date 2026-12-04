using System;
using Newtonsoft.Json.Linq;

namespace Parley.Core.Claude
{
    internal static class ClaudeMissingSession
    {
        internal const string Code = "claude_session_not_found";
        private const string Marker = "No conversation found with session ID";

        internal static bool MatchesResult(JObject message, string sessionId)
        {
            if ((string?)message["type"] != "result" || (bool?)message["is_error"] != true)
            {
                return false;
            }

            if (message["errors"] is JArray errors)
            {
                for (var i = 0; i < errors.Count; i++)
                {
                    if (errors[i].Type == JTokenType.String && MatchesDiagnostic((string?)errors[i], sessionId))
                    {
                        return true;
                    }
                }
            }

            return message["result"]?.Type == JTokenType.String && MatchesDiagnostic((string?)message["result"], sessionId);
        }

        internal static bool MatchesDiagnostic(string? line, string sessionId)
        {
            if (line is null)
            {
                return false;
            }

            var marker = line.IndexOf(Marker, StringComparison.Ordinal);
            if (marker < 0)
            {
                return false;
            }

            var id = line.Substring(marker + Marker.Length).TrimStart(' ', '\t', ':', '\'', '"');
            return id.StartsWith(sessionId, StringComparison.Ordinal) &&
                (id.Length == sessionId.Length || id[sessionId.Length] is ' ' or '\t' or '\'' or '"' or '.' or '\r' or '\u001b');
        }

        internal static AgentBackendException Error() => new(Code, "Claude no longer has the requested conversation.");
    }
}
