using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Application.DTOs;

public sealed record ImportSummaryDto(
    long DatasetVersionId,
    string DatasetType,
    string VersionCode,
    string SourceFileName,
    string FileHashSha256,
    int TotalRows,
    int CodeSplitRows,
    int ClosureRows,
    int RedirectEdgesTotal,
    int RedirectResolvedCount,
    int RedirectExternalTableCount,
    int RedirectAmbiguousCount,
    int RedirectUnresolvedCount,
    int SemanticTagCount,
    int QualityIssuesCount,
    string? ColdStartDraftPath,
    TimeSpan Elapsed);

public sealed record DatasetQualityReportDto(
    long DatasetVersionId,
    string VersionCode,
    string ImportStatus,
    bool IsActive,
    int TotalNodes,
    int TotalCodes,
    int RedirectTotal,
    int RedirectResolved,
    int RedirectExternalTable,
    int RedirectAmbiguous,
    int RedirectUnresolved,
    int SemanticTagCount,
    int SemanticTagConflicts,
    int EmptyLeafCount,
    int SuspectCrossTaxonCount,
    int LevelJumpCount,
    int CycleOrOrphanCount,
    decimal ClinicalSubcategoryCoverageRate,
    IReadOnlyList<QualityIssueItemDto> TopIssues);

public sealed record QualityIssueItemDto(
    long Id,
    int SourceId,
    int? ParentSourceId,
    string IssueType,
    string Severity,
    string Description,
    string ResolutionStatus,
    DateTime CreatedAt);

public sealed record IndexNodeSummaryDto
{
    public int SourceId { get; init; }
    public int ParentSourceId { get; init; }
    public int Level { get; init; }
    public string OriginalNameZh { get; init; } = string.Empty;
    public string? OriginalNameEn { get; init; }
    public string CleanNameZh { get; init; } = string.Empty;
    public string? CleanNameEn { get; init; }
    public string? RawCode { get; init; }
    public IndexNodeType NodeType { get; init; }
    public RedirectType RedirectType { get; init; }
    public string? RedirectTargetText { get; init; }
    public string? NonEssentialModifiersJson { get; init; }
    public string? BracketSynonymsJson { get; init; }
    public bool HasNec { get; init; }
    public bool HasNos { get; init; }
    public bool IsLeaf { get; init; }
    public string DataQualityStatus { get; init; } = string.Empty;
}

public sealed record IndexNodePathDto(
    int TargetSourceId,
    IReadOnlyList<IndexNodeSummaryDto> ChainFromRoot,
    IReadOnlyList<RedirectEdgeDto> RedirectEdges,
    IReadOnlyList<SemanticTagDto> SemanticTags);

public sealed record RedirectEdgeDto
{
    public long Id { get; init; }
    public int SourceId { get; init; }
    public int EdgeSeq { get; init; }
    public RedirectType RedirectType { get; init; }
    public string RawTargetText { get; init; } = string.Empty;
    public string TargetKind { get; init; } = string.Empty;
    public int? TargetSourceId { get; init; }
    public string? TargetExternalTable { get; init; }
    public string ResolutionStatus { get; init; } = string.Empty;
    public string? CandidateTargetIdsJson { get; init; }
    public string ReviewStatus { get; init; } = string.Empty;
}

public sealed record SemanticTagDto
{
    public long Id { get; init; }
    public int SourceId { get; init; }
    public string TagCategory { get; init; } = string.Empty;
    public string TagValue { get; init; } = string.Empty;
    public string TriggerSource { get; init; } = string.Empty;
    public string EvidenceText { get; init; } = string.Empty;
    public decimal Confidence { get; init; }
    public string ReviewStatus { get; init; } = string.Empty;
}

public sealed record RedirectEdgeReviewRequest(
    int? TargetSourceId,
    string ReviewStatus, // Approved / Rejected / Overridden
    string ReviewerName,
    string? Notes);

public sealed record SemanticTagReviewRequest(
    int SourceId,
    string TagCategory,
    string TagValue,
    string ReviewStatus, // Approved / Rejected / Overridden
    string ReviewerName,
    string? EvidenceText);

public sealed record ActiveDatasetsStatusDto(
    string? CommonIndexVersion,
    long? CommonIndexVersionId,
    int CommonIndexNodeCount,
    string? ClinicalV2Version,
    long? ClinicalV2VersionId,
    int ClinicalV2CodeCount,
    string EngineVersion);

public sealed record ClinicalCodeDto(
    string FullDiagnosisCode,
    string PrimaryCode,
    string? SecondaryCode,
    bool IsDaggerStar,
    string Category3Prefix,
    string SubcategoryPrefix,
    string DiseaseName,
    string CleanDiseaseName,
    int ChapterNo,
    string ChapterName);
