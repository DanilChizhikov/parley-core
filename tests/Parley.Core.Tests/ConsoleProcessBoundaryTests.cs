using Microsoft.VisualStudio.TestTools.UnitTesting;
using Parley.ConsoleHost;

namespace Parley.Core.Tests;

[TestClass]
public sealed class ConsoleProcessBoundaryTests
{
    [TestMethod]
    public async Task ProcessUsesRequestedDirectoryAndTerminationClosesDescendantPipe()
    {
        var parentDirectory = Environment.CurrentDirectory;
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        var token = timeout.Token;
        var root = Directory.CreateTempSubdirectory("parley-process-");
        try
        {
            var cwd = root.CreateSubdirectory("project with spaces").FullName;
            var request = CreateRequest(cwd);
            var runner = new ConsoleProcessRunner();
            await using var running = await runner.StartAsync(request, token);
            using var output = new StreamReader(running.StandardOutput, leaveOpen: true);
            var first = await output.ReadLineAsync(token).AsTask().WaitAsync(token);
            var ready = await output.ReadLineAsync(token).AsTask().WaitAsync(token);
            var files = ConsoleFileSystem.Instance;
            Assert.IsNotNull(first);
            var expected = files.NormalizeSystemAliases(cwd);
            var actual = files.NormalizeSystemAliases(first);
            Assert.AreEqual(expected, actual);
            Assert.AreEqual("ready", ready);
            Assert.AreEqual(parentDirectory, Environment.CurrentDirectory);

            await running.TerminateAsync(token);
            var tail = await output.ReadToEndAsync(token).WaitAsync(token);
            Assert.AreEqual(string.Empty, tail);
            await running.DisposeAsync();
            Assert.ThrowsExactly<ObjectDisposedException>(() => running.StandardInput.WriteByte(0));
            Assert.ThrowsExactly<ObjectDisposedException>(() => running.StandardOutput.ReadByte());
            Assert.ThrowsExactly<ObjectDisposedException>(() => running.StandardError.ReadByte());
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    private static ProcessRequest CreateRequest(string cwd)
    {
        if (OperatingSystem.IsWindows())
        {
            const string command = "$ErrorActionPreference='Stop'; $PWD.ProviderPath; " +
                "$child=Start-Process powershell.exe -ArgumentList '-NoProfile','-Command','Start-Sleep -Seconds 120' " +
                "-NoNewWindow -PassThru; 'ready'; $child.WaitForExit()";
            string[] arguments = ["-NoProfile", "-Command", command];
            return new ProcessRequest("powershell.exe", arguments, cwd);
        }

        const string script = "pwd -P; sleep 120 & child=$!; printf 'ready\\n'; wait \"$child\"";
        string[] shellArguments = ["-c", script];
        return new ProcessRequest("/bin/sh", shellArguments, cwd);
    }
}
