namespace Parley.Core
{
    public sealed record BackendModel(string Id, string DisplayName, string? Description)
    {
        public System.Collections.Generic.IReadOnlyList<string>? ReasoningEfforts { get; init; }
    }
}
