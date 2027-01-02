using DocMind.Application.Abstractions;
using DocMind.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Design;
using Pgvector;

namespace DocMind.Infrastructure.Persistence;

public sealed class DocMindDbContext(
    DbContextOptions<DocMindDbContext> options,
    ITenantContext tenantContext) : DbContext(options)
{
    private Guid CurrentTenantId => tenantContext.TenantId;
    private string CurrentOwnerUserId => tenantContext.GetOwnerUserId();

    public DbSet<Tenant> Tenants => Set<Tenant>();
    public DbSet<AdminAuditEvent> AdminAuditEvents => Set<AdminAuditEvent>();
    public DbSet<OcrCorrection> OcrCorrections => Set<OcrCorrection>();
    public DbSet<Notebook> Notebooks => Set<Notebook>();
    public DbSet<KnowledgeDocument> Documents => Set<KnowledgeDocument>();
    public DbSet<DocumentChunkEntity> Chunks => Set<DocumentChunkEntity>();
    internal DbSet<DocumentNodeEntity> Nodes => Set<DocumentNodeEntity>();
    internal DbSet<SpreadsheetSheet> Sheets => Set<SpreadsheetSheet>();
    internal DbSet<SpreadsheetRow> SheetRows => Set<SpreadsheetRow>();
    public DbSet<StudioArtifact> StudioArtifacts => Set<StudioArtifact>();
    public DbSet<Note> Notes => Set<Note>();
    public DbSet<IngestionJob> IngestionJobs => Set<IngestionJob>();
    public DbSet<ProvisionedAccount> ProvisionedAccounts => Set<ProvisionedAccount>();
    public DbSet<ChatSession> ChatSessions => Set<ChatSession>();
    public DbSet<StoredChatMessage> ChatMessages => Set<StoredChatMessage>();
    public DbSet<ChatFeedback> ChatFeedbacks => Set<ChatFeedback>();
    public DbSet<EvalRun> EvalRuns => Set<EvalRun>();
    public DbSet<OcrCacheEntry> OcrCacheEntries => Set<OcrCacheEntry>();
    public DbSet<EmbeddingCacheEntry> EmbeddingCacheEntries => Set<EmbeddingCacheEntry>();
    public DbSet<DocumentEntityLink> EntityLinks => Set<DocumentEntityLink>();
    public DbSet<ExternalSyncSource> ExternalSyncSources => Set<ExternalSyncSource>();
    public DbSet<ExternalSyncItem> ExternalSyncItems => Set<ExternalSyncItem>();
    internal DbSet<ExchangeRate> ExchangeRates => Set<ExchangeRate>();
    public DbSet<SystemSettings> SystemSettings => Set<SystemSettings>();

    public static string ImmutableUnaccent(string value)
        => throw new NotSupportedException("This function is translated to PostgreSQL.");

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasPostgresExtension("vector");
        modelBuilder.HasPostgresExtension("ltree");
        modelBuilder.HasDbFunction(typeof(DocMindDbContext).GetMethod(nameof(ImmutableUnaccent))!)
            .HasName("immutable_unaccent").HasSchema("public");

        modelBuilder.Entity<ExchangeRate>(entity =>
        {
            entity.ToTable("exchange_rates", table =>
            {
                table.HasCheckConstraint("ck_exchange_rates_positive", "\"Rate\" > 0");
                table.HasCheckConstraint("ck_exchange_rates_distinct", "\"BaseCurrency\" <> \"QuoteCurrency\"");
            });
            entity.HasKey(x => x.Id);
            entity.Property(x => x.BaseCurrency).HasMaxLength(3).IsRequired();
            entity.Property(x => x.QuoteCurrency).HasMaxLength(3).IsRequired();
            entity.Property(x => x.Source).HasMaxLength(128).IsRequired();
            entity.Property(x => x.Rate).HasPrecision(20, 8);
            entity.HasIndex(x => new { x.BaseCurrency, x.QuoteCurrency, x.EffectiveDate })
                .IsUnique().HasFilter("\"IsActive\"");
        });

        modelBuilder.Entity<OcrDailyUsage>(entity =>
        {
            entity.ToTable("ocr_daily_usage");
            entity.HasKey(x => new { x.TenantId, x.UtcDay });
            entity.HasQueryFilter(x => x.TenantId == tenantContext.TenantId);
        });

        modelBuilder.Entity<AccountDailyUsage>(entity =>
        {
            entity.ToTable("account_daily_usage");
            entity.HasKey(x => new { x.ScopeId, x.UtcDay });
            entity.HasIndex(x => new { x.AccountId, x.UtcDay });
            entity.HasQueryFilter(x => x.TenantId == tenantContext.TenantId);
        });

        modelBuilder.Entity<Tenant>(entity =>
        {
            entity.ToTable("tenants");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Name).HasMaxLength(256).IsRequired();
            entity.Property(x => x.DefaultAgentPrompt).HasMaxLength(4000);
            entity.Property(x => x.MaxDailySpendUsd).HasPrecision(18, 4);
            entity.Property(x => x.SigningKeyRef).HasMaxLength(128);
        });

        modelBuilder.Entity<AdminAuditEvent>(entity =>
        {
            entity.ToTable("admin_audit_events");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.ActorLabel).HasMaxLength(256).IsRequired();
            entity.Property(x => x.TargetOwnerUserId).HasMaxLength(128).IsRequired();
            entity.Property(x => x.Action).HasMaxLength(128).IsRequired();
            entity.Property(x => x.BeforeHash).HasMaxLength(128);
            entity.Property(x => x.AfterHash).HasMaxLength(128);
            entity.Property(x => x.Reason).HasMaxLength(1000);
            entity.HasIndex(x => new { x.TargetTenantId, x.CreatedAtUtc });
            entity.HasIndex(x => new { x.DocumentId, x.CreatedAtUtc });
        });

        modelBuilder.Entity<OcrCorrection>(entity =>
        {
            entity.ToTable("ocr_corrections");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.OwnerUserId).HasMaxLength(128).IsRequired();
            entity.Property(x => x.ErrorCategory).HasMaxLength(64).IsRequired();
            entity.Property(x => x.OcrProvider).HasMaxLength(64);
            entity.Property(x => x.OcrModel).HasMaxLength(128);
            entity.Property(x => x.PromptHash).HasMaxLength(128);
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.CreatedAtUtc });
            entity.HasIndex(x => new { x.DocumentId, x.PageNumber });
            entity.HasQueryFilter(x => x.TenantId == CurrentTenantId);
        });

        modelBuilder.Entity<Notebook>(entity =>
        {
            entity.ToTable("notebooks");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.OwnerUserId).HasMaxLength(128).HasDefaultValue(AccessOwnership.SystemOwner).IsRequired();
            entity.Property(x => x.Visibility).HasDefaultValue(DocumentVisibility.PrivateOwnerOnly);
            entity.Property(x => x.Title).HasMaxLength(256).IsRequired();
            entity.Property(x => x.Description).HasMaxLength(1000);
            entity.Property(x => x.AgentPrompt).HasMaxLength(4000);
            entity.Property(x => x.AgentPromptHash).HasMaxLength(128);
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId });
            entity.HasQueryFilter(x => x.TenantId == CurrentTenantId
                && (x.OwnerUserId == CurrentOwnerUserId || x.Visibility == DocumentVisibility.TenantShared));
        });

        modelBuilder.Entity<KnowledgeDocument>(entity =>
        {
            entity.ToTable("documents");
            entity.HasKey(x => x.Id);
            entity.HasAlternateKey(x => new { x.TenantId, x.Id });
            entity.Property(x => x.OwnerUserId).HasMaxLength(128).HasDefaultValue(AccessOwnership.SystemOwner).IsRequired();
            entity.Property(x => x.Visibility).HasDefaultValue(DocumentVisibility.PrivateOwnerOnly);
            entity.Property(x => x.CacheOwnerKey).HasMaxLength(128).HasDefaultValue(AccessOwnership.SystemOwner).IsRequired();
            entity.Property(x => x.FileName).HasMaxLength(512).IsRequired();
            entity.Property(x => x.ContentType).HasMaxLength(128).IsRequired();
            entity.Property(x => x.ContentHash).HasMaxLength(128).IsRequired();
            entity.Property(x => x.LogicalDocKey).IsRequired();
            entity.Property(x => x.Version).HasDefaultValue(1);
            entity.Property(x => x.IsActive).HasDefaultValue(true).HasSentinel(true);
            entity.Property(x => x.OriginalObjectKey).HasMaxLength(512);
            entity.Property(x => x.EmbeddingSignature).HasMaxLength(192);
            entity.Property(x => x.OcrQualityStatus).HasDefaultValue(OcrQualityStatus.NotApplicable);
            entity.Property(x => x.OcrPipelineMode).HasMaxLength(32).HasDefaultValue("layout_v1").IsRequired();
            entity.Property(x => x.OcrQualityIssuesJson).HasColumnType("jsonb");
            entity.Property(x => x.RowVersion).IsConcurrencyToken();
            entity.HasIndex(x => new { x.TenantId, x.NotebookId, x.CacheOwnerKey, x.LogicalDocKey, x.Version }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.NotebookId, x.CacheOwnerKey, x.LogicalDocKey }).IsUnique().HasFilter("\"IsActive\"");
            entity.HasIndex(x => new { x.TenantId, x.NotebookId, x.LogicalDocKey, x.ContentHash });
            entity.HasIndex(x => new { x.TenantId, x.NotebookId, x.DeletedFromWorkspaceAtUtc });
            entity.HasIndex(x => new { x.TenantId, x.ContentHash });
            entity.HasIndex(x => new { x.TenantId, x.OwnerUserId, x.NeedsReviewPageCount });
            entity.HasIndex(x => x.SummaryPending).HasFilter("\"SummaryPending\" = true");
            entity.Ignore(x => x.Chunks);
            entity.Ignore(x => x.Nodes);
            entity.Ignore(x => x.Sheets);
            entity.Ignore(x => x.EntityLinks);
            entity.Property(x => x.TreeRevision).IsConcurrencyToken();
            entity.HasQueryFilter(x => x.TenantId == CurrentTenantId
                && (x.OwnerUserId == CurrentOwnerUserId || x.Visibility == DocumentVisibility.TenantShared));
        });

        modelBuilder.Entity<DocumentNodeEntity>(entity =>
        {
            entity.ToTable("document_nodes");
            entity.HasKey(x => x.Id);
            entity.HasAlternateKey(x => new { x.DocumentId, x.Id });
            entity.Property(x => x.Path).HasColumnType("ltree");
            entity.Property(x => x.Title).HasMaxLength(512).IsRequired();
            entity.Property(x => x.SourceMetaJson).HasColumnType("jsonb");
            entity.Property(x => x.SummaryEmbedding).HasColumnType("vector(1536)");
            entity.HasIndex(x => x.Path).HasMethod("gist");
            entity.HasIndex(x => x.SummaryEmbedding).HasMethod("hnsw").HasOperators("vector_cosine_ops");
            entity.HasIndex(x => new { x.TenantId, x.NotebookId, x.DocumentId });
            entity.HasOne(x => x.Document).WithMany()
                .HasForeignKey(x => new { x.TenantId, x.NotebookId, x.DocumentId })
                .HasPrincipalKey(x => new { x.TenantId, x.NotebookId, x.Id })
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasOne<DocumentNodeEntity>().WithMany()
                .HasForeignKey(x => new { x.DocumentId, x.ParentId })
                .HasPrincipalKey(x => new { x.DocumentId, x.Id })
                .OnDelete(DeleteBehavior.NoAction);
            entity.HasQueryFilter(x => x.TenantId == tenantContext.TenantId);
        });

        modelBuilder.Entity<DocumentEntityLink>(entity =>
        {
            entity.ToTable("document_entity_links");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.NormalizedKey).HasMaxLength(160).IsRequired();
            entity.Property(x => x.DisplayValue).HasMaxLength(256).IsRequired();
            entity.Property(x => x.VendorHint).HasMaxLength(160);
            entity.Property(x => x.SectionPath).HasMaxLength(320);
            entity.HasIndex(x => new { x.TenantId, x.NotebookId, x.EntityType, x.NormalizedKey });
            entity.HasIndex(x => new { x.DocumentId, x.ChunkId });
            entity.HasOne<KnowledgeDocument>().WithMany()
                .HasForeignKey(x => new { x.TenantId, x.NotebookId, x.DocumentId })
                .HasPrincipalKey(d => new { d.TenantId, d.NotebookId, d.Id })
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasQueryFilter(x => x.TenantId == tenantContext.TenantId);
        });

        modelBuilder.Entity<ExternalSyncSource>(entity =>
        {
            entity.ToTable("external_sync_sources");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.RootUrl).HasMaxLength(2048).IsRequired();
            entity.Property(x => x.AllowedHost).HasMaxLength(255).IsRequired();
            entity.Property(x => x.CheckpointUrl).HasMaxLength(2048);
            entity.Property(x => x.LastError).HasMaxLength(1000);
            entity.HasIndex(x => new { x.TenantId, x.NotebookId, x.RootUrl }).IsUnique();
            entity.HasMany(x => x.Items).WithOne()
                .HasForeignKey(i => i.SourceId)
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasQueryFilter(x => x.TenantId == tenantContext.TenantId);
        });

        modelBuilder.Entity<ExternalSyncItem>(entity =>
        {
            entity.ToTable("external_sync_items");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.ExternalUrl).HasMaxLength(2048).IsRequired();
            entity.Property(x => x.ContentHash).HasMaxLength(128);
            entity.Property(x => x.LastError).HasMaxLength(512);
            entity.HasIndex(x => new { x.SourceId, x.ExternalUrl }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.DocumentId });
            entity.HasQueryFilter(x => x.TenantId == tenantContext.TenantId);
        });

        modelBuilder.Entity<SpreadsheetSheet>(entity =>
        {
            entity.ToTable("spreadsheet_sheets");
            entity.HasKey(sheet => sheet.Id);
            entity.HasAlternateKey(sheet => new { sheet.TenantId, sheet.Id });
            entity.Property(sheet => sheet.ColumnsJson).HasColumnType("jsonb");
            entity.Property(sheet => sheet.UnitScale).HasPrecision(18, 4);
            entity.Property(sheet => sheet.Currency).HasMaxLength(8);
            entity.HasIndex(sheet => new { sheet.DocumentId, sheet.Name }).IsUnique();
            entity.HasOne<KnowledgeDocument>().WithMany()
                .HasForeignKey(sheet => new { sheet.TenantId, sheet.NotebookId, sheet.DocumentId })
                .HasPrincipalKey(doc => new { doc.TenantId, doc.NotebookId, doc.Id }).OnDelete(DeleteBehavior.Cascade);
            entity.HasMany(sheet => sheet.Rows).WithOne()
                .HasForeignKey(row => new { row.TenantId, row.SheetId })
                .HasPrincipalKey(sheet => new { sheet.TenantId, sheet.Id })
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasQueryFilter(sheet => sheet.TenantId == tenantContext.TenantId);
        });
        modelBuilder.Entity<SpreadsheetRow>(entity =>
        {
            entity.ToTable("spreadsheet_rows");
            entity.HasKey(row => new { row.SheetId, row.RowNumber });
            entity.Property(row => row.CellsJson).HasColumnType("jsonb");
            entity.HasIndex(row => row.NodeId);
            entity.HasIndex(row => new { row.TenantId, row.SheetId });
            entity.HasQueryFilter(row => row.TenantId == tenantContext.TenantId);
        });

        modelBuilder.Entity<DocumentChunkEntity>(entity =>
        {
            entity.ToTable("document_chunks");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Content).IsRequired();
            entity.Property(x => x.SectionTitle).HasMaxLength(512);
            entity.Property(x => x.Embedding).HasColumnType("vector(1536)");
            entity.Property(x => x.SourceMetaJson).HasColumnType("jsonb");
            entity.Property(x => x.RowVersion).IsConcurrencyToken();
            entity.HasIndex(x => x.DocumentId);
            entity.HasIndex(x => new { x.TenantId, x.DocumentId });
            entity.HasIndex(x => new { x.DocumentId, x.ChunkIndex });
            entity.HasOne(x => x.Node).WithMany()
                .HasForeignKey(x => new { x.DocumentId, x.NodeId })
                .HasPrincipalKey(x => new { x.DocumentId, x.Id })
                .OnDelete(DeleteBehavior.NoAction);

            entity.HasOne(x => x.Document)
                .WithMany()
                .HasForeignKey(x => new { x.TenantId, x.DocumentId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasQueryFilter(x => x.TenantId == tenantContext.TenantId);
        });

        modelBuilder.Entity<StudioArtifact>(entity =>
        {
            entity.ToTable("studio_artifacts");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.OwnerUserId).HasMaxLength(128).HasDefaultValue(AccessOwnership.SystemOwner).IsRequired();
            entity.Property(x => x.Visibility).HasDefaultValue(DocumentVisibility.PrivateOwnerOnly);
            entity.Property(x => x.Title).HasMaxLength(256).IsRequired();
            entity.Property(x => x.Content).IsRequired();
            entity.HasIndex(x => new { x.TenantId, x.NotebookId });
            entity.HasQueryFilter(x => x.TenantId == CurrentTenantId
                && (x.OwnerUserId == CurrentOwnerUserId || x.Visibility == DocumentVisibility.TenantShared));
        });

        modelBuilder.Entity<Note>(entity =>
        {
            entity.ToTable("notes");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.OwnerUserId).HasMaxLength(128).HasDefaultValue(AccessOwnership.SystemOwner).IsRequired();
            entity.Property(x => x.Visibility).HasDefaultValue(DocumentVisibility.PrivateOwnerOnly);
            entity.Property(x => x.Title).HasMaxLength(256).IsRequired();
            entity.Property(x => x.Content).IsRequired();
            entity.HasIndex(x => new { x.TenantId, x.NotebookId });
            entity.HasQueryFilter(x => x.TenantId == CurrentTenantId
                && (x.OwnerUserId == CurrentOwnerUserId || x.Visibility == DocumentVisibility.TenantShared));
        });

        modelBuilder.Entity<IngestionJob>(entity =>
        {
            entity.ToTable("ingestion_jobs");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.OwnerUserId).HasMaxLength(128).HasDefaultValue(AccessOwnership.SystemOwner).IsRequired();
            entity.Property(x => x.Visibility).HasDefaultValue(DocumentVisibility.PrivateOwnerOnly);
            entity.Property(x => x.FileName).HasMaxLength(512).IsRequired();
            entity.Property(x => x.ContentType).HasMaxLength(128).IsRequired();
            entity.Property(x => x.ContentHash).HasMaxLength(128).IsRequired();
            entity.Property(x => x.StagingPath).HasMaxLength(1024).IsRequired();
            entity.Property(x => x.StartStage).HasMaxLength(16);
            entity.Property(x => x.CurrentStage).HasMaxLength(16);
            entity.Property(x => x.TraceParent).HasMaxLength(128);
            entity.HasIndex(x => new { x.TenantId, x.Status });
            entity.HasIndex(x => new { x.Status, x.LockedUntilUtc, x.CreatedAtUtc });
            entity.HasIndex(x => new { x.DocumentId, x.CreatedAtUtc }).IsDescending(false, true);
            entity.HasIndex(x => x.NotebookId);
            entity.HasQueryFilter(x => x.TenantId == CurrentTenantId
                && (x.OwnerUserId == CurrentOwnerUserId || x.Visibility == DocumentVisibility.TenantShared));
        });

        modelBuilder.Entity<ObjectDeletionIntent>(entity =>
        {
            entity.ToTable("object_deletion_intents");
            entity.HasKey(job => new { job.TenantId, job.DocumentId });
            entity.HasQueryFilter(job => job.TenantId == tenantContext.TenantId);
        });

        modelBuilder.Entity<ProvisionedAccount>(entity =>
        {
            entity.ToTable("provisioned_accounts");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Label).HasMaxLength(256).IsRequired();
            entity.Property(x => x.Email).HasMaxLength(320);
            entity.Property(x => x.PasswordHash).HasMaxLength(512);
            entity.Property(x => x.InviteTokenHash).HasMaxLength(128).IsRequired();
            entity.HasIndex(x => x.Email).IsUnique().HasFilter("\"Email\" IS NOT NULL");
            entity.HasIndex(x => x.InviteTokenHash).IsUnique();
            entity.HasIndex(x => x.TenantId);
        });

        modelBuilder.Entity<ChatSession>(entity =>
        {
            entity.ToTable("chat_sessions");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.OwnerUserId).HasMaxLength(128).HasDefaultValue(AccessOwnership.SystemOwner).IsRequired();
            entity.Property(x => x.Visibility).HasDefaultValue(DocumentVisibility.PrivateOwnerOnly);
            entity.Property(x => x.Title).HasMaxLength(256).IsRequired();
            entity.HasIndex(x => new { x.TenantId, x.NotebookId, x.UpdatedAtUtc });
            entity.HasQueryFilter(x => x.TenantId == CurrentTenantId
                && (x.OwnerUserId == CurrentOwnerUserId || x.Visibility == DocumentVisibility.TenantShared));
        });

        modelBuilder.Entity<StoredChatMessage>(entity =>
        {
            entity.ToTable("chat_messages");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Role).HasMaxLength(32).IsRequired();
            entity.Property(x => x.Content).IsRequired();
            entity.Property(x => x.CitationsJson).HasColumnType("jsonb");
            entity.Property(x => x.MetricsJson).HasColumnType("jsonb");
            entity.HasIndex(x => new { x.TenantId, x.SessionId, x.CreatedAtUtc });
            entity.HasQueryFilter(x => x.TenantId == tenantContext.TenantId);
        });

        modelBuilder.Entity<ChatFeedback>(entity =>
        {
            entity.ToTable("chat_feedback");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Comment).HasMaxLength(2000);
            entity.HasIndex(x => new { x.TenantId, x.MessageId }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.UpdatedAtUtc });
            entity.HasOne<StoredChatMessage>().WithMany()
                .HasForeignKey(x => new { x.TenantId, x.MessageId })
                .HasPrincipalKey(x => new { x.TenantId, x.Id })
                .OnDelete(DeleteBehavior.Cascade);
            entity.HasQueryFilter(x => x.TenantId == tenantContext.TenantId);
        });

        modelBuilder.Entity<EvalRun>(entity =>
        {
            entity.ToTable("eval_runs");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Provider).HasMaxLength(64).IsRequired();
            entity.Property(x => x.ReportJson).HasColumnType("jsonb").IsRequired();
            entity.HasIndex(x => new { x.TenantId, x.CreatedAtUtc });
            entity.HasQueryFilter(x => x.TenantId == tenantContext.TenantId);
        });

        modelBuilder.Entity<OcrCacheEntry>(entity =>
        {
            entity.ToTable("ocr_cache_entries");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.CacheOwnerKey).HasMaxLength(128).HasDefaultValue(AccessOwnership.SystemOwner).IsRequired();
            entity.Property(x => x.ContentHash).HasMaxLength(128);
            entity.Property(x => x.ImageHash).HasMaxLength(128).IsRequired();
            entity.Property(x => x.Provider).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Model).HasMaxLength(128).IsRequired();
            entity.Property(x => x.MarkdownText).IsRequired();
            entity.Property(x => x.Warning).HasMaxLength(512);
            entity.HasIndex(x => new { x.TenantId, x.CacheOwnerKey, x.ImageHash, x.Provider, x.Model }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.CacheOwnerKey, x.ContentHash, x.PageNumber });
            entity.HasIndex(x => x.CreatedAtUtc);
            entity.HasQueryFilter(x => x.TenantId == CurrentTenantId
                && (x.CacheOwnerKey == CurrentOwnerUserId || x.CacheOwnerKey == AccessOwnership.SharedCacheOwnerKey));
        });

        modelBuilder.Entity<EmbeddingCacheEntry>(entity =>
        {
            entity.ToTable("embedding_cache_entries");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.TextHash).HasMaxLength(64).IsRequired();
            entity.Property(x => x.Provider).HasMaxLength(32).IsRequired();
            entity.Property(x => x.Model).HasMaxLength(128).IsRequired();
            entity.Property(x => x.Embedding).HasColumnType("real[]").IsRequired();
            entity.HasIndex(x => new { x.TenantId, x.TextHash, x.Provider, x.Model, x.Dimensions }).IsUnique();
            entity.HasIndex(x => new { x.TenantId, x.LastAccessedAtUtc });
            entity.HasIndex(x => x.LastAccessedAtUtc);
            entity.HasQueryFilter(x => x.TenantId == tenantContext.TenantId);
        });

        modelBuilder.Entity<SystemSettings>(entity =>
        {
            entity.ToTable("system_settings", t =>
                t.HasCheckConstraint("CK_system_settings_singleton", "\"Id\" = 1"));
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Id).ValueGeneratedNever();
            entity.Property(x => x.OcrProvider).HasMaxLength(32);
            entity.Property(x => x.OcrModel).HasMaxLength(128);
            entity.Property(x => x.ChatProvider).HasMaxLength(32);
            entity.Property(x => x.ChatModel).HasMaxLength(128);
            entity.Property(x => x.EmbeddingProvider).HasMaxLength(32);
            entity.Property(x => x.EmbeddingModel).HasMaxLength(128);
            entity.Property(x => x.ActiveEmbeddingSignature).HasMaxLength(192);
        });
    }
}

