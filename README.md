# Tantrum

**Fault injection for .NET LLM apps built on Microsoft.Extensions.AI.**
Wrap any `IChatClient` or `IEmbeddingGenerator` and make it fail the way real providers fail:
429s with Retry-After, 503s, timeouts, hangs, slow tails, broken JSON, streams that stop half way,
empty answers, content filters, refusals, made-up tool calls and token bills that suddenly spike.
Seeded, scriptable, observable, and assertable from your tests.

```csharp
IChatClient client = new ChatClientBuilder(realClient)
    .UseChaos(chaos => chaos
        .WithSeed(42)
        .Inject(ChaosFault.RateLimited(TimeSpan.FromSeconds(2))).OnCalls(1, 2)
        .Inject(ChaosFault.MalformedJson()).WithProbability(0.1)
        .Inject(ChaosFault.Latency(LatencyDistribution.Percentiles(
            p50: TimeSpan.FromMilliseconds(400), p95: TimeSpan.FromSeconds(2), p99: TimeSpan.FromSeconds(6)))).Always())
    .Build();
```

## Why

LLM providers do not fail like a database. They fail in their own ways, and most of those ways
are not exceptions:

- **Rate limits are routine.** A 429 with `Retry-After: 20` is not an outage. Retrying immediately makes it worse.
- **Overload comes in waves.** 503s and 529s cluster, so the fallback model matters more than the third retry.
- **Latency has a long tail.** p50 of 400 ms, p99 of 8 s, and the occasional request that never answers at all.
- **Structured output is a suggestion.** Trailing commas, a markdown fence around the JSON, "Sure! Here is the JSON:", or the
  object cut off because `max_tokens` ran out (finish reason `length`).
- **Streams break in the middle**, sometimes with an error and sometimes by just stopping, with no finish reason.
- **Tool calls go wrong.** Arguments that are not JSON, a required argument missing, a function that does not exist, the same call twice.
- **The answer can be nothing**: an empty message, a content-filter block, a polite refusal.
- **Usage can spike**: a runaway prompt or a retry storm shows up as a 20× token bill, not as an error.

Mocks that always return the happy path never exercise any of that. Tantrum sits in the
`IChatClient` pipeline and makes those failures happen on purpose, reproducibly, so your retry,
fallback and validation code gets tested before production tests it for you.

## Install

```bash
dotnet add package Tantrum           # the decorators, policies, config binding, telemetry
dotnet add package Tantrum.Testing   # FakeChatClient, FakeEmbeddingGenerator, ChaosScenario + assertions
```

Targets `net8.0` and `net10.0`. Depends on `Microsoft.Extensions.AI` 11.1.0.

## Quick start: a test

```csharp
[Fact]
public async Task Triage_survives_a_bad_minute_at_the_provider()
{
    var scenario = new ChaosScenario(seed: 7);
    var primary = scenario.Wrap(realOrFakeClient, "primary", chaos => chaos
        .Inject(ChaosFault.RateLimited(TimeSpan.FromMilliseconds(50))).OnCalls(1)
        .Inject(ChaosFault.ServiceUnavailable()).OnCalls(2, 3));
    var fallback = scenario.Wrap(otherClient, "fallback");
    var app = new TicketTriager(new ResilientChatClient(primary, fallback));

    var result = await scenario.RunAsync(() => app.TriageAsync("I was charged twice"));

    scenario.AssertSurvived();
    scenario.AssertHonoredRetryAfter("primary");
    scenario.AssertRetriedWithBackoff("primary", minAttempts: 3, increasingDelays: true);
}
```

When an assertion fails the message contains the seed and the full call journal:

```
Call #2 on 'primary' started 0.1 ms after call #1 failed; expected a backoff of at least 1 ms.
Seed: 7
Journal:
#1 primary GetResponse @ 10:41:07.112: RateLimited (HTTP 429, Retry-After 0.05 s) -> Failed [ChaosHttpException]
#2 primary GetResponse @ 10:41:07.112: ServiceUnavailable (HTTP 503) -> Failed [ChaosHttpException]
```

### Assertions

| Method | Passes when |
|---|---|
| `AssertSurvived()` | the last `RunAsync` finished without an exception |
| `AssertCrashed()` | it threw (returns the exception) |
| `AssertHandled(kind)` | a fault of that kind was injected **and** the run finished cleanly ("handled invalid JSON") |
| `AssertFaultInjected(kind, times?, client?)` | the fault happened (exactly `times` times) |
| `AssertRetriedWithBackoff(client, minAttempts, minDelay, increasingDelays)` | after a faulted call the code tried again on the same client, with a real wait in between |
| `AssertHonoredRetryAfter(client)` | every Retry-After hint was waited out before the next call |
| `AssertFellBackTo(fallback, primary?)` | the fallback client was called after the primary hit a fault |
| `AssertCallCount(client, n)` | that client saw exactly `n` calls |

