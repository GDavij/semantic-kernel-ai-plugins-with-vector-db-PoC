# AI Agent Plugins with Vector DB (PoC)

A C# / .NET 10 proof of concept built with **Microsoft Agent Framework** (`Microsoft.Agents.AI` 1.28.0) and **Microsoft.Extensions.AI** (`11.0.1`), connecting an OpenAI-compatible local LLM provider (**LM Studio**) with vector-store memory abstractions, configuration guardrails, and OpenTelemetry instrumentation.

## Scope & Objective

This repository (`ContextAwardAiPoC.sln`) is a focused technical PoC demonstrating how to:

- Wire **Microsoft Agent Framework** (`AIAgent` / `ChatClientAgent`) to a local **LM Studio** OpenAI-compatible endpoint (`http://localhost:1234/v1`) via `OpenAIClient` and `Microsoft.Agents.AI.OpenAI`.
- Decouple agent tool/plugin logic (`TaskManagerPlugin` exposing `add_task` via `AIFunctionFactory.Create`) from vector database storage behind an `IVectorStoreMemory` contract.
- Enforce fail-fast configuration guardrails (`GetOrThrowValueForKey`) before initializing AI services.
- Keep agent registration, tool discovery, and vector-memory persistence testable 100% offline without running LM Studio or Weaviate.

## Architecture & SDK Decision

- **Agent SDK:** Migrated from `Microsoft.SemanticKernel` + `Connectors.Ollama` (1.56.0) to **Microsoft Agent Framework** (`Microsoft.Agents.AI` 1.28.0, `Microsoft.Agents.AI.OpenAI` 1.28.0) and `Microsoft.Extensions.AI.OpenAI` (11.0.1), which have stable NuGet releases compatible with `.NET 10`.
- **Solution Layout (`ContextAwardAiPoC/`):**
  - **`Core.Ai`** — `AddSelfHostedCoreAi` DI setup (`OpenAIClient` → `IChatClient` + `AIAgent`), `IVectorStoreMemory` contract, `LmStudioRequirements` / `WeaviateRequirements` keys, and `GetOrThrowValueForKey` guardrail.
  - **`TaskManager.Helper`** — `TaskManagerPlugin` exposing `add_task` (`AITool`) backed by `IVectorStoreMemory` and `Task` vector-store model attributes (`Microsoft.Extensions.VectorData`).
  - **`Infra.Weaviate`** — gRPC client (`WeaviateClient`) and `.proto` definitions for Weaviate batch/search operations.
  - **`Infra.Tracing`** — OpenTelemetry tracing and metrics configuration (`OTLP` + console exporters).
  - **`Infra.Auth`** — Tenant context abstraction (`ICurrentTenant`, `CurrentTenant`).
  - **`Presentation.Console`** — Console host with interactive loop and `--smoke` single-shot mode for testing against LM Studio.
  - **`Presentation.RealTime`** — ASP.NET Core SignalR host (`ChatHub`).
  - **`Core.Ai.Tests`** — Deterministic xUnit test suite covering configuration guardrails, offline `AIAgent` / `IChatClient` DI registration, `TaskManagerPlugin` tool registration, and in-memory `IVectorStoreMemory` persistence/error handling.

## Running & Testing Locally

### 1. Build & Offline Unit Tests (No External Services Required)

`Core.Ai.Tests` uses in-memory configuration and an in-memory `IVectorStoreMemory` implementation, so it runs without LM Studio or Weaviate:

```bash
cd ContextAwardAiPoC
dotnet build ContextAwardAiPoC.sln
dotnet test ContextAwardAiPoC.sln --no-build
```

### 2. Running Against Local LM Studio

