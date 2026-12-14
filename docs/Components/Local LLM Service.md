---
type: component
status: current
tags:
- component
- llm
- infrastructure
aliases:
- LLM Service
---

# Local LLM Service

## Purpose

Provider-agnostic local LLM communication for the first AI stages of the CerebraStill pipeline ([[architecture]]): knowledge extraction and narrative planning. The application depends only on the `ILLMService` abstraction — it never depends on LM Studio or any specific provider directly. The current implementation talks to LM Studio or any server exposing an OpenAI-compatible `/chat/completions` API.

This component covers LLM *transport* only. No knowledge extraction, graph generation, or prompt content lives here — that is future pipeline work.

## Responsibilities

- **Chat completion** — send a `Prompt` and return assistant text plus metadata-only diagnostics (`LlmCompletionResult`).
- **Structured JSON output** — `GenerateStructuredAsync<T>()` requests JSON mode and deserializes the reply into `T`; callers never parse JSON themselves. Almost-OK model output is repaired progressively (`StructuredJsonParser`): strict parse first, then serializer leniency (comments, trailing commas, control characters inside strings), then extraction of the balanced JSON span (strips markdown fences and surrounding prose). Strictly valid content is never modified; single-quoted strings and unquoted keys are deliberately not repaired — the corrective retry ([[Features/Knowledge Extraction]]) covers those.
- **Streaming** — `StreamChatAsync` yields content deltas over server-sent events as an `IAsyncEnumerable<string>`.
- **Cancellation and timeout** — cooperative cancellation via `CancellationToken`, plus a per-request timeout from `LlmSettings.Timeout`. The timeout surfaces as a bare `TaskCanceledException` (the CTS path carries no inner `TimeoutException`), and user cancellations are filtered upstream, so the pipeline records it as a stage failure instead of mislabelling it a user cancellation.
- **Graceful failure** — malformed or unexpected server responses never crash the caller; see the error contract below.
- **Diagnostics** — one metadata-only line per call: model, duration, token counts (when reported), success/failure. Prompt and completion content are never logged.

## Public Interfaces

- **`ILLMService`** (`src/Services/`) — the only interface callers use. The exception contract is documented on the interface itself:
  - HTTP failure → `HttpRequestException` (message includes the truncated response body).
  - Cancellation or timeout → `OperationCanceledException`.
  - Malformed/unusable response shape, or structured output that fails to parse → `LlmInvalidResponseException` (the only custom exception type).
  - No other exception types are part of the contract.
