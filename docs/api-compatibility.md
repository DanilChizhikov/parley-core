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

Projects using the earlier persistence constructors must pass an `IStorageFileSystem` to `FileSessionStore` or to the `ProjectSessionStore` overload for a custom session store. The `ProjectSessionStore` overload taking a `FileSessionStore` uses its file system. `IFileSystem` implementations still compile, and `FileOpenRequest.Share` defaults to read sharing. Hosts supply their own HTTP handler to `McpTransportFactory` and set `McpActivation.EnvironmentVariableComparer` to match their process environment. The default compares variable names using ordinal case-sensitive comparison.

## Turn contract

`PermissionMode`, `ApprovalOutcome` and `TurnStatus` use `byte` as their underlying type, with explicit member values starting at zero in declaration order. This changes their previous implicit `int` underlying type; consumers compiled against the earlier contracts must rebuild. Member names and numeric values are unchanged.

Create one `AgentSession` per backend instance. The session owns backend disposal and accepts one turn at a time. Supply the project/worktree working directory and optional resumable backend session ID in `SessionContext`. Adapters that start a new native session can report its ID with `BackendSessionStarted`.

`TurnStarted` precedes adapter output. Adapters await sink calls and keep them within the lifetime of `RunTurnAsync`. Delivery to the host is serialized. Await a published event to establish its ordering relative to later calls. The host completes publication once it has accepted an event and dispatches to its UI thread as required. The host must keep publication available through terminal delivery even if the turn is cancelled.

Set `TurnRequest.Images` to ordered `TurnImage` values with a PNG, JPEG, GIF or WebP MIME type and at most 8 MiB per image. The adapter may receive an empty prompt with images. Claude and Codex send native image inputs. Set `OpenAiCompatibleOptions.Vision` for an image-capable endpoint. Without Vision, the local adapter adds a text notice to the message. Core journals store the number of images and keep their bytes in memory. Native providers maintain their own conversation storage.

An approval publishes `ApprovalRequested` and waits for the host decision. It publishes `ApprovalSettled` before the awaited sink call finishes. Cancellation ends the wait even if the host has yet to answer. Hosts use the cancellation token to dismiss pending UI. `TurnFinished` is the single terminal event and is published after backend work and awaited approvals have settled. It reports completed, cancelled or failed. Adapters may supply a stable non-sensitive `AgentBackendException.Code`; other exceptions produce `backend_failure`. Adapters cooperate with cancellation and finish work before returning. Disposal requests cancellation, waits for the turn, and disposes the backend once.

Codex publishes ordered plan snapshots as `CodexPlanUpdated`. A successfully completed native plan turn with a final plan requests `ExitPlanMode` through the host. The call has `IsPlanReview` set and carries the final text as `plan` in its arguments. Hosts can start a separate turn after the original turn finishes. Approval grants no additional tool permissions in the original turn.

Claude reports `ToolInputSnapshot` when a final assistant tool block provides authoritative arguments for an already-started call. Replace the accumulated arguments for that exact `CallId`; do not append the snapshot as another delta. `ToolCompleted.StructuredResultJson` is optional structured JSON from an unambiguous successful top-level Claude task tool result, separate from the ordinary model-facing `Result`. Other providers and older sessions may omit it.

A native Claude plan approval emits `PermissionModeApplied` only after the allow response containing the Manual or Accept Edits mode change has actually been sent to the CLI. It is a live notification for the host's permission selector, not a historical permission replay or a claim that a separate restart has succeeded. Denials, unsuccessful writes, cancelled approvals and Bypass Permissions restart requests do not emit it.

OpenAI-compatible adapters emit `PlanModeResponseReported` for a bounded, nonempty final tool-free response of a successful Plan-mode turn. Treat this as proposed plan text, not a synthesized task list or approval request. Stage the event for its owning turn and promote it only after `TurnFinished` reports `Completed`; a cancellation can occur after a completed model round was recorded.

`ISecretStore` is implemented by hosts using Windows Credential Manager, macOS Keychain or libsecret. A missing entry returns null. Secret values stay outside turns, events, project files and logs. `IFileSystem` and `IProcessRunner` establish platform seams. The stream caller owns an opened file and each process owns its redirected streams. Process environment entries override inherited values, with null indicating removal. Process disposal releases owned resources and terminates the child if it is still running.

