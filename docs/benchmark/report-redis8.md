<!-- Single-store re-run after switching the Redis image to redis:8.8.5. Same parameters as report.md; shared machine, latency is indicative only. -->
# Vector store benchmark (Tier 2, deterministic)

Deterministic embedder and synthetic dataset; no LLM quality is included or summed. Shared hardware: values are indicative.

Parameters: tenants=3, docs/topic=25, warm-up=20, repetitions=5, topK=10

| store | docs/s | chunks/s | vector p50/p95/p99 ms | hybrid p50/p95/p99 ms | Recall@K (vs min(K, relevant)) | Precision@K | MRR | tenant leaks | private leaks | supersede ok |
|---|---|---|---|---|---|---|---|---|---|---|
| redis | 1743.8 | 1743.8 | 2.53/3.06/3.37 | 1.95/2.35/2.55 | 1.000 | 1.000 | 1.000 | 0 | 0 | True |
