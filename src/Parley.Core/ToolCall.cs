namespace Parley.Core
{
    public sealed record ToolCall(string Id, string Name, string ArgumentsJson)
    {
        public bool IsPlanReview { get; init; }

        public bool IsDeferredQuestion { get; init; }
    }
}
