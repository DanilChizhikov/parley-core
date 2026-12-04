# Session storage

Construct `FileSessionStore` with the project root and call `CreateAsync` with the execution working directory, a backend identifier, and the available tool and feature names. The working directory may belong to a worktree. For a persistent turn, construct `ProjectSessionStore` with the file store and the host's `ISessionFileLocks`, call `AcquireAsync` with the session ID, and keep the resulting `SessionAccess` alive until the turn and session disposal finish. Use `access.CreateBinding()` for `AgentSession` and `access.Metadata.CreateContext()` for turn requests. The two-argument `AgentSession` constructor uses an in-memory session.

Session files live under `<project-root>/.parley/sessions/<uuid>/`. Add `/.parley/` to the project's `.gitignore` and restrict access to that directory. Prompts, responses, and raw tool arguments and results may contain sensitive text. The storage layer records explicit transcript fields and capability names. Backend options, environment, credentials, and reasoning deltas are excluded. Reported backend failures are stored with their error code.

Call `OpenAsync` to read metadata, then enumerate `ReadHistoryAsync` as needed. An entry's `Position` is the byte offset immediately after its line. Pass that position to continue reading from the next entry. An LF commits each UTF-8 JSONL record. The reader ignores an unfinished suffix, and the writer removes that suffix before appending the next record. Invalid committed records fail when reached. Opening history reads data only.

Only one session can acquire write ownership per project root. A contender receives a read-only handle and the active session's ID and generation in `ActiveLease`. `IsWritable` reports the handle's admission state. Use `EnsureWritableAsync` to check current ownership before a consequential host operation. `TakeoverAsync` requires the observed `SessionLeaseInfo`. It replaces ownership of that session only if the observed generation still matches. Releasing a previous handle leaves its replacement in place.

The reference console uses operating-system locks on Windows, macOS and Linux. Host lock implementations must provide an exclusive file lock that also excludes independent acquisitions in the same process. `TryAcquire` returns null on contention and throws if locking fails. The stable `.parley/session.lock` coordinates lease changes and transcript writes. A distinct ownership lock stays open for each live generation. Once the operating system releases a terminated process's lock, the next acquisition can reclaim the project. Keep the project files on a filesystem that supports these locks and atomic file replacement.

A guarded append checks the current generation under the project lock and holds it through tail repair and flush. `AgentSession` also checks ownership before starting the backend and cooperatively cancels a running turn when it detects a takeover. External operations already in progress can continue if their backend ignores cancellation. Direct `ISessionStore.AppendAsync` on the underlying store is a low-level storage operation. Use the binding returned by `SessionAccess` for all writes to a managed project.

Run the offline reference flow with:

```sh
parley session create /path/to/project /path/to/worktree "Describe this session"
parley session history /path/to/project <session-id>
parley session run /path/to/project <session-id> "Continue"
parley session takeover /path/to/project <session-id> <observed-generation> "Continue"
```

Add `--interactive` before the prompt in `run` or `takeover` and enter `y` to approve the reference tool.
