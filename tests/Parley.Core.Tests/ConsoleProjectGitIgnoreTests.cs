using Microsoft.VisualStudio.TestTools.UnitTesting;
using Parley.ConsoleHost;

namespace Parley.Core.Tests;

[TestClass]
public sealed class ConsoleProjectGitIgnoreTests
{
    [TestMethod]
    [DataRow(false)]
    [DataRow(true)]
    public async Task ConcurrentSessionsProtectTheirProjectWithoutOverwritingIgnoreRules(bool linkedWorktree)
    {
        var directory = Directory.CreateTempSubdirectory("parley-gitignore-");
        try
        {
            var project = directory.FullName;
            var marker = Path.Combine(project, ".git");
            if (linkedWorktree)
            {
                await File.WriteAllTextAsync(marker, "gitdir: ../metadata\n");
            }
            else
            {
                Directory.CreateDirectory(marker);
            }

            var ignore = Path.Combine(project, ".gitignore");
            await File.WriteAllTextAsync(ignore, "# existing\r\n/cache/");
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var attempts = Enumerable.Range(0, 6)
                .Select(_ => Task.Run(() => ConsoleProjectGitIgnore.EnsureAsync(project, deadline.Token)));
            await Task.WhenAll(attempts);
            var create = new[] { "create", project, project, "hello" };
            var result = await ConsoleSessionCommands.RunAsync(create, deadline.Token);

            Assert.AreEqual(0, result);
            var contents = await File.ReadAllTextAsync(ignore);
            Assert.AreEqual("# existing\r\n/cache/\r\n/.parley/\r\n", contents);
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestMethod]
    public async Task RefusesToWriteHistoryIfGitIgnoreCannotBeProtected()
    {
        var directory = Directory.CreateTempSubdirectory("parley-gitignore-");
        try
        {
            var project = directory.FullName;
            Directory.CreateDirectory(Path.Combine(project, ".git"));
            Directory.CreateDirectory(Path.Combine(project, ".gitignore"));
            var create = new[] { "create", project, project, "hello" };

            var result = await ConsoleSessionCommands.RunAsync(create, CancellationToken.None);

            Assert.AreEqual(1, result);
            Assert.IsFalse(Directory.Exists(Path.Combine(project, ".parley")));
        }
        finally
        {
            directory.Delete(true);
        }
    }

    [TestMethod]
    public async Task MissingSessionDoesNotChangeTheProjectsIgnoreFile()
    {
        var directory = Directory.CreateTempSubdirectory("parley-gitignore-");
        try
        {
            var project = directory.FullName;
            Directory.CreateDirectory(Path.Combine(project, ".git"));
            var run = new[] { "run", project, Guid.NewGuid().ToString("D"), "hello" };

            var result = await ConsoleSessionCommands.RunAsync(run, CancellationToken.None);

            Assert.AreEqual(1, result);
            Assert.IsFalse(File.Exists(Path.Combine(project, ".gitignore")));
        }
        finally
        {
            directory.Delete(true);
        }
    }
}
