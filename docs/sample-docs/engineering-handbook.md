# Engineering Handbook

## Remote Work & Core Collaboration Hours
Engineers operate on a hybrid-first schedule with core collaboration hours from 10:00 to 15:00 local time. Asynchronous written RFCs are preferred for architectural decisions before scheduling synchronous meetings.

## Architecture & Vector Storage
DocMind stores document chunks in PostgreSQL 17 using the `pgvector` extension with HNSW cosine similarity indexes, paired with GIN full-text search (`tsvector`) fused through Reciprocal Rank Fusion (RRF, k = 60).

## Code Review & Release Policy
All pull requests require at least one peer approval and green CI checks (`dotnet test` and `pnpm build`). Production deployments run through staged rollouts with automated health checks.
