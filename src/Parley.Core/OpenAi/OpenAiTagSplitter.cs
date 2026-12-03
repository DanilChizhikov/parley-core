using System;

namespace Parley.Core.OpenAi
{
    internal sealed class OpenAiTagSplitter
    {
        private readonly string _openingTag;
        private readonly string _closingTag;
        private string _pending = string.Empty;
        private bool _inside;

        public OpenAiTagSplitter(string openingTag, string closingTag)
        {
            _openingTag = openingTag;
            _closingTag = closingTag;
        }

        public void Feed(string text, Action<bool, string> emit, Action? closed = null)
        {
            var remaining = _pending + text;
            _pending = string.Empty;
            var offset = 0;
            while (offset < remaining.Length)
            {
                var tag = _inside ? _closingTag : _openingTag;
                var index = remaining.IndexOf(tag, offset, StringComparison.Ordinal);
                if (index >= 0)
                {
                    Emit(remaining, (offset, index - offset), emit);
                    if (_inside)
                    {
                        closed?.Invoke();
                    }

                    _inside = !_inside;
                    offset = index + tag.Length;
                    continue;
                }

                var length = remaining.Length - offset;
                var keep = Math.Min(tag.Length - 1, length);
                while (keep > 0 && string.CompareOrdinal(remaining, remaining.Length - keep, tag, 0, keep) != 0)
                {
                    keep--;
                }

                Emit(remaining, (offset, length - keep), emit);
                _pending = remaining.Substring(remaining.Length - keep);
                break;
            }
        }

        public void Flush(Action<bool, string> emit, Action? unfinished = null)
        {
            Emit(_pending, (0, _pending.Length), emit);
            if (_inside)
            {
                unfinished?.Invoke();
            }

            _pending = string.Empty;
        }

        private void Emit(string text, (int Offset, int Length) range, Action<bool, string> emit)
        {
            if (range.Length > 0)
            {
                var piece = text.Substring(range.Offset, range.Length);
                emit(_inside, piece);
            }
        }
    }
}
