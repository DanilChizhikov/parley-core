using System;

namespace Parley.Core.Claude
{
    public sealed record ClaudeAttachmentDirectory
    {
        public string Path { get; }

        public ClaudeAttachmentDirectory(string path)
        {
            if (string.IsNullOrWhiteSpace(path) || !System.IO.Path.IsPathFullyQualified(path))
            {
                throw new ArgumentException("An attachment directory must be absolute and canonical.", nameof(path));
            }

            for (var i = 0; i < path.Length; i++)
            {
                if (char.IsControl(path[i]))
                {
                    throw new ArgumentException("An attachment directory cannot contain control characters.", nameof(path));
                }
            }

            var segments = path.Split(System.IO.Path.DirectorySeparatorChar, System.IO.Path.AltDirectorySeparatorChar);
            if (Array.IndexOf(segments, ".") >= 0 || Array.IndexOf(segments, "..") >= 0 ||
                (path[path.Length - 1] == System.IO.Path.DirectorySeparatorChar ||
                    path[path.Length - 1] == System.IO.Path.AltDirectorySeparatorChar) ||
                string.Equals(path, System.IO.Path.GetPathRoot(path), StringComparison.Ordinal) ||
                !string.Equals(path, System.IO.Path.GetFullPath(path), StringComparison.Ordinal))
            {
                throw new ArgumentException("An attachment directory must be absolute, canonical and non-root.", nameof(path));
            }

            Path = path;
        }
    }
}