They throw `ChaosAssertionException`, so they work with xUnit, NUnit, MSTest or anything else.

`FakeChatClient` gives you an offline model: fixed text, `FakeChatClient.Json(obj)`, a scripted queue
(`ThenReply`, `ThenThrow`), a tool-calling helper (`WithToolCall`) and realistic chunked streaming with a
finish reason and usage at the end.

## Fault catalog

| Fault | What your code sees | Streaming | Embeddings |
|---|---|---|---|
| `Latency(distribution)` | a delay before the call: `Fixed`, `Jitter(min, max)` or `Percentiles(p50, p95, p99)` | ✓ | ✓ |
| `RateLimited(retryAfter?)` | `ChaosHttpException` 429, `RetryAfter` set, `rate_limit_exceeded` | before first update | ✓ |
| `ServerError()` | `ChaosHttpException` 500 | before first update | ✓ |
| `ServiceUnavailable(retryAfter?)` | `ChaosHttpException` 503 | before first update | ✓ |
| `ContextLengthExceeded()` | `ChaosHttpException` 400, `context_length_exceeded`, not transient | before first update | ✓ |
| `HttpError(status, retryAfter?, message?)` | any status, e.g. 529 | before first update | ✓ |
| `Timeout(after?)` | `TaskCanceledException` wrapping `TimeoutException`, same as `HttpClient.Timeout` | before first update | ✓ |
| `Hang(safetyCap?)` | nothing, until your token cancels (or the cap, default 100 s, elapses) | before first update | ✓ |
| `TruncatedResponse(keepFraction?)` | text cut short, finish reason `Length`; JSON becomes unparseable | ✓ (buffered) | – |
| `MalformedJson(variant?)` | `TrailingComma`, `MissingClosingBrace`, `SingleQuotes`, `MarkdownFence`, `ProsePreamble`, `UnquotedKeys` | ✓ (buffered) | – |
| `StreamInterrupted(afterUpdates?, silent)` | stream stops after N updates with `HttpIOException`, or silently with no finish reason; non-streaming calls lose the whole body | ✓ | – |
| `EmptyResponse()` | an assistant message with no content | ✓ | – |
| `ContentFiltered()` | no content, finish reason `ContentFilter` | ✓ | – |
| `Refusal(message?)` | "I'm sorry, but I can't help with that request." | ✓ | – |
| `InvalidToolArguments()` | a `FunctionCallContent` whose `Exception` is set and arguments are half a JSON string | ✓ | – |
| `MissingToolArguments(removeAll)` | one (or every) argument removed from a tool call | ✓ | – |
| `UnknownTool(name?)` | a tool call to a function that was never offered (`get_weather_v2`, `search_web`...) | ✓ | – |
| `DuplicateToolCall(reuseCallId)` | the same tool call twice, with a new or the same call id | ✓ | – |
| `TokenUsageSpike(multiplier)` | `Usage` multiplied (default ×25) | ✓ | – |

Errors and latency happen **before** the inner client is called (the request never reaches the
provider). Content faults are applied **to the real response** of the inner client, so the rest of
the answer stays realistic. Content faults that do not fit (no tool call to break, no JSON to corrupt)
are skipped and not recorded.

`ChaosHttpException` derives from `HttpRequestException` and sets `StatusCode`, so existing
transport-error handling catches it. The Retry-After hint is also in `exception.Data["Retry-After"]`
for code that should not reference Tantrum.

## Triggers and determinism

```csharp
var policy = ChaosPolicy.Create(seed: 2026)
    .Inject(ChaosFault.ServerError()).OnCalls(2, 5)              // exactly calls 2 and 5
    .Inject(ChaosFault.RateLimited()).EveryNth(10)               // 10, 20, 30...
    .Inject(ChaosFault.MalformedJson()).WithProbability(0.1)     // 10% of calls
    .Inject(ChaosFault.Timeout()).Between(20, 30).WithProbability(0.5)
    .Inject(ChaosFault.StreamInterrupted()).Only(ChaosOperations.GetStreamingResponse).Always()
    .Script(ChaosFault.RateLimited(), null, ChaosFault.Timeout()) // call 1 fails, 2 passes, 3 times out
    .Build();
```

Call numbers are counted per decorated client, starting at 1. Each (seed, call number, rule) triple
gets its own random stream, so **call 7 with seed 2026 always does the same thing**, even when calls
run concurrently or you add an unrelated rule at the end. Leave the seed out and Tantrum picks one and
reports it (`policy.Seed`, assertion messages), so a failing CI run can be replayed locally.

All matching rules apply, in order: latency stacks, the first error wins, and every applicable content
fault is applied to the response.

