namespace ICD.Engine.Domain.Cm3.Models;

/// <summary>路径中单个节点的证据支持详情。</summary>
public sealed record Cm3PathStep(
    int NodeId,
    int ExcelRow,
    string PathSegment,
    Cm3MatchSourceKind SourceKind,
    bool ConditionSatisfied,
    IReadOnlyList<string> SupportingEvidenceIds,
    string? MissingCondition = null);

/// <summary>一条可追溯的转引边记录（含严格唯一性与解析状态）。</summary>
public sealed record Cm3ReferralEdge(
    int FromNodeId,
    int FromExcelRow,
    int EdgeSeq,
    Cm3DirectiveType DirectiveType,
    string RawDirectiveText,
    string TargetText,
    Cm3DirectiveParseStatus ParseStatus,
    int? TargetNodeId,
    IReadOnlyList<int> CandidateTargetNodeIds,
    string VersionId,
    string? Note = null);

/// <summary>单条成立或部分成立的索引路径证据。</summary>
public sealed record Cm3PathEvidence(
    IReadOnlyList<int> SourceNodeIds,
    IReadOnlyList<int> ExcelRows,
    IReadOnlyList<string> FullIndexPath,
    IReadOnlyList<Cm3PathStep> Steps,
    IReadOnlyList<Cm3ReferralEdge> ReferralEdges,
    IReadOnlyList<string> SupportingEvidenceIds,
    IReadOnlyList<Cm3MatchSourceKind> MatchSources,
    double PathScore,
    IReadOnlyList<string> MissingConditions,
    IReadOnlyList<string> QualityFlags);

/// <summary>按原始编码表达式归组后的候选（相同编码折叠，保留全部支持路径）。</summary>
public sealed record Cm3CodeCandidate(
    string CodeExpression,
    Cm3CodeExpressionType CodeExpressionType,
    bool CodeApproved,
    IReadOnlyList<Cm3PathEvidence> Paths,
    IReadOnlyList<string> FullIndexPath,
    IReadOnlyList<int> SourceNodeIds,
    IReadOnlyList<string> SupportingEvidenceIds,
    IReadOnlyList<Cm3MatchSourceKind> MatchSources,
    IReadOnlyList<string> CodeAlsoNotes,
    IReadOnlyList<string> ReviewReasons,
    double IndexMatchConfidence);

/// <summary>可选的闭集词项对齐输入（只接受当前快照中真实存在的节点/词项）。</summary>
public sealed record Cm3ClosedSetAlignment(
    string FactId,
    IReadOnlyList<int> AlignedNodeIds,
    IReadOnlyList<string> AlignedTerms,
    string? Rationale = null);

/// <summary>单个手术事实的 CM3 索引推理结果（V1.0 §5.4 / §6.6）。</summary>
public sealed record Cm3MatchResult(
    string FactId,
    string KnowledgeVersionId,
    string KnowledgeSha256,
    bool SearchCompleted,
    Cm3MatchStatus Status,
    IReadOnlyList<Cm3CodeCandidate> Candidates,
    IReadOnlyList<Cm3PathEvidence> PartialPaths,
    IReadOnlyList<Cm3ReferralEdge> UnresolvedReferrals,
    IReadOnlyList<string> ReviewReasons,
    double IndexMatchConfidence,
    int VisitedNodeCount,
    int ExpandedBranchCount,
    int MaxReferralDepthReached,
    string? SearchIncompleteReason = null,
    bool AiDegraded = false,
    Cm3DegradeReason? DegradeReason = null,
    string? CandidateDifferenceExplanation = null);
