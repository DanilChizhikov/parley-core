namespace Parley.Core
{
    public sealed record ToolPlanItem(string Text, string? Status, string? ActiveForm)
    {
        public string? Id { get; init; }
    }
}
