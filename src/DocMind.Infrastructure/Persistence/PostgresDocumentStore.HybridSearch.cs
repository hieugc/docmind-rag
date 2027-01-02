using System.Collections.Concurrent;
using System.Linq.Expressions;
using DocMind.Application.Abstractions;
using DocMind.Application.Services;
using DocMind.Domain.Entities;
using DocMind.Domain.Models;
using Microsoft.EntityFrameworkCore;
using NpgsqlTypes;
using Pgvector;
using Pgvector.EntityFrameworkCore;

namespace DocMind.Infrastructure.Persistence;

public sealed partial class PostgresDocumentStore
{
    private async Task<string?> GetActiveEmbeddingSignatureAsync(CancellationToken ct)
    {
        if (settingsProvider is not null)
            return await settingsProvider.GetPersistedActiveEmbeddingSignatureAsync(ct);
        return await db.SystemSettings.AsNoTracking()
            .Where(s => s.Id == SystemSettings.SingletonId)
            .Select(s => s.ActiveEmbeddingSignature)
            .FirstOrDefaultAsync(ct);
    }

    private static readonly ConcurrentDictionary<string, bool> IterativeScanSupportByConnection = new(StringComparer.Ordinal);
    private static readonly ConcurrentDictionary<string, bool> TrgmSupportByConnection = new(StringComparer.Ordinal);

    private async Task<bool> SupportsPgTrgmAsync(CancellationToken ct)
    {
        var key = db.Database.GetConnectionString() ?? string.Empty;
        if (TrgmSupportByConnection.TryGetValue(key, out var cached))
            return cached;
        var supported = await db.Database
            .SqlQueryRaw<bool>("SELECT EXISTS (SELECT 1 FROM pg_extension WHERE extname = 'pg_trgm') AS \"Value\"")
            .SingleAsync(ct);
        TrgmSupportByConnection.TryAdd(key, supported);
        return supported;
    }

    private async Task<bool> SupportsHnswIterativeScanAsync(CancellationToken ct)
    {
        var key = db.Database.GetConnectionString() ?? string.Empty;
        if (IterativeScanSupportByConnection.TryGetValue(key, out var cached))
            return cached;
        var version = await db.Database
            .SqlQueryRaw<string>("SELECT extversion AS \"Value\" FROM pg_extension WHERE extname = 'vector'")
            .FirstOrDefaultAsync(ct);
        var supported = IsPgvectorAtLeast08(version);
        IterativeScanSupportByConnection.TryAdd(key, supported);
        return supported;
    }

    internal static bool IsPgvectorAtLeast08(string? extversion)
    {
        if (string.IsNullOrWhiteSpace(extversion)) return false;
        var clean = extversion.Split('-', '+')[0];
        var parts = clean.Split('.');
        if (parts.Length < 2 || !int.TryParse(parts[0], out var major) || !int.TryParse(parts[1], out var minor))
            return false;
        return major > 0 || minor >= 8;
    }

    public Task<IReadOnlyList<RetrievalResult>> HybridSearchAsync(
        string query,
        float[] queryEmbedding,
        int topK,
        Guid? documentIdFilter = null,
        Guid? notebookId = null,
        IReadOnlyList<Guid>? documentIds = null,
        CancellationToken ct = default,
        IReadOnlyList<Guid>? selectedNodeIds = null,
        bool vectorOnly = false)
        => HybridAsync(query, queryEmbedding, topK, new RetrievalScope(notebookId, documentIdFilter, documentIds, selectedNodeIds), vectorOnly, ct);

