using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Domain.Entities;

public sealed class IcdDatasetVersion
{
    public long Id { get; set; }
    public string DatasetType { get; set; } = string.Empty;
    public string VersionCode { get; set; } = string.Empty;
    public string SourceFileName { get; set; } = string.Empty;
    public string? SheetName { get; set; }
    public string FileHashSha256 { get; set; } = string.Empty;
    public int RecordCount { get; set; }
    public string ImportStatus { get; set; } = "Importing";
    public bool IsActive { get; set; }
    public string ImportedBy { get; set; } = string.Empty;
    public DateTime ImportedAt { get; set; }
    public DateTime? ActivatedAt { get; set; }
    public string? Notes { get; set; }
}

public sealed class IcdIndexNode
{
    public long Id { get; set; }
    public long DatasetVersionId { get; set; }
    public int SourceId { get; set; }
    public int ParentSourceId { get; set; }
    public int Level { get; set; }
    public string OriginalNameZh { get; set; } = string.Empty;
    public string? OriginalNameEn { get; set; }
    public string RawIndexNameZh { get; set; } = string.Empty;
    public string CleanNameZh { get; set; } = string.Empty;
    public string? CleanNameEn { get; set; }
    public string? NonEssentialModifiersJson { get; set; }
    public string? BracketSynonymsJson { get; set; }
    public string? RawCode { get; set; }
    public string FullPathText { get; set; } = string.Empty;
    public byte LeadTermStatus { get; set; }
    public IndexNodeType NodeType { get; set; }
    public RedirectType RedirectType { get; set; }
    public string? RedirectTargetText { get; set; }
    public bool HasNec { get; set; }
    public bool HasNos { get; set; }
    public bool IsLeaf { get; set; }
    public string DataQualityStatus { get; set; } = "Normal";
}

public sealed class IcdIndexNodeCode
{
    public long Id { get; set; }
    public long DatasetVersionId { get; set; }
    public int SourceId { get; set; }
    public int GroupNo { get; set; }
    public string RawGroupCode { get; set; } = string.Empty;
    public IcdCodeForm CodeForm { get; set; }
    public string PrimaryCode { get; set; } = string.Empty;
    public string? SecondaryCode { get; set; }
    public string Category3Prefix { get; set; } = string.Empty;
    public string SubcategoryPrefix { get; set; } = string.Empty;
    public bool IsIncomplete { get; set; }
}

public sealed class IcdIndexNodeClosure
{
    public long DatasetVersionId { get; set; }
    public int AncestorSourceId { get; set; }
    public int DescendantSourceId { get; set; }
    public int Depth { get; set; }
}

public sealed class IcdClinicalCode
{
    public long Id { get; set; }
    public long DatasetVersionId { get; set; }
    public int ChapterNo { get; set; }
    public string ChapterName { get; set; } = string.Empty;
    public string ClassificationCode { get; set; } = string.Empty;
    public string FullDiagnosisCode { get; set; } = string.Empty;
    public string PrimaryCode { get; set; } = string.Empty;
    public string? SecondaryCode { get; set; }
    public bool IsDaggerStar { get; set; }
    public string Category3Prefix { get; set; } = string.Empty;
    public string SubcategoryPrefix { get; set; } = string.Empty;
    public string DiseaseName { get; set; } = string.Empty;
    public string CleanDiseaseName { get; set; } = string.Empty;
    public int CodeLength { get; set; }
    public string NodeLevel { get; set; } = string.Empty;
    public bool IsCategoryHeader { get; set; }
    public string? ExtractedTokensJson { get; set; }
}

