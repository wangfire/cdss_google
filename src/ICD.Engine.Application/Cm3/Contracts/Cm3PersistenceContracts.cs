using ICD.Engine.Domain.Cm3.Models;

namespace ICD.Engine.Application.Cm3.Contracts;

/// <summary>CM3 索引持久化导入结果摘要（V1.0 §9.3）。</summary>
public sealed record Cm3ImportSummary(
    long DatasetVersionId,
    string VersionCode,
    string Sha256,
    bool IdempotentReused,
    int NodeCount,
    int RootCount,
    int ClosureCount,
    int CodeExpressionCount,
    int DirectiveCount,
    int QualityIssueCount,
    string ImportStatus,
    bool IsActive,
    TimeSpan Elapsed);

/// <summary>CM3 数据集版本头元数据。</summary>
public sealed record Cm3VersionInfo(
    long Id,
    string DatasetType,
    string VersionCode,
    string SourceFileName,
    string? SheetName,
    string FileHashSha256,
    int RecordCount,
    string ImportStatus,
    bool IsActive,
    string ImportedBy,
    DateTime ImportedAt,
    DateTime? ActivatedAt);

/// <summary>CM3 独立知识库持久化存储与版本管理接口（与诊断导入彻底隔离）。</summary>
public interface ICm3KnowledgeStore
{
    public const string Cm3DatasetType = "CM3_INDEX";

    Task<Cm3ImportSummary> ImportWorkbookAsync(
        string workbookPath,
        string versionCode,
        string importedBy,
        CancellationToken ct = default);

    Task<Cm3VersionInfo> ActivateVersionAsync(long datasetVersionId, CancellationToken ct = default);

    Task<Cm3VersionInfo> RollbackToVersionAsync(long targetVersionId, CancellationToken ct = default);

    Task<IReadOnlyList<Cm3VersionInfo>> ListVersionsAsync(CancellationToken ct = default);

    Task<Cm3KnowledgeSnapshot?> LoadSnapshotByVersionIdAsync(long datasetVersionId, CancellationToken ct = default);

    Task<Cm3KnowledgeSnapshot?> LoadActiveSnapshotAsync(CancellationToken ct = default);
}
