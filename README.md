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
