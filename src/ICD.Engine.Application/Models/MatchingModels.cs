using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Application.Models;

public sealed record MatchRequestDto(
    string DiagnosisText,
    PatientContextDto? Context = null,
    MatchOptionsDto? Options = null);

public sealed record PatientContextDto(
    string? AgeGroup = null,
    string? Sex = null,
    string? EncounterType = null);

public sealed record MatchOptionsDto(
    int MaxLeadTermCandidates = 5,
    bool EnableClinicalV2DrillDown = true,
    bool EnableClinicalCrossCheckAlert = true,
    bool RequireRuleValidation = true,
    bool IncludeAlternativePaths = true,
    bool IncludeSuspectPaths = true,
    bool IncludeRejected = false);

public sealed record ParsedEntity(
    string EntityId,
    string Dimension,
    string SurfaceText,
    string NormalizedValue,
    string CanonicalConceptId,
    ClinicalAssertionStatus Status,
    decimal Confidence,
    string Source,
    int TextStart,
    int TextLength,
    string? TaxonClass = null);

public sealed record ParsedTestEvidence(
    string TestType,
    ClinicalAssertionStatus Status,
    string? SurfaceText,
    int TextStart = -1,
    int TextLength = 0,
    string? EvidenceCategory = null,
    string? AliasTestType = null);

public sealed record ParsedRelation(
    string RelationType,
    string SourceEntityId,
    string TargetEntityId,
    string? EvidencePhrase);

public enum DiagnosisComponentRole
{
    PrimaryDisease = 1,
    Complication = 2,
    Manifestation = 3,
    EtiologyCondition = 4,
    ProcedureContext = 5
}

public sealed record DiagnosisComponent(
    string ComponentId,
    DiagnosisComponentRole Role,
    string EntityId,
    string SurfaceText,
    string NormalizedName,
    string? AnatomicalSite = null,
    string? RelationToPrimary = null);

public sealed record DiseaseAttributesProfile(
    string DiseaseCategory,
    bool IsInfectious,
    bool IsNeoplasm,
    bool IsCongenital,
    bool IsPostprocedural,
    bool IsExternalCause);

public sealed record AnatomicalProfile(
    IReadOnlyList<string> ExplicitSites,
    IReadOnlyList<string> ImplicitSites,
    string? Laterality = null);

public sealed record NeoplasmProfile(
    bool IsNeoplasm,
    string? PrimaryOrSecondary = null,
    string? Behavior = null,
    string? Histology = null);

public sealed record TemporalCourseProfile(
    string? Acuity = null,
    string? CourseSubtype = null,
    string? ClinicalSubtype = null,
    string? Morphology = null,
    string? TreatmentHistory = null);

public sealed record EtiologyExternalProfile(
    IReadOnlyList<string> Pathogens,
    IReadOnlyList<string> PathogenSubtypes,
    string? PathogenCategory = null,
    IReadOnlyList<string>? SubstancesOrDrugs = null,
    string? ProcedureContext = null,
    string? ExposureMechanism = null);

public sealed record UncertaintyProfile(
    IReadOnlyDictionary<string, ClinicalAssertionStatus> MissingDimensions,
    IReadOnlyList<string> Ambiguities,
    IReadOnlyList<string> ClinicalConfirmationNeeded);

public sealed record StructuredDiagnosisProfile(
    DiseaseAttributesProfile DiseaseAttributes,
    IReadOnlyList<DiagnosisComponent> Components,
    AnatomicalProfile Anatomy,
    NeoplasmProfile? Neoplasm,
    TemporalCourseProfile TemporalAndCourse,
    IReadOnlyList<ParsedRelation> SemanticRelations,
    EtiologyExternalProfile EtiologyAndExternal,
    UncertaintyProfile Uncertainty);

public sealed record DiagnosisParseResult(
    string OriginalText,
    string NormalizedText,
    IReadOnlyList<ParsedEntity> Entities,
    IReadOnlyList<ParsedTestEvidence> TestEvidences,
    IReadOnlyList<ParsedRelation> Relations,
    IReadOnlyDictionary<string, ClinicalAssertionStatus> MissingDimensions,
    IReadOnlyList<string> UnmappedModifiers,
    IReadOnlyList<string> Ambiguities,
    IReadOnlyList<string> ParseWarnings,
    string DiseaseCategoryHint,
    decimal ParseConfidence,
    StructuredDiagnosisProfile? StructuredProfile = null);

