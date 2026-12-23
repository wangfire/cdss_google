using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Domain.Cm3.Models;

namespace ICD.Engine.Application.Cm3.Matching;

/// <summary>单份（或同次住院多份）手术记录的双引擎完整运行结果。</summary>
public sealed record Cm3DualEngineRunResult(
    string? RecordId,
    string KnowledgeVersionId,
    string KnowledgeSha256,
    Cm3FactExtractionResult Extraction,
    IReadOnlyList<Cm3MatchResult> MatchResults,
    bool AiDegraded,
    Cm3DegradeReason? DegradeReason);

/// <summary>双引擎执行阶段进度事件（供 SSE 流式推送，不含病历原文）。</summary>
public sealed record Cm3ExecutionProgressEvent(
    string Stage,
    string Message,
    int? SessionCount = null,
    int? FactIndex = null,
    int? TotalFacts = null,
    string? FactId = null,
    bool? AiDegraded = null,
    Cm3DegradeReason? DegradeReason = null);

/// <summary>
/// CM3 手术事实抽取与索引推理双引擎端到端编排器（V1.0 §3 / §5.4 / §7）：
/// - 单次请求入口处冻结一个不可变 CM3 知识快照，全程不跨版本；
/// - 事实引擎先独立抽取事实与原文证据（不含编码）；
/// - 索引引擎对每个事实独立确定性推理，绝不按编码跨场全局去重；
/// - 仅在确定性召回缺口时请求受控 AI 做真实闭集词表对齐（二次由确定性树校验）；
/// - 仅在多候选/部分匹配时请求受控 AI 生成差异解读（绝不改动定级或删减候选）。
/// </summary>
public sealed class Cm3DualEngineOrchestrator
{
    private readonly ICm3KnowledgeSnapshotProvider _snapshotProvider;
    private readonly ICm3OperationFactExtractor _factExtractor;
    private readonly ICm3IndexMatcher _indexMatcher;
    private readonly ICm3SemanticAssistService _aiAssist;

    public Cm3DualEngineOrchestrator(
        ICm3KnowledgeSnapshotProvider snapshotProvider,
        ICm3OperationFactExtractor factExtractor,
        ICm3IndexMatcher indexMatcher,
        ICm3SemanticAssistService? aiAssist = null)
    {
        _snapshotProvider = snapshotProvider ?? throw new ArgumentNullException(nameof(snapshotProvider));
        _factExtractor = factExtractor ?? throw new ArgumentNullException(nameof(factExtractor));
        _indexMatcher = indexMatcher ?? throw new ArgumentNullException(nameof(indexMatcher));
        _aiAssist = aiAssist ?? new NullCm3SemanticAssistService();
    }

    public Task<Cm3DualEngineRunResult> RunAsync(Cm3ExtractionRequest request, CancellationToken ct = default)
        => RunAsync(request, onProgress: null, ct);

    public async Task<Cm3DualEngineRunResult> RunAsync(
        Cm3ExtractionRequest request,
        Func<Cm3ExecutionProgressEvent, Task>? onProgress,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        // 1. 入口冻结单一不可变知识快照版本
        var snapshot = _snapshotProvider.GetActiveSnapshot();
        var allowAi = request.AllowAiAssist && _aiAssist.IsEnabled;

        if (onProgress is not null)
        {
            await onProgress(new Cm3ExecutionProgressEvent(
                Stage: "extracting_facts",
                Message: allowAi
                    ? "已锁定 CM3 知识快照，正在进行场次切分与手术事实抽取（本地模型协同）..."
                    : "已锁定 CM3 知识快照，正在进行场次切分与确定性手术事实抽取...")).ConfigureAwait(false);
        }

        // 2. 事实抽取引擎（含反查硬校验与降级）
        var extraction = await _factExtractor.ExtractAsync(request, ct).ConfigureAwait(false);

        var aiDegraded = extraction.AiDegraded;
        var degradeReason = extraction.DegradeReason;

        if (onProgress is not null)
        {
            await onProgress(new Cm3ExecutionProgressEvent(
                Stage: "facts_extracted",
                Message: $"已完成事实抽取：{extraction.Sessions.Count} 个场次，{extraction.Facts.Count} 条手术事实（证据反查率 {extraction.EvidenceGroundingRate:P0}）。",
                SessionCount: extraction.Sessions.Count,
                TotalFacts: extraction.Facts.Count,
                AiDegraded: aiDegraded,
                DegradeReason: degradeReason)).ConfigureAwait(false);
        }

        var evidencesByFact = extraction.Evidences
            .GroupBy(e => e.FactId, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<Cm3OperationEvidence>)g.ToArray(), StringComparer.Ordinal);

        var matchResults = new List<Cm3MatchResult>(extraction.Facts.Count);