    public async Task<IReadOnlyList<RetrievalResult>> HybridAsync(string query, float[] queryEmbedding, int topK,
        RetrievalScope scope, bool vectorOnly, CancellationToken ct)
    {
        var candidateLimit = Math.Max(topK * 3, 15);
        var queryVector = new Vector(queryEmbedding);

        var baseQuery = ScopedChunks(scope);

        var routed = vectorOnly
            ? []
            : await RouteDocumentScoresAsync(query, queryEmbedding, scope, Math.Clamp(topK, 3, 5), ct);
        var routedDocIds = routed.Select(r => r.DocumentId).ToArray();
        Dictionary<Guid, double>? docBoosts = routed.Count > 0 ? routed.ToDictionary(r => r.DocumentId, r => r.Score) : null;
        if (scope.SoftDocumentBoosts is { Count: > 0 } softBoosts)
        {
            docBoosts ??= new Dictionary<Guid, double>(softBoosts.Count);
            foreach (var (docId, boost) in softBoosts)
                docBoosts[docId] = docBoosts.TryGetValue(docId, out var existing) ? Math.Max(existing, boost) : boost;
            routedDocIds = routedDocIds.Concat(softBoosts.Keys).Distinct().ToArray();
        }

        var activeEmbSig = await GetActiveEmbeddingSignatureAsync(ct);

        async Task<List<RetrievalResult>> QueryVectorAsync(IQueryable<DocumentChunkEntity> source, int limit)
        {
            var filtered = source.Where(c => c.Embedding != null);
            if (!string.IsNullOrWhiteSpace(activeEmbSig))
            {
                filtered = filtered.Where(c => c.Document!.EmbeddingSignature == activeEmbSig);
            }

            var rows = await filtered
                .Select(c => new
                {
                    c.Id,
                    c.DocumentId,
                    FileName = c.Document!.FileName,
                    c.ChunkIndex,
                    c.Content,
                    c.SectionTitle,
                    c.PageNumber,
                    c.IsOcr,
                    c.OcrConfidence,
                    c.NeedsReview,
                    c.NodeId,
                    c.SourceMetaJson,
                    Distance = c.Embedding!.CosineDistance(queryVector)
                })
                .OrderBy(x => x.Distance)
                .Take(limit)
                .ToListAsync(ct);

            return rows.Select(x => new RetrievalResult(
                x.Id,
                x.DocumentId,
                x.FileName,
                x.ChunkIndex,
                x.Content,
                x.SectionTitle,
                x.PageNumber,
                VectorScore: Math.Max(0, 1.0 - x.Distance),
                LexicalScore: 0,
                RrfScore: 0,
                IsOcr: x.IsOcr,
                OcrConfidence: x.OcrConfidence,
                NeedsReview: x.NeedsReview,
                NodeId: x.NodeId,
                SourceMeta: DocumentSourceMeta.Deserialize(x.SourceMetaJson),
                VectorRanked: true))
                .ToList();
        }

        async Task<T> RunInHnswSessionAsync<T>(Func<Task<T>> action)
        {
            var supportsIterativeScan = await SupportsHnswIterativeScanAsync(ct);
            await using var hnswTx = db.Database.CurrentTransaction is null
                ? await db.Database.BeginTransactionAsync(ct)
                : null;
            var setLocalSql = supportsIterativeScan
                ? "SET LOCAL hnsw.iterative_scan = relaxed_order; SET LOCAL hnsw.ef_search = 100;"
                : "SET LOCAL hnsw.ef_search = 100;";
            await db.Database.ExecuteSqlRawAsync(setLocalSql, ct);

            var result = await action();
            if (hnswTx is not null)
                await hnswTx.CommitAsync(ct);
            return result;
        }

        var vectorResults = await RunInHnswSessionAsync(async () =>
        {
            if (routedDocIds.Length > 0)
            {
                var routedLimit = Math.Max(topK * 2, 12);
                var routedVector = await QueryVectorAsync(baseQuery.Where(c => routedDocIds.Contains(c.DocumentId)), routedLimit);
                var globalVector = await QueryVectorAsync(baseQuery, candidateLimit);
                return routedVector
                    .Concat(globalVector)
                    .DistinctBy(x => x.ChunkId)
                    .OrderByDescending(x => x.VectorScore)
                    .Take(candidateLimit)
                    .ToList();
            }
            return await QueryVectorAsync(baseQuery, candidateLimit);
        });

        if (vectorOnly) return vectorResults.Take(topK).ToArray();

        async Task<List<RetrievalResult>> QueryLexicalAsync(IQueryable<DocumentChunkEntity> source, int limit)
            => AccentInsensitiveText.HasCjk(query)
                ? await SearchCjkLexicalAsync(source, query, limit, ct)
                : await SearchCascadingUnaccentFtsAsync(source, query, topK, limit, ct);

        List<RetrievalResult> lexicalResults;
        if (routedDocIds.Length > 0)
        {
            var routedLexical = await QueryLexicalAsync(
                baseQuery.Where(c => routedDocIds.Contains(c.DocumentId)),
                Math.Max(topK * 2, 12));
            var globalLexical = await QueryLexicalAsync(baseQuery, candidateLimit);
            lexicalResults = routedLexical
                .Concat(globalLexical)
                .DistinctBy(x => x.ChunkId)
                .OrderByDescending(x => x.LexicalScore)
                .Take(candidateLimit)
                .ToList();
        }
        else
        {
            lexicalResults = await QueryLexicalAsync(baseQuery, candidateLimit);
        }

        // A global candidate window can contain only one long file. Recover absent sources before fusion.
        var represented = vectorResults.Concat(lexicalResults).Select(h => h.DocumentId).Distinct().ToArray();
        if (topK > 1 && represented.Length < topK && (vectorResults.Count >= candidateLimit || lexicalResults.Count >= candidateLimit))
        {
            var missing = await baseQuery.Where(c => !represented.Contains(c.DocumentId))
                .Select(c => c.DocumentId).Distinct().OrderBy(id => id).Take(Math.Min(topK - represented.Length, 15)).ToListAsync(ct);
            if (missing.Count > 0)
            {
                var missingVectors = await RunInHnswSessionAsync(async () =>
                {
                    var collected = new List<RetrievalResult>(missing.Count);
                    foreach (var id in missing)
                    {
                        collected.AddRange(await QueryVectorAsync(baseQuery.Where(c => c.DocumentId == id), 1));
                    }
                    return collected;
                });
                vectorResults.AddRange(missingVectors);
                if (lexicalResults.Count >= candidateLimit)
                {
                    foreach (var id in missing)
                    {
                        lexicalResults.AddRange(await QueryLexicalAsync(baseQuery.Where(c => c.DocumentId == id), 1));
                    }
                }
            }
        }
        return ReciprocalRankFusion.Fuse(
            vectorResults,
            lexicalResults,
            topK,
            vectorWeight: 1.0,
            lexicalWeight: 0.72,
            documentBoosts: docBoosts);
    }