1. Start **LM Studio** and enable the local OpenAI-compatible server (default: `http://localhost:1234/v1`) with a chat model loaded.
2. Configure `Presentation.Console/appsettings.json` or pass environment variables (no secrets required for local LM Studio; `LmStudio:ApiKey` is optional):
   ```bash
   export IsSelfHosted=true
   export LmStudio__ServiceEndpoint="http://localhost:1234/v1"
   export LmStudio__ModelId="<loaded-model-id>"
   export ConnectionStrings__Weaviate__Url="http://localhost:8080"
   ```
3. Run a single-shot smoke check:
   ```bash
   cd ContextAwardAiPoC
   dotnet run --project Presentation.Console/Presentation.Console.csproj -- --smoke "Reply with OK and nothing else."
   ```

### 3. Optional Vector Store & Telemetry Containers

[`ContextAwardAiPoC/docker-compose.infra.yml`](ContextAwardAiPoC/docker-compose.infra.yml) defines optional Weaviate and OpenTelemetry collector services for local integration testing.

## RAG Workflows and Vector Store Benchmark

`Core.Rag` defines a store-agnostic retrieval contract (`IKnowledgeStore`) and five deterministic workflows: scoped hybrid retrieval, bounded context assembly with citations, proposal validation with a human-approval gate and audit receipt, incremental ingestion with versioning and superseding, and append-only ambiguity resolution. Authorization (`TenantId`, `ProjectId`, `UserId`, document types, status, access scope) is applied by every store before ranking; vector similarity is never an authorization source.

### Projects

| Project | Role |
|---|---|
| `Core.Rag` | Contracts, deterministic 768-d embedder, golden dataset, the five workflows, in-memory reference store |
| `Core.Rag.Maf` | Microsoft Agent Framework 1.28.0 workflows (`WorkflowBuilder`, typed executors): the grounded-proposal workflow plus the six scenarios below (`Scenarios/`). Emits `workflow.run`, `policy.validate` and per-scenario spans; framework spans (`executor.process`, `edge_group.process`, `workflow_invoke`) are routed to the same `Rag.Workflows` source |
| `Infra.Canonical.PostgreSql` | Authoritative state (documents, audit receipts, ambiguity events). Row-level security keyed by `app.tenant_id`, forced for the table owner; receipts and events are append-only (privileges and triggers) |
| `Infra.Stores` | Adapters: PostgreSQL + pgvector, Qdrant (REST), Weaviate (REST/GraphQL), Redis (RediSearch) |
| `Infra.Observability` | ActivitySource/Meter, OTLP export, instrumented store decorator |
| `Benchmark.Runner` | Tier 2 benchmark and the Agent Framework scenario steps; writes `report.json` and `report.md` |
| `Eval.LmStudio` | Tier 3 optional local evaluation |

Vector stores are derived indexes. Whether a user may see a document is decided by the canonical PostgreSQL state and by the same filter snapshot applied in every store; a store is never trusted to widen access.

### Evidence tiers (never summed)

| Tier | What | How to run |
|---|---|---|
| 1 | Offline, deterministic tests: workflows, MAF workflow and scenarios, isolation, supersede, approval gate, checkpoint resume | `dotnet test ContextAwardAiPoC/ContextAwardAiPoC.sln` (canonical tests need a container runtime or `CANONICAL_TEST_ADMIN_CONNECTION`) |
| 2 | Same golden dataset against PostgreSQL+pgvector, Qdrant, Weaviate and Redis | see below |
| 3 | Optional local evaluation with real embeddings from an OpenAI-compatible server (LM Studio) | `dotnet run -c Release --project ContextAwardAiPoC/Eval.LmStudio` |

Tier 3 is local-only and not part of CI because it needs a running model server and models that are not available on hosted runners. It embeds six single-chunk documents and six paraphrase queries (no shared keywords) and compares vector-only retrieval with the deterministic hashing embedder. A reference run is in `docs/benchmark/tier3.json` (hashing MRR 0.33 vs `text-embedding-nomic-embed-text-v1.5` MRR 1.00 on this tiny set). It is illustrative, not a general quality claim.

### Run the Tier 2 benchmark

