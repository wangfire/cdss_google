using ICD.Engine.Domain.Cm3.Models;

namespace ICD.Engine.Application.Cm3.Contracts;

/// <summary>阶段① 受控 LLM 事实草稿抽取结果。</summary>
public sealed record Cm3AiDraftExtractionResponse(
    bool Success,
    IReadOnlyList<Cm3OperationDraft> Drafts,
    IReadOnlyList<Cm3OperationRelation> Relations,
    Cm3DegradeReason? FailureReason = null,
    string? ErrorCategory = null,
    int PromptTokens = 0,
    int CompletionTokens = 0,
    long ElapsedMs = 0);

/// <summary>阶段② 受控 LLM 闭集词表对齐结果（只允许从真实快照闭集选择，绝不自创节点/编码）。</summary>
public sealed record Cm3AiClosedSetAlignmentResponse(
    bool Success,
    Cm3ClosedSetAlignment? Alignment,
    Cm3DegradeReason? FailureReason = null,
    string? ErrorCategory = null,
    long ElapsedMs = 0);

/// <summary>阶段③ 受控 LLM 多候选差异解读结果（只解释差异，绝不改级或删候选）。</summary>
public sealed record Cm3AiDifferenceExplanationResponse(
    bool Success,
    string? Explanation,
    Cm3DegradeReason? FailureReason = null,
    string? ErrorCategory = null,
    long ElapsedMs = 0);

/// <summary>
/// 应用层依赖的 CM3 受控语义辅助服务接口（由 ICD.Engine.AI 实现）。
/// </summary>
public interface ICm3SemanticAssistService
{
    bool IsEnabled { get; }

    Task<Cm3AiDraftExtractionResponse> ExtractOperationDraftsAsync(
        string sessionText,
        Cm3SessionSegment session,
        CancellationToken ct = default);

    Task<Cm3AiClosedSetAlignmentResponse> AlignClosedSetAsync(
        Cm3OperationFact fact,
        IReadOnlyList<Cm3ClosedSetRecallItem> closedSetCandidates,
        CancellationToken ct = default);

    Task<Cm3AiDifferenceExplanationResponse> ExplainCandidateDifferencesAsync(
        Cm3OperationFact fact,
        Cm3MatchResult matchResult,
        CancellationToken ct = default);
}

/// <summary>AI 关闭时的默认空实现。</summary>
public sealed class NullCm3SemanticAssistService : ICm3SemanticAssistService
{
    public bool IsEnabled => false;

    public Task<Cm3AiDraftExtractionResponse> ExtractOperationDraftsAsync(
        string sessionText, Cm3SessionSegment session, CancellationToken ct = default) =>
        Task.FromResult(new Cm3AiDraftExtractionResponse(
            false, Array.Empty<Cm3OperationDraft>(), Array.Empty<Cm3OperationRelation>(),
            Cm3DegradeReason.EndpointUnavailable, "AiDisabled"));

    public Task<Cm3AiClosedSetAlignmentResponse> AlignClosedSetAsync(
        Cm3OperationFact fact, IReadOnlyList<Cm3ClosedSetRecallItem> closedSetCandidates, CancellationToken ct = default) =>
        Task.FromResult(new Cm3AiClosedSetAlignmentResponse(
            false, null, Cm3DegradeReason.EndpointUnavailable, "AiDisabled"));

    public Task<Cm3AiDifferenceExplanationResponse> ExplainCandidateDifferencesAsync(
        Cm3OperationFact fact, Cm3MatchResult matchResult, CancellationToken ct = default) =>
        Task.FromResult(new Cm3AiDifferenceExplanationResponse(
            false, null, Cm3DegradeReason.EndpointUnavailable, "AiDisabled"));
}
