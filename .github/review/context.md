# Parley Core context

Parley Core is a portable C#/.NET library for the agent and session engine, with a reference console host. Its public API follows semantic versioning. The Unity plugin and the desktop application are separate hosts; the library does not depend on Unity, Avalonia or any other UI.

The boundaries and requirements apply to the changed functionality; each PR is not expected to implement every item listed here:

- Backend adapters handle message streaming, tool calls, approvals and cancellation. Specific tools and platform integrations belong to the hosts.
- File, process, secret and host access is provided through injected abstractions. Secrets are stored in the OS keychain through `ISecretStore`; configuration contains references rather than secret values.
- Sessions are stored in `.parley/sessions/<guid>/`: `meta.json` contains the version, cwd and capability snapshot, and `messages.jsonl` is append-only. History is read incrementally; an interrupted final record must not destroy earlier records.
- A lease ensures one active writer. A second owner reads history; an explicit takeover revokes the previous owner's write authority. Resuming sessions across different hosts is deferred.
- Permission policy is enforced in Core. Full-auto requires worktree capability; paths must not escape the permitted directory, including through links. Unity tools require separate permission.
- Timeouts, heartbeat/stalled states, rate limits and cooperative cancellation must be reported to the host. Retries are allowed for idempotent reads and model requests, but not for commands or file writes.
- MCP and skills are merged by name: project configuration overrides global configuration. MCP processes run with the project or worktree as their cwd.
- Unit and replay tests run in regular CI. Contract tests against real backends gate releases; replay fixtures are updated manually.

Do not impose ASP.NET Core, EF Core, SQLite, PostgreSQL, CQRS, DDD or a network topology on the library without evidence in the PR's code and configuration. Listing these technologies in a general checklist does not establish that the project uses them.

Check compatibility of public contracts and target platforms against the actual project files, configuration and calling code. Do not invent specific .NET versions, data schemas or guarantees that are absent from the supplied code.