internal sealed class OcrDailyUsage
{
    public Guid TenantId { get; init; }
    public DateOnly UtcDay { get; init; }
    public int PagesUsed { get; init; }
    public int OcrCallsUsed { get; init; }
}

internal sealed class AccountDailyUsage
{
    public Guid ScopeId { get; init; }
    public Guid? AccountId { get; init; }
    public Guid TenantId { get; init; }
    public DateOnly UtcDay { get; init; }
    public int OcrPagesReserved { get; init; }
    public int OcrApiCalls { get; init; }
    public long OcrInputTokens { get; init; }
    public long OcrOutputTokens { get; init; }
    public int ChatCalls { get; init; }
    public long ChatInputTokens { get; init; }
    public long ChatOutputTokens { get; init; }
    public int EmbeddingCalls { get; init; }
    public long EmbeddingTokens { get; init; }
    public int TtsCalls { get; init; }
    public long TtsCharacters { get; init; }
}

internal sealed class DesignTimeDocMindDbContextFactory : IDesignTimeDbContextFactory<DocMindDbContext>
{
    public DocMindDbContext CreateDbContext(string[] args)
    {
        var connStr = Environment.GetEnvironmentVariable("ConnectionStrings__DefaultConnection")
            ?? TryReadConnectionStringFromEnvLocal()
            ?? "Host=localhost;Port=5433;Database=docmind;Username=docmind;Password=docmind_dev_password";

        var optionsBuilder = new DbContextOptionsBuilder<DocMindDbContext>();
        optionsBuilder.UseNpgsql(connStr, npgsql => npgsql.UseVector());

        return new DocMindDbContext(optionsBuilder.Options, new DesignTimeTenantContext());
    }

    private static string? TryReadConnectionStringFromEnvLocal()
    {
        var dir = new DirectoryInfo(Directory.GetCurrentDirectory());
        for (var i = 0; i < 4 && dir is not null; i++, dir = dir.Parent)
        {
            var envFile = Path.Combine(dir.FullName, ".env.local");
            if (!File.Exists(envFile)) continue;
            foreach (var raw in File.ReadAllLines(envFile))
            {
                var line = raw.Trim();
                if (!line.StartsWith("ConnectionStrings__DefaultConnection=", StringComparison.Ordinal)) continue;
                var value = line["ConnectionStrings__DefaultConnection=".Length..].Trim().Trim('"', '\'');
                if (!string.IsNullOrWhiteSpace(value)) return value;
            }
        }
        return null;
    }

    private sealed class DesignTimeTenantContext : ITenantContext
    {
        public Guid TenantId => Guid.Parse("11111111-1111-1111-1111-111111111111");
        public Guid? AccountId => null;
        public string Role => "Admin";
        public bool IsAdmin => true;
        public bool IsAuthenticated => true;
    }
}
