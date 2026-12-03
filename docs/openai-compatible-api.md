# OpenAI-compatible API

The portable adapter uses the Chat Completions API on either a hosted endpoint or a server on the same machine. Supply an API base URI, such as `https://api.example.com/v1`, or the complete `/chat/completions` URI, and the model ID accepted by that endpoint.

## Reference console

```sh
dotnet run --project src/Parley.Console -- run openai --endpoint http://127.0.0.1:11434/v1 --model example-model -- "Reply with a greeting."
dotnet run --project src/Parley.Console -- contract openai --endpoint https://api.example.com/v1 --model example-model --secret-ref openai/example
```

`--secret-ref` resolves an entry in the operating system credential store under service `DTech.Parley`. On Windows the credential target is `DTech.Parley/<reference>`. Use HTTPS for authenticated remote endpoints. Leave out the flag for servers that accept unauthenticated requests.

Add `--text-tools` for models that accept tool definitions and calls through plain text. The regular console command runs without host tools. The contract command makes real model requests and checks streamed text, approved and denied calls to a harmless echo tool, and cancellation after a streamed text delta. It requires a model capable of following the selected tool protocol. CI uses synthetic replay data under `tests/Parley.Core.Tests/Replay/openai/v1`.

An SSE stream must end with `[DONE]` or report a successful `finish_reason` for the first choice before closing. A stream that closes without either fails with `openai_incomplete_stream` before any tool from that response can run. A length limit or content filter also fails the turn before tool execution. For NDJSON responses, a clean end of the HTTP body after complete JSON records is a valid terminator. The adapter uses the SSE or NDJSON media type when provided and otherwise recognizes the framing from the response body.

## Embedding the adapter

Create one `OpenAiCompatibleBackend` per `AgentSession` using the types in `Parley.Core.OpenAi`. The host owns the injected `HttpClient` and configures its handler. Use a client without default authorization headers. The adapter resolves the optional `ISecretStore` reference each turn and sets authorization on individual requests.

Pass an `IOpenAiToolExecutor` to make tools available. It supplies descriptors with JSON parameter schemas and executes approved calls through the host. The adapter checks that original and approval-updated arguments are JSON objects. The executor validates them against its tool requirements and enforces host-specific constraints. Manual and Accept Edits ask for each recognized, well-formed call. Plan blocks execution, and Full Auto is unavailable until the portable policy layer lands.

The adapter retains history for the life of the session. Sending `/compact` replaces it with a model-generated summary. The context estimator calibrates from reported usage, elides older native tool output, and drops older message groups together. It protects the initial user prompt and the last six messages, including any adjoining tool messages needed for a coherent request. Protected history can exceed the estimated budget.

The extraction maps Unity’s `Editor/Agents/Local/LocalAgentBackend.cs`, `OpenAiCompatClient.cs`, `ContextBudget.cs`, and `Streaming/` into this portable adapter. Unity project instructions, skills, MCP, and filesystem/process tools stay with their corresponding host integrations.
