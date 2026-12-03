# Unity extraction inventory

Baseline is `com.dtech.parley` 0.5.0 at source revision `63d5f250`. See [the license notice](../THIRD-PARTY-NOTICES) for source attribution. Paths below are relative to the Unity package's `Editor/` directory.

| Source area | Extraction candidates | Host and platform boundaries |
| --- | --- | --- |
| `Agents/Claude/` | `ClaudeCodeBackend`, `ClaudeWire`, `ClaudeStreamMapper`, auth environment, usage, limits and approval mapping | CLI discovery, process I/O and termination, account sign-in browser flow, Editor scheduling and Unity SDK tool bridge |
| `Agents/Codex/` | `CodexBackend`, `CodexWire`, `CodexEventMapper`, approvals, permissions, usage and auth protocol | CLI discovery, persistent app-server streams, host sign-in, tool bridge and logging |
| `Agents/Local/` | `LocalAgentBackend`, `OpenAiCompatClient`, streaming parsers, context budget and tool call accumulation map to the [OpenAI-compatible API adapter](openai-compatible-api.md) | HTTP client ownership, secret lookup, Unity-specific prompt/tool configuration and the filesystem/process implementations |
| `Agents/Preview/` | Fixtures for stream and approval examples | Editor preview scenarios and visuals |
| `Sessions/` | `ChatSession` lifecycle, transcript mapping, context handoff, usage and persistence concepts from `SessionRecord` and `SessionStore` | `ChatTabInstaller` and Editor quit/reload/play-mode handling, `EditorApplication.update` flush and UI settings. C05 introduces project JSONL storage and C06 adds ownership. |
| `Tools/` | `ToolCatalog`, `Contrancts/` invocation/schema types and permission routing | Built-in file, search, shell and HTTP operations run through host services. `UnityTools/` retains scene, asset, console and panel integration. |
| `Orchestration/` | `OrchestrationEngine`, `OrchestrationState`, `DelegateToAgentTool`, `DelegationRequest` and `DelegationStreamParser` | Child session/profile construction, Unity JSON profile cloning, project and tool permissions, and Editor state are host dependencies. |
| `Infrastructure/`, `Secrets/` | Process, filesystem, scheduling and secret seams | Keep reload guards, `MainThread`, `UnityWebRequest`, process-tree management, platform logging and keychain implementations outside core. |

C02–C04 adapt the three production backends. Carried protocol JSON stays within adapter implementations or crosses the public boundary as immutable text. C07 introduces the tool provider and policy. C11 completes platform extraction after MCP and skills.