Run the included reference backend with `dotnet run --project src/Parley.Console -- hello`. Pass `--approve` before the prompt to allow the reference tool. The tool displays the result of a single approval decision.

## Shared chat data

`ToolQuestion.Parse` reads question text, IDs and choices. Hosts retain their own answer format.
`ToolPlan.Parse` returns a Markdown plan or a list of steps. A missing or malformed plan returns null,
while an empty list clears previous steps. Call these parsers with complete tool input.
`UsageReported.UncachedInputTokens()` excludes cache reads when the provider includes them.
`PlanLimitWindow.RemainingPercent(now)` returns a value between 0 and 100 and accounts for resets.

`Parley.Core.Diffs.LineDiff` splits and compares text using a bounded Myers search. Changed lines
have one-based line numbers with zero for the missing side. Hunk ranges use inclusive zero-based
indices into the comparison result. Hosts supply their own headers, row limits and rendering.

## Claude Code adapter API

`Parley.Core.Claude.ClaudeCodeBackend` implements `IAgentBackend` with an injected `IProcessRunner`, `ClaudeOptions` and optional `ISecretStore`. It reuses a native process for sequential turns with the same session, working directory and permission mode. Supply `SessionContext.BackendSessionId` to resume a native conversation. A failed native turn is reported to the host and is safe to retry only when the caller can establish that the earlier turn had no side effects.

`ClaudeAuthProfile` describes credential references and provider configuration. `ClaudeAuthCommands` provides status and delegates interactive authentication to `IClaudeInteractiveHost`. `IClaudeToolBridge` optionally supplies host tools over the native SDK MCP protocol. Host tools require an approval before invocation. Existing C01 signatures are unchanged. Legacy bridges continue returning text as a successful tool response. Hosts may implement the derived `IClaudeToolResultBridge` interface to return `ClaudeHostToolResult(Text, IsError)` for an expected tool failure; the SDK MCP bridge selects the typed method after the existing approval and registration checks. The original string method remains required for compatibility with callers of the base interface. Governed registry dispatch is unchanged.

`ClaudeOptions.AttachmentDirectory` is an optional single absolute, lexically canonical, non-root directory. It is available only for legacy Manual prompt turns with an explicitly supplied `IClaudeAttachmentDirectoryRunner`; ordinary runners, native tool policy, governed requests and other modes cannot use it. The typed runner receives the exact session, process request and additional directory, and must verify the current owner's rights and physical directory identity, constrain native access to those rights and maintain the verified scope through launch, execution and drain. The directory string is not authority or a physical verification. The backend passes one `--add-dir=<path>` argument and does not reuse the admitted process after the turn. If the admitted process cannot confirm disposal, the backend refuses further launches, including detached discovery; the host must retain ownership until verified cleanup. Resume remains available through a new admitted launch. Discovery runs do not receive the extra directory. A runner that cannot return a process after admission must settle its own possible launch before reporting a normal refusal, or retain custody and deny later admissions. This option does not grant access or implement an owner-bound runner.


Set `ClaudeOptions.UseNativeToolPolicy` for interactive CLI sessions that combine native tools with the host registry. Manual, Accept Edits and Plan delegate native tool permissions to the CLI. The host still controls registered MCP tools. Plan forwards questions and plan reviews to the host. This option defaults to false and does not apply to Full-auto.

## Tool policy

Create a `ToolRegistry` from `IToolProvider` definitions, build a `SessionToolPolicy` with the owning `SessionAccess` and a trusted `IBoundedToolExecutor`, and set `TurnRequest.ToolPolicy`. Use that same access to bind the `AgentSession` journal. The registry snapshots tool definitions and rejects duplicate names. The dispatcher publishes tool start and completion events and uses the existing approval protocol.

| Mode | Tool policy |
| --- | --- |
| Manual | Ask for each registered tool call. |
| Accept Edits | Allow registered reads and edits. Ask for process, opaque, diagnostics and user input calls. |
| Plan | Allow registered reads and ask for user input. Require an explicit host grant and per-call approval for diagnostics. Deny other calls. |
| Full-auto | Require the session's worktree capability and verification by an `IWorktreeToolExecutor`. Ask for diagnostics and user input. |

