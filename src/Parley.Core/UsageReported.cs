namespace Parley.Core
{
    public sealed record UsageReported(long InputTokens, long OutputTokens) : BackendEvent
    {
        public long CacheReadTokens { get; init; }

        public long CacheWriteTokens { get; init; }

        public long ReasoningTokens { get; init; }

        public bool InputIncludesCachedTokens { get; init; }

        public long UncachedInputTokens() =>
            InputIncludesCachedTokens ? System.Math.Max(0, InputTokens - CacheReadTokens) : InputTokens;
    }
}