## Configuration (toggle chaos in staging)

```json
{
  "Tantrum": {
    "Enabled": true,
    "Seed": 42,
    "Rules": [
      { "Fault": "RateLimited", "Probability": 0.05, "RetryAfter": "00:00:02" },
      { "Fault": "Latency", "P50": "00:00:00.400", "P95": "00:00:02", "P99": "00:00:06" },
      { "Fault": "ServerError", "Calls": [ 2, 5 ] },
      { "Fault": "MalformedJson", "Variant": "MarkdownFence", "EveryNth": 4 },
      { "Fault": "StreamInterrupted", "Probability": 0.1, "Operations": "GetStreamingResponse" },
      { "Fault": "HttpError", "StatusCode": 529, "FromCall": 100, "ToCall": 120 }
    ]
  }
}
```

```csharp
builder.Services.AddChatClient(sp => CreateProviderClient(sp))
    .UseFunctionInvocation()
    .UseChaosFromConfiguration();          // reads the "Tantrum" section
```

- A **missing section means no chaos**, so the line can stay in production code and only staging gets the section.
- The policy **follows configuration reloads**. Flip `Tantrum:Enabled` (or `Tantrum__Enabled=false` as an
  environment variable, or an App Configuration key) and the next call uses the new policy, no restart.
- An invalid edit keeps the previous policy; `ConfigurationChaosPolicySource.LastError` says why.
  An invalid policy at startup throws `ChaosConfigurationException` naming the rule (`rule #3 (HttpError) is invalid: HttpError needs a StatusCode`).
- If a `ChaosJournal`, `TimeProvider` or `ILoggerFactory` is registered in DI, the chaos client uses it.

Rule keys: `Fault`, trigger (`Probability` | `Calls` | `EveryNth`, plus `FromCall`/`ToCall`, `Operations`)
and fault parameters (`RetryAfter`, `StatusCode`, `Message`, `Delay`, `MinDelay`/`MaxDelay`,
`P50`/`P95`/`P99`, `SafetyCap`, `KeepFraction`, `Variant`, `AfterUpdates`, `Silent`, `FunctionName`,
`RemoveAll`, `ReuseCallId`, `Multiplier`).

### Where to put it in the pipeline

Put `UseChaos` **last** (closest to the provider) so your retry, fallback, caching and function-invocation
layers sit above it and see the faults, exactly as they would see a real provider failure:

```csharp
new ChatClientBuilder(providerClient)
    .UseFunctionInvocation()   // outer: sees UnknownTool / InvalidToolArguments
    .UseChaos(policy)          // inner: closest to the provider
    .Build();
```

## Observability

Every call and every injected fault is recorded three ways:

- **`ChaosJournal`**: in-memory, thread-safe. `Calls` (outcome, timestamps, exception, faults) and `Faults`
  (kind, detail, call number, client name, delay, Retry-After). Share one journal across primary and
  fallback clients to see the whole story.
- **`ActivitySource "Tantrum"`**: a `tantrum <operation>` activity per faulted call, with a `tantrum.fault`
  event per fault (`tantrum.fault.kind`, `tantrum.fault.detail`, `tantrum.call`, `tantrum.client`). Without a
  listener the events go on `Activity.Current`, so they show up inside your existing request traces.
- **`Meter "Tantrum"`**: `tantrum.calls`, `tantrum.faults` (tagged by kind, operation, client) and the
  `tantrum.injected_delay` histogram (ms). Add `"Tantrum"` to your OpenTelemetry meters and chart the
  faults next to your error rate.

## Samples

[`samples/SupportTriage`](samples/SupportTriage) classifies support tickets into JSON and streams draft replies,
twice: a **naive** version (one call, trust the output) and a **resilient** one:

- `ResilientChatClient`: a Polly v8 pipeline (the engine behind `Microsoft.Extensions.Http.Resilience`)
  with a per-attempt timeout, exponential retry that honours Retry-After, no retry for 400s, and a
  fallback `IChatClient`. Streams fail over only before the first update arrives.
- `ResilientTriager`: re-asks the model after broken or truncated JSON, pulls JSON out of prose and fences,
  routes content-filtered tickets to a human, and restarts streams that broke or stopped without a
  finish reason.

`dotnet run --project samples/SupportTriage` runs both against an offline "model" using the chaos policy in
`appsettings.json`:

```
              correct  to human   wrong  crashed
naive              31         -       0        9
resilient          40         0       0        0

Streamed replies (8 each):
  naive:     7 complete, 0 silently cut, 1 crashed
  resilient: 8 complete, 0 canned fallback
```

