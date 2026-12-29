# Session storage

Construct `FileSessionStore` with the project root and a host-provided `IStorageFileSystem`, then call `CreateAsync` with the execution working directory, a backend identifier, and the available tool and feature names. The working directory may belong to a worktree. For a persistent turn, construct `ProjectSessionStore` with the file store and the host's `ISessionFileLocks`, call `AcquireAsync` with the session ID, and keep the resulting `SessionAccess` alive until the turn and session disposal finish. Use `access.CreateBinding()` for `AgentSession` and `access.Metadata.CreateContext()` for turn requests. The two-argument `AgentSession` constructor uses an in-memory session.

The file system supplies seekable history streams with the requested access and sharing modes. Session storage and locks use the host's absolute paths. For working-directory checks the host supplies a containment comparison and can normalize system aliases before core validates each component below the volume root. Attribute reads must report links or reparse points and distinguish missing entries from inaccessible ones. Directory rename publishes a complete staged session. Atomic file replacement must flush the replacement before publishing it at the destination on the same filesystem. The project store serializes these updates under the injected file locks. If you implement a custom `ISessionStore`, also supply the file system to the `ProjectSessionStore` constructor for lease files and working-directory checks.

Session files live under `<project-root>/.parley/sessions/<uuid>/`. The console ensures `/.parley/` is in the Git project's `.gitignore` before writing session data. Hosts using the storage API should set the project's ignore rule and restrict access to that directory. Prompts, responses, and raw tool arguments and results may contain sensitive text. The storage layer records explicit transcript fields and capability names. Backend options, environment, credentials, reasoning deltas, and image bytes are excluded. Reported backend failures are stored with their error code.

Call `OpenAsync` to read metadata, then enumerate `ReadHistoryAsync` as needed. An entry's `Position` is the byte offset immediately after its line. Pass that position to continue reading from the next entry. An LF commits each UTF-8 JSONL record. The reader ignores an unfinished suffix, and the writer removes that suffix before appending the next record. Invalid committed records fail when reached. Opening history reads data only.

Only one session can acquire write ownership per project root. A contender receives a read-only handle and the active session's ID and generation in `ActiveLease`. `IsWritable` reports the handle's admission state. Use `EnsureWritableAsync` to check current ownership before a consequential host operation. `TakeoverAsync` requires the observed `SessionLeaseInfo`. It replaces ownership of that session only if the observed generation still matches. Releasing a previous handle leaves its replacement in place.

The reference console uses operating-system locks on Windows, macOS and Linux. Host lock implementations must provide an exclusive file lock that also excludes independent acquisitions in the same process. `TryAcquire` returns null on contention and throws if locking fails. The stable `.parley/session.lock` coordinates lease changes and transcript writes. A distinct ownership lock stays open for each live generation. Once the operating system releases a terminated process's lock, the next acquisition can reclaim the project. Keep the project files on a filesystem that supports these locks and atomic file replacement.

A guarded append checks the current generation under the project lock and holds it through tail repair and flush. `AgentSession` also checks ownership before starting the backend and cooperatively cancels a running turn when it detects a takeover. A separate project execution lock stays held until the running backend and its tool calls return. After takeover, the new owner waits for that lock before starting a turn. A backend or tool that ignores cancellation can delay the next turn. Direct `ISessionStore.AppendAsync` on the underlying store is a low-level storage operation. Use the binding returned by `SessionAccess` for all writes to a managed project.

Hosts that run several independent conversations in a project can set `SessionCreateRequest.UseSessionScopedLease` when creating each session. The store records that choice in metadata version 2. Ownership, takeover, and the execution lock are then scoped to the session ID. Existing version 1 sessions retain project-scoped ownership. Upgrade readers before using version 2 sessions.

Run the offline reference flow with:

```sh
parley session create /path/to/project /path/to/worktree "Describe this session"
parley session history /path/to/project <session-id>
parley session run /path/to/project <session-id> "Continue"
parley session takeover /path/to/project <session-id> <observed-generation> "Continue"
```

Add `--interactive` before the prompt in `run` or `takeover` and enter `y` to approve the reference tool.


The stored backend and working directory govern subsequent turns. Select the backend at creation and supply its connection options each time it runs.

```sh
parley session create /path/to/project /path/to/project --backend claude --interactive -- "Describe this session"
parley session create /path/to/project /path/to/project --backend openai --endpoint http://localhost:11434/v1 --model local -- "Describe this session"
parley session create /path/to/project /path/to/project --backend codex --endpoint https://api.openai.com/v1 --secret-ref parley/codex -- "Describe this session"
parley session run /path/to/project <session-id> --endpoint http://localhost:11434/v1 --model local -- "Continue"
```

The persisted console registers `describe_session` and `ask_user` through the tool policy. Use `--mode manual`, `--mode accept-edits`, or `--mode plan` before the prompt separator. In interactive mode `y` approves a tool and a nonempty answer approves a question. Without interactive mode the host declines approval requests. Claude resumes from the native ID of its last completed turn. Governed Codex verifies its committed rollout before resuming.

OpenAI-compatible sessions restore successfully completed turns, including the model's text and native or text-format tool calls and results. New `openai_round` records retain each completed exchange with the model. Journals written before round recording restore their prior user and assistant text. A successful `/compact` replaces the earlier context with its summary. Image attachments from an earlier process are represented by a textual omission notice.

Authoritative Claude tool argument snapshots retain the existing `tool_input` record kind with empty `ArgumentsJson` and the complete replacement in `UpdatedArgumentsJson`. Consumers should replace the accumulated input for that call when `UpdatedArgumentsJson` is present. Optional structured task results use `Text` on the existing `tool_completed` record; `Result` remains the original model-facing text. Older record readers can ignore these optional values. The live `PermissionModeApplied` event is not replayed from history.

An `openai_round` with `Code` equal to `plan_mode_response` stores proposed Plan-mode text in `Text` while preserving the round's ordinary `Result`. When reconstructing plans, stage this proposal by turn ID and promote it only if that same turn's terminal record is completed. A cancelled or failed turn may retain a committed model round without having produced a completed plan.

The console allows five minutes per turn by default, including outstanding approvals. Adjust it with `--timeout-seconds`. The tool execution deadline defaults to 30 seconds and is configurable with `--tool-timeout-seconds`. It starts after approval. Ctrl+C requests cooperative cancellation. A second Ctrl+C skips the native interrupt grace period. The session retains its execution lock through backend cleanup. A stalled turn remains active and returns to running on backend activity. Timeouts and rate limits have distinct terminal statuses, and their error records precede the terminal record.

Governed Codex uses Docker on Linux or macOS. The first turn prepares the pinned image and requires access to its public build dependencies. Select a local Unix Docker context, or set `PARLEY_CODEX_DOCKER_SOCKET` to the absolute path of its socket. Keep using the same daemon for a session so recovery can find its earlier container. The protected rollout lives under the console account's private runtime directory. The project stays on the host, and the container's model channel forwards only Responses requests to the configured endpoint. Store the API key through `parley run codex auth key-store` and supply its reference with `--secret-ref`.