public sealed record LeadTermCandidate(
    string LeadTerm,
    string SourceType,
    string Reason,
    int? AnchorSourceId,
    decimal Confidence);

public sealed record RedirectStepDto(
    int FromSourceId,
    RedirectType RedirectType,
    string TargetText,
    int? ToSourceId,
    string? ExternalTable);

public sealed record PathNodeStep(
    int SourceId,
    int ParentSourceId,
    int Level,
    string CleanNameZh,
    string? OriginalNameEn,
    string? RawCode,
    IndexNodeType NodeType,
    IReadOnlyList<string> ConsumedTokens,
    string? OriginalDisplayNameZh = null);

public sealed record IndexMatchPath(
    string PathId,
    string LeadTerm,
    IReadOnlyList<PathNodeStep> Nodes,
    IReadOnlyList<RedirectStepDto> RedirectChain,
    IReadOnlyList<string> ExternalTableHints,
    string PrimarySubcategoryCode,
    string? SecondaryCode,
    bool IsDaggerStar,
    bool IsIncomplete,
    string Category3Prefix,
    IReadOnlyList<string> ConsumedTokens,
    IReadOnlyList<string> ConditionWarnings,
    bool IsSpecializedPath,
    PathSemanticStatus InitialSemanticStatus,
    string PathChannel = "PrimaryDirect")
{
    // 仅在每层关系和整段原文均已核验时设置，不替代规则或语义校验。
    public bool HasFullRelationEvidence { get; init; }
    // 仅提示核对索引译名或跨卷限定，不改变原始父链或裁决分桶。
    public string? TissueReview { get; init; }
}

public sealed record PathSemanticValidation(
    IndexMatchPath Path,
    PathSemanticStatus SemanticStatus,
    IReadOnlyList<string> Messages,
    string? OverriddenBySubcategory = null,
    int MatchedCoreElementsCount = 0,
    bool IsLeafOrTerminalMatch = false);

public sealed record RuleValidationResultDto(
    RuleValidationStatus Status,
    IReadOnlyList<string> MatchedRuleCodes,
    IReadOnlyList<string> Messages);

public sealed record SpecificityReviewDto(
    bool Triggered,
    string Result,
    string? SuggestedMoreSpecificCode,
    string? Message);

public sealed record ClinicalV2CandidateDto(
    string ClinicalCode,
    string DiseaseName,
    string MatchType,
    IReadOnlyList<string> ConsumedModifiers,
    CandidateDecisionStatus InheritedDecisionStatus);

public sealed record ClinicalCrossCheckAlertDto(
    string AlertType,
    string Category3Prefix,
    string SuggestedSubcategory,
    string SuggestedClinicalCode,
    string SuggestedDiseaseName,
    string Reason);

public sealed record SubcategoryCandidateGroup(
    string SubcategoryCode,
    string? SecondaryCode,
    bool IsDaggerStar,
    bool IsIncomplete,
    string Category3Prefix,
    CandidateDecisionStatus DecisionStatus,
    IReadOnlyList<PathSemanticValidation> ValidatedPaths,
    IReadOnlyList<string> ConditionWarnings,
    IReadOnlyList<string> ExternalTableHints,
    RuleValidationResultDto RuleValidation,
    SpecificityReviewDto SpecificityReview,
    IReadOnlyList<ClinicalV2CandidateDto> ClinicalV2Candidates,
    int BucketRank,
    bool IsSpecializedOverGeneric,
    int MatchedCoreElementsCount,
    int SupportingPathCount,
    decimal PathMatchConfidence,
    decimal ClinicalDrillDownConfidence,
    DiagnosisComponentRole PrimaryComponentRole = DiagnosisComponentRole.PrimaryDisease,
    string? SuggestedRangeSubcategory = null);