```bash
podman compose -f docker-compose.benchmark.yml up -d      # or: docker compose ...
cd ContextAwardAiPoC
OTEL_EXPORTER_OTLP_ENDPOINT=http://localhost:14317 \
  dotnet run -c Release --project Benchmark.Runner            # optional arg: pgvector,qdrant,weaviate,redis
```

The runner writes `report.json` and `report.md` (default `benchmark-results/`; override with `BENCH_OUTPUT`). Parameters: `BENCH_TENANTS`, `BENCH_DOCS_PER_TOPIC`, `BENCH_WARMUP`, `BENCH_REPETITIONS`, `BENCH_TOPK`. A reference result is in `docs/benchmark/report.md`.

### Observability

Traces and metrics are exported over OTLP to the collector in the compose stack, which forwards traces to Jaeger and exposes metrics to Prometheus. The Grafana dashboard `benchmark/grafana/dashboards/store-comparison.json` is provisioned automatically and compares the stores side by side.

- Grafana: http://localhost:13000 (dashboard "Vector store comparison", anonymous viewer)
- Jaeger: http://localhost:16686 (spans `workflow.run`, `rag.retrieve`, `rag.retrieve.step`, `rag.filter`, `rag.ingest`, `policy.validate`)
- Prometheus: http://localhost:19090

Metrics: `rag.query.duration`, `rag.ingestion.duration`, `rag.workflow.duration` (histograms), `rag.tenant.leak.checks`, plus counters for tokens, estimated cost and validation outcomes that are declared for model-backed workflows (the deterministic workflows do not produce tokens).

### Limitations

The dataset is synthetic and the Tier 2 embedder is a deterministic hashing embedder, so recall/MRR values mostly validate filtering and plumbing, not semantic quality. Ingestion throughput is dominated by each adapter's write path (per-document writes with different durability settings) and is not a tuned bulk-load comparison. Latency was measured on a shared machine; treat it as indicative. The Redis adapter runs against the official `redis:8.8.5` image (Redis Open Source, used unmodified under the AGPLv3 option); see `docs/benchmark/redis-licensing.md` for the license check and its limits.

## Agent Framework scenarios (MEM-213)

`Core.Rag.Maf/Scenarios/` ports workflows 4 and 5 of `Core.Rag` to the Microsoft Agent Framework (MAF) and adds the orchestration patterns below. All of them are offline and deterministic (in-memory store, scripted model, fixed clock, counter-based ids), have `Core.Rag.Maf.Tests/Scenarios/*` tests, emit OpenTelemetry spans and run as a step of `Benchmark.Runner`. Only APIs of the stable `Microsoft.Agents.AI.Workflows` 1.28.0 are used (nothing marked experimental).

| Workflow of `Core.Rag` | MAF form | Scenario |
|---|---|---|
| 1 scoped retrieval, 2 context assembly, 3 validation + approval | `retrieve -> assemble -> draft -> validate` (`GroundedProposalWorkflow`, sequential typed pipeline with a conditional refusal branch) | C2 replaces the approval gate by a real pause |
| 4 incremental ingestion with supersede | `chunk -> embed -> upsert -> supersede` (sequential typed pipeline) | C3 |
| 5 ambiguity resolution | `detect -> request port -> apply -> detect` (bounded cycle) | C4 |

What is native in MAF 1.28.0 and what is composed here: sequential pipelines, fan-out/fan-in, handoff, request ports (human in the loop), tool approval, checkpoints and OpenTelemetry are native. Retry, timeout and compensation are **composed** (Polly through `Microsoft.Extensions.Resilience` 11.0.1 inside an executor, plus conditional edges to a compensation executor); there is no `WithRetry`/`WithTimeout`. MCP is composed with the official `ModelContextProtocol` 2.4.1 SDK.

Things the implementation had to respect (found by running it):

