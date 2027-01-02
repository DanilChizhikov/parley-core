using Newtonsoft.Json.Linq;

namespace Parley.Core.Claude
{
    /// <summary>
    /// Decides which CLI message ends a Parley turn.
    /// A prompt turn ends on the first <c>result</c> after the CLI echoed the prompt (<c>--replay-user-messages</c>),
    /// or on a result for a user prompt (<c>origin</c> absent). Results of turns the CLI ran on its own before taking
    /// the prompt, such as task notifications, do not end it. A continuation turn ends on its first result.
    /// <c>session_state_changed: idle</c> ends either kind once the turn produced a result or the prompt was taken.
    /// </summary>
    internal sealed class ClaudeTurnBoundary
    {
        internal static readonly JObject Synthetic = new JObject { ["type"] = "result", ["subtype"] = "success" };

        private readonly string? _promptId;
        private bool _echoed;

        internal ClaudeTurnBoundary(string? promptId)
        {
            _promptId = promptId;
        }

        /// <summary>The turn produced top-level output (not only subagent activity or control requests).</summary>
        internal bool HasOutput { get; private set; }

        internal JObject? LastResult { get; private set; }

        // Native result metadata has stricter identity semantics than the legacy display boundary.
        internal bool CorrelatesResult(JObject message)
        {
            var explicitlyMatched = false;
            if (message["user_message_uuid"] is { Type: not JTokenType.Null } uuid)
            {
                if (_promptId is null || uuid.Type != JTokenType.String || (string?)uuid != _promptId)
                {
                    return false;
                }
                explicitlyMatched = true;
            }

            if (message["user_message_uuids"] is { Type: not JTokenType.Null } ids)
            {
                if (_promptId is null || ids is not JArray { Count: > 0 } values)
                {
                    return false;
                }
                foreach (var value in values)
                {
                    if (value.Type != JTokenType.String || (string?)value != _promptId)
                    {
                        return false;
                    }
                }
                explicitlyMatched = true;
            }

            // A replay echo alone cannot attribute unrelated background output to this prompt.
            return explicitlyMatched || message["origin"]?.Type is null or JTokenType.Null;
        }

        internal bool Ends(JObject message)
        {
            switch ((string?)message["type"])
            {
                case "user" when message["isReplay"]?.Type == JTokenType.Boolean:
                    _echoed |= _promptId is not null && (string?)message["uuid"] == _promptId;
                    return false;
                case "result":
                    HasOutput = true;
                    var ends = _promptId is null || _echoed || message["origin"]?.Type is null or JTokenType.Null;
                    if (!ends)
                    {
                        LastResult = message;
                    }

                    return ends;
                case "system" when (string?)message["subtype"] == "session_state_changed":
                    return (string?)message["state"] == "idle" && (LastResult is not null || _echoed || (_promptId is null && HasOutput));
                case "system" when (string?)message["subtype"] == "init":
                    HasOutput = true;
                    return false;
                case "assistant" or "stream_event" or "user":
                    HasOutput |= message["parent_tool_use_id"]?.Type is null or JTokenType.Null;
                    return false;
                default:
                    return false;
            }
        }

        /// <summary>A copy of a result without its text, so an earlier result does not add a reply to this turn.</summary>
        internal static JObject WithoutText(JObject result)
        {
            var copy = (JObject)result.DeepClone();
            copy.Remove("result");
            return copy;
        }
    }
}
