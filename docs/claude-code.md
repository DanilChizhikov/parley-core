# Claude Code adapter

Install the native Claude Code CLI and check that `claude --version` works. The console also checks common installation locations. Use `--cli /path/to/claude` for a different executable and `--cwd /path/to/project` for a different project.

```sh
dotnet run --project src/Parley.Console -- run claude "Explain this project"
dotnet run --project src/Parley.Console -- run claude --mode plan "Plan a parser change"
dotnet run --project src/Parley.Console -- run claude --resume SESSION_ID "Continue the discussion"
```

The adapter maps manual, accept-edits and plan to Claude's native modes. The console declines approval requests. Claude's native modes still govern tools that do not require an approval. Use Ctrl+C to interrupt the active turn. The adapter closes the native process and settles outstanding approvals before the turn finishes.

If Claude reports that the requested conversation is missing, Parley can open a fresh native conversation and retry once. It does this before the original turn has produced model output or started tool work. The host receives a notice, and any saved Parley history remains available. When replay is unsafe, the turn fails with `claude_session_not_found`.

## Authentication

The default profile uses the native CLI sign-in. Run `run claude login` with `--auth subscription`, `--auth console` or `--auth sso` to select the native browser flow, optionally with `--email`. To inspect or end native sign-in, use `run claude status` or `run claude logout`. Use `--config-dir` to select a separate native CLI profile directory.

For explicit credentials, provision entries in the OS credential store under service `DTech.Parley` with account names formed from your chosen prefix and the suffix below. On Windows, use the generic target `DTech.Parley/PREFIX/SUFFIX`. Pass only the prefix with `--secret-ref PREFIX`.

| `--auth` | Provider settings and credential suffixes |
| --- | --- |
| `api-key` | `apiKey` |
| `oauth` | `oauthToken`, created by the native `run claude setup-token` flow |
| `gateway` | `--base-url`, optional `authToken` and `customHeaders` |
| `helper` | `--api-key-helper` with a trusted credential helper command |
| `bedrock` | `--aws-region` and optional `--bedrock-base-url`. `--bedrock-credentials profile` uses `--aws-profile`. `access-keys` uses `awsAccessKeyId`, `awsSecretAccessKey` and optional `awsSessionToken`. `bearer` uses `bedrockBearerToken`. The default uses the native AWS credential chain. |
| `vertex` | `--vertex-region`, `--vertex-project` and optional `--google-credentials` for the native Google credential provider |
| `foundry` | `--foundry-resource` or `--foundry-base-url`. Uses `foundryApiKey` unless you select the native Entra provider with `--foundry-credentials entra`. |
| `profile` | `--anthropic-profile` for a native Anthropic profile |

## Contract check

```sh
dotnet run --project src/Parley.Console -- contract claude
```

This command contacts the configured Claude provider and may incur usage. It checks streaming text, denial of a request to run a harmless tool command and cancellation during a later streamed reply in the same native session. It uses fixed prompts and only enables the Bash tool for its permission check. Ordinary CI runs the versioned replay under `tests/Parley.Core.Tests/Replay/claude/v1` without backend credentials.
