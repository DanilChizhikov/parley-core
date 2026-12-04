using System.Diagnostics;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Parley.ConsoleHost;

namespace Parley.Core.Tests;

[TestClass]
public sealed class WindowsConsoleSkillFilesTests
{
    [TestMethod]
    public async Task EnumeratesDirectoriesAndReadsARegularFile()
    {
        RequireWindows();
        var sandbox = Directory.CreateTempSubdirectory("parley-win-skills-");
        try
        {
            var root = sandbox.FullName;
            var skill = Path.Combine(root, "пример");
            var file = Path.Combine(skill, "SKILL.md");
            var otherFile = Path.Combine(root, "ignored.md");
            Directory.CreateDirectory(skill);
            await File.WriteAllTextAsync(file, "Skill contents");
            await File.WriteAllTextAsync(otherFile, "Not a directory");

            var files = new ConsoleSkillFiles();
            var directories = files.ListDirectories(root);
            Assert.AreEqual(skill, directories.Single());
            var innerDirectories = files.ListDirectories(skill);
            Assert.IsEmpty(innerDirectories);

            using (var stream = await files.OpenReadAsync(file, CancellationToken.None))
            using (var reader = new StreamReader(stream))
            {
                var text = await reader.ReadToEndAsync();
                Assert.AreEqual("Skill contents", text);
            }

            await Assert.ThrowsAsync<IOException>(async () => await files.OpenReadAsync(skill, CancellationToken.None));
            var missing = otherFile + ".missing";
            await Assert.ThrowsExactlyAsync<FileNotFoundException>(
                async () => await files.OpenReadAsync(missing, CancellationToken.None));

            using var cancelled = new CancellationTokenSource();
            cancelled.Cancel();
            var token = cancelled.Token;
            await Assert.ThrowsAsync<OperationCanceledException>(async () => await files.OpenReadAsync(file, token));
            File.Delete(file);
            Directory.Delete(skill);
        }
        finally
        {
            sandbox.Delete(true);
        }
    }

    [TestMethod]
    public async Task RejectsJunctionAsRootOrAncestor()
    {
        RequireWindows();
        var sandbox = Directory.CreateTempSubdirectory("parley-win-junction-");
        try
        {
            var root = sandbox.FullName;
            var outside = Path.Combine(root, "outside");
            var link = Path.Combine(root, "link");
            var outsideFile = Path.Combine(outside, "SKILL.md");
            var linkedFile = Path.Combine(link, "SKILL.md");
            Directory.CreateDirectory(outside);
            await File.WriteAllTextAsync(outsideFile, "Outside contents");
            await CreateJunctionAsync(root);

            var files = new ConsoleSkillFiles();
            await Assert.ThrowsAsync<IOException>(async () => await files.OpenReadAsync(linkedFile, CancellationToken.None));
            Assert.Throws<IOException>(() => files.ListDirectories(link));
        }
        finally
        {
            sandbox.Delete(true);
        }
    }

    [TestMethod]
    public async Task RejectsFileSymbolicLink()
    {
        RequireWindows();
        var sandbox = Directory.CreateTempSubdirectory("parley-win-file-link-");
        try
        {
            var root = sandbox.FullName;
            var file = Path.Combine(root, "file");
            var link = Path.Combine(root, "link");
            await File.WriteAllTextAsync(file, "Outside contents");
            try
            {
                File.CreateSymbolicLink(link, file);
            }
            catch (UnauthorizedAccessException)
            {
                Assert.Inconclusive("A Windows file link requires developer mode or permission to create symbolic links.");
            }
            catch (IOException error) when ((error.HResult & 0xFFFF) == 1314)
            {
                Assert.Inconclusive("A Windows file link requires developer mode or permission to create symbolic links.");
            }

            var files = new ConsoleSkillFiles();
            await Assert.ThrowsAsync<IOException>(async () => await files.OpenReadAsync(link, CancellationToken.None));
        }
        finally
        {
            sandbox.Delete(true);
        }
    }

    [TestMethod]
    [DataRow(@"\\.\pipe\parley-skill-pipe")]
    [DataRow(@"\\?\UNC\localhost\pipe\parley-skill-pipe")]
    [DataRow(@"\\localhost\mailslot\parley-skill-slot")]
    public async Task RejectsDeviceNamespaces(string path)
    {
        RequireWindows();
        var files = new ConsoleSkillFiles();
        await Assert.ThrowsExactlyAsync<IOException>(async () => await files.OpenReadAsync(path, CancellationToken.None));
    }

    private static void RequireWindows()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Inconclusive("Windows skill file access requires Windows.");
        }
    }

    private static async Task CreateJunctionAsync(string root)
    {
        var command = Path.Combine(Environment.SystemDirectory, "cmd.exe");
        var info = new ProcessStartInfo(command, "/d /c mklink /J link outside")
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        using var process = Process.Start(info)!;
        var timeout = TimeSpan.FromSeconds(10);
        using var deadline = new CancellationTokenSource(timeout);
        await process.WaitForExitAsync(deadline.Token);
        var output = await process.StandardOutput.ReadToEndAsync();
        var error = await process.StandardError.ReadToEndAsync();
        Assert.AreEqual(0, process.ExitCode, output + error);
    }
}