- An executor must declare every message type it sends with `[SendsMessage]`; otherwise the executor fails at run time.
- A fan-in barrier delivers one message per source, in any order, to the target handler; a branch that fails must still send a result or the barrier never closes.
- `StreamingRun.WatchStreamAsync()` blocks while a request is pending; `WatchStreamAsync(blockOnPendingRequest: false, ...)` ends at the pause and is what a host uses to persist and exit.
- `FileSystemJsonCheckpointStore` takes an exclusive lock on its directory; a host opens it per operation (a resume from "another process" is a new store and a new workflow over the same directory).
- Resuming requires the same topology and executor ids; a changed workflow fails with `InvalidDataException`.
- Handoff tools are named `handoff_to_<n>` and carry the target agent's description; agent executor ids are `<name>_<id>`. Tool call ids must be unique across the shared handoff conversation.
- `WorkflowTelemetryOptions.EnableSensitiveData` is obsolete in 1.28.0 (payload attributes are no longer emitted). The framework's default `ActivitySource` is `Microsoft.Agents.AI.Workflows`; the workflows here pass `RagTelemetry.Source` (`Rag.Workflows`) so one `AddSource` covers everything.
- The MCP SDK supports an in-memory transport (`StreamServerTransport`/`StreamClientTransport` over `System.IO.Pipelines`), so the MCP tests need no child process.

### Determinism and concurrency fixes (G1-G5)

`ProposalId` is a truncated SHA-256 of the query (it used `string.GetHashCode`, randomized per process, which broke resume across processes); the grounded workflow has a stable name and OpenTelemetry; `AuditLog`, `AmbiguityResolutionWorkflow` and the ingestion version ledger are thread-safe (`DocumentVersionLedger` reserves versions atomically); receipt and event ids come from an injectable factory (default `Guid.CreateVersion7`).

### C1 - Federated retrieval (fan-out / fan-in)

```mermaid
flowchart LR
  Q[FederatedQueryExecutor] -->|fan-out| S1[retrieve-store-1]
  Q --> S2[retrieve-store-2]
  Q --> S3[retrieve-store-N]
  S1 -->|fan-in barrier| M[MergeRrfExecutor]
  S2 --> M
  S3 --> M
  M -->|0 leaks| O[FederatedOutputExecutor]
  M -->|leaks > 0| R[FederatedRefuseExecutor]
```

Same query against N stores concurrently, reciprocal rank fusion (k = 60, order-independent), per-store leak check; any leak refuses the whole result, a failing store yields a `Degraded` partial result. Spans: `federated.run`, `federated.store` (`store`, `hits`, `leaked`), `federated.merge` (`method=rrf`, `k`).

### C2 - Durable human approval (pause, checkpoint, resume)

```mermaid
flowchart LR
  R[retrieve] --> A[assemble] --> D[draft] --> V[policy-validate]
  V -->|violations| X[receipt-policy: rejected-by-policy]
  V -->|passed| P((RequestPort approval))
  P -->|Approve / Reject| H[receipt-human]
  A -->|refused| F[refuse]
```

`DurableApprovalWorkflow.StartAsync` runs to the port, returns `AwaitingApproval` with the `CheckpointInfo` and exits; `ResumeAsync` builds a new workflow and a new `CheckpointManager` over the same directory and answers. A policy failure never opens the port. Spans: `approval.requested`, `approval.decided`, `checkpoint.saved`, `checkpoint.restored`, `policy.validate`. The checkpoint directory is a trust boundary: use a private directory and never resume from a checkpoint that came from outside.

### C3 - Resilient ingestion (retry, timeout, compensation)

```mermaid
flowchart LR
  C[chunk] --> E[embed: retry + timeout] --> U[upsert: stage as superseded] --> S[supersede: activate new, retire previous] --> OK[Ingested]
  E -->|exhausted| F[compensate]
  U -->|error| F
  S -->|error| F
  F --> OUT[Compensated]
```

