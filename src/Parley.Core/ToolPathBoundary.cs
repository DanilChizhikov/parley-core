using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.InteropServices;
using Newtonsoft.Json.Linq;

namespace Parley.Core
{
    internal static class ToolPathBoundary
    {
        internal static IReadOnlyDictionary<string, IReadOnlyList<string>> Resolve(
            string root, IReadOnlyList<string> pathArguments, JObject arguments)
        {
            var result = new Dictionary<string, IReadOnlyList<string>>(StringComparer.Ordinal);
            var prefix = CanonicalDirectory(root);

            if (!EndsInSeparator(prefix))
            {
                prefix += Path.DirectorySeparatorChar;
            }

            for (var i = 0; i < pathArguments.Count; i++)
            {
                var name = pathArguments[i];
                var value = arguments[name];
                if (value is JArray array)
                {
                    var paths = new string[array.Count];
                    for (var j = 0; j < array.Count; j++)
                    {
                        paths[j] = ResolvePath(prefix, array[j]);
                    }

                    result.Add(name, Array.AsReadOnly(paths));
                }
                else
                {
                    var path = ResolvePath(prefix, value);
                    result.Add(name, Array.AsReadOnly(new[] { path }));
                }
            }

            return new ReadOnlyDictionary<string, IReadOnlyList<string>>(result);
        }

        internal static bool EndsInSeparator(string path) =>
            path.Length > 0 && (path[path.Length - 1] == Path.DirectorySeparatorChar || path[path.Length - 1] == Path.AltDirectorySeparatorChar);

        internal static string CanonicalDirectory(string directory)
        {
            if (!Path.IsPathRooted(directory))
            {
                throw new ArgumentException("The working directory must be absolute.");
            }

            var separators = new[] { Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar };
            var originalSegments = directory.Split(separators);
            if (Array.IndexOf(originalSegments, "..") >= 0)
            {
                throw new ArgumentException("The working directory cannot traverse a parent directory.");
            }

            var fullPath = Path.GetFullPath(directory);
            if (RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            {
                var aliases = new[] { "/tmp", "/var", "/etc" };
                for (var i = 0; i < aliases.Length; i++)
                {
                    var alias = aliases[i];
                    if (fullPath == alias || fullPath.StartsWith(alias + "/", StringComparison.Ordinal))
                    {
                        fullPath = "/private" + fullPath;
                        break;
                    }
                }
            }

            var root = Path.GetPathRoot(fullPath)!;
            var segments = fullPath.Substring(root.Length).Split(Path.DirectorySeparatorChar);
            var current = root;
            for (var i = 0; i < segments.Length; i++)
            {
                if (segments[i].Length == 0)
                {
                    continue;
                }

                current = Path.Combine(current, segments[i]);
                VerifyEntry(current, false);
            }

            return current;
        }

        private static string ResolvePath(string root, JToken? value)
        {
            if (value?.Type != JTokenType.String || string.IsNullOrWhiteSpace((string?)value))
            {
                throw new ArgumentException("A path argument must be a non-empty string or an array of paths.");
            }

            var path = (string)value!;
            if (Path.IsPathRooted(path) || path.IndexOf(':') >= 0 || path.IndexOf('\\') >= 0)
            {
                throw new ArgumentException("A tool path must be relative to its working directory.");
            }

            var segments = path.Split('/');
            var current = root;
            for (var i = 0; i < segments.Length; i++)
            {
                var segment = segments[i];
                if (segment.Length == 0 ||
                    string.Equals(segment, ".git", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(segment, ".parley", StringComparison.OrdinalIgnoreCase) ||
                    segment.EndsWith(".", StringComparison.Ordinal) ||
                    segment.EndsWith(" ", StringComparison.Ordinal))
                {
                    throw new ArgumentException("A tool path has an invalid component.");
                }

                current = Path.Combine(current, segment);
                VerifyEntry(current, i == segments.Length - 1);
            }

            return current;
        }

        private static void VerifyEntry(string path, bool isLeaf)
        {
            try
            {
                var attributes = File.GetAttributes(path);
                if ((attributes & FileAttributes.ReparsePoint) != 0 ||
                    (!isLeaf && (attributes & FileAttributes.Directory) == 0))
                {
                    throw new IOException("A tool path crosses a link or a non-directory component.");
                }
            }
            catch (FileNotFoundException) when (isLeaf)
            {
            }
        }
    }
}
