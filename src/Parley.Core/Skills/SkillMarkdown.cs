using System;
using System.Collections.Generic;
using System.Text;
using System.Text.RegularExpressions;

namespace Parley.Core.Skills
{
    internal sealed record SkillMarkdown(string Name, string Description, string Body)
    {
        private const string Fence = "---";

        private static readonly Regex NamePattern = new(@"\A[A-Za-z0-9][A-Za-z0-9-]{0,63}\z", RegexOptions.CultureInvariant);

        internal string? ArgumentHint { get; init; }

        internal static SkillMarkdown? Parse(string text)
        {
            var lines = text.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
            if (lines[0].TrimEnd() != Fence)
            {
                return null;
            }

            var end = Array.FindIndex(lines, 1, line => line.TrimEnd() == Fence);
            if (end < 0)
            {
                return null;
            }

            var fields = ReadFields(lines, end);
            var body = string.Join("\n", lines, end + 1, lines.Length - end - 1).TrimEnd().TrimStart('\n');
            if (fields is null || !fields.TryGetValue("name", out var name) || !NamePattern.IsMatch(name) ||
                !fields.TryGetValue("description", out var description) || string.IsNullOrWhiteSpace(description) ||
                string.IsNullOrWhiteSpace(body))
            {
                return null;
            }

            fields.TryGetValue("argument-hint", out var hint);
            return new SkillMarkdown(name, description, body) { ArgumentHint = hint };
        }

        private static Dictionary<string, string>? ReadFields(string[] lines, int end)
        {
            var fields = new Dictionary<string, string>(StringComparer.Ordinal);
            for (var i = 1; i < end;)
            {
                var line = lines[i];
                if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith("#", StringComparison.Ordinal))
                {
                    i++;
                    continue;
                }

                var colon = line.IndexOf(':');
                if (colon <= 0 || char.IsWhiteSpace(line[0]))
                {
                    return null;
                }

                var key = line.Substring(0, colon).TrimEnd();
                var inline = line.Substring(colon + 1).Trim();
                var next = i + 1;
                var known = key is "name" or "description" or "argument-hint";
                if (!known && inline.StartsWith("[", StringComparison.Ordinal))
                {
                    next = SkipFlowSequence(inline, lines, (next, end));
                    if (next < 0)
                    {
                        return null;
                    }
                }

                while (next < end && IsContinuation(lines[next]))
                {
                    next++;
                }

                if (known)
                {
                    var value = ReadScalar(inline, lines, (i + 1, next));
                    if (value is null || fields.ContainsKey(key))
                    {
                        return null;
                    }

                    fields.Add(key, value);
                }

                i = next;
            }

            return fields;
        }

        private static bool IsContinuation(string line) =>
            line.Length == 0 || char.IsWhiteSpace(line[0]) || line.StartsWith("#", StringComparison.Ordinal) ||
            line.StartsWith("- ", StringComparison.Ordinal);

        private static int SkipFlowSequence(string inline, string[] lines, (int Start, int End) range)
        {
            var depth = 0;
            var quote = '\0';
            var line = inline;
            for (var next = range.Start; ; next++)
            {
                for (var i = 0; i < line.Length; i++)
                {
                    var character = line[i];
                    if (quote != '\0')
                    {
                        if (character == '\\' && quote == '"')
                        {
                            i++;
                        }
                        else if (character == '\'' && quote == '\'' && i + 1 < line.Length && line[i + 1] == '\'')
                        {
                            i++;
                        }
                        else if (character == quote)
                        {
                            quote = '\0';
                        }

                        continue;
                    }

                    if (character == '#' && (i == 0 || char.IsWhiteSpace(line[i - 1])))
                    {
                        break;
                    }

                    if (character is '\'' or '"' && (i == 0 || line[i - 1] is '[' or ',' || char.IsWhiteSpace(line[i - 1])))
                    {
                        quote = character;
                    }
                    else if (character == '[')
                    {
                        depth++;
                    }
                    else if (character == ']' && --depth == 0)
                    {
                        return next;
                    }
                }

                if (next == range.End)
                {
                    return -1;
                }

                line = lines[next];
            }
        }

        private static string? ReadScalar(string inline, string[] lines, (int Start, int End) range)
        {
            var value = StripComment(inline);
            var literal = value is "|" or "|-" or "|+";
            var block = literal || value is ">" or ">-" or ">+";
            var parts = new List<string>();
            for (var i = range.Start; i < range.End; i++)
            {
                var line = lines[i];
                if (!block || (line.Length > 0 && !char.IsWhiteSpace(line[0])))
                {
                    if (string.IsNullOrWhiteSpace(line) || line.TrimStart().StartsWith("#", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    return null;
                }

                parts.Add(line.Trim());
            }

            if (block)
            {
                return string.Join(literal ? "\n" : " ", parts).Trim();
            }

            if (value.StartsWith("'", StringComparison.Ordinal) || value.StartsWith("\"", StringComparison.Ordinal))
            {
                return Unquote(value);
            }

            for (var i = 0; i < value.Length; i++)
            {
                if (value[i] == ':' && (i + 1 == value.Length || char.IsWhiteSpace(value[i + 1])))
                {
                    return null;
                }
            }

            return value.Length > 0 && value[0] is ('[' or '{' or '!' or '&' or '*') ? null : value;
        }

        private static string StripComment(string value)
        {
            var quote = value.Length > 0 && value[0] is ('\'' or '"') ? value[0] : '\0';
            for (var i = quote == '\0' ? 0 : 1; i < value.Length; i++)
            {
                var character = value[i];
                if (character == '\\' && quote == '"')
                {
                    i++;
                }
                else if (character == '\'' && quote == '\'' && i + 1 < value.Length && value[i + 1] == '\'')
                {
                    i++;
                }
                else if (character == quote)
                {
                    quote = '\0';
                }
                else if (quote == '\0' && character == '#' && (i == 0 || char.IsWhiteSpace(value[i - 1])))
                {
                    return value.Substring(0, i).TrimEnd();
                }
            }

            return value;
        }

        private static string? Unquote(string value)
        {
            var quote = value[0];
            if (value.Length < 2 || value[value.Length - 1] != quote)
            {
                return null;
            }

            var text = new StringBuilder(value.Length - 2);
            for (var i = 1; i < value.Length - 1; i++)
            {
                var character = value[i];
                if (quote == '"' && character == '\\')
                {
                    if (++i == value.Length - 1)
                    {
                        return null;
                    }

                    character = value[i] switch
                    {
                        'n' => '\n',
                        'r' => '\r',
                        't' => '\t',
                        _ => value[i]
                    };
                }
                else if (character == quote)
                {
                    if (quote != '\'' || ++i == value.Length - 1 || value[i] != quote)
                    {
                        return null;
                    }
                }

                text.Append(character);
            }

            return text.ToString();
        }
    }
}
