# Semantic Kernel AI Plugins with Vector DB (PoC)

A C# / .NET 10 proof of concept exploring Semantic Kernel agent orchestration with custom plugins, vector-store memory abstractions, configuration guardrails, and OpenTelemetry instrumentation.

## Scope & Objective

This repository is a focused technical PoC (`ContextAwardAiPoC.sln`) demonstrating how to:

- Wire **Microsoft Semantic Kernel** with a self-hosted **Ollama** chat completion backend via configuration-validated DI (`AddSelfHostedCoreAi`).
- Decouple plugin logic (`TaskManagerPlugin`) from vector database storage behind an `IVectorStoreMemory` contract.
- Enforce fail-fast configuration guardrails (`GetOrThrowValueForKey`) before initializing AI services.
- Keep plugin behavior and configuration validation testable offline without running Ollama or Weaviate.

## Architecture

The solution under [`ContextAwardAiPoC/ContextAwardAiPoC.sln`](ContextAwardAiPoC/ContextAwardAiPoC.sln) includes:

- **`Core.Ai`** — Semantic Kernel DI setup (`AddSelfHostedCoreAi`), `IVectorStoreMemory` contract, configuration keys (`OllamaRequirements`, `WeaviateRequirements`), and `GetOrThrowValueForKey` guardrail.
- **`TaskManager.Helper`** — `TaskManagerPlugin` exposing `[KernelFunction("add_task")]` backed by `IVectorStoreMemory` and `Task` vector-store model attributes (`Microsoft.Extensions.VectorData`).
- **`Infra.Weaviate`** — gRPC client (`WeaviateClient`) and `.proto` definitions for Weaviate batch/search operations.
- **`Infra.Tracing`** — OpenTelemetry tracing and metrics configuration (`OTLP` + console exporters).
- **`Infra.Auth`** — Tenant context abstraction (`ICurrentTenant`, `CurrentTenant`).
- **`Presentation.RealTime`** — ASP.NET Core SignalR host (`ChatHub`).
- **`Core.Ai.Tests`** — Deterministic xUnit test suite covering configuration guardrails, offline `Kernel` DI registration, Semantic Kernel plugin discovery, and in-memory `IVectorStoreMemory` persistence/error handling.

## Running & Testing Locally

### 1. Build & Offline Unit Tests (No External Services Required)

`Core.Ai.Tests` uses in-memory configuration and an in-memory `IVectorStoreMemory` implementation, so it runs without Ollama or Weaviate:

```bash
cd ContextAwardAiPoC
dotnet build ContextAwardAiPoC.sln
dotnet test ContextAwardAiPoC.sln --no-build
```

### 2. Optional Local Services (Ollama & Weaviate)

To run the PoC against local infrastructure, start the containers defined in [`ContextAwardAiPoC/docker-compose.infra.yml`](ContextAwardAiPoC/docker-compose.infra.yml) (Weaviate, Ollama, and OpenTelemetry collector) and configure:

- `Ollama:IsSelfHosted` (`true`)
- `Ollama:ModelId` (e.g., `llama3.2`)
- `Ollama:ServiceEndpoint` (e.g., `http://localhost:11434`)
- `Weaviate:DatabaseUrl` (e.g., `http://localhost:8080`)