`tests/SupportTriage.Tests` proves each resilience behaviour with a `ChaosScenario`, and pins down the naive
version's failures (it crashes on the first 429, on malformed JSON and on a content filter, waits as long as a
hanging provider, and happily sends half a reply when a stream stops silently).

No real LLM is needed. To try a real one, replace `KeywordModel.Create()` with any `IChatClient`
(OpenAI, Azure OpenAI, Ollama...).

## CI usage

Chaos tests are ordinary unit tests: no server, no network, no Docker. Fix the seed so CI is reproducible,
and when you want broader coverage run the same suite over several seeds:

```csharp
[Theory]
[InlineData(1)] [InlineData(2)] [InlineData(3)] [InlineData(42)] [InlineData(2026)]
public async Task Survives_mixed_chaos(int seed) { var scenario = new ChaosScenario(seed); /* ... */ }
```

A soak test (a few hundred calls with a mixed probabilistic policy) is a good canary for regressions in
retry and fallback code; see `Soak_test_never_crashes_under_mixed_chaos` in the sample tests.

## How this differs from prior art

Chaos and mocking for LLM calls already exists in other ecosystems:

- **agentchaos** (Python; several projects go by the name) injects faults into agent tool calls and API
  responses and scores how well the agent recovers.
- **llmposter** (Rust) is a drop-in mock server for the OpenAI, Anthropic and Gemini APIs with failure
  injection, streaming chaos, scenarios and record/replay.
- **MockServer** offers an LLM chaos profile at the HTTP mock level.

Those work at the HTTP or framework level: you run a server or proxy and point the SDK at it. That is the right
tool for testing an SDK's own HTTP handling, and it is language-agnostic.

Tantrum takes a different spot: it is an **in-process `IChatClient` decorator**.

- **Provider-agnostic in .NET.** Anything behind `IChatClient` works: OpenAI, Azure OpenAI, Ollama, Anthropic,
  Bedrock, local ONNX models, your own adapters. No base-URL overrides, no wire format to emulate.
- **Faults on typed content.** Tool-call faults produce real `FunctionCallContent` objects, so
  `FunctionInvokingChatClient` and your own agent loop react the way they would in production. JSON faults hit
  `GetResponseAsync<T>` exactly where your structured-output code reads them.
- **Deterministic by seed and call number**, with assertions written for resilience
  (`AssertRetriedWithBackoff`, `AssertFellBackTo`, `AssertHandled`) instead of raw request logs.
- **No infrastructure.** No ports, containers or network, so it runs in every unit-test job, and the same
  library can be switched on in a staging deployment from configuration.

The trade-off: Tantrum sits above the provider SDK, so it does not exercise the SDK's own HTTP retry and
parsing code. If you rely on the SDK's built-in retries, test those with an HTTP-level tool and use Tantrum for
everything your application does on top.

## Build

```bash
dotnet build
dotnet test
dotnet pack -c Release -o artifacts
```

## Türkçe özet

**Tantrum**, Microsoft.Extensions.AI üzerine kurulu .NET uygulamaları için bir hata enjeksiyonu (chaos)
kütüphanesidir. Herhangi bir `IChatClient` veya `IEmbeddingGenerator`'ı sarar ve gerçek LLM sağlayıcılarının
başına gelenleri bilerek üretir: Retry-After'lı 429, 500/503, zaman aşımı, hiç dönmeyen istekler, uzun kuyruklu
gecikme, bozuk veya yarıda kesilmiş JSON, ortasında kopan stream'ler, boş cevaplar, içerik filtresi ve ret
mesajları, hatalı tool çağrıları (geçersiz argüman, eksik argüman, olmayan fonksiyon, çift çağrı) ve token
kullanımında ani sıçramalar.

- Seed ile tekrarlanabilir: aynı seed ve aynı çağrı numarası her zaman aynı hatayı üretir.
- Kurallar olasılıkla, çağrı numarasıyla (`OnCalls(2, 5)`) veya senaryo olarak (`Script(...)`) tanımlanır;
  fluent API veya `appsettings.json` ile yapılandırılır. Yapılandırma canlı yeniden yüklenir, staging'de
  restart olmadan açılıp kapatılabilir; bölüm yoksa chaos kapalıdır.
- Her hata bellek içi günlüğe (`ChaosJournal`), `ActivitySource` olaylarına ve `Meter` sayaçlarına yazılır.
- `Tantrum.Testing` paketi çevrimdışı `FakeChatClient` ve "backoff ile yeniden denedi", "yedek modele geçti",
  "bozuk JSON'u tolere etti" gibi doğrulamalar sunan `ChaosScenario` içerir.
- Örnek proje, aynı özelliğin naif ve dayanıklı (Polly v8 retry + timeout + fallback) sürümlerini kaos altında
  karşılaştırır.

## License

[MIT](LICENSE) © 2026 Anıl Düz
