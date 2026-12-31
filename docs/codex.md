# Codex adapter

The console host starts the Codex CLI app server during a turn. It streams assistant text to stdout and prints the native thread ID to stderr. Pass that ID back with `--resume` when using native CLI credentials. Core hosts can read the same ID from `BackendSessionStarted`.

```sh
dotnet run --project src/Parley.Console -- run codex -- "Summarize this project."
dotnet run --project src/Parley.Console -- run codex --resume YOUR_THREAD_ID -- "Continue."
dotnet run --project src/Parley.Console -- run codex --interactive --mode manual -- "Describe the proposed edit."
```

Manual uses a read-only sandbox and requests approval for actions outside it. Accept Edits allows writes within the workspace and requests approval for escalation. Plan uses Codex plan collaboration with a read-only sandbox and disables permission escalation. These modes disable sandbox network access. The console denies approval requests by default. With `--interactive` on a terminal, it shows the request and accepts explicit confirmation or an answer to a question.

Core hosts decide through `ISessionHost.RequestApprovalAsync`. Approvals apply to the original native operation. If the host supplies replacement arguments for a native operation, the adapter declines it. User input accepts `UpdatedArgumentsJson` with an `answers` object keyed by question ID, or an answer in `Message`. Ctrl+C interrupts the active turn and stops the child process if it does not settle.

Core hosts can set `CodexOptions.ThreadDeveloperInstructions` for developer guidance on native thread start, resume, and fork while leaving the built-in collaboration instructions intact. The existing `DeveloperInstructions` option continues to override collaboration-mode instructions and is used as thread guidance when `ThreadDeveloperInstructions` is unset. Leave `DeveloperInstructions` unset to keep the native Plan and Default presets when switching modes.

The console shows plan steps as Codex updates them. After a successful planning turn it presents the final plan for review. In interactive mode, enter `yes` to continue in Manual using the same Codex thread, or enter feedback to revise the plan. A blank answer or `no` ends the interaction. Without interactive input the console leaves the plan for review and stops after the planning turn.

Hosts using native tool policy can provide explicitly selected folders in `CodexOptions.AdditionalWritableRoots`. The default is empty. Native Accept Edits turns validate each absolute directory and include distinct additional paths in the workspace sandbox. Missing folders, linked paths, parent traversal and filesystem roots fail the turn before launch. Recreate the backend after changing the selection. Manual, Plan and governed runs receive no extra write access.

## Authentication

The default uses CLI-managed credentials, including the CLI's existing `CODEX_HOME` and its credential configuration. The console exposes native browser login, device login, status and logout.

```sh
dotnet run --project src/Parley.Console -- run codex auth login
dotnet run --project src/Parley.Console -- run codex auth device-login
dotnet run --project src/Parley.Console -- run codex auth status
dotnet run --project src/Parley.Console -- run codex auth logout
```

For an app-managed API key, store it under a name in the OS credential store and pass only that name to Parley. The store command reads concealed terminal input or redirected stdin. The adapter requires Codex CLI 0.162.0 or newer, creates an isolated temporary Codex home in the console host, and signs in over stdin with ephemeral credentials. The temporary home lasts for the owning backend instance. A fresh console invocation in app-key mode starts a new thread.

```sh
dotnet run --project src/Parley.Console -- run codex auth key-store codex/work
dotnet run --project src/Parley.Console -- run codex --key-ref codex/work -- "Summarize this project."
```

## Release contract

In an authorized environment with Codex installed and an account configured, use an empty working directory for the release contract. It checks receipt of the requested text, a denied native approval, and cancellation after streamed output.

```sh
dotnet run --project src/Parley.Console -- contract codex --real --cwd /path/to/empty/directory
```

Set `--cli` to select an installed CLI executable. The ordinary CI suite uses versioned JSONL app-server transcripts under `tests/Parley.Core.Tests/Replay/Codex` and runs without credentials.
