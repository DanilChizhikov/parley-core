using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using Newtonsoft.Json;
using Newtonsoft.Json.Linq;

namespace Parley.Core
{
    internal static class SessionJson
    {
        private const int Version = 1;
        private const int SessionScopedMetadataVersion = 2;
        private static readonly UTF8Encoding Utf8 = new(false, true);
        private static readonly Regex JsonTokens = new(
            @"\A(?>(?>[ \t\r\n]+)|""(?>[^""\\\x00-\x1F]+|\\(?:[""\\/bfnrt]|u[0-9a-fA-F]{4}))*""|"
            + @"(?:true|false|null|-?(?:0|[1-9][0-9]*)(?:\.[0-9]+)?(?:[eE][+-]?[0-9]+)?)(?![A-Za-z0-9_.+-])|"
            + @"[[\]{}:]|,(?![ \t\r\n]*[,\]}]))*\z",
            RegexOptions.CultureInvariant);
        private static readonly JsonSerializerSettings Settings = new()
        {
            TypeNameHandling = TypeNameHandling.None,
            MetadataPropertyHandling = MetadataPropertyHandling.Ignore,
            DateParseHandling = DateParseHandling.None,
            MissingMemberHandling = MissingMemberHandling.Error,
            NullValueHandling = NullValueHandling.Ignore
        };

        public static byte[] WriteMetadata(SessionMetadata metadata)
        {
            var envelope = new MetadataDocument
            {
                Version = metadata.Configuration.UseSessionScopedLease ? SessionScopedMetadataVersion : Version,
                Id = metadata.Id,
                CreatedAt = metadata.CreatedAt,
                WorkingDirectory = metadata.WorkingDirectory,
                LeaseScope = metadata.Configuration.UseSessionScopedLease ? "session" : null,
                Backend = metadata.Backend,
                Tools = metadata.Capabilities.Tools,
                Features = metadata.Capabilities.Features
            };
            return Serialize(envelope);
        }

        public static SessionMetadata ReadMetadata(ReadOnlyMemory<byte> bytes, Guid sessionId)
        {
            var value = ReadDocument(bytes.Span, SessionScopedMetadataVersion);
            CheckFieldTypes(value, MetadataFieldType);
            var document = Deserialize<MetadataDocument>(value);
            var configuration = new SessionCreateRequest(
                document.WorkingDirectory, document.Backend, new SessionCapabilitySnapshot(document.Tools, document.Features))
            {
                UseSessionScopedLease = document.Version == SessionScopedMetadataVersion
            };
            var leaseScope = document.Version == SessionScopedMetadataVersion ? "session" : null;
            if (document.LeaseScope != leaseScope ||
                document.Id != sessionId || document.CreatedAt == default || document.CreatedAt.Offset != TimeSpan.Zero ||
                !IsValid(configuration))
            {
                throw new InvalidDataException("Invalid session metadata.");
            }

            return new SessionMetadata(document.Id, document.CreatedAt, configuration);
        }

        public static bool IsValid(SessionCreateRequest request) =>
            !string.IsNullOrWhiteSpace(request.WorkingDirectory) &&
            !string.IsNullOrWhiteSpace(request.Backend) && request.Capabilities is not null;

        public static byte[] WriteRecord(SessionRecord record)
        {
            if (!IsValid(record))
            {
                throw new ArgumentException("Invalid session history record.", nameof(record));
            }

            var envelope = new RecordDocument { Version = Version, Record = record };
            return Serialize(envelope, "\n");
        }

        public static SessionRecord ReadRecord(byte[] bytes)
        {
            var value = ReadDocument(bytes);
            if (value["record"] is not JObject record)
            {
                throw new InvalidDataException("Invalid session history record.");
            }

            CheckFieldTypes(record, RecordFieldType);
            var envelope = Deserialize<RecordDocument>(value);
            if (!IsValid(envelope.Record))
            {
                throw new InvalidDataException("Invalid session history record.");
            }

            return envelope.Record;
        }

        private static bool IsValid(SessionRecord record) => record.TurnId != Guid.Empty && (record.Kind switch
        {
            "turn_started" => record.Prompt is not null && IsName<PermissionMode>(record.Mode) &&
                (record.ImageCount is null or > 0),
            "text" => record.Text is not null,
            "tool_started" or "approval_requested" => record.CallId is not null && record.Tool is not null && record.ArgumentsJson is not null,
            "tool_input" => record.CallId is not null && record.ArgumentsJson is not null,
            "tool_completed" => record.CallId is not null && record.Result is not null && record.IsError.HasValue,
            "backend_session_started" => record.BackendSessionId is not null,
            "backend_session_pending" => record.BackendSessionId is not null && record.GovernedSnapshot is not null,
            "notice" => record.Code is not null && record.Text is not null,
            "usage" => record.InputTokens.HasValue && record.OutputTokens.HasValue,
            "openai_round" => !string.IsNullOrEmpty(record.Result),
            "approval_settled" => record.CallId is not null && IsName<ApprovalOutcome>(record.Status),
            "turn_finished" => IsName<TurnStatus>(record.Status),
            "error" => !string.IsNullOrWhiteSpace(record.Code),
            _ => false
        });

