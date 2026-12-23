using ICD.Engine.Domain.Cm3.Entities;
using ICD.Engine.Domain.Entities;
using Microsoft.EntityFrameworkCore;

namespace ICD.Engine.Infrastructure.Persistence;

public sealed class IcdEngineDbContext : DbContext
{
    public IcdEngineDbContext(DbContextOptions<IcdEngineDbContext> options) : base(options) { }

    public DbSet<IcdDatasetVersion> DatasetVersions => Set<IcdDatasetVersion>();
    public DbSet<IcdIndexNode> IndexNodes => Set<IcdIndexNode>();
    public DbSet<IcdIndexNodeCode> IndexNodeCodes => Set<IcdIndexNodeCode>();
    public DbSet<IcdIndexNodeClosure> IndexNodeClosures => Set<IcdIndexNodeClosure>();
    public DbSet<IcdClinicalCode> ClinicalCodes => Set<IcdClinicalCode>();
    public DbSet<IcdIndexRedirectEdge> IndexRedirectEdges => Set<IcdIndexRedirectEdge>();
    public DbSet<IcdIndexNodeSemanticTag> IndexNodeSemanticTags => Set<IcdIndexNodeSemanticTag>();
    public DbSet<IndexDataQualityIssue> DataQualityIssues => Set<IndexDataQualityIssue>();
    public DbSet<MedicalTerm> MedicalTerms => Set<MedicalTerm>();
    public DbSet<MedicalTermMapping> MedicalTermMappings => Set<MedicalTermMapping>();
    public DbSet<IcdClassificationRule> ClassificationRules => Set<IcdClassificationRule>();
    public DbSet<MatchAuditRecord> MatchAuditRecords => Set<MatchAuditRecord>();
    public DbSet<ManualReviewRecord> ManualReviewRecords => Set<ManualReviewRecord>();
    public DbSet<IcdNeoplasmEntry> NeoplasmEntries => Set<IcdNeoplasmEntry>();
    public DbSet<IcdMorphologyTerm> MorphologyTerms => Set<IcdMorphologyTerm>();
    public DbSet<IcdDrugChemicalEntry> DrugChemicalEntries => Set<IcdDrugChemicalEntry>();
    public DbSet<IcdAbortionEntry> AbortionEntries => Set<IcdAbortionEntry>();

    // CM3 物理独立持久化表（V1.0 §9.2）
    public DbSet<Cm3IndexNodeEntity> Cm3IndexNodes => Set<Cm3IndexNodeEntity>();
    public DbSet<Cm3IndexClosureEntity> Cm3IndexClosures => Set<Cm3IndexClosureEntity>();
    public DbSet<Cm3IndexCodeExpressionEntity> Cm3IndexCodeExpressions => Set<Cm3IndexCodeExpressionEntity>();
    public DbSet<Cm3IndexDirectiveEntity> Cm3IndexDirectives => Set<Cm3IndexDirectiveEntity>();
    public DbSet<Cm3IndexQualityIssueEntity> Cm3IndexQualityIssues => Set<Cm3IndexQualityIssueEntity>();

    protected override void OnModelCreating(ModelBuilder modelBuilder)
    {
        modelBuilder.Entity<IcdDatasetVersion>(e =>
        {
            e.ToTable("IcdDatasetVersion", "dbo");
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<IcdIndexNode>(e =>
        {
            e.ToTable("IcdIndexNode", "dbo");
            e.HasKey(x => x.Id);
            e.Property(x => x.NodeType).HasConversion<byte>();
            e.Property(x => x.RedirectType).HasConversion<byte>();
        });

        modelBuilder.Entity<IcdIndexNodeCode>(e =>
        {
            e.ToTable("IcdIndexNodeCode", "dbo");
            e.HasKey(x => x.Id);
            e.Property(x => x.CodeForm).HasConversion<byte>();
        });

        modelBuilder.Entity<IcdIndexNodeClosure>(e =>
        {
            e.ToTable("IcdIndexNodeClosure", "dbo");
            e.HasKey(x => new { x.DatasetVersionId, x.AncestorSourceId, x.DescendantSourceId });
        });

        modelBuilder.Entity<IcdClinicalCode>(e =>
        {
            e.ToTable("IcdClinicalCode", "dbo");
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<IcdIndexRedirectEdge>(e =>
        {
            e.ToTable("IcdIndexRedirectEdge", "dbo");
            e.HasKey(x => x.Id);
            e.Property(x => x.RedirectType).HasConversion<byte>();
        });

        modelBuilder.Entity<IcdIndexNodeSemanticTag>(e =>
        {
            e.ToTable("IcdIndexNodeSemanticTag", "dbo");
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<IndexDataQualityIssue>(e =>
        {
            e.ToTable("IndexDataQualityIssue", "dbo");
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<MedicalTerm>(e =>
        {
            e.ToTable("MedicalTerm", "dbo");
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<MedicalTermMapping>(e =>
        {
            e.ToTable("MedicalTermMapping", "dbo");
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<IcdClassificationRule>(e =>
        {
            e.ToTable("IcdClassificationRule", "dbo");
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<MatchAuditRecord>(e =>
        {
            e.ToTable("MatchAuditRecord", "dbo");
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<ManualReviewRecord>(e =>
        {
            e.ToTable("ManualReviewRecord", "dbo");
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<IcdNeoplasmEntry>(e =>
        {
            e.ToTable("IcdNeoplasmEntry", "dbo");
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<IcdMorphologyTerm>(e =>
        {
            e.ToTable("IcdMorphologyTerm", "dbo");
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<IcdDrugChemicalEntry>(e =>
        {
            e.ToTable("IcdDrugChemicalEntry", "dbo");
            e.HasKey(x => x.Id);
        });

        modelBuilder.Entity<IcdAbortionEntry>(e =>
        {
            e.ToTable("IcdAbortionEntry", "dbo");
            e.HasKey(x => x.Id);
        });

        // CM3 物理独立表映射
        modelBuilder.Entity<Cm3IndexNodeEntity>(e =>
        {
            e.ToTable("Cm3IndexNode", "dbo");
            e.HasKey(x => new { x.DatasetVersionId, x.SourceId });
        });

        modelBuilder.Entity<Cm3IndexClosureEntity>(e =>
        {
            e.ToTable("Cm3IndexClosure", "dbo");
            e.HasKey(x => new { x.DatasetVersionId, x.DescendantSourceId, x.AncestorSourceId });
        });

        modelBuilder.Entity<Cm3IndexCodeExpressionEntity>(e =>
        {
            e.ToTable("Cm3IndexCodeExpression", "dbo");
            e.HasKey(x => new { x.DatasetVersionId, x.SourceId, x.ExpressionSeq });
        });

        modelBuilder.Entity<Cm3IndexDirectiveEntity>(e =>
        {
            e.ToTable("Cm3IndexDirective", "dbo");
            e.HasKey(x => new { x.DatasetVersionId, x.SourceId, x.EdgeSeq });
        });

        modelBuilder.Entity<Cm3IndexQualityIssueEntity>(e =>
        {
            e.ToTable("Cm3IndexQualityIssue", "dbo");
            e.HasKey(x => new { x.DatasetVersionId, x.SourceId, x.IssueSeq });
        });
    }
}
