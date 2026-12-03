using System.Text;
using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Parley.ConsoleHost;

namespace Parley.Core.Tests;

[TestClass]
public sealed class SecretStoreTests
{
    [TestMethod]
    public async Task LinuxUsesSystemBinaryAndPreservesCredentialBytes()
    {
        var runner = new CredentialRunner(new CredentialProcess(0, "test-placeholder\n", ""));
        var store = new LinuxSecretToolStore(runner, "/usr/bin/secret-tool");

        var value = await store.GetAsync("profile/apiKey", CancellationToken.None);

        value.Should().Be("test-placeholder\n");
        runner.Request!.FileName.Should().Be("/usr/bin/secret-tool");
        runner.Request.Environment["SECRET_BACKEND"].Should().Be("service");
        runner.Request.Environment["SNAP_NAME"].Should().BeNull();
    }

    [TestMethod]
    public async Task LinuxDistinguishesMissingFromUnavailableService()
    {
        var absent = new CredentialRunner(new CredentialProcess(1, "", ""));
        var denied = new CredentialRunner(new CredentialProcess(1, "", "Service unavailable"));
        var missing = new LinuxSecretToolStore(absent, "/usr/bin/secret-tool");
        var inaccessible = new LinuxSecretToolStore(denied, "/usr/bin/secret-tool");
        var uninstalled = new LinuxSecretToolStore(denied, null);

        var value = await missing.GetAsync("profile/apiKey", CancellationToken.None);
        var getDenied = async () => await inaccessible.GetAsync("profile/apiKey", CancellationToken.None);
        var getUninstalled = async () => await uninstalled.GetAsync("profile/apiKey", CancellationToken.None);

        value.Should().BeNull();
        await getDenied.Should().ThrowAsync<InvalidOperationException>();
        await getUninstalled.Should().ThrowAsync<InvalidOperationException>();
    }

    [TestMethod]
    public async Task LinuxWritesTheCredentialOnlyToStandardInput()
    {
        var process = new CredentialProcess(0, "", "");
        var runner = new CredentialRunner(process);
        var store = new LinuxSecretToolStore(runner, "/usr/bin/secret-tool");
        const string value = "placeholder\n";

        await store.SetAsync("profile/apiKey", value, CancellationToken.None);

        var input = (MemoryStream)process.StandardInput;
        var bytes = input.ToArray();
        Encoding.UTF8.GetString(bytes).Should().Be(value);
        runner.Request!.Arguments.Should().NotContain(value);
        input.CanWrite.Should().BeFalse();
    }

    [TestMethod]
    public void MacCancellationPreventsNativeAccess()
    {
        var store = new MacKeychainStore();
        var cancelled = new CancellationToken(canceled: true);
        Action read = () => store.GetAsync("profile/apiKey", cancelled);
        Action write = () => store.SetAsync("profile/apiKey", "placeholder", cancelled);
        Action delete = () => store.DeleteAsync("profile/apiKey", cancelled);

        read.Should().Throw<OperationCanceledException>();
        write.Should().Throw<OperationCanceledException>();
        delete.Should().Throw<OperationCanceledException>();
    }

    private sealed class CredentialRunner(CredentialProcess process) : IProcessRunner
    {
        internal ProcessRequest? Request { get; private set; }

        public ValueTask<IRunningProcess> StartAsync(ProcessRequest request, CancellationToken cancellationToken)
        {
            Request = request;
            return ValueTask.FromResult<IRunningProcess>(process);
        }
    }

    private sealed class CredentialProcess(int code, string output, string error) : IRunningProcess
    {
        public Stream StandardInput { get; } = new MemoryStream();

        public Stream StandardOutput { get; } = StreamOf(output);

        public Stream StandardError { get; } = StreamOf(error);

        public ValueTask<int> WaitForExitAsync(CancellationToken cancellationToken) => ValueTask.FromResult(code);

        public ValueTask TerminateAsync(CancellationToken cancellationToken) => ValueTask.CompletedTask;

        public ValueTask DisposeAsync()
        {
            StandardInput.Dispose();
            StandardOutput.Dispose();
            StandardError.Dispose();
            return ValueTask.CompletedTask;
        }

        private static MemoryStream StreamOf(string text)
        {
            var bytes = Encoding.UTF8.GetBytes(text);
            return new MemoryStream(bytes);
        }
    }
}