    private async Task<List<RetrievalResult>> SearchCjkLexicalAsync(
        IQueryable<DocumentChunkEntity> baseQuery,
        string query,
        int candidateLimit,
        CancellationToken ct)
    {
        var exactQuery = baseQuery;
        foreach (var term in AccentInsensitiveText.CjkTerms(query))
        {
            var literal = term.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_");
            var pattern = $"%{literal}%";
            exactQuery = exactQuery.Where(c => EF.Functions.ILike(c.Content, pattern, "!"));
        }

        var hits = await exactQuery
            .Select(c => new
            {
                c.Id,
                c.DocumentId,
                FileName = c.Document!.FileName,
                c.ChunkIndex,
                c.Content,
                c.SectionTitle,
                c.PageNumber,
                c.IsOcr,
                c.OcrConfidence,
                c.NeedsReview,
                c.NodeId,
                c.SourceMetaJson
            })
            .OrderBy(x => x.Id)
            .Take(candidateLimit)
            .ToListAsync(ct);

        if (hits.Count > 0)
        {
            return hits.Select(x => new RetrievalResult(
                x.Id, x.DocumentId, x.FileName, x.ChunkIndex, x.Content, x.SectionTitle, x.PageNumber,
                VectorScore: 0, LexicalScore: 1.0, RrfScore: 0,
                IsOcr: x.IsOcr, OcrConfidence: x.OcrConfidence, NeedsReview: x.NeedsReview,
                NodeId: x.NodeId, SourceMeta: DocumentSourceMeta.Deserialize(x.SourceMetaJson),
                LexicalRanked: true))
                .ToList();
        }

        // Only when literal ILIKE returns zero hits on unspaced CJK queries, fall back to CJK 2-gram matching.
        var bigrams = AccentInsensitiveText.CjkBigrams(query);
        if (bigrams.Length == 0)
            return [];

        var param = Expression.Parameter(typeof(DocumentChunkEntity), "c");
        var contentProp = Expression.Property(param, nameof(DocumentChunkEntity.Content));
        var efFunctions = Expression.Constant(EF.Functions);
        var ilikeMethod = typeof(NpgsqlDbFunctionsExtensions).GetMethod(
            nameof(NpgsqlDbFunctionsExtensions.ILike),
            [typeof(DbFunctions), typeof(string), typeof(string), typeof(string)])!;
        var escape = Expression.Constant("!");
        Expression? anyBigram = null;
        foreach (var bg in bigrams)
        {
            var escaped = bg.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_");
            var call = Expression.Call(null, ilikeMethod, efFunctions, contentProp, Expression.Constant($"%{escaped}%"), escape);
            anyBigram = anyBigram is null ? call : Expression.OrElse(anyBigram, call);
        }
        var predicate = Expression.Lambda<Func<DocumentChunkEntity, bool>>(anyBigram!, param);

        var candidates = await baseQuery
            .Where(predicate)
            .Select(c => new
            {
                c.Id,
                c.DocumentId,
                FileName = c.Document!.FileName,
                c.ChunkIndex,
                c.Content,
                c.SectionTitle,
                c.PageNumber,
                c.IsOcr,
                c.OcrConfidence,
                c.NeedsReview,
                c.NodeId,
                c.SourceMetaJson
            })
            .Take(Math.Min(candidateLimit * 3, 60))
            .ToListAsync(ct);

        return candidates
            .Select(x =>
            {
                var matched = bigrams.Count(bg => x.Content.Contains(bg, StringComparison.Ordinal));
                var ratio = matched / (double)bigrams.Length;
                return new { Row = x, Score = Math.Round(ratio * 0.65, 4) };
            })
            .Where(x => x.Score > 0)
            .OrderByDescending(x => x.Score).ThenBy(x => x.Row.Id)
            .Take(candidateLimit)
            .Select(x => new RetrievalResult(
                x.Row.Id, x.Row.DocumentId, x.Row.FileName, x.Row.ChunkIndex, x.Row.Content,
                x.Row.SectionTitle, x.Row.PageNumber,
                VectorScore: 0, LexicalScore: x.Score, RrfScore: 0,
                IsOcr: x.Row.IsOcr, OcrConfidence: x.Row.OcrConfidence, NeedsReview: x.Row.NeedsReview,
                NodeId: x.Row.NodeId, SourceMeta: DocumentSourceMeta.Deserialize(x.Row.SourceMetaJson),
                LexicalRanked: true))
            .ToList();
    }

