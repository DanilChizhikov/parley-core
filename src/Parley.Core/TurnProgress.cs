namespace Parley.Core
{
    public sealed record TurnProgress(string Stage, double? Fraction = null) : BackendEvent;
}
