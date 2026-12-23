using ICD.Engine.Domain.Cm3.Models;

namespace ICD.Engine.Application.Cm3.Contracts;

/// <summary>手术事实抽取请求。</summary>
public sealed record Cm3ExtractionRequest(
    string RecordText,
    string? RecordId = null,
    bool AllowAiAssist = true);

/// <summary>受控模型或规则抽取的未校验操作草稿。</summary>
public sealed record Cm3OperationDraft(
    string DraftId,
    string SessionId,
    Cm3TermValue Action,
    Cm3TermValue? Target,
    string? AnatomicalSite,
    string? Subsite,
    Cm3Laterality Laterality,
    string? AnatomicalLayer,
    string? Approach,
    string? Extent,
    IReadOnlyList<string> DeviceOrMaterial,
    Cm3ExecutionStatus ExecutionStatus,
    Cm3Independence Independence,
    Cm3TemporalScope TemporalScope,
    IReadOnlyList<Cm3EvidenceDraft> EvidenceDrafts,
    double ExtractionConfidence,
    IReadOnlyList<string> ReviewFlags,
    string? SourceTitleText = null);

public sealed record Cm3EvidenceDraft(
    string Field,
    string Quote,
    string SourceSection,
    Cm3EvidenceRole EvidenceRole,
    string? AnchorBefore = null,
    string? AnchorAfter = null);

/// <summary>原文坐标反查结果。</summary>
public sealed record Cm3GroundingResult(
    IReadOnlyList<Cm3OperationFact> Facts,
    IReadOnlyList<Cm3OperationEvidence> Evidences,
    int RejectedUnverifiedQuoteCount,
    int UnverifiedAttributeCount,
    double EvidenceGroundingRate);

/// <summary>手术事实抽取引擎总输出（不含任何编码结论）。</summary>
public sealed record Cm3FactExtractionResult(
    IReadOnlyList<Cm3SessionSegment> Sessions,
    IReadOnlyList<Cm3OperationFact> Facts,
    IReadOnlyList<Cm3OperationEvidence> Evidences,
    IReadOnlyList<Cm3OperationRelation> Relations,
    double EvidenceGroundingRate,
    int RejectedUnverifiedQuoteCount,
    bool AiDegraded = false,
    Cm3DegradeReason? DegradeReason = null);

/// <summary>CM3 索引推理引擎输入（仅允许传入已验证的事实属性与证据）。</summary>
public sealed record Cm3IndexMatchRequest(
    Cm3OperationFact Fact,
    IReadOnlyList<Cm3OperationEvidence> VerifiedEvidences,
    Cm3KnowledgeSnapshot Snapshot,
    Cm3ClosedSetAlignment? ClosedSetAlignment = null,
    bool AiDegraded = false,
    Cm3DegradeReason? DegradeReason = null,
    IReadOnlyList<Cm3OperationFact>? CoPerformedSessionFacts = null);

/// <summary>经审核的只读术语词证条目（不含目标码或自由规则）。</summary>
public sealed record Cm3TerminologyEntry(
    string Id,
    int Version,
    string Alias,
    string Canonical,
    string English,
    string RuleKind,
    string ProvenancePublisher,
    string ProvenanceRecordId,
    string ProvenanceVersion);

/// <summary>向受控模型提供闭集对齐候选时的真实索引词项条目。</summary>
public sealed record Cm3ClosedSetRecallItem(
    int NodeId,
    int ExcelRow,
    string PathSegment,
    string OriginalPath,
    string RawEnglish,
    bool IsRoot);

/// <summary>手术事实抽取引擎接口（V1.0 §8.2）。</summary>
public interface ICm3OperationFactExtractor
{
    Task<Cm3FactExtractionResult> ExtractAsync(Cm3ExtractionRequest request, CancellationToken ct = default);
}

/// <summary>原文证据反查硬校验器接口（V1.0 §8.2）。</summary>
public interface ICm3EvidenceGrounder
{
    Cm3GroundingResult Verify(string originalText, IReadOnlyList<Cm3OperationDraft> drafts);
}

/// <summary>CM3 纯确定性索引推理引擎接口（V1.0 §8.2）。</summary>
public interface ICm3IndexMatcher
{
    Task<Cm3MatchResult> MatchAsync(Cm3IndexMatchRequest request, CancellationToken ct = default);

    IReadOnlyList<Cm3ClosedSetRecallItem> GetClosedSetCandidates(
        Cm3OperationFact fact,
        Cm3KnowledgeSnapshot snapshot,
        int limit = 25);
}

/// <summary>CM3 独立知识快照提供者接口（与诊断 IKnowledgeSnapshotProvider 物理分离）。</summary>
public interface ICm3KnowledgeSnapshotProvider
{
    Cm3KnowledgeSnapshot GetActiveSnapshot();
}

/// <summary>版本化只读术语词证存储接口（支持多条目，严禁码值映射）。</summary>
public interface ICm3TerminologyAliasStore
{
    string RegistryVersion { get; }
    bool IsActive { get; }
    IReadOnlyList<Cm3TerminologyEntry> Entries { get; }
    IReadOnlyList<Cm3TerminologyEntry> FindByAlias(string alias);
}

/// <summary>未来手术分类表（第一卷）规则校验扩展插槽（V1.0 §8.2，首版空实现）。</summary>
public interface ICm3TabularRuleValidator
{
    bool IsEnabled { get; }
}

/// <summary>未来国家临床版 3.0 手术扩展码下钻插槽（V1.0 §8.2，首版空实现）。</summary>
public interface ICm3ClinicalCodeDrillDownService
{
    bool IsEnabled { get; }
}

public sealed class NullCm3TabularRuleValidator : ICm3TabularRuleValidator
{
    public bool IsEnabled => false;
}

public sealed class NullCm3ClinicalCodeDrillDownService : ICm3ClinicalCodeDrillDownService
{
    public bool IsEnabled => false;
}
