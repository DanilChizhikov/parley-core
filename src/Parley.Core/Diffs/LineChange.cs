namespace Parley.Core.Diffs
{
    public readonly struct LineChange
    {
        public ChangeKind Kind { get; }
        public string Text { get; }
        public int OldNumber { get; }
        public int NewNumber { get; }

        internal LineChange(ChangeKind kind, string text, (int Old, int New) numbers)
        {
            Kind = kind;
            Text = text;
            OldNumber = numbers.Old;
            NewNumber = numbers.New;
        }
    }
}
