using System.Collections.Frozen;
using System.Collections.Immutable;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Application.Models;

public sealed record IndexNodeCodeRuntime(
    int GroupNo,
    string RawGroupCode,
    IcdCodeForm CodeForm,
    string PrimaryCode,
    string? SecondaryCode,
    string Category3Prefix,
    string SubcategoryPrefix,
    bool IsIncomplete);

public sealed record RedirectEdgeRuntime(
    long Id,
    int SourceId,
    RedirectType RedirectType,
    string RawTargetText,
    ImmutableArray<string> TargetPathTokens,
    string TargetKind,
    int? TargetSourceId,
    string? TargetExternalTable,
    string ResolutionStatus,
    string ReviewStatus);

public sealed record NodeSemanticTagRuntime(
    int SourceId,
    string TagCategory,
    string TagValue,
    string EvidenceText);

public sealed record InvertedIndexNodeEntry(
    int SourceId,
    int Level,
    string CleanPathText,
    ImmutableArray<char> DistinctHanChars,
    string RootCleanName);

public sealed record IndexNodeRuntime(
    int SourceId,
    int ParentSourceId,
    int Level,
    string OriginalNameZh,
    string? OriginalNameEn,
    string CleanNameZh,
    string? CleanNameEn,
    ImmutableArray<string> NonEssentialModifiers,
    ImmutableArray<string> BracketSynonyms,
    string? RawCode,
    IndexNodeType NodeType,
    RedirectType RedirectType,
    string? RedirectTargetText,
    bool HasNec,
    bool HasNos,
    bool IsLeaf,
    string DataQualityStatus,
    ImmutableArray<IndexNodeCodeRuntime> Codes,
    ImmutableArray<string> ExpandedVariants = default);

public sealed record ClinicalCodeRuntime(
    string FullDiagnosisCode,
    string PrimaryCode,
    string? SecondaryCode,
    bool IsDaggerStar,
    string Category3Prefix,
    string SubcategoryPrefix,
    string DiseaseName,
    string CleanDiseaseName,
    ImmutableArray<string> ExtractedTokens,
    ImmutableArray<ParsedTestEvidence> TestEvidences = default);

public sealed record ClassificationRuleRuntime(
    string RuleCode,
    string RuleName,
    string RuleType,
    string TargetCodeExpr,
    string ConditionJson,
    string ActionJson,
    int Priority,
    string SourceCitation);

public sealed record MedicalTermRuntime(
    string SurfaceText,
    string Dimension,
    string NormalizedValue,
    string CanonicalConceptId,
    int Priority = 100,
    string? TaxonClass = null,
    string SurfaceType = "ChineseTerm",
    string? ContextConstraint = null);

public sealed record LeadTermAliasRuntime(
    string TargetIndexText,
    decimal ConfidenceWeight,
    string? ContextConstraint = null);

public sealed record CompoundExpansionRuntime(
    string TargetDimension,
    string SurfaceText,
    string NormalizedValue,
    string TargetConceptId,
    string RelationType,
    string SourceTag,
    decimal ConfidenceWeight = 0.99m,
    string? TaxonClass = null,
    string? ContextConstraint = null);

public sealed record NeoplasmEntryRuntime(
    int RowSeq,
    int ParentRowSeq,
    int Level,
    string RawSiteNameZh,
    string CleanSiteNameZh,
    string FullSitePath,
    ImmutableArray<string> Aliases,
    string? RedirectTargetText,
    string? MalignantPrimaryCode,
    string? MalignantSecondaryCode,
    string? InSituCode,
    string? BenignCode,
    string? UncertainCode);

public sealed record MorphologyTermRuntime(
    string MorphologyCode,
    string BehaviorDigit,
    string TermNameZh,
    string CleanTermNameZh);

public sealed record DrugChemicalEntryRuntime(
    int RowSeq,
    int ParentRowSeq,
    int Level,
    string RawNameZh,
    string CleanNameZh,
    string FullPathText,
    ImmutableArray<string> Aliases,
    string? NameEn,
    string? PoisoningCode,
    string? AccidentalCode,
    string? SelfHarmCode,
    string? UndeterminedCode,
    string? AdverseEffectCode);

public sealed record AbortionEntryRuntime(
    int RowSeq,
    int ParentRowSeq,
    int Level,
    string RawNameZh,
    string CleanNameZh,
    string FullPathText,
    ImmutableArray<string> Aliases,
    string? CompleteSuffix,
    string? IncompleteSuffix,
    string? SubsequentO08Suffix);

