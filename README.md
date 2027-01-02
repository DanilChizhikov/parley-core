# Parley Core

## Overview

Parley Core lets Unity and .NET applications run agent sessions through a common API. A host can stream replies, keep conversation history, and handle tool approval requests using the same session API across backends.

`Parley.Core` targets `netstandard2.1` and runs in Unity 6000.0 and compatible .NET applications. `Parley.Console` is the .NET 10 reference host. It provides a command-line entry point and implementations for filesystem access, child processes, and the OS credential store.

## Table of Contents

- [Getting Started](#getting-started)
- [Features](#features)
- [Usage](#usage)
- [Embedding Parley Core](#embedding-parley-core)
- [Development](#development)
- [Changelog](CHANGELOG.md)
- [License](#license)

## Getting Started

To work from a checkout, install the .NET 10 SDK (`10.0.100` or a later .NET 10 SDK feature band) and Git with SHA-256 repository support.

From the repository root, run the offline reference backend. It needs no agent CLI, credentials, or model server.

```sh
dotnet run --project src/Parley.Console -- "Hello, Parley"
```

The console prints `Echo: Hello, Parley`, declines the example tool request, and finishes with `Turn Completed.`

## Features

- Stream replies and tool events from Claude Code, Codex, or an OpenAI-compatible Chat Completions endpoint.
- Keep project-scoped conversation history in JSONL with one active writer per project by default. Embedded hosts can opt into one writer per session.
- Route tool calls through a registry and permission policy, with approval decisions supplied by the host.
- Track turn status, set timeouts, and cancel active turns.
- Expose MCP tools over stdio or Streamable HTTP and load Markdown skills from global and project directories.
- Embed the experimental [Personal Dot relay contract](docs/personal-dot.md) with host-owned durable conversation storage and an explicitly configured trusted HTTPS relay. Core provides no built-in service connection, public Dot API, or host UI.

## Usage

### Save and Resume a Session

The first path to `session create` is the project root for configuration and history. The second is the working directory used by the backend. Use the same directory for both in this example. Run the commands from the repository root in a POSIX shell.

```sh
project_dir=$(mktemp -d)
dotnet run --project src/Parley.Console -- session create "$project_dir" "$project_dir" -- "Describe this session."
```

Copy the UUID from the `Session <uuid>` line into `session_id` before running these commands.

```sh
session_id='<uuid>'
dotnet run --project src/Parley.Console -- session history "$project_dir" "$session_id"
dotnet run --project src/Parley.Console -- session run "$project_dir" "$session_id" -- "Continue the session."
```

Parley stores metadata and the transcript in `.parley/sessions/<uuid>/` under the project root. Use `--backend` when creating a session to select a different adapter. Supply its connection options again when resuming. See the [session storage guide](docs/session-storage.md).

### Run a Backend

| Backend | Requirements | Guide |
| --- | --- | --- |
| `claude` | Claude Code CLI and a configured authentication profile | [Claude Code](docs/claude-code.md) |
| `codex` | Codex CLI and CLI sign-in or a stored API key for a standalone turn. Persistent sessions use the Docker runtime. | [Codex](docs/codex.md), [persistent sessions](docs/session-storage.md) |
| `openai` | A local or hosted Chat Completions endpoint and a model ID. Authenticated endpoints also need an OS credential reference. | [OpenAI-compatible API](docs/openai-compatible-api.md) |

For example, with a local OpenAI-compatible server running, replace `example-model` with a model ID it serves.

```sh
dotnet run --project src/Parley.Console -- run openai --endpoint http://127.0.0.1:11434/v1 --model example-model -- "Reply with a greeting."
```

The console declines approval requests by default. Use `--interactive` where supported to answer them. The `contract` subcommand runs backend-specific checks. Each adapter guide lists its prerequisites and whether it makes real model requests.

### Configure MCP and Skills

Put project MCP configuration in `.parley/mcp.json` and opt in with `--mcp` for each turn that needs it. Put project skills in `.parley/skills/<folder>/SKILL.md` and select a skill with `--skill <name>`. See the [MCP server guide](docs/mcp.md) and [skills guide](docs/skills.md) for global settings and host integration.

## Embedding Parley Core

- **.NET.** Add a project reference to `src/Parley.Core/Parley.Core.csproj` from a checkout. The release workflow publishes versioned `Parley.Core` packages as [GitHub Releases](https://github.com/DanilChizhikov/parley-core/releases) assets. To consume a release package, place its `.nupkg` in a local NuGet source and reference that version in your project.

- **Unity 6000.0.** Build the solution in Release and import `src/Parley.Core/bin/Release/netstandard2.1/Parley.Core.dll` into the Unity project. Set the API Compatibility Level to .NET Standard 2.1 and include `com.unity.nuget.newtonsoft-json`. See the [compatibility guide](docs/api-compatibility.md) for dependency versions and the public API contract.

For maintainers: commit the next dated `## [X.Y.Z] - YYYY-MM-DD` entry in [CHANGELOG.md](CHANGELOG.md), then run **release-start** from master with source develop (or master for a hotfix). The workflow derives the package version and notes from that entry, opens the release PR, and publishes the final download link, artifact SHA-256 and changelog after merge and successful CI.

Pass an `IAgentBackend` and your `ISessionHost` to `AgentSession`. The host receives session events and answers approval requests. The session owns backend disposal and runs one turn at a time.

```csharp
using System;
using System.Threading;
using System.Threading.Tasks;
using Parley.Core;

static async Task<TurnFinished> RunAsync(
    IAgentBackend backend,
    ISessionHost host,
    CancellationToken cancellationToken)
{
    await using var session = new AgentSession(backend, host);
    var sessionId = Guid.NewGuid();
    var workingDirectory = Environment.CurrentDirectory;
    var context = new SessionContext(sessionId, workingDirectory);
    var request = new TurnRequest("Summarize this project.", context);
    return await session.RunTurnAsync(request, cancellationToken);
}
```

This example keeps the session in memory. To persist turns in your host, create a session binding as described in the [session storage guide](docs/session-storage.md).

### Host integration

- Set `SessionCreateRequest.UseSessionScopedLease` for new conversations that should run in parallel within the same project. Each session has its own write ownership and execution lock. Use `FileSessionStore.ImportAsync` with session metadata and history records to migrate an existing transcript. Upgrade readers before using session-scoped metadata.
- Use `ReadModelsAsync` to populate model selection from the native Claude Code or Codex profile. Use `BackendModel.ReasoningEfforts` when supplied to show the selected model's effort levels. Check `SupportsUltracode` for Claude Code and `SupportsPersistent` for Codex before offering those options.
- Set `SessionContext.ForkBackendSessionId` on the first turn of a fork, then keep the new ID from `BackendSessionStarted` for resume. The [API compatibility guide](docs/api-compatibility.md) covers native Codex setup and host tool permissions.
- With native Codex, use `CodexOptions.ThreadDeveloperInstructions` for host guidance and leave `DeveloperInstructions` unset to preserve the built-in collaboration instructions in Plan and Default. Existing uses of `DeveloperInstructions` retain their behavior.
- Hosts may opt into fixed, narrowly typed diagnostics in Plan through `ToolEffect.Diagnostic` and a session-bound `DiagnosticToolGrant`. Each call requires approval; ordinary tools with write effects and arbitrary commands remain excluded. Core supplies the policy and effect-admission primitives, not diagnostic implementations or an execution sandbox. See the [tool policy contract](docs/api-compatibility.md#tool-policy).
- To send a follow-up during an active native Claude Code or Codex turn, set `TurnRequest.Input` to a new `TurnInput` for that turn. Check `Available` before calling `SendAsync` and use its `InputDelivery` result to show whether delivery was confirmed.
- Implement `IBackgroundActivityHost` to receive Claude Code background task updates. When Claude starts a turn after a background task finishes, run a turn with `TurnRequest.Continuation` to receive its output.
- Set `TurnRequest.ReportFinalAnswer` to receive an optional `FinalAnswerCompleted` event from Claude Code or Codex. It carries the exact confirmed native result text, not reconstructed streaming deltas. Codex prefers the final-answer phase and otherwise uses the last completed assistant message. The event is emitted by `AgentSession` only for a completed turn, immediately before `TurnFinished`; it is runtime metadata rather than a second visible message or history entry. Providers may omit it when there is no confirmed result. The default is off, so existing clients retain their normal event stream.
- Handle `UsageReported` for token counts, including cache and reasoning details when the backend supplies them. Handle `ContextUsageReported` for used tokens and window size. Set `ClaudeOptions.ReportContextUsage` to request Claude's context summary. Codex reports context usage when it provides a window size, and the OpenAI-compatible adapter reports an estimate.
- Handle `PlanLimitsReported` for Claude Code and Codex usage percentages and reset times when available. Call `ReadPlanLimitsAsync` on either adapter to query the profile separately from a turn.

## Development

```sh
dotnet build Parley.slnx --configuration Release
dotnet test Parley.slnx --configuration Release --no-build
```

CI runs on Linux and uses local fixtures without backend credentials. In VS Code, install the recommended C# extension, press **F5** to start **Parley Console**, or run **test** from **Tasks: Run Task**.

The GitHub Project scripts require Bash, `gh` with the `project` scope, and `jq`. See the [script reference](scripts/README.md). The [Unity extraction inventory](docs/core-extraction.md) tracks the boundaries between the library and Unity host.

## License

Parley Core is licensed under the [Apache License 2.0](LICENSE).
