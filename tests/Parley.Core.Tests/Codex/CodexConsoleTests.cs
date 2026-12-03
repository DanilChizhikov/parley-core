using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSubstitute;
using Parley.ConsoleHost;

namespace Parley.Core.Tests;

[TestClass]
public sealed class CodexConsoleTests
{
    [TestMethod]
    public async Task RegistersBothRoutesAndRequiresRealContractOptIn()
    {
        var adapters = BackendRegistration.Create();
        Assert.IsTrue(adapters.TryGetValue("codex", out var codex));
        Assert.IsNotNull(codex);
        var args = Array.Empty<string>();
        var run = await codex.RunAsync(args, CancellationToken.None);
        var contract = await codex.ContractAsync(args, CancellationToken.None);
        Assert.AreEqual(2, run);
        Assert.AreEqual(2, contract);
    }

    [TestMethod]
    public async Task RejectsCustomProfilesInAppKeyModeBeforeLaunchingCli()
    {
        var runner = Substitute.For<IProcessRunner>();
        var codex = new CodexConsoleBackend(runner);
        string[] args = ["--key-ref", "example", "--profile", "custom", "--", "hello"];
        var result = await codex.RunAsync(args, CancellationToken.None);
        Assert.AreEqual(2, result);
        Assert.IsFalse(runner.ReceivedCalls().Any());
    }
}