        private static bool IsName<T>(string? value) where T : Enum =>
            value is not null && Enum.IsDefined(typeof(T), value);

        private static byte[] Serialize(object value, string suffix = "")
        {
            var serializer = JsonSerializer.Create(Settings);
            using var output = new StringWriter(CultureInfo.InvariantCulture);
            using var writer = new JsonTextWriter(output);
            serializer.Serialize(writer, value);
            return Utf8.GetBytes(output.ToString() + suffix);
        }

        private static JObject ReadDocument(ReadOnlySpan<byte> bytes, int supportedVersion = Version)
        {
            try
            {
                var json = Utf8.GetString(bytes);
                if (!JsonTokens.IsMatch(json))
                {
                    throw new InvalidDataException("Invalid JSON tokens in session document.");
                }

                using var source = new StringReader(json);
                using var reader = new JsonTextReader(source) { DateParseHandling = DateParseHandling.None };
                var settings = new JsonLoadSettings { DuplicatePropertyNameHandling = DuplicatePropertyNameHandling.Error };
                var content = JObject.Load(reader, settings);
                if (reader.Read())
                {
                    throw new InvalidDataException("Unexpected content after the session document.");
                }

                if (content["version"] is not JValue { Value: long version } ||
                    (version != Version && version != supportedVersion))
                {
                    throw new InvalidDataException("Unsupported session document version.");
                }

                return content;
            }
            catch (Exception error) when (error is JsonException or DecoderFallbackException)
            {
                throw new InvalidDataException("Invalid session document.", error);
            }
        }

        private static T Deserialize<T>(JObject document) where T : class
        {
            try
            {
                var serializer = JsonSerializer.Create(Settings);
                return document.ToObject<T>(serializer) ?? throw new InvalidDataException("Invalid session document.");
            }
            catch (Exception error) when (error is JsonException or FormatException or OverflowException)
            {
                throw new InvalidDataException("Invalid session document.", error);
            }
        }

        private static void CheckFieldTypes(JObject document, Func<string, JTokenType> expectedType)
        {
            foreach (var property in document.Properties())
            {
                var value = property.Value;
                if (value.Type != JTokenType.Null && value.Type != expectedType(property.Name))
                {
                    throw new InvalidDataException("Invalid field type in session document.");
                }

                if (value is JArray list)
                {
                    for (var i = 0; i < list.Count; i++)
                    {
                        if (list[i] is not JValue { Value: string name } || string.IsNullOrWhiteSpace(name))
                        {
                            throw new InvalidDataException("Invalid capability name in session metadata.");
                        }
                    }
                }
            }
        }

        private static JTokenType MetadataFieldType(string name) => name switch
        {
            "version" => JTokenType.Integer,
            "tools" or "features" => JTokenType.Array,
            _ => JTokenType.String
        };

        private static JTokenType RecordFieldType(string name) => name switch
        {
            "isError" => JTokenType.Boolean,
            "imageCount" or "inputTokens" or "outputTokens" => JTokenType.Integer,
            _ => JTokenType.String
        };

        [JsonObject(MemberSerialization.OptIn)]
        private sealed class MetadataDocument
        {
            [JsonProperty("version", Required = Required.Always)]
            public int Version { get; set; }

            [JsonProperty("id", Required = Required.Always)]
            public Guid Id { get; set; }

            [JsonProperty("createdAt", Required = Required.Always)]
            public DateTimeOffset CreatedAt { get; set; }

            [JsonProperty("workingDirectory", Required = Required.Always)]
            public string WorkingDirectory { get; set; } = null!;

            [JsonProperty("leaseScope")]
            public string? LeaseScope { get; set; }

            [JsonProperty("backend", Required = Required.Always)]
            public string Backend { get; set; } = null!;

            [JsonProperty("tools", Required = Required.Always)]
            public IReadOnlyList<string> Tools { get; set; } = null!;

            [JsonProperty("features", Required = Required.Always)]
            public IReadOnlyList<string> Features { get; set; } = null!;
        }

        [JsonObject(MemberSerialization.OptIn)]
        private sealed class RecordDocument
        {
            [JsonProperty("version", Required = Required.Always)]
            public int Version { get; set; }

            [JsonProperty("record", Required = Required.Always)]
            public SessionRecord Record { get; set; } = null!;
        }
    }
}
