using Newtonsoft.Json;
using Parley.Core;
using Parley.Core.Skills;

namespace Parley.ConsoleHost;

internal static class ConsoleSkills
{
    internal static async ValueTask<SkillCatalog> LoadAsync(string project, string? global, CancellationToken token)
    {
        var projectRoot = Path.GetFullPath(project);
        var globalRoot = global is null ? null : Path.GetFullPath(global);
        var paths = new SkillCatalogPaths(projectRoot, globalRoot);
        var files = new ConsoleSkillFiles();
        var loader = new SkillCatalogLoader(files);
        var catalog = await loader.LoadAsync(paths, token);
        for (var i = 0; i < catalog.Diagnostics.Count; i++)
        {
            var diagnostic = catalog.Diagnostics[i];
            var path = JsonConvert.ToString(diagnostic.Path);
            Console.Error.WriteLine($"Skill {diagnostic.Code}: {path}.");
        }

        return catalog;
    }

    internal static string PreparePrompt(
        ConsoleSessionOptions options, SkillCatalog catalog, SessionCapabilitySnapshot? snapshot = null)
    {
        if (options.Skill is not { } invocation)
        {
            return options.Prompt;
        }

        return catalog.PreparePrompt(options.Prompt, invocation, snapshot);
    }
}
