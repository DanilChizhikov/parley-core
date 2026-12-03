namespace Parley.Core
{
    public sealed record BackendNotice(string Code, string Message) : BackendEvent;
}
