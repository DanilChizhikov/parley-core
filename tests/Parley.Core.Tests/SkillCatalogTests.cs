using System.Runtime.InteropServices;
using System.Text;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Parley.ConsoleHost;
using Parley.Core.Skills;

namespace Parley.Core.Tests;

[TestClass]
public sealed class SkillCatalogTests
{
    [TestMethod]
    public async Task LoadsSkillWithMultilineUnityMetadata()
    {
        var project = Path.Combine(Path.GetTempPath(), "project");
        var local = Path.Combine(project, ".parley", "skills");
        var paths = new SkillCatalogPaths(project);
        var files = new MemorySkillFiles();
        const string document = """
            ---
            name: orchestrator
            allowed_targets: [
              "reviewer]", # brackets in quoted values are literal
              worker
            ]
            description: Coordinates work
            ---
            Review the changes.
            """;
        files.Add(local, "orchestrator", document);
        var loader = new SkillCatalogLoader(files);

        var catalog = await loader.LoadAsync(paths, CancellationToken.None);

        Assert.AreEqual(0, catalog.Diagnostics.Count);
        var skill = catalog.Skills.Single();
        Assert.AreEqual("orchestrator", skill.Name);
        Assert.AreEqual("Coordinates work", skill.Description);
    }

    [TestMethod]
    public async Task ResolvesScopesByOrdinalNameAndRejectsAllSameScopeDuplicates()
    {
        var project = Path.Combine(Path.GetTempPath(), "project");
        var global = Path.Combine(Path.GetTempPath(), "global");
        var paths = new SkillCatalogPaths(project, global);
        var local = Path.Combine(project, ".parley", "skills");
        var files = new MemorySkillFiles();
        var globalSame = Document("same", "global");
        var globalRetained = Document("retained", "global retained");
        var capital = Document("Zed", "capital");
        var projectSame = Document("same", "project");
        var firstDuplicate = Document("retained", "duplicate 1");
        var secondDuplicate = Document("retained", "duplicate 2");
        var lower = Document("zed", "lowercase");
        files.Add(global, "q", globalSame);
        files.Add(global, "a", globalRetained);
        files.Add(global, "b", capital);
        files.Add(local, "b", projectSame);
        files.Add(local, "a", "---\nname: retained\n---\nInvalid.");
        files.Add(local, "m", firstDuplicate);
        files.Add(local, "n", secondDuplicate);
        files.Add(local, "p", lower);
        files.Deny(local, "x");
        var loader = new SkillCatalogLoader(files);

        var catalog = await loader.LoadAsync(paths, CancellationToken.None);

        var expectedNames = new[] { "Zed", "retained", "same", "zed" };
        var names = catalog.Skills.Select(skill => skill.Name).ToArray();
        CollectionAssert.AreEqual(expectedNames, names);
        var expectedDiagnostics = new[] { "skill_invalid", "skill_duplicate", "skill_duplicate", "skill_unreadable" };
        var diagnostics = catalog.Diagnostics.Select(diagnostic => diagnostic.Code).ToArray();
        CollectionAssert.AreEqual(expectedDiagnostics, diagnostics);
        var invocation = new SkillInvocation("same");
        var projectPrompt = catalog.PreparePrompt("question", invocation);
        Assert.AreEqual("project\n\nquestion", projectPrompt);
        invocation = new SkillInvocation("retained");
        var globalPrompt = catalog.PreparePrompt("question", invocation);
        Assert.AreEqual("global retained\n\nquestion", globalPrompt);
    }

    [TestMethod]
    public async Task RendersArgumentsAndDirectoryInOnePassAndDetectsMissingSkill()
    {
        var project = Path.Combine(Path.GetTempPath(), "project");
        var local = Path.Combine(project, ".parley", "skills");
        var files = new MemorySkillFiles();
        var source = """
            ---
            name: Verify # display name
            description: >-
              Check the requested
              item.
            argument-hint: 'it''s a path # literal'
            ---

            Folder: ${CLAUDE_SKILL_DIR}
            Value: $ARGUMENTS
            """;
        var directory = files.Add(local, "$ARGUMENTS", source);
        var appended = Document("append", "No arguments token.");
        files.Add(local, "append", appended);
        var paths = new SkillCatalogPaths(project);
        var loader = new SkillCatalogLoader(files);
        var catalog = await loader.LoadAsync(paths, CancellationToken.None);
        var invocation = new SkillInvocation("Verify", "  $(touch marker) ${CLAUDE_SKILL_DIR} $ARGUMENTS  ");
        var tools = Array.Empty<string>();
        var features = new[] { "approvals" };
        var snapshot = new SessionCapabilitySnapshot(tools, features);
        var capabilities = catalog.AddCapabilities(snapshot);

        var rendered = catalog.PreparePrompt("Question", invocation, capabilities);
        Assert.AreEqual($"Folder: {directory}\nValue: $(touch marker) ${{CLAUDE_SKILL_DIR}} $ARGUMENTS\n\nQuestion", rendered);
        Assert.AreEqual("Check the requested item.", catalog.Skills[0].Description);
        Assert.AreEqual("it's a path # literal", catalog.Skills[0].ArgumentHint);
        invocation = new SkillInvocation("append", "raw");
        var withArguments = catalog.PreparePrompt("Question", invocation);
        Assert.AreEqual("No arguments token.\n\nARGUMENTS: raw\n\nQuestion", withArguments);
        invocation = new SkillInvocation("verify");
        var missing = Assert.ThrowsExactly<AgentBackendException>(() => catalog.PreparePrompt("Question", invocation));
        Assert.AreEqual("skill_unavailable", missing.Code);
    }