Unity tools require an explicit session grant. Ordinary Unity tools remain unavailable in Plan; a fixed trusted diagnostic that requires Unity access must have both the existing Unity grant and the independent diagnostic grant. A host approval cannot grant either access or override the working directory. Policy checks each declared path field, including every element of a path array, before asking and again before dispatch. Path fields are working-directory-relative strings or arrays of those strings. The dispatcher rejects linked entries, linked working-directory ancestors, and paths into `.git` or `.parley`. The console filesystem canonicalizes the macOS system aliases `/tmp`, `/var` and `/etc` before checking the working directory. Executors must implement validation as a side-effect-free operation and account for every affected path. They must independently enforce the root at the point of access using a bounded filesystem or sandbox, including concurrent filesystem changes. The path checks alone provide no operating-system sandbox. Opaque tools and processes require a runtime that can constrain their effects without inferring them from command text.

`ToolEffect.Diagnostic` is for host-owned, narrowly typed actions that collect metrics or control the runtime without implementing source, scene or Git changes. It does not certify the effects of existing project code being executed by a test or runtime. When strict source immutability is required, the host must isolate the project execution and allowed output paths. Register only fixed adapters with bounded arguments, execution, cancellation and output. Never classify an arbitrary shell command, free-form evaluator or a remote MCP declaration as a diagnostic. Ordinary MCP remains opaque and cannot activate in Plan.

Set `SessionToolPolicy.DiagnosticGrant` to a host-created `DiagnosticToolGrant` for the exact session access, registry and allowlisted diagnostic tool names; the default is no grant. Revocation is irreversible: revoke the grant before changing its scope and construct a new policy/grant for the new scope. The dispatcher checks grants before approval and samples the nonblocking grant, current lease and cancellation in the same session gate at logical dispatch admission. No host callback or executor runs under that gate; the dispatcher checks the irreversible grant once more after returning from it, before invoking the executor. Revoking an already admitted call does not roll back its effects. Every diagnostic invocation requires approval, including in otherwise automatic modes; DontAsk disallows diagnostics. Approval cannot widen the grant or bypass argument validation. The host still owns point-of-effect validation and cancellation. `BoundedToolInvocation.CallerCancellationToken` carries the original dispatch token independently of the linked execution token. A trusted host may prepare a synchronous effect outside the lease gate, then use `using (await access.AcquireEffectAdmissionAsync(invocation.CallerCancellationToken, executionToken))` for the shortest possible synchronous admission (for example, starting an already prepared process). Inside the scope, recheck the exact grant with `Allows(name)`, identity and both tokens, perform only the bounded synchronous start, and dispose the gate immediately. Never await the operation, its output, callbacks, or other work inside the scope; the gate serializes takeover and persistence. Do not retain an unrestricted execution capability. Trusted read-only metric adapters can be registered as Read without accepting arbitrary expressions.

`SessionToolPolicy.AdvertisedTools(mode)` describes the callable Plan catalog and omits ungranted diagnostics in other modes. OpenAI and non-native Claude build declarations from that view. Native Claude and both Codex runtimes use `ThreadTools()` to preserve existing non-diagnostic declarations across permission-mode transitions and omit ungranted diagnostics, because these providers may retain their catalog when a plan is approved. The current dispatcher always refuses prohibited Plan calls even if an existing declaration is visible. Native Codex resumes its existing thread catalog rather than replacing it, so hosts must rotate the native thread when its diagnostic declaration set changes; stale declarations cannot grant permission. Protected governed Codex continues to verify exact catalog equality on resume and refuses an incompatible catalog; permission-mode changes alone do not change the catalog. Legacy executors without trusted policy metadata remain unable to execute in Plan.

The dispatcher checks current lease ownership immediately before handing off a tool. An in-flight effect cooperates with cancellation, and a takeover can supersede an admitted operation while it is still finishing. Providers and executors are trusted host integration code. The approval response supplies a decision and optional replacement arguments. It has no authority to change tool metadata or the runtime boundary.

