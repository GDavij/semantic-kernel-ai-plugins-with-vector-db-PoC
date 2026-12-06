# Vector store benchmark (Tier 2, deterministic)

Deterministic embedder and synthetic dataset; no LLM quality is included or summed. Shared hardware: values are indicative.

Parameters: tenants=3, docs/topic=25, warm-up=20, repetitions=5, topK=10

| store | docs/s | chunks/s | vector p50/p95/p99 ms | hybrid p50/p95/p99 ms | Recall@K (vs min(K, relevant)) | Precision@K | MRR | tenant leaks | private leaks | supersede ok |
|---|---|---|---|---|---|---|---|---|---|---|
| pgvector | 25.6 | 25.6 | 3.66/4.95/6.65 | 3.80/4.58/4.89 | 1.000 | 1.000 | 1.000 | 0 | 0 | True |
| qdrant | 10.6 | 10.6 | 4.53/6.20/7.33 | 4.81/6.75/7.52 | 1.000 | 1.000 | 1.000 | 0 | 0 | True |
| weaviate | 822.1 | 822.1 | 6.67/9.59/12.17 | 6.43/8.98/9.59 | 1.000 | 1.000 | 1.000 | 0 | 0 | True |
| redis | 4695.7 | 4695.7 | 2.05/2.82/4.12 | 1.74/2.25/2.39 | 1.000 | 1.000 | 1.000 | 0 | 0 | True |