`IKnowledgeStore` has no delete-by-version, so the saga stages the new version as `Superseded` (invisible) and activates it last; compensation re-upserts the staged chunks as `Superseded` (a tombstone), which leaves the previous version as the only active one. Spans: `ingest.step`, `ingest.retry` (`attempt`), `ingest.timeout`, `ingest.compensate` (`reason`, `version`).

### C4 - Ambiguity clarification loop

```mermaid
flowchart LR
  R[retrieve] --> A[assemble] --> S[ambiguity-start] --> D{ambiguity-detect}
  D -->|no tie| O[Resolved]
  D -->|tie| Q((RequestPort question)) --> AP[ambiguity-apply: append-only event] --> D
  D -->|round limit| H[NeedsHuman]
```

The round counter lives in checkpointed workflow state, so a resume keeps it. Each answer narrows the candidates and appends an event (`AmbiguityResolutionWorkflow`); corrections append a new event. Spans: `ambiguity.detected`, `ambiguity.resolved`, `ambiguity.rounds`.

### C5 - Multi-agent handoff with tool approval

```mermaid
flowchart LR
  U[user] --> T[triage_agent]
  T -->|handoff| RA[retrieval_agent: search_knowledge]
  RA -->|handoff| W[writer_agent]
  W -->|handoff| RV[reviewer_agent: publish_proposal needs approval]
  RV -->|tool approval request| H((human))
  H --> RV
```

Stable handoff orchestration with a scripted offline `IChatClient` (`ScriptedChatClient`), so no model is involved and no model quality is measured. `search_knowledge` is fixed to the session's tenant; arguments such as `tenantId` sent by the "model" are ignored. `publish_proposal` is wrapped in `ApprovalRequiredAIFunction`: a denial never executes it. `WithAutonomousMode(turnLimit)` bounds an agent that never hands off. Spans: `agent.handoff` (`from`, `to`), `tool.call` (`tool`, `approved`), and per agent `invoke_agent <name>` / `execute_tool <tool>` from the agent instrumentation (the handoff builder returns a workflow with no OpenTelemetry hook, so `executor.process` spans are not emitted for this scenario).

### C6 - Retrieval as an MCP tool

```mermaid
flowchart LR
  A[ChatClientAgent] -->|AIFunction| C[McpClient]
  C -->|in-memory pipes| S[McpServer: search_knowledge, read-only]
  S --> RW[ScopedRetrievalWorkflow, session tenant]
```

The server exposes one read-only tool; the tenant comes from the session filter, never from arguments. Span: `mcp.tool.call` (`tool`, `tenant`).

### Running the scenarios

```bash
dotnet test ContextAwardAiPoC/Core.Rag.Maf.Tests            # all scenarios, offline
cd ContextAwardAiPoC && BENCH_OUTPUT=out dotnet run -c Release --project Benchmark.Runner -- ""   # scenario steps only (no stores)
```

With store names (`pgvector,qdrant,...`) the `federated` step uses the adapters that started; set `BENCH_SCENARIOS=false` to skip the scenario steps. Steps: `federated`, `approval-durable` (pause-to-resume time), `ingest-chaos` (injected failures, attempts, compensations, orphan chunks), `ambiguity-loop`, `agent-panel` (scripted model), `mcp-tool` (in-memory MCP transport; a `tenantId` argument must not widen access).

## Security pipelines

`.github/workflows/ci.yml`: every action is pinned to a full commit SHA with its version in a comment, `permissions` are `contents: read` (CodeQL adds `security-events: write` and `actions: read`), checkouts do not persist credentials and every job has `timeout-minutes`. Jobs: build with `-warnaserror` + offline tests + coverage + NuGet audit (fails on vulnerable direct or transitive packages), image build + Trivy (HIGH/CRITICAL, fails), Trivy filesystem scan of Dockerfiles/compose/dependencies (fails), CodeQL (C#), gitleaks, dependency review, Testcontainers integration tests and the Tier 2 benchmark. Dart is not part of this repository.