    [TestMethod]
    public async Task MissingRootsAndNonSkillFoldersAreEmpty()
    {
        var root = Path.Combine(Path.GetTempPath(), "project");
        var local = Path.Combine(root, ".parley", "skills");
        var files = new MemorySkillFiles();
        files.Add(local, "ordinary", null);
        var absent = Path.Combine(root, "absent");
        var paths = new SkillCatalogPaths(root, absent);
        var loader = new SkillCatalogLoader(files);

        var catalog = await loader.LoadAsync(paths, CancellationToken.None);

        Assert.IsEmpty(catalog.Skills);
        Assert.IsEmpty(catalog.Diagnostics);
    }

    [TestMethod]
    public async Task ConsoleFileReaderRejectsLinkedFoldersFilesAndRoots()
    {
        if (OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Symbolic link creation requires developer mode or an elevated account.");
        }

        var sandbox = Directory.CreateTempSubdirectory("parley-skills-links-");
        try
        {
            var project = Path.Combine(sandbox.FullName, "project");
            var local = Path.Combine(project, ".parley", "skills");
            var outside = Path.Combine(sandbox.FullName, "outside");
            var outsideSkill = Path.Combine(outside, "external");
            var outsideFile = Path.Combine(outsideSkill, "SKILL.md");
            Directory.CreateDirectory(outsideSkill);
            var text = Document("outside", "External content.");
            await File.WriteAllTextAsync(outsideFile, text);

            var linkedFileFolder = Path.Combine(local, "linked-file");
            Directory.CreateDirectory(linkedFileFolder);
            var linkedFolder = Path.Combine(local, "linked-folder");
            var linkedFile = Path.Combine(linkedFileFolder, "SKILL.md");
            var linkedRoot = Path.Combine(sandbox.FullName, "global");
            Directory.CreateSymbolicLink(linkedFolder, outsideSkill);
            File.CreateSymbolicLink(linkedFile, outsideFile);
            Directory.CreateSymbolicLink(linkedRoot, outside);

            var paths = new SkillCatalogPaths(project, linkedRoot);
            var files = new ConsoleSkillFiles();
            var loader = new SkillCatalogLoader(files);
            var catalog = await loader.LoadAsync(paths, CancellationToken.None);

            Assert.IsEmpty(catalog.Skills);
            var expected = new[] { "skill_root_unreadable", "skill_unreadable", "skill_unreadable" };
            var diagnostics = catalog.Diagnostics.Select(diagnostic => diagnostic.Code).ToArray();
            CollectionAssert.AreEqual(expected, diagnostics);
        }
        finally
        {
            sandbox.Delete(true);
        }
    }

    [TestMethod]
    public async Task InvalidPlainFrontmatterDoesNotOverrideGlobalSkill()
    {
        var project = Path.Combine(Path.GetTempPath(), "project");
        var global = Path.Combine(Path.GetTempPath(), "global");
        var paths = new SkillCatalogPaths(project, global);
        var local = Path.Combine(project, ".parley", "skills");
        var files = new MemorySkillFiles();
        var fallback = Document("inspect", "Global instructions.");
        files.Add(global, "inspect", fallback);
        files.Add(local, "inspect", "---\nname: inspect\ndescription: broken: value\n---\nInvalid.");
        var loader = new SkillCatalogLoader(files);

        var catalog = await loader.LoadAsync(paths, CancellationToken.None);

        var invocation = new SkillInvocation("inspect");
        var prompt = catalog.PreparePrompt("Question", invocation);
        Assert.AreEqual("Global instructions.\n\nQuestion", prompt);
        Assert.AreEqual("skill_invalid", catalog.Diagnostics.Single().Code);
    }

