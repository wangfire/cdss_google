namespace ICD.Engine.Domain.Cm3.Models;

/// <summary>原始与规范化词项对；规范化视图绝不覆盖原文。</summary>
public sealed record Cm3TermValue(string Raw, string? Normalized = null);

/// <summary>原始字符串中的左闭右开 UTF-16 坐标区间 [Start, Start + Length)。</summary>
public sealed record Cm3TextSpan(int Start, int Length);

/// <summary>文书场次切分结果。</summary>
public sealed record Cm3SessionSegment(
    string SessionId,
    int SessionIndex,
    int Start,
    int Length,
    bool BoundaryUncertain,
    string? SessionDateTime = null,
    string? BoundaryNote = null);

/// <summary>绑定到单个事实属性的原文证据与反查坐标（V1.0 §5.2）。</summary>
public sealed record Cm3OperationEvidence(
    string EvidenceId,
    string FactId,
    string SessionId,
    string Field,
    string Quote,
    int? Start,
    int? Length,
    string CoordinateUnit,
    string SourceSection,
    Cm3EvidenceVerification VerificationStatus,
    Cm3EvidenceRole EvidenceRole,
    string? AnchorBefore = null,
    string? AnchorAfter = null,
    IReadOnlyList<Cm3TextSpan>? CandidateSpans = null);

/// <summary>两个事实对象之间的关系（V1.0 §5.3）。</summary>
public sealed record Cm3OperationRelation(
    string RelationId,
    string FromFactId,
    string ToFactId,
    Cm3RelationType RelationType,
    IReadOnlyList<string> EvidenceIds,
    double Confidence);

/// <summary>独立手术/操作事实对象，不含任何编码结论（V1.0 §4.4 / §5.1）。</summary>
public sealed record Cm3OperationFact(
    string FactId,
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
    IReadOnlyList<string> EvidenceIds,
    IReadOnlyList<Cm3OperationRelation> Relations,
    double ExtractionConfidence,
    IReadOnlyList<string> ReviewFlags,
    string? SourceTitleText = null);
