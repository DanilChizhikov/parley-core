# MCP servers

The console can expose MCP tools to Claude, Codex and OpenAI-compatible sessions. Pass `--mcp` before the prompt separator on every turn where you want this access. The host reads `<project-root>/.parley/mcp.json` and an optional global file supplied through `--mcp-config <file>`.

```sh
parley session create /path/to/project /path/to/worktree --backend openai \
  --endpoint http://localhost:11434/v1 --model local \
  --mcp --mcp-config /path/to/global/mcp.json --interactive -- "Query the catalog"
```

Review both configuration files before enabling servers. The switch authorizes the host to start the selected commands and connect to the configured endpoints, including retrieving their named credentials. Stdio runs with the console user's privileges, with the session working directory and inherited environment. The worktree path sets the process's working directory. Plan and Full-auto reject MCP activation, and history access and ordinary session opens do not start servers. Interactive approval is required for each MCP call in Manual and Accept Edits. Tool annotations do not grant permission or trigger retries.

## Configuration

Names are case-sensitive. A project entry replaces the entire global entry of the same name, including its transport, arguments and credential references. Missing files are treated as empty. A malformed file fails configuration loading before startup. An invalid server entry or failed connection reports a status while compatible servers can still supply tools. Stdio takes an executable and an array of arguments. HTTP takes a Streamable HTTP endpoint.

```json
{
  "mcpServers": {
    "catalog": {
      "transport": "stdio",
      "command": "/path/to/catalog-server",
      "args": ["--format", "json"],
      "env": {
        "CATALOG_REGION": "local",
        "CATALOG_API_KEY": { "secretRef": "parley/catalog" }
      }
    },
    "reports": {
      "transport": "http",
      "url": "https://reports.example/mcp",
      "headers": {
        "Authorization": { "secretRef": "parley/reports-authorization" }
      }
    }
  }
}
```

Store the complete environment variable or header value in the OS credential store. For a bearer header include the `Bearer ` prefix in that value. Use literals for non-secret data only, including command-line arguments and endpoint paths. HTTP URLs must omit user information, query strings and fragments. HTTP credentials require TLS outside loopback. The shipped HTTP transport factory disables redirects and automatic cookies. Status text excludes raw server errors and stderr. Tool metadata and responses redact configured secret values and the credential portion of Basic and Bearer authorization headers before entering the tool registry or transcript.

The host discovers tools on each explicit activation. Capabilities saved at creation record the initial tool names. A governed Codex thread requires the same tool catalog when it resumes. Activate the same configuration when resuming a Codex thread created with MCP tools. OpenAI-compatible and Claude sessions discover the available catalog for each activated turn.

## Host integration

Use `McpConfiguration.LoadAsync` with an `IFileSystem` and the configuration project root. It reads configuration without invoking processes, opening network connections or retrieving credentials. On explicit host activation call `McpHub.ActivateAsync` with the session's actual execution directory, mode, secret store and transport factory. The status snapshot and optional `IProgress<McpServerStatus>` report connection changes. Register the hub with `ToolRegistry` and route it through the session's `IBoundedToolExecutor` and `SessionToolPolicy`. Dispose the hub when its owning session or turn ends, before releasing session ownership. Stdio shutdown gives the server one second to exit after closing input, then requests forced termination with a three-second deadline. The host process disposal contract still requires termination and reaping before disposal returns. Shutdown failures are reported through server status. Supply an HTTP handler with automatic redirection and cookies disabled. Set the activation’s environment variable comparer to match the process host. Windows uses ordinal case-insensitive names.

The client implements MCP initialization, paginated tool discovery and tool calls over newline-delimited stdio and Streamable HTTP JSON or POST event streams. It handles cancellation and closes owned transports on disposal. Re-activate to refresh the catalog or reconnect an expired session. References are resolved only for winning entries on activation. See the [MCP transport specification](https://modelcontextprotocol.io/specification/2025-11-25/basic/transports).