    private async Task<List<RetrievalResult>> SearchCascadingUnaccentFtsAsync(
        IQueryable<DocumentChunkEntity> baseQuery,
        string query,
        int topK,
        int candidateLimit,
        CancellationToken ct)
    {
        var terms = AccentInsensitiveText.ExtractQueryTerms(query);
        if (terms.Length == 0) return [];

        var andExpr = string.Join(" & ", terms);
        var tierAHits = await baseQuery
            .Where(c => EF.Functions.ToTsVector("simple", DocMindDbContext.ImmutableUnaccent(c.Content))
                .Matches(EF.Functions.ToTsQuery("simple", andExpr)))
            .Select(c => new
            {
                c.Id,
                c.DocumentId,
                FileName = c.Document!.FileName,
                c.ChunkIndex,
                c.Content,
                c.SectionTitle,
                c.PageNumber,
                c.IsOcr,
                c.OcrConfidence,
                c.NeedsReview,
                c.NodeId,
                c.SourceMetaJson,
                Rank = (double)EF.Functions.ToTsVector("simple", DocMindDbContext.ImmutableUnaccent(c.Content))
                    .RankCoverDensity(EF.Functions.ToTsQuery("simple", andExpr), NpgsqlTsRankingNormalization.DivideByItselfPlusOne)
            })
            .OrderByDescending(x => x.Rank).ThenBy(x => x.Id)
            .Take(candidateLimit)
            .ToListAsync(ct);

        var results = tierAHits.Select(x => new RetrievalResult(
            x.Id, x.DocumentId, x.FileName, x.ChunkIndex, x.Content, x.SectionTitle, x.PageNumber,
            VectorScore: 0, LexicalScore: x.Rank, RrfScore: 0,
            IsOcr: x.IsOcr, OcrConfidence: x.OcrConfidence, NeedsReview: x.NeedsReview,
            NodeId: x.NodeId, SourceMeta: DocumentSourceMeta.Deserialize(x.SourceMetaJson)))
            .ToList();

        if (terms.Length <= 4 && results.Count > 0)
            return results;

        var needsRelaxed = (results.Count == 0 && terms.Length >= 2)
            || (terms.Length >= 5 && results.Count < Math.Min(topK, 3));
        if (needsRelaxed && results.Count < candidateLimit)
        {
            var remaining = candidateLimit - results.Count;
            var tierAIds = results.Select(r => r.ChunkId).ToArray();
            var orExpr = string.Join(" | ", terms);
            var quorum = Math.Max(2, (int)Math.Ceiling(terms.Length * 0.4));
            var quorumPredicate = BuildDistinctTermQuorumPredicate(terms, quorum);

            var tierBHits = await baseQuery
                .Where(c => !tierAIds.Contains(c.Id)
                    && EF.Functions.ToTsVector("simple", DocMindDbContext.ImmutableUnaccent(c.Content))
                        .Matches(EF.Functions.ToTsQuery("simple", orExpr)))
                .Where(quorumPredicate)
                .Select(c => new
                {
                    c.Id,
                    c.DocumentId,
                    FileName = c.Document!.FileName,
                    c.ChunkIndex,
                    c.Content,
                    c.SectionTitle,
                    c.PageNumber,
                    c.IsOcr,
                    c.OcrConfidence,
                    c.NeedsReview,
                    c.NodeId,
                    c.SourceMetaJson,
                    Rank = (double)EF.Functions.ToTsVector("simple", DocMindDbContext.ImmutableUnaccent(c.Content))
                        .RankCoverDensity(EF.Functions.ToTsQuery("simple", orExpr), NpgsqlTsRankingNormalization.DivideByItselfPlusOne)
                })
                .OrderByDescending(x => x.Rank).ThenBy(x => x.Id)
                .Take(remaining)
                .ToListAsync(ct);

            var tierACeiling = results.Count > 0 ? results.Min(r => r.LexicalScore) * 0.9 : 1.0;
            foreach (var x in tierBHits)
            {
                results.Add(new RetrievalResult(
                    x.Id, x.DocumentId, x.FileName, x.ChunkIndex, x.Content, x.SectionTitle, x.PageNumber,
                    VectorScore: 0, LexicalScore: Math.Min(x.Rank * 0.5, tierACeiling), RrfScore: 0,
                    IsOcr: x.IsOcr, OcrConfidence: x.OcrConfidence, NeedsReview: x.NeedsReview,
                    NodeId: x.NodeId, SourceMeta: DocumentSourceMeta.Deserialize(x.SourceMetaJson)));
            }
        }

        if (results.Count == 0)
            return await RunOptionalTrigramOrCodeFallbackAsync(baseQuery, terms, candidateLimit, ct);

        return results;
    }

