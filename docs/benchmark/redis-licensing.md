# Redis image and licensing decision

Checked on 2026-12-06 against the vendor's licensing page (https://redis.io/legal/licenses/) and the Redis 8.0 release notes.

## Finding
- The benchmark used `redis/redis-stack-server:7.4.0-v3`. Redis Stack 6.2.6 and later is licensed under RSALv2 **or** SSPLv1. Neither is an OSI-approved open source license, and the Docker Hub repository has had no new push since November 2025.
- Since Redis 8.0 the query engine (vector search), JSON, time series and probabilistic types are part of Redis Open Source, which is available under RSALv2, SSPLv1 **or AGPLv3**. The vendor states that Redis 8 deprecates earlier Redis and Redis Stack versions.
- Note: the upstream repository has an open question about some file headers that mention only RSALv2/SSPLv1 (redis/redis issue 16193). This project therefore does not claim that every file is AGPLv3.

## Decision
- Replace `redis-stack-server` with the official `redis:8.8.5` image in the benchmark compose file, the CI service container and the Testcontainers fixture.
- Use the image unmodified, for local benchmarking and CI only; nothing is redistributed or offered as a service. The AGPLv3 option was **accepted by the repository owner on 2026-12-06** (vendor source: https://redis.io/legal/licenses/; Redis 8+ is offered under RSALv2, SSPLv1 or AGPLv3). Status: decided.
- The Redis adapter did not change: the same `FT.CREATE` / `FT.SEARCH` KNN calls work on Redis 8 (see `report-redis8.md`: 0 tenant leaks, 0 private leaks, supersede consistent, Recall@K, Precision@K and MRR = 1.0 on the synthetic dataset).
- Alternative considered: `valkey/valkey-bundle` (BSD-3-Clause, valkey-search). It is a different engine and would need its own adapter validation, so it is not part of this comparison.

## Limits
- Image layers were not vulnerability-scanned (no scanner on the host); the CI image scan ticket covers this. The image is pinned by tag and by digest (`redis:8.8.5@sha256:fa50141efeffa53830c4fa892dbc1569c1eab16810b1787b736daf7f65238440`, the multi-arch index digest, resolved on 2026-12-06) in the compose file, the CI service container and the Testcontainers fixture.
- `report.md` still holds the original reference run with Redis Stack 7.4; `report-redis8.md` is a single-store re-run, not a full four-store re-run.
