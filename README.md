# Parley Core

Parley Core defines portable contracts for agent backends, sessions, and tools. The library targets `netstandard2.1` for Unity 6000.0 and modern .NET hosts. The `net10.0` console project provides a minimal reference host.

See [API compatibility and versioning](docs/api-compatibility.md) and the [Unity extraction inventory](docs/core-extraction.md).

## Develop in VS Code

Open the repository root with the .NET 10 SDK installed and install the recommended C# extension (`ms-dotnettools.csharp`).

- Build the solution with **⇧⌘B** on macOS or **Ctrl+Shift+B** on Windows and Linux.
- Start the **Parley Console** debugger with **F5**. VS Code builds the solution and opens the console in the integrated terminal.
- Run the tests with the **test** task from **Tasks: Run Task**.

## Develop from the command line

```sh
dotnet build Parley.slnx --configuration Debug
dotnet test Parley.slnx --configuration Debug --no-build
dotnet run --project src/Parley.Console/Parley.Console.csproj --configuration Debug --no-build
```

CI builds and runs tests in Release on Linux. The test run uses local fixtures and requires no backend credentials.

Use `parley run <backend> [options]` to start a registered adapter with tool approvals denied by default. Use `parley contract <backend> [options]` to exercise a real backend explicitly. Configure native CLI authentication or supply a reference to an OS credential when the adapter supports it. The console uses Windows Credential Manager, macOS Keychain or Linux Secret Service through `secret-tool`.

Use `parley session` to create a persistent reference session or read its history. See the [session storage guide](docs/session-storage.md) for console usage and host integration.

See the [MCP server guide](docs/mcp.md) for project configuration, credential references and explicit tool access.
See the [skill guide](docs/skills.md) for global defaults, project overrides and explicit invocation.

The repository uses Git SHA-256. Source Link is disabled because the .NET 10 GitHub provider rejects 64-character revision IDs.

## GitHub Project scripts

The scripts use Bash, GitHub CLI (`gh`), and `jq`. Authenticate `gh` with access to the Parley Core project and the `project` scope before updating issue status. See the [script reference](scripts/README.md).

Before merging the first feature PR, configure the `PROJECT_TOKEN` repository Actions secret with a dedicated token that can update GitHub Project 38. Keep local `gh` credentials separate from Actions credentials.
