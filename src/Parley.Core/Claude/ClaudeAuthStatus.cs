namespace Parley.Core.Claude
{
    public sealed record ClaudeAuthStatus(bool LoggedIn, string? AuthMethod, string? ApiProvider);
}
