using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Parley.Core.Skills
{
    public sealed class SkillCatalogLoader
    {
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private readonly ISkillFiles _files;

        public SkillCatalogLoader(ISkillFiles files)
        {
            _files = files ?? throw new ArgumentNullException(nameof(files));
        }

        public async ValueTask<SkillCatalog> LoadAsync(SkillCatalogPaths paths, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var global = new Scope("global", paths.GlobalRoot);
            var projectRoot = Path.Combine(paths.ProjectRoot, ".parley", "skills");
            var project = new Scope("project", projectRoot);
            await LoadScopeAsync(global, cancellationToken).ConfigureAwait(false);
            await LoadScopeAsync(project, cancellationToken).ConfigureAwait(false);
            var skills = new Dictionary<string, LoadedSkill>(global.Skills, StringComparer.Ordinal);
            foreach (var entry in project.Skills)
            {
                skills[entry.Key] = entry.Value;
            }

            var diagnostics = global.Diagnostics.Concat(project.Diagnostics);
            return new SkillCatalog(skills.Values, diagnostics);
        }

        private async ValueTask LoadScopeAsync(Scope scope, CancellationToken token)
        {
            if (scope.Root is not { } root)
            {
                return;
            }

            string[] directories;
            try
            {
                var listed = _files.ListDirectories(root);
                directories = listed.OrderBy(path => path, StringComparer.Ordinal).ToArray();
            }
            catch (Exception error) when (error is DirectoryNotFoundException or FileNotFoundException)
            {
                return;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                scope.Report("skill_root_unreadable", root);
                return;
            }

            for (var i = 0; i < directories.Length; i++)
            {
                token.ThrowIfCancellationRequested();
                await LoadSkillAsync(scope, directories[i], token).ConfigureAwait(false);
            }
        }

        private async ValueTask LoadSkillAsync(Scope scope, string directory, CancellationToken token)
        {
            var path = Path.Combine(directory, "SKILL.md");
            try
            {
                await using var stream = await _files.OpenReadAsync(path, token).ConfigureAwait(false);
                using var reader = new StreamReader(stream, Utf8, detectEncodingFromByteOrderMarks: false, bufferSize: 4096, leaveOpen: true);
                var text = await ReadAsync(reader, token).ConfigureAwait(false);
                token.ThrowIfCancellationRequested();
                var markdown = SkillMarkdown.Parse(text);
                if (markdown is null)
                {
                    scope.Report("skill_invalid", path);
                    return;
                }

                var folder = Path.GetFileName(directory);
                var revision = Revision(scope.Name, folder, text);
                var skill = new LoadedSkill(markdown, directory, revision);
                if (scope.Duplicates.Contains(markdown.Name) || scope.Skills.ContainsKey(markdown.Name))
                {
                    if (scope.Skills.TryGetValue(markdown.Name, out var earlier))
                    {
                        var earlierPath = Path.Combine(earlier.Directory, "SKILL.md");
                        scope.Report("skill_duplicate", earlierPath);
                        scope.Skills.Remove(markdown.Name);
                        scope.Duplicates.Add(markdown.Name);
                    }

                    scope.Report("skill_duplicate", path);
                    return;
                }

                scope.Skills.Add(markdown.Name, skill);
            }
            catch (Exception error) when (error is FileNotFoundException or DirectoryNotFoundException)
            {
            }
            catch (DecoderFallbackException)
            {
                scope.Report("skill_invalid", path);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                scope.Report("skill_unreadable", path);
            }
        }

        private static async ValueTask<string> ReadAsync(StreamReader reader, CancellationToken token)
        {
            var text = new StringBuilder();
            Memory<char> buffer = new char[4096];
            int count;
            while ((count = await reader.ReadAsync(buffer, token).ConfigureAwait(false)) > 0)
            {
                text.Append(buffer.Span.Slice(0, count));
            }

            return text.ToString();
        }

        private static string Revision(string scope, string folder, string text)
        {
            using var hash = SHA256.Create();
            var normalized = text.TrimStart('\uFEFF').Replace("\r\n", "\n").Replace('\r', '\n');
            var input = Utf8.GetBytes(scope + "\0" + folder + "\0" + normalized);
            var digest = hash.ComputeHash(input);
            return BitConverter.ToString(digest).Replace("-", string.Empty).ToLowerInvariant();
        }

        private sealed class Scope
        {
            internal string Name { get; }
            internal string? Root { get; }
            internal Dictionary<string, LoadedSkill> Skills { get; } = new(StringComparer.Ordinal);
            internal HashSet<string> Duplicates { get; } = new(StringComparer.Ordinal);
            internal List<SkillDiagnostic> Diagnostics { get; } = new();

            internal Scope(string name, string? root)
            {
                Name = name;
                Root = root;
            }

            internal void Report(string code, string path)
            {
                var diagnostic = new SkillDiagnostic(code, path);
                Diagnostics.Add(diagnostic);
            }
        }
    }
}
