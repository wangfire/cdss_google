using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Application.Cm3.Options;
using ICD.Engine.Domain.Cm3.Models;
using ICD.Engine.Matching.Cm3.OmitCode;
using ICD.Engine.Matching.Cm3.Recall;
using ICD.Engine.Matching.Cm3.ReferralGraph;
using ICD.Engine.Matching.Cm3.ResultGrading;
using ICD.Engine.Matching.Cm3.TreeTraversal;
using Microsoft.Extensions.Options;

namespace ICD.Engine.Matching.Cm3;

/// <summary>
/// 纯通用确定性 CM3 索引推理引擎（V1.0 §6 / §8.2）：
/// 串联多源主导词召回、全量转引图、父链验证、OmitCode 例外、特殊码形保护与四级定级；
/// 首版只输出 CM3 原始索引编码，预留分类表与国临 3.0 扩展插槽（V1 为空实现）。
/// </summary>
public sealed class Cm3IndexMatcher : ICm3IndexMatcher
{
    private readonly Cm3Options _options;
    private readonly Cm3LeadTermRecaller _recaller;
    private readonly Cm3IndexTreeTraverser _traverser;
    private readonly ICm3TabularRuleValidator _tabularRuleValidator;
    private readonly ICm3ClinicalCodeDrillDownService _clinicalDrillDown;

    public Cm3IndexMatcher(
        IOptions<Cm3Options>? options = null,
        ICm3TerminologyAliasStore? aliasStore = null,
        ICm3TabularRuleValidator? tabularRuleValidator = null,
        ICm3ClinicalCodeDrillDownService? clinicalDrillDown = null)
    {
        _options = options?.Value ?? new Cm3Options();
        _recaller = new Cm3LeadTermRecaller(aliasStore);
        _traverser = new Cm3IndexTreeTraverser();
        _tabularRuleValidator = tabularRuleValidator ?? new NullCm3TabularRuleValidator();
        _clinicalDrillDown = clinicalDrillDown ?? new NullCm3ClinicalCodeDrillDownService();
    }

    public Task<Cm3MatchResult> MatchAsync(Cm3IndexMatchRequest request, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(request);
        ct.ThrowIfCancellationRequested();

        // 1. 仅使用已通过原文校验的证据参与确定性推理；未验证/拒收证据一律屏蔽
        var usableEvidences = request.VerifiedEvidences
            .Where(e => e.FactId == request.Fact.FactId &&
                        e.VerificationStatus is Cm3EvidenceVerification.Verified or Cm3EvidenceVerification.SpanAmbiguous)
            .ToArray();

        // 2. 非本次已实施事实或主手术常规组成步骤（ComponentStep）直接交由定级器前置闸门处理，不独立出码
        if (request.Fact.ExecutionStatus is Cm3ExecutionStatus.NotPerformed or Cm3ExecutionStatus.Planned
            or Cm3ExecutionStatus.Historical or Cm3ExecutionStatus.Superseded ||
            request.Fact.Independence == Cm3Independence.ComponentStep)
        {
            var emptyTraversal = new Cm3TraversalOutput(
                true, null, 0, 0, 0,
                Array.Empty<Cm3CodedPathHit>(),
                Array.Empty<Cm3PathEvidence>(),
                Array.Empty<Cm3OmitCodeHit>(),
                Array.Empty<Cm3ReferralEdge>());
            var nonPerformed = Cm3ResultGrader.Grade(
                request.Fact, request.Snapshot, emptyTraversal,
                new Cm3OmitCodeDecision(false, Array.Empty<Cm3PathEvidence>(), Array.Empty<string>()),
                _options, request.AiDegraded, request.DegradeReason);
            return Task.FromResult(nonPerformed);
        }

        // 3. 获取或构建当前不可变快照的全量转引有向图
        var referralGraph = Cm3ReferralGraphBuilder.GetOrBuild(request.Snapshot);

        // 4. 多源主导词与真实节点召回（含版本化词证库与受控闭集对齐校验）
        var recallEntries = _recaller.Recall(request.Fact, usableEvidences, request.Snapshot, request.ClosedSetAlignment);

        // 5. 全父链验证、转引遍历、同场伴随归并与预算截断监控
        var traversal = _traverser.Traverse(
            request.Fact, usableEvidences, request.Snapshot, referralGraph, recallEntries, _options,
            request.CoPerformedSessionFacts);

        // 6. OmitCode 下级例外优先判定
        var omitDecision = Cm3OmitCodeEvaluator.Evaluate(
            request.Fact,
            traversal.OmitHits,
            traversal.CodedHits.Select(c => c.PathEvidence).ToArray());

        // 7. 四级定级与置信度分离（V1 插槽 _tabularRuleValidator / _clinicalDrillDown 保持关闭）
        _ = _tabularRuleValidator.IsEnabled;
        _ = _clinicalDrillDown.IsEnabled;

        var result = Cm3ResultGrader.Grade(
            request.Fact,
            request.Snapshot,
            traversal,
            omitDecision,
            _options,
            request.AiDegraded,
            request.DegradeReason);

        return Task.FromResult(result);
    }

    /// <summary>向 M1c 闭集词表对齐提供当前快照中真实存在的候选主导词闭集。</summary>
    public IReadOnlyList<Cm3ClosedSetRecallItem> GetClosedSetCandidates(
        Cm3OperationFact fact,
        Cm3KnowledgeSnapshot snapshot,
        int limit = 25) =>
        _recaller.GetClosedSetCandidates(fact, snapshot, limit);
}
