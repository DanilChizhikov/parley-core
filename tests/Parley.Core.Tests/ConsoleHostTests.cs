using FluentAssertions;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using Parley.ConsoleHost;

namespace Parley.Core.Tests;

[TestClass]
public sealed class ConsoleHostTests
{
    [TestMethod]
    public void RegistersAllConsoleBackends()
    {
        var backends = BackendRegistration.Create();

        backends.Should().HaveCount(3);
        backends["claude"].Should().BeOfType<ClaudeConsoleBackend>();
        backends["codex"].Should().BeOfType<CodexConsoleBackend>();
        backends["openai"].Should().BeOfType<OpenAiConsoleBackend>();
    }

    [TestMethod]
    public async Task ProcessRedirectsStreamsAndAppliesEnvironmentAndDirectory()
    {
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var token = timeout.Token;
        var directory = Path.GetTempPath();
        var request = OperatingSystem.IsWindows()
            ? new ProcessRequest("cmd.exe", ["/d", "/c", "set /p line= & echo %PARLEY_TEST_VALUE% & cd & echo diagnostic 1>&2 & exit /b 7"], directory)
            : new ProcessRequest("/bin/sh", ["-c", "read line; printf '%s\\n' \"$PARLEY_TEST_VALUE\"; pwd -P; echo diagnostic >&2; exit 7"], directory);
        var environment = new Dictionary<string, string?> { ["PARLEY_TEST_VALUE"] = "child-value" };
        request = request.WithEnvironment(environment);
        var runner = new ConsoleProcessRunner();
        await using var process = await runner.StartAsync(request, token);
        using var output = new StreamReader(process.StandardOutput);
        using var error = new StreamReader(process.StandardError);
        var readOutput = output.ReadToEndAsync(token);
        var readError = error.ReadToEndAsync(token);
        var input = "payload\n"u8.ToArray();
        await process.StandardInput.WriteAsync(input, token);
        await process.StandardInput.FlushAsync(token);

        var code = await process.WaitForExitAsync(token);
        var stdout = await readOutput;
        var stderr = await readError;

        code.Should().Be(7);
        stdout.Should().StartWith("child-value").And.Contain(Path.GetFileName(Path.TrimEndingDirectorySeparator(directory)));
        stderr.Trim().Should().Be("diagnostic");
    }

    [TestMethod]
    public async Task AgentHostDeniesToolRequests()
    {
        using var output = new StringWriter();
        var host = new ConsoleAgentHost(output);
        var call = new ToolCall("approval", "example", "{}");
        var request = new ApprovalRequest(Guid.NewGuid(), call);

        var decision = await host.RequestApprovalAsync(request, CancellationToken.None);

        decision.Allowed.Should().BeFalse();
        host.ApprovalCount.Should().Be(1);
    }
}
