namespace Parley.Core
{
    public sealed record UsageReported(long InputTokens, long OutputTokens) : BackendEvent;
}
