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
    }
}
