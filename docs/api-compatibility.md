# API compatibility and versioning

## Compatibility

| Consumer | Target | Integration |
| --- | --- | --- |
| Unity 6000.0 Editor | .NET Standard 2.1 | Import `Parley.Core.dll` with the .NET Standard API compatibility level. The Unity package supplies host services and Editor scheduling. |
| Desktop | .NET 10 | Reference the same DLL in process. The desktop application supplies host services and UI dispatch. |
| Reference console and core tests | .NET 10 on Windows, macOS and Linux | Reference the core project directly. |

Core compiles against .NET Standard 2.1 using C# 9. Its public contracts expose only BCL and core types. Unity integration is verified as part of the Unity migration.

Adapters compile against Newtonsoft.Json 13.0.2 and accept compatible 13.x releases at runtime. Unity hosts supply it through `com.unity.nuget.newtonsoft-json` 3.2.1, which includes assembly version 13.0.0.0. .NET consumers receive it as a transitive package dependency.

## Public API versioning

Public signatures, event payloads, event ordering, state transitions and cancellation behavior are covered by SemVer. Use a patch version for compatible fixes, a minor version for compatible additions, and a major version for a breaking change after 1.0. Before 1.0, announce breaking changes in a minor version. Adding required interface members, removing a target or changing an event's meaning is breaking. Use new interfaces or optional capabilities to extend existing host contracts. Consumers should handle new event types and enum values. Session file schema versions are independent of the assembly and package version.

## Turn contract

`PermissionMode`, `ApprovalOutcome` and `TurnStatus` use `byte` as their underlying type, with explicit member values starting at zero in declaration order. This changes their previous implicit `int` underlying type; consumers compiled against the earlier contracts must rebuild. Member names and numeric values are unchanged.

Create one `AgentSession` per backend instance. The session owns backend disposal and accepts one turn at a time. Supply the project/worktree working directory and optional resumable backend session ID in `SessionContext`. Adapters that start a new native session can report its ID with `BackendSessionStarted`.

`TurnStarted` precedes adapter output. Adapters await sink calls and keep them within the lifetime of `RunTurnAsync`. Delivery to the host is serialized. Await a published event to establish its ordering relative to later calls. The host completes publication once it has accepted an event and dispatches to its UI thread as required. The host must keep publication available through terminal delivery even if the turn is cancelled.

An approval publishes `ApprovalRequested` and waits for the host decision. It publishes `ApprovalSettled` before the awaited sink call finishes. Cancellation ends the wait even if the host has yet to answer. Hosts use the cancellation token to dismiss pending UI. `TurnFinished` is the single terminal event and is published after backend work and awaited approvals have settled. It reports completed, cancelled or failed. Adapters may supply a stable non-sensitive `AgentBackendException.Code`; other exceptions produce `backend_failure`. Adapters cooperate with cancellation and finish work before returning. Disposal requests cancellation, waits for the turn, and disposes the backend once.

`ISecretStore` is implemented by hosts using Windows Credential Manager, macOS Keychain or libsecret. A missing entry returns null. Secret values stay outside turns, events, project files and logs. `IFileSystem` and `IProcessRunner` establish platform seams. The stream caller owns an opened file and each process owns its redirected streams. Process environment entries override inherited values, with null indicating removal. Process disposal releases owned resources and terminates the child if it is still running.

Run the included reference backend with `dotnet run --project src/Parley.Console -- hello`. Pass `--approve` before the prompt to allow the reference tool. The tool displays the result of a single approval decision.

## Claude Code adapter API

`Parley.Core.Claude.ClaudeCodeBackend` implements `IAgentBackend` with an injected `IProcessRunner`, `ClaudeOptions` and optional `ISecretStore`. It reuses a native process for sequential turns with the same session, working directory and permission mode. Supply `SessionContext.BackendSessionId` to resume a native conversation. A failed native turn is reported to the host and is safe to retry only when the caller can establish that the earlier turn had no side effects.

`ClaudeAuthProfile` describes credential references and provider configuration. `ClaudeAuthCommands` provides status and delegates interactive authentication to `IClaudeInteractiveHost`. `IClaudeToolBridge` optionally supplies host tools over the native SDK MCP protocol. Host tools require an approval before invocation. Existing C01 signatures are unchanged.
