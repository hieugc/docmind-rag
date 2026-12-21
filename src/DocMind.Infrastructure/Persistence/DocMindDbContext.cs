using DocMind.Domain.Entities;
using Microsoft.EntityFrameworkCore;
using Pgvector;

namespace DocMind.Infrastructure.Persistence;

public sealed class DocMindDbContext(DbContextOptions<DocMindDbContext> options) : DbContext(options)
{
    public DbSet<Notebook> Notebooks => Set<Notebook>();
    public DbSet<KnowledgeDocument> Documents => Set<KnowledgeDocument>();
    public DbSet<DocumentChunkEntity> Chunks => Set<DocumentChunkEntity>();
    public DbSet<StudioArtifact> StudioArtifacts => Set<StudioArtifact>();
    public DbSet<Note> Notes => Set<Note>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.HasPostgresExtension("vector");

        modelBuilder.Entity<Notebook>(entity =>
        {
            entity.ToTable("notebooks");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Title).HasMaxLength(256).IsRequired();
            entity.Property(x => x.Description).HasMaxLength(1000);
        });

        modelBuilder.Entity<KnowledgeDocument>(entity =>
        {
            entity.ToTable("documents");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.FileName).HasMaxLength(512).IsRequired();
            entity.Property(x => x.ContentType).HasMaxLength(128).IsRequired();
            entity.Property(x => x.ContentHash).HasMaxLength(128).IsRequired();
            entity.HasIndex(x => new { x.NotebookId, x.ContentHash }).IsUnique();
            entity.Ignore(x => x.Chunks);
        });

        modelBuilder.Entity<DocumentChunkEntity>(entity =>
        {
            entity.ToTable("document_chunks");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Content).IsRequired();
            entity.Property(x => x.SectionTitle).HasMaxLength(512);
            entity.Property(x => x.Embedding).HasColumnType("vector");
            entity.HasIndex(x => x.DocumentId);

            entity.HasOne(x => x.Document)
                .WithMany()
                .HasForeignKey(x => x.DocumentId)
                .OnDelete(DeleteBehavior.Cascade);
        });

        modelBuilder.Entity<StudioArtifact>(entity =>
        {
            entity.ToTable("studio_artifacts");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Title).HasMaxLength(256).IsRequired();
            entity.Property(x => x.Content).IsRequired();
            entity.HasIndex(x => x.NotebookId);
        });

        modelBuilder.Entity<Note>(entity =>
        {
            entity.ToTable("notes");
            entity.HasKey(x => x.Id);
            entity.Property(x => x.Title).HasMaxLength(256).IsRequired();
            entity.Property(x => x.Content).IsRequired();
            entity.HasIndex(x => x.NotebookId);
        });
    }
}

public sealed class DocumentChunkEntity
{
    public Guid Id { get; set; }
    public Guid DocumentId { get; set; }
    public int ChunkIndex { get; set; }
    public required string Content { get; set; }
    public string? SectionTitle { get; set; }
    public int? PageNumber { get; set; }
    public int TokenEstimate { get; set; }
    public Vector? Embedding { get; set; }
    public KnowledgeDocument? Document { get; set; }
}
