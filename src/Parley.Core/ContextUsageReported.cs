namespace Parley.Core
{
    public sealed record ContextUsageReported(long UsedTokens, long WindowTokens) : BackendEvent;
}