    private async Task<List<RetrievalResult>> RunOptionalTrigramOrCodeFallbackAsync(
        IQueryable<DocumentChunkEntity> baseQuery,
        string[] terms,
        int candidateLimit,
        CancellationToken ct)
    {
        var hasPgTrgm = await SupportsPgTrgmAsync(ct);

        if (hasPgTrgm)
        {
            var folded = string.Join(' ', terms);
            if (folded.Length >= 3)
            {
                var trgmHits = await baseQuery
                    .Where(c => EF.Functions.TrigramsAreWordSimilar(folded, DocMindDbContext.ImmutableUnaccent(c.Content)))
                    .Select(c => new
                    {
                        c.Id,
                        c.DocumentId,
                        FileName = c.Document!.FileName,
                        c.ChunkIndex,
                        c.Content,
                        c.SectionTitle,
                        c.PageNumber,
                        c.IsOcr,
                        c.OcrConfidence,
                        c.NeedsReview,
                        c.NodeId,
                        c.SourceMetaJson,
                        Score = (double)EF.Functions.TrigramsWordSimilarity(folded, DocMindDbContext.ImmutableUnaccent(c.Content))
                    })
                    .OrderByDescending(x => x.Score).ThenBy(x => x.Id)
                    .Take(candidateLimit)
                    .ToListAsync(ct);

                if (trgmHits.Count > 0)
                {
                    return trgmHits.Select(x => new RetrievalResult(
                        x.Id, x.DocumentId, x.FileName, x.ChunkIndex, x.Content, x.SectionTitle, x.PageNumber,
                        VectorScore: 0, LexicalScore: x.Score * 0.25, RrfScore: 0,
                        IsOcr: x.IsOcr, OcrConfidence: x.OcrConfidence, NeedsReview: x.NeedsReview,
                        NodeId: x.NodeId, SourceMeta: DocumentSourceMeta.Deserialize(x.SourceMetaJson)))
                        .ToList();
                }
            }
        }

        // Last-resort code/identifier substring fallback (uses IX_document_chunks_Content_unaccent_trgm when pg_trgm exists).
        var codeToken = terms.FirstOrDefault(t => t.Any(char.IsDigit) && t.Length >= 3);
        if (codeToken is null) return [];

        var escaped = codeToken.Replace("!", "!!").Replace("%", "!%").Replace("_", "!_");
        var pattern = $"%{escaped}%";
        var codeHits = await baseQuery
            .Where(c => EF.Functions.ILike(DocMindDbContext.ImmutableUnaccent(c.Content), pattern, "!"))
            .Select(c => new
            {
                c.Id,
                c.DocumentId,
                FileName = c.Document!.FileName,
                c.ChunkIndex,
                c.Content,
                c.SectionTitle,
                c.PageNumber,
                c.IsOcr,
                c.OcrConfidence,
                c.NeedsReview,
                c.NodeId,
                c.SourceMetaJson
            })
            .OrderBy(x => x.Id)
            .Take(candidateLimit)
            .ToListAsync(ct);

        return codeHits.Select(x => new RetrievalResult(
            x.Id, x.DocumentId, x.FileName, x.ChunkIndex, x.Content, x.SectionTitle, x.PageNumber,
            VectorScore: 0, LexicalScore: 0.1, RrfScore: 0,
            IsOcr: x.IsOcr, OcrConfidence: x.OcrConfidence, NeedsReview: x.NeedsReview,
            NodeId: x.NodeId, SourceMeta: DocumentSourceMeta.Deserialize(x.SourceMetaJson)))
            .ToList();
    }

