---
name: ef-pgvector-migration
description: Use for DocMind RAG EF Core entities, PostgreSQL schema changes, pgvector indexes, and migration history.
---

# EF Core and pgvector

1. Use the Infrastructure design-time factory and EF tooling to generate model metadata. Keep the IDs and operations of migrations already shared or deployed. For a metadata repair, generate the target model of each historical migration in a temporary checkout and compare upgrade and downgrade SQL before and after.
2. Check tenant ownership and query filters when changing tenant-scoped tables. Verify installed PostgreSQL extensions and index declarations against the generated SQL, including HNSW and dimensions for vectors, GIN for text search, and GiST for planned `ltree` fields.
3. Run `has-pending-model-changes` and test the applicable upgrade and rollback paths on disposable PostgreSQL. Preserve existing data and confirm expected indexes and history rows.

See `docs/AGENT-SETUP.md` for EF commands.