public sealed record PathEvidenceDto(
    string PathId,
    string LeadTerm,
    IReadOnlyList<int> SourceIds,
    IReadOnlyList<string> PathNames,
    PathSemanticStatus SemanticStatus,
    IReadOnlyList<RedirectStepDto> RedirectChain,
    IReadOnlyList<string> ConsumedTokens,
    IReadOnlyList<string> ValidationMessages,
    IReadOnlyList<string>? OriginalPathNames = null,
    string PathChannel = "PrimaryDirect");

public sealed record ConfidenceVectorDto(
    decimal ParseConfidence,
    decimal LeadTermConfidence,
    decimal PathMatchConfidence,
    decimal ClinicalDrillDownConfidence);

public sealed record DaggerStarCodePairDto(
    string EtiologyCode,
    string ManifestationCode,
    string FormattedCombinedCode,
    string PairRoleDescription = "病因编码(†) + 临床表现编码(*)");

public sealed record CandidateGroupDto(
    int Rank,
    int BucketRank,
    CandidateDecisionStatus DecisionStatus,
    string SubcategoryCode,
    string? SecondaryCode,
    bool IsDaggerStar,
    bool IsIncomplete,
    int SupportingPathCount,
    IReadOnlyList<string> ConditionWarnings,
    IReadOnlyList<string> ExternalTableHints,
    IReadOnlyList<PathEvidenceDto> PathEvidence,
    RuleValidationResultDto RuleValidation,
    SpecificityReviewDto SpecificityReview,
    IReadOnlyList<ClinicalV2CandidateDto> ClinicalV2Candidates,
    ConfidenceVectorDto ConfidenceVector,
    string ComponentRole = "PrimaryDisease",
    string CodeMatchKind = "SingleCode",
    DaggerStarCodePairDto? DaggerStarPair = null,
    // 仅为国临全名印证的范围细分建议，原索引主码与路径仍独立保留。
    string? SuggestedRangeSubcategory = null);

public sealed record RedirectSemanticConflictDto(
    string RedirectSource,
    int RedirectTarget,
    string RedirectTargetPath,
    string RedirectCode,
    IReadOnlyList<string> AlternativePaths,
    string AlternativeCode,
    string SemanticConflict,
    string DecisionStatus);

public sealed record VersionTupleDto(
    string IndexDataset,
    string ClinicalV2Dataset,
    string TermDict,
    string RuleSet,
    string Engine);

// 第一卷主码依据与第三卷待核实路径分开返回，不进入已验证的候选组。
public sealed record InfectionReview(string PrimaryCode, string Heading, int[] SourceIds,
    string[] PathNames, string ConditionalSecondaryCode, string[] MissingConditions);

public sealed record MatchResponseDto(
    Guid MatchId,
    RequestMatchStatus RequestStatus,
    string Input,
    string NormalizedInput,
    string StrategyCode,
    bool RequiresManualReview,
    DiagnosisParseResult ParsedDiagnosis,
    IReadOnlyList<CandidateGroupDto> CandidateGroups,
    IReadOnlyList<ClinicalCrossCheckAlertDto> ClinicalCrossCheckAlerts,
    IReadOnlyList<string> UnmappedModifiersInIndex,
    IReadOnlyList<string> UnmappedModifiersFinal,
    IReadOnlyList<string> ManualReviewItems,
    VersionTupleDto Versions,
    long DurationMs,
    IReadOnlyList<RedirectSemanticConflictDto>? RedirectSemanticConflicts = null, InfectionReview? InfectionReview = null);

public sealed record StrategyExecutionResult(
    string StrategyCode,
    IReadOnlyList<SubcategoryCandidateGroup> CandidateGroups,
    IReadOnlyList<ClinicalCrossCheckAlertDto> CrossCheckAlerts,
    IReadOnlyList<string> UnmappedModifiersInIndex,
    IReadOnlyList<string> UnmappedModifiersFinal,
    IReadOnlyList<string> ManualReviewItems,
    IReadOnlyList<RedirectSemanticConflictDto>? RedirectSemanticConflicts = null)
{
    // An earlier rule or semantic veto can be hidden by IncludeRejected or another strategy.
    public bool HasIndexedReviewBlocker { get; init; }
}
