# Changelog

## [0.5.1]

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
