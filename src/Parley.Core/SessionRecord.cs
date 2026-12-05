using System;
using Newtonsoft.Json;

namespace Parley.Core
{
    [JsonObject(MemberSerialization.OptIn)]
    public sealed record SessionRecord(
        [property: JsonProperty("kind", Required = Required.Always)] string Kind,
        [property: JsonProperty("turnId", Required = Required.Always)] Guid TurnId)
    {
        [JsonProperty("prompt")]
        public string? Prompt { get; init; }

        [JsonProperty("imageCount")]
        public int? ImageCount { get; init; }

        [JsonProperty("mode")]
        public string? Mode { get; init; }

        [JsonProperty("text")]
        public string? Text { get; init; }

        [JsonProperty("callId")]
        public string? CallId { get; init; }

        [JsonProperty("tool")]
        public string? Tool { get; init; }

        [JsonProperty("arguments")]
        public string? ArgumentsJson { get; init; }

        [JsonProperty("updatedArguments")]
        public string? UpdatedArgumentsJson { get; init; }

        [JsonProperty("result")]
        public string? Result { get; init; }

        [JsonProperty("isError")]
        public bool? IsError { get; init; }

        [JsonProperty("status")]
        public string? Status { get; init; }

        [JsonProperty("code")]
        public string? Code { get; init; }

        [JsonProperty("backendSessionId")]
        public string? BackendSessionId { get; init; }

        [JsonProperty("governedSnapshot")]
        public string? GovernedSnapshot { get; init; }

        [JsonProperty("inputTokens")]
        public long? InputTokens { get; init; }

        [JsonProperty("outputTokens")]
        public long? OutputTokens { get; init; }
    }
}