/// <summary>
/// 进程内不可变只读知识库快照（Interlocked.Exchange 原子热切换）。
/// </summary>
public sealed class IcdKnowledgeSnapshot
{
    public required long CommonIndexVersionId { get; init; }
    public required string CommonIndexVersionCode { get; init; }
    public required long? ClinicalV2VersionId { get; init; }
    public required string ClinicalV2VersionCode { get; init; }
    public required string TermDictVersionCode { get; init; }
    public required string RuleSetVersionCode { get; init; }
    public required DateTime LoadedAtUtc { get; init; }

    public required FrozenDictionary<int, IndexNodeRuntime> NodesBySourceId { get; init; }
    public required FrozenDictionary<int, ImmutableArray<IndexNodeRuntime>> ChildrenByParentId { get; init; }
    public required FrozenDictionary<string, ImmutableArray<IndexNodeRuntime>> RootNodesByTerm { get; init; }
    public FrozenDictionary<string, OverlappingIndexTerms> OverlappingTerms { get; init; }
        = FrozenDictionary<string, OverlappingIndexTerms>.Empty;
    // 仅用于普通路径穷尽后的完整表述反查，编码冲突的词不入表。
    public FrozenDictionary<string, int> ExactExpressionNodes { get; init; } = FrozenDictionary<string, int>.Empty;
    // 核准的双语名称只允许整词回查，不参与删除限定、词尾派生或局部组合。
    public FrozenDictionary<string, int> VerifiedExpressionNodes { get; init; } = FrozenDictionary<string, int>.Empty;
    // 按核准原词展示排除条件，不扩散至同码的其他术语。
    public FrozenDictionary<string, string> TermReviewNotes { get; init; } = FrozenDictionary<string, string>.Empty;
    // 仅限原文精确匹配的上位概念，不供词素和组合检索使用。
    public FrozenDictionary<string, int> BroaderExpressionNodes { get; init; } = FrozenDictionary<string, int>.Empty;
    public FrozenDictionary<string, int> NormalizedExpressionNodes { get; init; } = FrozenDictionary<string, int>.Empty;
    public required FrozenDictionary<int, ImmutableArray<RedirectEdgeRuntime>> RedirectEdgesBySourceId { get; init; }
    public required FrozenDictionary<int, ImmutableArray<NodeSemanticTagRuntime>> SemanticTagsBySourceId { get; init; }
    public required FrozenDictionary<string, ImmutableArray<ClinicalCodeRuntime>> ClinicalBySubcategory { get; init; }
    public required FrozenDictionary<string, ImmutableArray<ClinicalCodeRuntime>> ClinicalByCategory3 { get; init; }
    public FrozenDictionary<string, ImmutableArray<ClinicalCodeRuntime>> ClinicalByNormalizedName { get; init; }
        = FrozenDictionary<string, ImmutableArray<ClinicalCodeRuntime>>.Empty;
    public required ImmutableArray<ClassificationRuleRuntime> ActiveRules { get; init; }
    public FrozenDictionary<int, FrozenSet<string>> SubtreeModifierTermsByRootId { get; init; }
        = FrozenDictionary<int, FrozenSet<string>>.Empty;
    // 只记录原索引明写的水平名称，避免将组织名或任意拼接的部位当作水平。
    public FrozenSet<string> ExplicitLevelRegions { get; init; } = FrozenSet<string>.Empty;
    // 组织译名只能在相同分支和中英文节点下解释，不加入全局同义词。
    public FrozenDictionary<(string Tissue, string Chinese, string English), string> TissueTerms { get; init; }
        = FrozenDictionary<(string, string, string), string>.Empty;
    public FrozenSet<(string Region, string Group, string Tissue)> OtherScopes { get; init; }
        = FrozenSet<(string, string, string)>.Empty;
    public FrozenSet<(string Region, string Part, string Tissue)> LevelComponents { get; init; }
        = FrozenSet<(string, string, string)>.Empty;