public sealed class IcdIndexRedirectEdge
{
    public long Id { get; set; }
    public long DatasetVersionId { get; set; }
    public int SourceId { get; set; }
    public int EdgeSeq { get; set; } = 1;
    public RedirectType RedirectType { get; set; }
    public string RawTargetText { get; set; } = string.Empty;
    public string TargetPathTokensJson { get; set; } = "[]";
    public string TargetKind { get; set; } = "InternalNode";
    public int? TargetSourceId { get; set; }
    public string? TargetExternalTable { get; set; }
    public string ResolutionStatus { get; set; } = "Unresolved";
    public string? CandidateTargetIdsJson { get; set; }
    public string ReviewStatus { get; set; } = "Auto";
    public string? ReviewedBy { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public string? Notes { get; set; }
}

public sealed class IcdIndexNodeSemanticTag
{
    public long Id { get; set; }
    public long DatasetVersionId { get; set; }
    public int SourceId { get; set; }
    public string TagCategory { get; set; } = string.Empty;
    public string TagValue { get; set; } = string.Empty;
    public string TriggerSource { get; set; } = string.Empty;
    public string EvidenceText { get; set; } = string.Empty;
    public decimal Confidence { get; set; } = 1.000m;
    public string ReviewStatus { get; set; } = "Auto";
    public string? ReviewedBy { get; set; }
    public DateTime? ReviewedAt { get; set; }
}

public sealed class IndexDataQualityIssue
{
    public long Id { get; set; }
    public long DatasetVersionId { get; set; }
    public int SourceId { get; set; }
    public int? ParentSourceId { get; set; }
    public string IssueType { get; set; } = string.Empty;
    public string Severity { get; set; } = "Warning";
    public string Description { get; set; } = string.Empty;
    public string? EvidenceJson { get; set; }
    public string ResolutionStatus { get; set; } = "Open";
    public string? ReviewedBy { get; set; }
    public DateTime? ReviewedAt { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class MedicalTerm
{
    public long Id { get; set; }
    public long DictVersionId { get; set; }
    public string CanonicalConceptId { get; set; } = string.Empty;
    public string CanonicalName { get; set; } = string.Empty;
    public string SurfaceText { get; set; } = string.Empty;
    public string TermCategory { get; set; } = string.Empty;
    public string SurfaceType { get; set; } = string.Empty;
    public string? ContextConstraint { get; set; }
    public int Priority { get; set; } = 100;
    public string ReviewStatus { get; set; } = "Approved";
    public DateTime EffectiveFrom { get; set; }
    public DateTime? EffectiveTo { get; set; }
}

public sealed class MedicalTermMapping
{
    public long Id { get; set; }
    public long DictVersionId { get; set; }
    public string CanonicalConceptId { get; set; } = string.Empty;
    public string MappingType { get; set; } = string.Empty;
    public string TargetIndexText { get; set; } = string.Empty;
    public int? TargetSourceId { get; set; }
    public decimal ConfidenceWeight { get; set; } = 1.000m;
    public string ReviewStatus { get; set; } = "Approved";
}

public sealed class IcdClassificationRule
{
    public long Id { get; set; }
    public long RuleVersionId { get; set; }
    public string RuleCode { get; set; } = string.Empty;
    public string RuleName { get; set; } = string.Empty;
    public string RuleType { get; set; } = string.Empty;
    public string TargetCodeExpr { get; set; } = string.Empty;
    public string ConditionJson { get; set; } = "{}";
    public string ActionJson { get; set; } = "{}";
    public int Priority { get; set; } = 100;
    public string SourceCitation { get; set; } = string.Empty;
    public string ReviewStatus { get; set; } = "Approved";
    public bool IsActive { get; set; } = true;
}

public sealed class MatchAuditRecord
{
    public Guid Id { get; set; }
    public string RequestTraceId { get; set; } = string.Empty;
    public string OriginalDiagnosis { get; set; } = string.Empty;
    public string NormalizedDiagnosis { get; set; } = string.Empty;
    public string StrategyCode { get; set; } = string.Empty;
    public string RequestStatus { get; set; } = string.Empty;
    public string IndexDatasetVersion { get; set; } = string.Empty;
    public string ClinicalDatasetVersion { get; set; } = string.Empty;
    public string TermDictVersion { get; set; } = string.Empty;
    public string RuleSetVersion { get; set; } = string.Empty;
    public string EngineVersion { get; set; } = string.Empty;
    public string ParsedDiagnosisJson { get; set; } = "{}";
    public string CandidatePathsJson { get; set; } = "[]";
    public string RuleEvaluationJson { get; set; } = "{}";
    public string FinalResponseJson { get; set; } = "{}";
    public string? PrimarySelectedSubcat { get; set; }
    public string? PrimarySelectedClinical { get; set; }
    public bool RequiresManualReview { get; set; }
    public int DurationMs { get; set; }
    public DateTime CreatedAt { get; set; }
}

public sealed class ManualReviewRecord
{
    public long Id { get; set; }
    public Guid MatchAuditId { get; set; }
    public string ReviewAction { get; set; } = string.Empty;
    public string? BeforeSubcatCode { get; set; }
    public string? AfterSubcatCode { get; set; }
    public string? BeforeClinicalCode { get; set; }
    public string? AfterClinicalCode { get; set; }
    public string? AffectedSourceIds { get; set; }
    public string ReviewerName { get; set; } = string.Empty;
    public string Rationale { get; set; } = string.Empty;
    public DateTime ReviewedAt { get; set; }
    public bool UsedForCorpusExport { get; set; }
}

public sealed class IcdNeoplasmEntry
{
    public long Id { get; set; }
    public long DatasetVersionId { get; set; }
    public int RowSeq { get; set; }
    public int ParentRowSeq { get; set; }
    public int Level { get; set; }
    public string RawSiteNameZh { get; set; } = string.Empty;
    public string CleanSiteNameZh { get; set; } = string.Empty;
    public string? SiteNameEn { get; set; }
    public string FullSitePath { get; set; } = string.Empty;
    public string? AliasesJson { get; set; }
    public string? RedirectTargetText { get; set; }
    public string? MalignantPrimaryCode { get; set; }
    public string? MalignantSecondaryCode { get; set; }
    public string? InSituCode { get; set; }
    public string? BenignCode { get; set; }
    public string? UncertainCode { get; set; }
}

public sealed class IcdMorphologyTerm
{
    public long Id { get; set; }
    public long DatasetVersionId { get; set; }
    public string MorphologyCode { get; set; } = string.Empty;
    public string BehaviorDigit { get; set; } = string.Empty;
    public string TermNameZh { get; set; } = string.Empty;
    public string CleanTermNameZh { get; set; } = string.Empty;
}

public sealed class IcdDrugChemicalEntry
{
    public long Id { get; set; }
    public long DatasetVersionId { get; set; }
    public int RowSeq { get; set; }
    public int ParentRowSeq { get; set; }
    public int Level { get; set; }
    public string RawNameZh { get; set; } = string.Empty;
    public string CleanNameZh { get; set; } = string.Empty;
    public string? AliasesJson { get; set; }
    public string? NameEn { get; set; }
    public string FullPathText { get; set; } = string.Empty;
    public string? PoisoningCode { get; set; }
    public string? AccidentalCode { get; set; }
    public string? SelfHarmCode { get; set; }
    public string? UndeterminedCode { get; set; }
    public string? AdverseEffectCode { get; set; }
}

public sealed class IcdAbortionEntry
{
    public long Id { get; set; }
    public long DatasetVersionId { get; set; }
    public int RowSeq { get; set; }
    public int ParentRowSeq { get; set; }
    public int Level { get; set; }
    public string RawNameZh { get; set; } = string.Empty;
    public string CleanNameZh { get; set; } = string.Empty;
    public string? NameEn { get; set; }
    public string FullPathText { get; set; } = string.Empty;
    public string? AliasesJson { get; set; }
    public string? CompleteSuffix { get; set; }
    public string? IncompleteSuffix { get; set; }
    public string? SubsequentO08Suffix { get; set; }
}