- **`Prompt`** record (`src/Models/`) — `SystemPrompt` (optional), `UserPrompt`, `PromptVersion` (default `"1.0"`). The version field records the prompt template revision; user-editable system prompts and their override store live in the pipeline layer ([[Features/Prompt Editing]]). A `Prompt` may carry `Images` (`PromptImage` records — MIME type + bytes) for vision-capable models; the user message is then sent as content parts (text first, then `image_url` data: URLs), while image-free prompts keep the plain string shape byte-identical (issue: Figure Information Pipeline, phase 2).
- **`LlmSettings`** (`src/Models/`) — Endpoint (defaults to LM Studio's `http://localhost:1234/v1`), ApiKey (optional Bearer header), Model, Temperature (0.2, matching `ProjectSettingsEntity.Temperature`), MaxTokens, Timeout (120 s), ReadingWordsPerMinute (200), SpeakingWordsPerMinute (130) and EnableFigureVision (off — the optional figure-vision enrichment toggle, issue: Figure Information Pipeline, phase 2). The two WPM values are **display estimation only** — they feed the duration statistics of [[Features/MVP Avalonia UI]], never the pipeline's spoken-word budget (`DistillationSettings.WordsPerMinute`, see [[Features/Graph Analysis and Progressive Distillation]]).
- **`LlmCompletionResult`** record — `Content`, `Model`, `Duration`, nullable `PromptTokens`/`CompletionTokens`, `PromptVersion`.

## Dependencies

- `IHttpClientFactory` (from `Microsoft.Extensions.Http`, already referenced before this component) — no new package references.
- Registered in `AddCerebraStill()` (`src/Services/CerebraStillServiceCollectionExtensions.cs`) as singletons: `LlmSettings` instance, `AddHttpClient()`, `ILLMService → OpenAICompatibleLLMService`. This follows the DI rules in [[architecture]].

## Design Decisions

- **Abstraction over provider coupling.** The application depends on `ILLMService`, not LM Studio. Only `OpenAICompatibleLLMService` knows about HTTP or OpenAI request/response shapes, so swapping or adding providers stays localized. This keeps the "Infrastructure must remain replaceable" principle from [[architecture]] intact.
- **Typed `IHttpClientFactory`, not a typed client.** `LlmSettings` is a swappable singleton instance; a future settings UI can re-register it (or the service can be changed to read per-call values) without touching the service implementation.
- **Timeout is a linked `CancellationTokenSource.CancelAfter`.** Timeouts therefore surface as `OperationCanceledException`, not a distinct timeout type. A single contract keeps callers simple; tests assert via `ThrowsAnyAsync<OperationCanceledException>`. The `HttpClient` itself gets an infinite timeout per request, so its own default 100 s cap cannot fire before this CTS and silently ignore the configured value.
- **Early cancellation check.** An already-cancelled token never touches the network (`ThrowIfCancellationRequested` before `SendAsync`); a test asserts the stub handler records zero requests.
- **Response content fully buffered for non-streaming calls** (`HttpCompletionOption.ResponseContentRead`) so the timeout covers body reads, not just headers.
- **Defensive response parsing.** Responses are validated shape-by-shape (`JsonDocument`-based): non-JSON body, missing/empty `choices`, or missing content all become `LlmInvalidResponseException`. Missing `usage` yields null token counts rather than an error.
- **`max_tokens` isolated in one constant** (`MaxTokensField`) — the single point to change if a target server rejects the field name (e.g. `max_completion_tokens`).
- **Structured parsing is case-insensitive** (`PropertyNameCaseInsensitive`) because LLM JSON casing is not guaranteed to match the target type.
- **SSE streaming is forgiving by design.** Unparseable chunks, comments, and keep-alives are skipped rather than failing the stream; the sequence ends at `data: [DONE]` or end of response. Exceptions surface on enumeration, not on the call.
- **Diagnostics use `Debug.WriteLine`** (matching the existing App.axaml.cs precedent); if a logging framework ships later, only `LogDiagnostics` changes.
- **Vision content parts are additive.** A `Prompt` with `Images` sends the user message as OpenAI content parts (text first, then `image_url` data: URLs); a prompt without images keeps the plain string content byte-identical, so every text-only run is unaffected (issue: Figure Information Pipeline, phase 2).

## Limitations

- Knowledge extraction now consumes this component ([[Features/Knowledge Extraction]]); graph construction exists but is deterministic and never calls the LLM ([[Features/Concept Resolution and Knowledge Graph]]). The full pipeline is now orchestrated end-to-end by `PipelineOrchestrator` with the MVP UI on top ([[Features/MVP Avalonia UI]]); this component remains transport only.
- Streaming mode does not report token usage (most compatible servers only send it in a final chunk, if at all); documented as a `shortcut:` on the interface.
- Live LM Studio round-trip is not automated — tests use a stub `HttpMessageHandler`; verification against a real server is manual.
- Settings are editable through the LLM settings dialog and persisted via `LlmSettingsStore` to the workspace settings file; loading keeps a saved value only when it is valid (positive), so a partial or hand-edited file can never produce a broken configuration.

## Related

- [[architecture]] — pipeline stages that will consume this service; infrastructure replaceability and DI rules
- [[Features/Knowledge Extraction]] — first consumer of the structured-output path (`GenerateStructuredAsync<KnowledgeFragment>`)
- [[project]] — current implementation status
- [[persistence]] — `ProjectSettingsEntity.Temperature` alignment and future settings origin