    public ImmutableArray<MedicalTermRuntime> LexiconEntries { get; init; } = ImmutableArray<MedicalTermRuntime>.Empty;
    public FrozenDictionary<string, ImmutableArray<string>> IndexSynonymsByTerm { get; init; }
        = FrozenDictionary<string, ImmutableArray<string>>.Empty;
    public FrozenDictionary<string, ImmutableArray<LeadTermAliasRuntime>> LeadTermAliasesByConcept { get; init; }
        = FrozenDictionary<string, ImmutableArray<LeadTermAliasRuntime>>.Empty;
    public FrozenDictionary<string, ImmutableArray<CompoundExpansionRuntime>> CompoundExpansionsByConcept { get; init; }
        = FrozenDictionary<string, ImmutableArray<CompoundExpansionRuntime>>.Empty;
    public FrozenDictionary<string, ImmutableArray<string>> ConditionalNodesByConcept { get; init; }
        = FrozenDictionary<string, ImmutableArray<string>>.Empty;
    public FrozenDictionary<string, string> PathogenStemAliases { get; init; }
        = FrozenDictionary<string, string>.Empty;

    public FrozenSet<string> SingleCharDiseaseRoots { get; init; }
        = FrozenSet<string>.Empty;
    public FrozenDictionary<string, ImmutableArray<int>> BigramToCodedNodeIds { get; init; }
        = FrozenDictionary<string, ImmutableArray<int>>.Empty;
    // 末级可能只有“上、下、小”等单字。首字只作检索入口，不作为路径证据。
    public FrozenDictionary<(int Root, char Initial), ImmutableArray<int>> CodedEndsByRoot { get; init; }
        = FrozenDictionary<(int, char), ImmutableArray<int>>.Empty;
    public FrozenDictionary<int, InvertedIndexNodeEntry> CodedNodesForInverted { get; init; }
        = FrozenDictionary<int, InvertedIndexNodeEntry>.Empty;
    public FrozenSet<int> ParentIdsWithSuspectChild { get; init; }
        = FrozenSet<int>.Empty;

    // Phase 2 专业表运行时快照（默认全空以保持向后兼容）
    public string NeoplasmVersionCode { get; init; } = "NONE";
    public FrozenDictionary<int, NeoplasmEntryRuntime> NeoplasmEntriesByRow { get; init; }
        = FrozenDictionary<int, NeoplasmEntryRuntime>.Empty;
    public FrozenDictionary<int, ImmutableArray<NeoplasmEntryRuntime>> NeoplasmChildrenByParent { get; init; }
        = FrozenDictionary<int, ImmutableArray<NeoplasmEntryRuntime>>.Empty;
    public FrozenDictionary<string, ImmutableArray<int>> NeoplasmNameToRows { get; init; }
        = FrozenDictionary<string, ImmutableArray<int>>.Empty;
    public FrozenDictionary<string, ImmutableArray<int>> NeoplasmBigramToRows { get; init; }
        = FrozenDictionary<string, ImmutableArray<int>>.Empty;

    public string MorphologyVersionCode { get; init; } = "NONE";
    public ImmutableArray<MorphologyTermRuntime> MorphologyTerms { get; init; }
        = ImmutableArray<MorphologyTermRuntime>.Empty;

    public string DrugTableVersionCode { get; init; } = "NONE";
    public FrozenDictionary<int, DrugChemicalEntryRuntime> DrugEntriesByRow { get; init; }
        = FrozenDictionary<int, DrugChemicalEntryRuntime>.Empty;
    public FrozenDictionary<string, ImmutableArray<int>> DrugNameToRows { get; init; }
        = FrozenDictionary<string, ImmutableArray<int>>.Empty;
    public FrozenDictionary<string, ImmutableArray<int>> DrugBigramToRows { get; init; }
        = FrozenDictionary<string, ImmutableArray<int>>.Empty;

    public string AbortionVersionCode { get; init; } = "NONE";
    public ImmutableArray<AbortionEntryRuntime> AbortionEntries { get; init; }
        = ImmutableArray<AbortionEntryRuntime>.Empty;

    public string ExternalCauseVersionCode { get; init; } = "NONE";
    public IcdKnowledgeSnapshot? ExternalCauseSnapshot { get; init; }

    public ImmutableArray<IndexNodeRuntime> GetChildren(int parentSourceId)
        => ChildrenByParentId.TryGetValue(parentSourceId, out var list) ? list : ImmutableArray<IndexNodeRuntime>.Empty;

    public ImmutableArray<RedirectEdgeRuntime> GetRedirects(int sourceId)
        => RedirectEdgesBySourceId.TryGetValue(sourceId, out var list) ? list : ImmutableArray<RedirectEdgeRuntime>.Empty;

    public ImmutableArray<NodeSemanticTagRuntime> GetSemanticTags(int sourceId)
        => SemanticTagsBySourceId.TryGetValue(sourceId, out var list) ? list : ImmutableArray<NodeSemanticTagRuntime>.Empty;
}