| Backend | Governed Manual, Accept Edits and Plan | Governed Full-auto |
| --- | --- | --- |
| Claude Code | The SDK MCP bridge uses the registry and disables built-in tools. | Requires an `IGovernedClaudeRunner` and a verified worktree. |
| Codex | Codex CLI 0.169.1 with an `IGovernedCodexRunner` and a leased persistent session. | Requires the same runtime and a verified worktree. |
| OpenAI-compatible | Structured and text tool calls share the dispatcher. | Unavailable because the adapter has no worktree capability. |

Trusted runners must prevent side effects through native tools, configuration, hooks, external MCP and plugins. The standard Claude runner uses CLI restrictions in Manual, Accept Edits and Plan. These modes use the SDK MCP bridge and the registry when a tool policy is supplied. Process-level isolation for Claude Full-auto requires `IGovernedClaudeRunner`. Governed Codex requires its trusted runtime, sets read-only, network-off tool permissions and denies native command, edit and permission escalation requests. Native user input continues through the host approval protocol.

### Governed Codex persistence

Include `CodexBackend.GovernedCapability` in the immutable session capability snapshot at creation. Always supply the matching registry, grant and policy when opening that session. A governed turn commits the versioned tool catalog and thread identity to the session journal before sending the first prompt. The Codex thread uses legacy history with durable rollouts.

`IGovernedCodexRunner.GetProtectedHomeAsync` returns an existing absolute state directory dedicated to that Parley session. The runner supplies the same directory across processes, host restarts and credential rotation. Keep it outside paths writable by project or model tools and exclude config, rollouts and authentication state from untrusted or concurrent mutation. The runner launches the pinned executable with this home and isolates its configuration and environment. An operator account may use an explicitly provisioned protected home. In API-key mode, Codex uses ephemeral login and disposes the separate credential home without deleting the governed history. Do not copy credentials between these homes.

On cold resume, core verifies the journal, toolkit definition, protected home, rollout identity, creation metadata and effective tool catalog, then resumes by thread ID. It verifies the returned thread and restrictions before a new prompt. An absent or incompatible snapshot or rollout fails closed. Existing sessions created without the governed capability continue using their legacy settings.

On first startup, `BackendSessionStarted.IsPending` indicates a candidate thread ID, recorded as `backend_session_pending`. Treat it as provisional. After the host callback returns, core rechecks cancellation and lease ownership, then records `backend_session_started` before dispatching the first prompt. If a turn ends before that commit and the candidate has no rollout, the next turn without an explicit backend session ID may prepare a fresh ID and record its own pending event. A caller-supplied ID must match a committed thread. After the commit, any uncertainty about dispatch requires a valid rollout to resume.

Run the contract against a local Codex CLI 0.169.1 with a loopback Responses fixture. It exercises two independent app-server processes and does not require model credentials.

```sh
PARLEY_CODEX_CONTRACT_EXECUTABLE="$(command -v codex)" dotnet test Parley.slnx --configuration Release --no-build --filter TestCategory=CodexGovernedContract
```

Turns created without `ToolPolicy` use the compatibility paths for legacy tool executors and native backend permissions. These paths use the backend's existing approval and sandbox controls, without the common registry, Unity grant or lease-bound tool dispatch.

The Unity host can set `CodexOptions.UseNativeToolPolicy` and record `CodexBackend.NativeToolPolicyCapability` when creating a leased session. Native Codex uses the host's CLI profile, and registered host tools go through the lease and tool policy. The native CLI remains responsible for sandboxing its own commands. This mode supports Manual, Accept Edits, and Plan. Existing isolated sessions require their original governed runtime. `CodexOptions.ReasoningEffort` applies to native turns, including plan turns.

Set `SessionContext.ForkBackendSessionId` when first opening a new Claude or native Codex conversation fork. Persist the new ID reported by `BackendSessionStarted` and pass it as `BackendSessionId` on later turns.

Claude and native Codex expose `ReadModelsAsync` for a profile's live model catalog. Model discovery initializes
the provider and closes it without opening an agent thread or submitting a prompt.
Hosts that expose the earlier Unity permission choices can opt in via `SessionToolPolicy.UseLegacyPermissionModes`.
Claude uses its native classifier in Auto. Bypass Permissions is an explicit host choice and still requires the
separate Unity grant for registered editor tools. The isolated Full-auto runtime continues to require a verified worktree.
