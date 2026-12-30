using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core.PersonalDot
{
    internal static class DotWire
    {
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private static readonly Regex Tokens = new(
            @"\A(?>(?>[ \t\r\n]+)|""(?>[^""\\\x00-\x1F]+|\\(?:[""\\/bfnrt]|u[0-9a-fA-F]{4}))*""|"
            + @"(?:true|false|null|-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?)(?![A-Za-z0-9_.+-])|"
            + @"[[\]{}:]|,(?![ \t\r\n]*[,\]}]))*\z", RegexOptions.CultureInvariant, TimeSpan.FromSeconds(1));

        internal static byte[] WriteRequest(DotRequest request) => Encode(new JObject
        {
            ["version"] = 1, ["identity"] = Identity(request.Identity), ["prompt"] = request.Prompt
        });

        internal static byte[] WritePoll(DotCursor cursor) => Encode(new JObject
        {
            ["version"] = 1, ["scope"] = Scope(cursor.Scope), ["after"] = cursor.Sequence
        });

        private static JObject Scope(DotScope scope) => new()
        {
            ["conversationId"] = scope.ConversationId.ToString("D"), ["connectionRevision"] = scope.ConnectionRevision.ToString("D"),
            ["generation"] = scope.Generation.ToString("D")
        };

        private static JObject Identity(DotIdentity identity) => new()
        {
            ["scope"] = Scope(identity.Scope), ["requestId"] = identity.RequestId.ToString("D"), ["attemptId"] = identity.AttemptId.ToString("D")
        };

        private static byte[] Encode(JObject document) => Utf8.GetBytes(document.ToString(Formatting.None));

        internal static DotDeliveryReceipt ReadReceipt(byte[] bytes, DotIdentity expected)
        {
            try
            {
                var document = Object(Parse(bytes), "version", "identity", "receiptId");
                Version(document);
                var receipt = new DotDeliveryReceipt(ReadIdentity(document["identity"]), Id(document["receiptId"]));
                DotBounds.Receipt(receipt, expected);
                return receipt;
            }
            catch (DotRelayException) { throw Invalid(); }
        }

        internal static DotEventPage ReadPage(byte[] bytes, DotCursor expected)
        {
            try
            {
                var document = Object(Parse(bytes), "version", "scope", "after", "events");
                Version(document);
                var cursor = new DotCursor(ReadScope(document["scope"]), Number(document["after"]));
                if (cursor != expected || document["events"] is not JArray values || values.Count > DotBounds.MaxPage)
                    throw Invalid();
                var events = new List<DotEvent>(values.Count);
                var ids = new HashSet<Guid>();
                for (var i = 0; i < values.Count; i++)
                {
                    var item = ReadEvent(values[i]);
                    if (item.Identity.Scope != expected.Scope || expected.Sequence > long.MaxValue - i - 1 ||
                        item.Sequence != expected.Sequence + i + 1 || !ids.Add(item.EventId))
                        throw Invalid();
                    events.Add(item);
                }
                return new DotEventPage(cursor, events);
            }
            catch (DotRelayException) { throw Invalid(); }
        }

        private static DotEvent ReadEvent(JToken? token)
        {
            if (token is not JObject obj) throw Invalid();
            var kind = Text(obj["kind"]);
            var payload = kind == "report" ? "nodes" : "text";
            var value = Object(obj, "identity", "eventId", "sequence", "kind", payload);
            var item = new DotEvent(ReadIdentity(value["identity"]), Id(value["eventId"]), Number(value["sequence"]));
            item = kind switch
            {
                "progress" => item with { Kind = DotEventKind.Progress, Text = Text(value["text"]) },
                "reply" => item with { Kind = DotEventKind.Reply, Text = Text(value["text"]) },
                "report" => item with { Kind = DotEventKind.Report, Report = ReadReport(value["nodes"]) },
                _ => throw Invalid()
            };
            DotBounds.Event(item);
            return item;
        }

        private static DotTaskReport ReadReport(JToken? token)
        {
            if (token is not JArray values || values.Count > DotBounds.MaxNodes) throw Invalid();
            var nodes = new List<DotTaskNode>(values.Count);
            for (var i = 0; i < values.Count; i++)
            {
                var value = Object(values[i], "id", "parentId", "label", "status");
                var status = Text(value["status"]) switch
                {
                    "pending" => DotTaskStatus.Pending, "running" => DotTaskStatus.Running,
                    "completed" => DotTaskStatus.Completed, "failed" => DotTaskStatus.Failed, _ => throw Invalid()
                };
                nodes.Add(new DotTaskNode(Id(value["id"]), value["parentId"]!.Type == JTokenType.Null ? null : Id(value["parentId"]), Text(value["label"]), status));
            }
            return new DotTaskReport(nodes);
        }

        private static DotScope ReadScope(JToken? token)
        {
            var value = Object(token, "conversationId", "connectionRevision", "generation");
            return new DotScope(Id(value["conversationId"]), Id(value["connectionRevision"]), Id(value["generation"]));
        }

        private static DotIdentity ReadIdentity(JToken? token)
        {
            var value = Object(token, "scope", "requestId", "attemptId");
            return new DotIdentity(ReadScope(value["scope"]), Id(value["requestId"]), Id(value["attemptId"]));
        }

        private static JObject Parse(byte[] bytes)
        {
            if (bytes.Length == 0 || bytes.Length > DotBounds.MaxBody) throw Invalid();
            try
            {
                var json = Utf8.GetString(bytes);
                if (!Tokens.IsMatch(json) || !WellFormedEscapes(json)) throw Invalid();
                using var text = new StringReader(json);
                using var reader = new JsonTextReader(text) { MaxDepth = 16, DateParseHandling = DateParseHandling.None };
                var document = JObject.Load(reader, new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error });
                if (reader.Read()) throw Invalid();
                return document;
            }
            catch (Exception error) when (error is JsonException or DecoderFallbackException or RegexMatchTimeoutException)
            {
                throw Invalid();
            }
        }

        private static bool WellFormedEscapes(string json)
        {
            for (var i = 0; i < json.Length; i++)
            {
                if (json[i] != '\\') continue;
                if (json[++i] != 'u') continue;
                var code = Convert.ToInt32(json.Substring(i + 1, 4), 16);
                i += 4;
                if (code is >= 0xdc00 and <= 0xdfff) return false;
                if (code is < 0xd800 or > 0xdbff) continue;
                if (i + 6 >= json.Length || json[i + 1] != '\\' || json[i + 2] != 'u') return false;
                var low = Convert.ToInt32(json.Substring(i + 3, 4), 16);
                if (low is < 0xdc00 or > 0xdfff) return false;
                i += 6;
            }
            return true;
        }

        private static JObject Object(JToken? token, params string[] names)
        {
            if (token is not JObject value || value.Count != names.Length) throw Invalid();
            for (var i = 0; i < names.Length; i++)
                if (!value.ContainsKey(names[i])) throw Invalid();
            return value;
        }

        private static void Version(JObject value) { if (Number(value["version"]) != 1) throw Invalid(); }
        private static long Number(JToken? token) => token is JValue { Type: JTokenType.Integer, Value: long number } ? number : throw Invalid();
        private static string Text(JToken? token) => token is JValue { Type: JTokenType.String, Value: string text } ? text : throw Invalid();
        private static Guid Id(JToken? token) => Guid.TryParseExact(Text(token), "D", out var id) && id != Guid.Empty ? id : throw Invalid();
        private static DotRelayException Invalid() => new(DotRelayFailure.InvalidResponse);
    }
}
