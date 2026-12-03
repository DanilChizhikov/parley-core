# Session storage

Construct `FileSessionStore` with the project root and call `CreateAsync` with the execution working directory, a backend identifier, and the available tool and feature names. The working directory may belong to a worktree. Pass a `SessionBinding` with the store and returned metadata to `AgentSession`, then use `metadata.CreateContext()` when starting a turn. The existing two-argument `AgentSession` constructor remains in-memory.

Session files live under `<project-root>/.parley/sessions/<uuid>/`. Add `/.parley/` to the project's `.gitignore` and restrict access to that directory. Prompts, responses, and raw tool arguments and results may contain sensitive text. The storage layer records explicit transcript fields and capability names. Backend options, environment, credentials, and reasoning deltas are excluded. Reported backend failures are stored with their error code.

Call `OpenAsync` to read metadata, then enumerate `ReadHistoryAsync` as needed. An entry's `Position` is the byte offset immediately after its line. Pass that position to continue reading from the next entry. An LF commits each UTF-8 JSONL record. The reader ignores an unfinished suffix, and append removes that suffix before writing. Invalid committed records fail when reached. Hosts are responsible for single-writer ownership. Opening history reads data only, with no backend startup, model-context restoration, or tool execution.

Run the offline reference flow with:

```sh
parley session create /path/to/project /path/to/worktree "Describe this session"
parley session history /path/to/project <session-id>
```