    [TestMethod]
    public async Task ConsoleRejectsSkillFifoWithoutWaitingForAWriter()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Named pipe fixture requires macOS or Linux.");
        }

        var sandbox = Directory.CreateTempSubdirectory("parley-skills-fifo-");
        try
        {
            var project = sandbox.FullName;
            var skill = Path.Combine(project, ".parley", "skills", "pipe");
            var file = Path.Combine(skill, "SKILL.md");
            Directory.CreateDirectory(skill);
            Assert.AreEqual(0, MakeFifo(file, 0x180));
            var paths = new SkillCatalogPaths(project);
            var files = new ConsoleSkillFiles();
            var loader = new SkillCatalogLoader(files);
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            var token = deadline.Token;

            var load = Task.Run(async () => await loader.LoadAsync(paths, token), token);
            var catalog = await load.WaitAsync(token);

            Assert.IsEmpty(catalog.Skills);
            var diagnostic = catalog.Diagnostics.Single();
            Assert.AreEqual("skill_unreadable", diagnostic.Code);
            Assert.AreEqual(file, diagnostic.Path);
        }
        finally
        {
            sandbox.Delete(true);
        }
    }

    [TestMethod]
    public async Task ConcurrentLinkReplacementNeverReadsTheLinkTarget()
    {
        if (!OperatingSystem.IsMacOS() && !OperatingSystem.IsLinux())
        {
            Assert.Inconclusive("Symbolic link replacement fixture requires macOS or Linux.");
        }

        var sandbox = Directory.CreateTempSubdirectory("parley-skill-swap-");
        try
        {
            var root = sandbox.FullName;
            var skill = Path.Combine(root, "skill");
            Directory.CreateDirectory(skill);
            var file = Path.Combine(skill, "SKILL.md");
            var staging = Path.Combine(skill, "staging");
            var outside = Path.Combine(root, "outside");
            await File.WriteAllTextAsync(outside, "outside");
            await File.WriteAllTextAsync(file, "inside");
            var files = new ConsoleSkillFiles();
            using var stop = new CancellationTokenSource();
            using var started = new SemaphoreSlim(0);
            var writer = Task.Run(async () =>
            {
                File.CreateSymbolicLink(staging, outside);
                File.Move(staging, file, overwrite: true);
                started.Release();
                while (!stop.IsCancellationRequested)
                {
                    await File.WriteAllTextAsync(staging, "inside");
                    File.Move(staging, file, overwrite: true);
                    File.CreateSymbolicLink(staging, outside);
                    File.Move(staging, file, overwrite: true);
                }
            });

            try
            {
                var observedFirstSwap = await started.WaitAsync(TimeSpan.FromSeconds(5));
                Assert.IsTrue(observedFirstSwap);
                for (var i = 0; i < 256; i++)
                {
                    Stream stream;
                    try
                    {
                        stream = await files.OpenReadAsync(file, CancellationToken.None);
                    }
                    catch (IOException)
                    {
                        continue;
                    }

                    using (stream)
                    using (var reader = new StreamReader(stream))
                    {
                        var text = await reader.ReadToEndAsync();
                        Assert.AreEqual("inside", text);
                    }
                }
            }
            finally
            {
                stop.Cancel();
                await writer;
            }
        }
        finally
        {
            sandbox.Delete(true);
        }
    }

    [DllImport("libc", EntryPoint = "mkfifo")]
    private static extern int MakeFifo([MarshalAs(UnmanagedType.LPUTF8Str)] string path, uint mode);

    private static string Document(string name, string body) => $"---\nname: {name}\ndescription: Describe {name}\n---\n{body}";

    private sealed class MemorySkillFiles : ISkillFiles
    {
        private readonly Dictionary<string, List<string>> _roots = new(StringComparer.Ordinal);
        private readonly Dictionary<string, string> _files = new(StringComparer.Ordinal);
        private readonly HashSet<string> _denied = new(StringComparer.Ordinal);

        internal string Add(string root, string folder, string? text)
        {
            var directory = Path.Combine(root, folder);
            if (!_roots.TryGetValue(root, out var entries))
            {
                entries = [];
                _roots.Add(root, entries);
            }

            entries.Add(directory);
            if (text is not null)
            {
                var path = Path.Combine(directory, "SKILL.md");
                _files.Add(path, text);
            }

            return directory;
        }

        internal void Deny(string root, string folder)
        {
            var directory = Add(root, folder, null);
            var path = Path.Combine(directory, "SKILL.md");
            _denied.Add(path);
        }

        public IReadOnlyList<string> ListDirectories(string root)
        {
            return _roots.TryGetValue(root, out var entries) ? entries : throw new DirectoryNotFoundException();
        }

        public ValueTask<Stream> OpenReadAsync(string file, CancellationToken cancellationToken)
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (_denied.Contains(file))
            {
                throw new UnauthorizedAccessException("fixture");
            }

            if (!_files.TryGetValue(file, out var text))
            {
                throw new FileNotFoundException();
            }

            var bytes = Encoding.UTF8.GetBytes(text);
            Stream stream = new MemoryStream(bytes);
            return ValueTask.FromResult(stream);
        }
    }
}
