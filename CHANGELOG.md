# Changelog

## [0.9.0] - 2026-12-30

### Added

- Experimental `Parley.Core.PersonalDot` contracts let hosts implement separate personal assistant conversations using an explicitly configured relay and host-owned durable workspace storage. Conversation, connection revision and generation identities are independent of coding sessions.
- `DotWorkspace` records an uncertain request before submission, prevents automatic resend, and accepts only matching, ordered relay events. Hosts can display relayed progress, terminal replies and task reports, and explicitly archive retained events without resetting the durable cursor.
- `DotHttpsRelayTransport` provides a reference HTTPS implementation with bounded request and response data, strict TLS validation, no automatic redirects or retries, and credential references. Hosts can explicitly configure a supported custom bearer header or use the standard `Authorization` header.

The Personal Dot contract is experimental and requires a host-provided trusted relay and workspace persistence. Core does not supply a direct ChatGPT or Dot API, service endpoint, credentials, or a Desktop or Unity interface.

### Changed

- Release preparation reads the newest dated changelog entry, and GitHub release descriptions include the actual NuGet package download, SHA-256 checksum, selected changelog and comparison with the preceding version when available.

## [0.8.2] - 2026-12-29

### Fixed

- Claude Code now reports authoritative final tool arguments when streamed input was incomplete, preserves the structured result of unambiguous top-level task tools, and prevents unrelated or duplicate messages from replacing the active tool call.
- Native Claude plan approval now reports the permission mode actually sent to the CLI. Denied, failed, cancelled and restart-only approvals do not report a mode transition.
- OpenAI-compatible Plan turns report the final successful response as a proposed plan, without interpreting ordinary chat, intermediate tool rounds or unsuccessful turns as plans.

The compatible `ToolInputSnapshot`, `ToolCompleted.StructuredResultJson`, `PermissionModeApplied` and `PlanModeResponseReported` events/fields allow hosts to update their plan, task and permission displays without changing older session record kinds.

## [0.8.1] - 2026-12-28

### Added

- Hosts can register narrowly typed diagnostics through `ToolEffect.Diagnostic` and an explicit `DiagnosticToolGrant` for the owning session and registry. Plan mode requires both the host grant and approval for each diagnostic call; diagnostics are disabled without a grant. Arbitrary commands, ordinary MCP tools and source, scene or Git edits are not authorized by this capability.
- Trusted host executors can use `BoundedToolInvocation.CallerCancellationToken` and `SessionAccess.AcquireEffectAdmissionAsync` to check the original cancellation token and serialize the shortest synchronous effect admission with session takeover and persistence.

### Fixed

- Native Codex hosts can supply `CodexOptions.ThreadDeveloperInstructions` separately from collaboration-mode instructions, preserving the built-in Plan and Default presets when `DeveloperInstructions` is unset. Existing hosts retain the previous developer-instruction behavior.

## [0.8.0] - 2026-12-20

### Added

- Embedded hosts can send follow-up prompts and images during an active native Claude Code or Codex turn through `TurnRequest.Input`. `TurnInput.SendAsync` reports `Delivered`, `Rejected`, or `Unconfirmed`.
- Native Claude Code and Codex model catalogs expose reasoning effort levels per model through `BackendModel.ReasoningEfforts` when the backend reports them.
- Interactive native Codex turns expose deferred questions to the host as `AskUserQuestion` calls with `IsDeferredQuestion` set. The host can use the answers to start a follow-up turn.
- Claude Code hosts can set `ApprovalDecision.ApprovedMode` on an approved plan review. Manual and Accept Edits continue in the selected mode. Bypass Permissions ends the planning process and emits `ClaudeCodeBackend.PlanRestartNotice` after successful completion so the host can resume the plan.

### Changed

- Claude Code model discovery reports Ultracode availability through `BackendModel.SupportsUltracode`. Configure it with `ClaudeOptions.Ultracode` independently of `ClaudeOptions.Effort`.
- Codex model discovery reports `persistent` through `BackendModel.SupportsPersistent` and excludes it from the discovered effort lists. Hosts select it through `CodexOptions.ReasoningEffort`, including for plan turns.

### Fixed

- Plans produced before user questions are answered are kept out of review. Claude Code asks for a revised plan after the answers, and Codex suppresses stale plan updates and the final review when it emits deferred questions.
- An early Claude Code result no longer hides response text produced after a follow-up prompt.
- Stored turns now record prompt acceptance when reasoning is the first output, preserving the accepted prompt in session history if the turn is then cancelled.

## [0.7.0] - 2026-12-18

### Added

- `ClaudeCodeBackend` keeps one process per session across turns and reads its output between turns. It implements `IBackgroundActivitySource`. Hosts that implement `IBackgroundActivityHost` learn about background tasks (`BackgroundTask`) and about turns Claude starts on its own after a task finishes, and receive those turns with `TurnRequest.Continuation`. A continuation is stored as `turn_started` with an empty prompt followed by a `notice` with code `TurnStarted.ContinuationNotice`.
- `ClaudeOptions.DisableSlashCommands` (default `true`). Set it to `false` so `/name args` runs skills the CLI loads, for example from a `--plugin-dir` the host adds.
- `ClaudeOptions.InterruptGrace` sets how long a stopped turn may take to close before the process is stopped.

### Fixed

- A Claude prompt turn no longer ends on the result of a turn the CLI ran for a background-task notification. The turn ends on the first result after the CLI took the prompt (`--replay-user-messages`).
- Claude text is no longer repeated when the CLI sends a separate assistant message for each content block.
- A background task resumed with a new tool call is reported on that call, not on the call of its previous run.
- Changing the permission mode or passing a new but equivalent tool policy no longer restarts Claude. The mode is switched with `set_permission_mode`.
- Cancelling a Claude turn interrupts it and keeps the process, unless the turn is force-stopped or does not close within the grace period. Pending tool approvals are answered with a denial so the CLI does not wait on them.

## [0.5.1] - 2026-12-05

### Added

- Opt-in session-scoped ownership, takeover, and execution locks for parallel conversations in one project. Existing sessions retain project-scoped ownership. Upgrade readers before opening the new session metadata format.
- Import of existing session metadata and history through `FileSessionStore.ImportAsync`.
- Independent conversation forks and live model discovery for native Claude Code and Codex, with reasoning effort selection for Codex.
- Native Codex profile support for leased sessions, with registered host tools routed through the shared permission policy. Unity hosts can also opt into legacy permission modes.
- Cache and reasoning token details, context-window reporting, and structured Claude Code and Codex plan limits. Hosts can query plan limits outside a turn.

### Changed

- Codex publishes plan-limit updates as `PlanLimitsReported` in place of the `codex_rate_limits` notice. Update host event handlers that display account usage.

## [0.5.0] - 2026-12-05

### Added

- Portable `Parley.Core` library targeting .NET Standard 2.1 and a .NET 10 reference console.
- Streaming adapters for Claude Code, Codex, and OpenAI-compatible Chat Completions endpoints.
- Project-scoped JSONL session history with resume, single-writer ownership, and explicit takeover.
- Host tool registration and approvals, turn cancellation, execution deadlines, and liveness reporting.
- MCP tools over stdio and Streamable HTTP, OS credential references, and global and project Markdown skills.
- GitHub release workflow for versioned `Parley.Core` NuGet packages.