        // 3. 逐事实执行确定性 CM3 索引推理
        for (var i = 0; i < extraction.Facts.Count; i++)
        {
            var fact = extraction.Facts[i];
            ct.ThrowIfCancellationRequested();

            if (onProgress is not null)
            {
                await onProgress(new Cm3ExecutionProgressEvent(
                    Stage: "matching_fact",
                    Message: $"正在对第 {i + 1}/{extraction.Facts.Count} 条事实执行 CM3 索引树与转引图推理...",
                    SessionCount: extraction.Sessions.Count,
                    FactIndex: i + 1,
                    TotalFacts: extraction.Facts.Count,
                    FactId: fact.FactId,
                    AiDegraded: aiDegraded,
                    DegradeReason: degradeReason)).ConfigureAwait(false);
            }

            var factEvidences = evidencesByFact.TryGetValue(fact.FactId, out var evs)
                ? evs
                : Array.Empty<Cm3OperationEvidence>();

            // 仅收集同一场次内（严格不跨场）其他已实施的手术事实，供索引树中“伴XXX”归并分支使用
            var coPerformedInSession = extraction.Facts
                .Where(other =>
                    other.FactId != fact.FactId &&
                    string.Equals(other.SessionId, fact.SessionId, StringComparison.Ordinal) &&
                    other.ExecutionStatus is Cm3ExecutionStatus.Performed
                        or Cm3ExecutionStatus.PartiallyPerformed
                        or Cm3ExecutionStatus.AbortedAfterPartial)
                .ToArray();

            var initialResult = await _indexMatcher.MatchAsync(
                new Cm3IndexMatchRequest(
                    fact, factEvidences, snapshot,
                    ClosedSetAlignment: null, aiDegraded, degradeReason,
                    CoPerformedSessionFacts: coPerformedInSession),
                ct).ConfigureAwait(false);

            var finalResult = initialResult;

            // 4. 仅在召回缺口（Unmatched/PartialMatch）且为已实施的独立/辅助事实、且 AI 可用时，尝试受控闭集词表对齐
            if (allowAi && !aiDegraded &&
                fact.ExecutionStatus is Cm3ExecutionStatus.Performed or Cm3ExecutionStatus.PartiallyPerformed or Cm3ExecutionStatus.AbortedAfterPartial &&
                fact.Independence != Cm3Independence.ComponentStep &&
                initialResult.Status is Cm3MatchStatus.Unmatched or Cm3MatchStatus.PartialMatch)
            {
                var closedSet = _indexMatcher.GetClosedSetCandidates(fact, snapshot, limit: 25);
                if (closedSet.Count > 0)
                {
                    var alignResp = await _aiAssist.AlignClosedSetAsync(fact, closedSet, ct).ConfigureAwait(false);
                    if (alignResp.Success && alignResp.Alignment is { AlignedNodeIds.Count: > 0 })
                    {
                        finalResult = await _indexMatcher.MatchAsync(
                            new Cm3IndexMatchRequest(
                                fact, factEvidences, snapshot,
                                alignResp.Alignment, aiDegraded, degradeReason,
                                CoPerformedSessionFacts: coPerformedInSession),
                            ct).ConfigureAwait(false);
                    }
                    else if (!alignResp.Success && alignResp.FailureReason.HasValue)
                    {
                        aiDegraded = true;
                        degradeReason ??= alignResp.FailureReason;
                        finalResult = finalResult with { AiDegraded = true, DegradeReason = degradeReason };
                    }
                }
            }

            // 5. 仅在多候选/部分匹配/复核项且 AI 可用时生成临床差异解读（严禁改动 Status 或 Candidates）
            if (allowAi && !aiDegraded &&
                finalResult.Status is Cm3MatchStatus.MultiCandidate or Cm3MatchStatus.PartialMatch or Cm3MatchStatus.ReviewRequired &&
                (finalResult.Candidates.Count > 0 || finalResult.PartialPaths.Count > 0))
            {
                var expResp = await _aiAssist.ExplainCandidateDifferencesAsync(fact, finalResult, ct).ConfigureAwait(false);
                if (expResp.Success && !string.IsNullOrWhiteSpace(expResp.Explanation))
                {
                    finalResult = finalResult with { CandidateDifferenceExplanation = expResp.Explanation };
                }
            }

            matchResults.Add(finalResult);
        }

        return new Cm3DualEngineRunResult(
            RecordId: request.RecordId,
            KnowledgeVersionId: snapshot.Version.VersionId,
            KnowledgeSha256: snapshot.Version.Sha256,
            Extraction: extraction,
            MatchResults: matchResults,
            AiDegraded: aiDegraded,
            DegradeReason: degradeReason);
    }
}
