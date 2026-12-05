namespace Parley.Core
{
    public enum TurnStatus : byte
    {
        Completed = 0,
        Cancelled = 1,
        Failed = 2,
        RateLimited = 3,
        TimedOut = 4
    }
}