    private static Expression<Func<DocumentChunkEntity, bool>> BuildDistinctTermQuorumPredicate(
        IReadOnlyList<string> terms,
        int quorum)
    {
        var param = Expression.Parameter(typeof(DocumentChunkEntity), "c");
        var contentProp = Expression.Property(param, nameof(DocumentChunkEntity.Content));
        var unaccentMethod = typeof(DocMindDbContext).GetMethod(
            nameof(DocMindDbContext.ImmutableUnaccent),
            [typeof(string)])!;
        var unaccentCall = Expression.Call(null, unaccentMethod, contentProp);
        var efFunctions = Expression.Constant(EF.Functions);
        var simple = Expression.Constant("simple");
        var toTsVectorMethod = typeof(NpgsqlFullTextSearchDbFunctionsExtensions).GetMethod(
            nameof(NpgsqlFullTextSearchDbFunctionsExtensions.ToTsVector),
            [typeof(DbFunctions), typeof(string), typeof(string)])!;
        var toTsQueryMethod = typeof(NpgsqlFullTextSearchDbFunctionsExtensions).GetMethod(
            nameof(NpgsqlFullTextSearchDbFunctionsExtensions.ToTsQuery),
            [typeof(DbFunctions), typeof(string), typeof(string)])!;
        var matchesMethod = typeof(NpgsqlFullTextSearchLinqExtensions).GetMethod(
            nameof(NpgsqlFullTextSearchLinqExtensions.Matches),
            [typeof(NpgsqlTsVector), typeof(NpgsqlTsQuery)])!;

        var tsvCall = Expression.Call(null, toTsVectorMethod, efFunctions, simple, unaccentCall);
        Expression? sum = null;
        foreach (var term in terms)
        {
            var tsqCall = Expression.Call(null, toTsQueryMethod, efFunctions, simple, Expression.Constant(term));
            var matchCall = Expression.Call(null, matchesMethod, tsvCall, tsqCall);
            var hit = Expression.Condition(matchCall, Expression.Constant(1), Expression.Constant(0));
            sum = sum is null ? hit : Expression.Add(sum, hit);
        }

        var body = Expression.GreaterThanOrEqual(sum ?? Expression.Constant(0), Expression.Constant(quorum));
        return Expression.Lambda<Func<DocumentChunkEntity, bool>>(body, param);
    }
}
