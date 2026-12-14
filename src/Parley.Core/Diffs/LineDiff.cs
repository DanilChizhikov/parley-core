using System;
using System.Collections.Generic;

namespace Parley.Core.Diffs
{
    public static class LineDiff
    {
        private const int MaxEditDistance = 1000;

        public static string[] Split(string? text) =>
            string.IsNullOrEmpty(text) ? Array.Empty<string>() : text.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');

        public static IReadOnlyList<LineChange> Compute(string[] oldLines, string[] newLines)
        {
            var prefix = 0;
            while (prefix < oldLines.Length && prefix < newLines.Length && oldLines[prefix] == newLines[prefix])
            {
                prefix++;
            }

            var suffix = 0;
            while (suffix < oldLines.Length - prefix && suffix < newLines.Length - prefix &&
                oldLines[oldLines.Length - 1 - suffix] == newLines[newLines.Length - 1 - suffix])
            {
                suffix++;
            }

            var result = new List<LineChange>();
            for (var index = 0; index < prefix; index++)
            {
                var context = new LineChange(ChangeKind.Context, oldLines[index], (index + 1, index + 1));
                result.Add(context);
            }

            var left = new ArraySegment<string>(oldLines, prefix, oldLines.Length - prefix - suffix);
            var right = new ArraySegment<string>(newLines, prefix, newLines.Length - prefix - suffix);
            var oldIndex = prefix;
            var newIndex = prefix;
            var operations = Myers(left, right);
            for (var index = 0; index < operations.Count; index++)
            {
                switch (operations[index])
                {
                    case ChangeKind.Context:
                        var context = new LineChange(ChangeKind.Context, oldLines[oldIndex], (++oldIndex, ++newIndex));
                        result.Add(context);
                        break;
                    case ChangeKind.Removed:
                        var removed = new LineChange(ChangeKind.Removed, oldLines[oldIndex], (++oldIndex, 0));
                        result.Add(removed);
                        break;
                    default:
                        var added = new LineChange(ChangeKind.Added, newLines[newIndex], (0, ++newIndex));
                        result.Add(added);
                        break;
                }
            }

            for (var index = 0; index < suffix; index++)
            {
                var context = new LineChange(ChangeKind.Context, oldLines[oldIndex], (++oldIndex, ++newIndex));
                result.Add(context);
            }

            return result;
        }

        public static IReadOnlyList<(int Start, int End)> Hunks<T>(
            IReadOnlyList<T> lines, Func<T, bool> changed, int context = 3)
        {
            if (context < 0)
            {
                throw new ArgumentOutOfRangeException(nameof(context));
            }

            var ranges = new List<(int Start, int End)>();
            for (var index = 0; index < lines.Count; index++)
            {
                if (!changed(lines[index]))
                {
                    continue;
                }

                var start = Math.Max(0, index - context);
                var end = index + Math.Min(context, lines.Count - 1 - index);
                var last = ranges.Count - 1;
                if (last >= 0 && start <= ranges[last].End + 1)
                {
                    ranges[last] = (ranges[last].Start, end);
                }
                else
                {
                    ranges.Add((start, end));
                }
            }

            return ranges;
        }

        private static List<ChangeKind> Replace(int deleted, int inserted)
        {
            var operations = new List<ChangeKind>(deleted + inserted);
            for (var index = 0; index < deleted; index++)
            {
                operations.Add(ChangeKind.Removed);
            }

            for (var index = 0; index < inserted; index++)
            {
                operations.Add(ChangeKind.Added);
            }

            return operations;
        }

        private static List<ChangeKind> Myers(ArraySegment<string> left, ArraySegment<string> right)
        {
            var n = left.Count;
            var m = right.Count;
            if (n == 0 || m == 0 || n + m > MaxEditDistance * 16)
            {
                return Replace(n, m);
            }

            var max = Math.Min(n + m, MaxEditDistance);
            var offset = max;
            var v = new int[2 * max + 2];
            var trace = new List<int[]>();
            var finalD = -1;
            for (var d = 0; d <= max && finalD < 0; d++)
            {
                trace.Add((int[])v.Clone());
                for (var k = -d; k <= d; k += 2)
                {
                    var x = k == -d || (k != d && v[offset + k - 1] < v[offset + k + 1]) ? v[offset + k + 1] : v[offset + k - 1] + 1;
                    var y = x - k;
                    while (x < n && y < m && left[x] == right[y])
                    {
                        x++;
                        y++;
                    }

                    v[offset + k] = x;
                    if (x >= n && y >= m)
                    {
                        finalD = d;
                        break;
                    }
                }
            }

            if (finalD < 0)
            {
                return Replace(n, m);
            }

            var operations = new List<ChangeKind>();
            var cx = n;
            var cy = m;
            for (var d = finalD; d >= 0; d--)
            {
                var previous = trace[d];
                var k = cx - cy;
                var previousK = k == -d || (k != d && previous[offset + k - 1] < previous[offset + k + 1]) ? k + 1 : k - 1;
                var previousX = d == 0 ? 0 : previous[offset + previousK];
                var previousY = d == 0 ? 0 : previousX - previousK;
                while (cx > previousX && cy > previousY)
                {
                    operations.Add(ChangeKind.Context);
                    cx--;
                    cy--;
                }

                if (d > 0)
                {
                    if (cx == previousX)
                    {
                        operations.Add(ChangeKind.Added);
                        cy--;
                    }
                    else
                    {
                        operations.Add(ChangeKind.Removed);
                        cx--;
                    }
                }
            }

            operations.Reverse();
            return operations;
        }
    }
}
