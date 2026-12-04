using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;

namespace Parley.Core.Skills
{
    public sealed record SkillDefinition(string Name, string Description, string? ArgumentHint);

    public sealed record SkillDiagnostic(string Code, string Path);

    public sealed record SkillInvocation(string Name, string Arguments = "");

    public sealed class SkillCatalog
    {
        private const string FeaturePrefix = "skill:";
        private const string RevisionPrefix = "skill-content:";
        private const string ArgumentsToken = "$ARGUMENTS";
        private static readonly Regex Tokens = new(@"\$ARGUMENTS|\$\{CLAUDE_SKILL_DIR\}", RegexOptions.CultureInvariant);
        private readonly Dictionary<string, LoadedSkill> _skills;

        public IReadOnlyList<SkillDefinition> Skills { get; }
        public IReadOnlyList<SkillDiagnostic> Diagnostics { get; }

        internal SkillCatalog(IEnumerable<LoadedSkill> skills, IEnumerable<SkillDiagnostic> diagnostics)
        {
            var ordered = skills.OrderBy(skill => skill.Markdown.Name, StringComparer.Ordinal).ToArray();
            _skills = ordered.ToDictionary(skill => skill.Markdown.Name, StringComparer.Ordinal);
            var definitions = ordered.Select(skill =>
                new SkillDefinition(skill.Markdown.Name, skill.Markdown.Description, skill.Markdown.ArgumentHint));
            var definitionsArray = definitions.ToArray();
            var diagnosticsArray = diagnostics.ToArray();
            Skills = Array.AsReadOnly(definitionsArray);
            Diagnostics = Array.AsReadOnly(diagnosticsArray);
        }

        public static bool IsSkillFeature(string feature) =>
            feature.StartsWith(FeaturePrefix, StringComparison.Ordinal) ||
            feature.StartsWith(RevisionPrefix, StringComparison.Ordinal);

        public SessionCapabilitySnapshot AddCapabilities(SessionCapabilitySnapshot snapshot)
        {
            var builtIn = snapshot.Features.Where(feature => !IsSkillFeature(feature));
            var skillFeatures = _skills.Values.OrderBy(skill => skill.Markdown.Name, StringComparer.Ordinal)
                .SelectMany(skill => new[] { FeaturePrefix + skill.Markdown.Name, RevisionFeature(skill) });
            var features = builtIn.Concat(skillFeatures);
            return new SessionCapabilitySnapshot(snapshot.Tools, features);
        }

        public string PreparePrompt(string prompt, SkillInvocation invocation, SessionCapabilitySnapshot? snapshot = null)
        {
            if (string.IsNullOrEmpty(invocation.Name) || !_skills.TryGetValue(invocation.Name, out var skill))
            {
                throw new AgentBackendException("skill_unavailable", "The selected skill is unavailable.");
            }

            var revision = RevisionFeature(skill);
            var feature = FeaturePrefix + invocation.Name;
            if (snapshot is not null &&
                (!snapshot.Features.Contains(feature, StringComparer.Ordinal) ||
                 !snapshot.Features.Contains(revision, StringComparer.Ordinal)))
            {
                throw new AgentBackendException("skill_capability_mismatch", "The selected skill differs from the session snapshot.");
            }

            var arguments = invocation.Arguments.Trim();
            var body = skill.Markdown.Body;
            var rendered = Tokens.Replace(body, match => match.Value == ArgumentsToken ? arguments : skill.Directory);
            if (arguments.Length > 0 && body.IndexOf(ArgumentsToken, StringComparison.Ordinal) < 0)
            {
                rendered += "\n\nARGUMENTS: " + arguments;
            }

            return rendered + "\n\n" + prompt;
        }

        private static string RevisionFeature(LoadedSkill skill) =>
            RevisionPrefix + skill.Markdown.Name + ":" + skill.Revision;
    }

    internal sealed record LoadedSkill(SkillMarkdown Markdown, string Directory, string Revision);
}
