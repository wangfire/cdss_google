namespace ICD.Engine.Domain.Cm3.Models;

/// <summary>手术/操作实施状态（V1.0 附录 A）。</summary>
public enum Cm3ExecutionStatus
{
    Performed,
    PartiallyPerformed,
    AbortedAfterPartial,
    Superseded,
    NotPerformed,
    Planned,
    Historical,
    Uncertain
}

/// <summary>操作独立性判定（V1.0 附录 A）。</summary>
public enum Cm3Independence
{
    Independent,
    AuxiliaryStep,
    ComponentStep,
    Repeated,
    Uncertain
}

/// <summary>原文证据反查校验状态（V1.0 附录 A）。</summary>
public enum Cm3EvidenceVerification
{
    Verified,
    SpanAmbiguous,
    EvidenceUnverified,
    RejectedUnverifiedQuote
}

/// <summary>原文证据语义角色（V1.0 附录 A）。</summary>
public enum Cm3EvidenceRole
{
    DirectExecution,
    DirectAttribute,
    ContextOnly,
    PlannedOnly,
    HistoricalOnly
}

/// <summary>CM3 索引推理结果分级（V1.0 附录 A）。</summary>
public enum Cm3MatchStatus
{
    ExactMatch,
    MultiCandidate,
    PartialMatch,
    Unmatched,
    SearchIncomplete,
    ReviewRequired,
    OmittedByIndexRule
}

/// <summary>CM3 索引指引类型（V1.0 附录 A）。</summary>
public enum Cm3DirectiveType
{
    See,
    SeeAlso,
    OmitCode,
    CodeAlso,
    Subcategory
}

/// <summary>CM3 转引边解析状态（V1.0 附录 A）。</summary>
public enum Cm3DirectiveParseStatus
{
    Resolved,
    Ambiguous,
    Unresolved
}

/// <summary>CM3 编码表达式形态分类（V1.0 附录 A）。</summary>
public enum Cm3CodeExpressionType
{
    SingleCode,
    Range,
    Combination,
    Conflict,
    Empty,
    InvalidSyntax,
    PendingReview
}

/// <summary>受控 AI 降级原因（V1.0 附录 A）。</summary>
public enum Cm3DegradeReason
{
    Timeout,
    EndpointUnavailable,
    CircuitOpen,
    InvalidSchema,
    LowGroundingRate,
    ConcurrencyRejected
}

/// <summary>路径节点匹配证据来源分层。</summary>
public enum Cm3MatchSourceKind
{
    DirectEvidence,
    ApprovedAlias,
    ClosedSetAlignment,
    StructuralContext,
    ReferralTraversal
}

/// <summary>解剖侧别。</summary>
public enum Cm3Laterality
{
    Unspecified,
    Left,
    Right,
    Bilateral,
    Midline,
    NotApplicable
}

/// <summary>操作时间归属范围。</summary>
public enum Cm3TemporalScope
{
    CurrentProcedure,
    HistoricalProcedure,
    PreoperativePlan,
    PostoperativeCare,
    Uncertain
}

/// <summary>操作事实间关系类型。</summary>
public enum Cm3RelationType
{
    PartOfSameProcedure,
    Sequential,
    SupersededBy,
    SameTarget,
    RepeatedExecution,
    Uncertain
}
