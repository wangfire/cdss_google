using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Application.Options;
using ICD.Engine.Domain.Enums;
using Microsoft.Extensions.Options;

namespace ICD.Engine.Matching;

/// <summary>
/// Phase 2 损伤的外部原因匹配策略：直接复用 ILeadTermGenerator + IIndexTreeMatcher 作用于独立的 EXTERNAL_CAUSE_INDEX 树，
/// 并补充整句倒排直检，最后经国临 V2.0 下钻与 5 级排序输出完整外因编码（V01-Y98）。
/// </summary>
public sealed class ExternalCauseStrategy : IMatchingStrategy
{
    private readonly ILeadTermGenerator _leadTermGenerator;
    private readonly IIndexTreeMatcher _indexTreeMatcher;
    private readonly IPathSemanticValidator _semanticValidator;
    private readonly IClassificationRuleValidator _ruleValidator;
    private readonly IClinicalCodeDrillDownService _clinicalDrillDown;
    private readonly ICandidateRanker _ranker;
    private readonly MatchingLimitsOptions _limits;

    public string StrategyCode => "EXTERNAL_CAUSE";

    public ExternalCauseStrategy(
        ILeadTermGenerator leadTermGenerator,
        IIndexTreeMatcher indexTreeMatcher,
        IPathSemanticValidator semanticValidator,
        IClassificationRuleValidator ruleValidator,
        IClinicalCodeDrillDownService clinicalDrillDown,
        ICandidateRanker ranker,
        IOptions<MatchingLimitsOptions> limits)
    {
        _leadTermGenerator = leadTermGenerator;
        _indexTreeMatcher = indexTreeMatcher;
        _semanticValidator = semanticValidator;
        _ruleValidator = ruleValidator;
        _clinicalDrillDown = clinicalDrillDown;
        _ranker = ranker;
        _limits = limits.Value;
    }

    public Task<StrategyExecutionResult> ExecuteAsync(
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        MatchOptionsDto options,
        CancellationToken ct)
    {
        var extSnap = snapshot.ExternalCauseSnapshot;
        if (extSnap is null || extSnap.NodesBySourceId.Count == 0)
        {
            return Task.FromResult(new StrategyExecutionResult(
                StrategyCode, Array.Empty<SubcategoryCandidateGroup>(),
                Array.Empty<ClinicalCrossCheckAlertDto>(),
                parseResult.UnmappedModifiers, parseResult.UnmappedModifiers, Array.Empty<string>()));
        }

        var maxLead = options.MaxLeadTermCandidates > 0 ? options.MaxLeadTermCandidates : _limits.MaxLeadTermCandidates;

        // 1. 尝试复用树搜索（外因树上的主导词 & 树展开；排除仅用于普通树陈旧病变桥接的 OldLesionSequelaeBridge）
        var leadTerms = _leadTermGenerator.Generate(parseResult, extSnap, maxLead)
            .Where(l => !string.Equals(l.SourceType, "OldLesionSequelaeBridge", StringComparison.Ordinal))
            .ToList();
        var treePaths = leadTerms.Count > 0
            ? _indexTreeMatcher.SearchAndExpand(leadTerms, parseResult, extSnap, _limits)
            : Array.Empty<IndexMatchPath>();

        if (treePaths.Count > 0)
        {
            var validated = _semanticValidator.ValidateAll(treePaths, parseResult, extSnap)
                .Where(v => v.SemanticStatus != PathSemanticStatus.Invalid)
                .ToList();

            if (validated.Count > 0)
            {
                var grouped = validated
                    .GroupBy(v => v.Path.PrimarySubcategoryCode, StringComparer.OrdinalIgnoreCase)
                    .Select(grp =>
                    {
                        var list = grp.ToList();
                        var first = list[0].Path;
                        var isOverridden = list.All(p => !string.IsNullOrEmpty(p.OverriddenBySubcategory));
                        var decision = isOverridden ? CandidateDecisionStatus.PartialPathMatch :
                                       list.Count > 1 ? CandidateDecisionStatus.MultiPathSameCode :
                                       CandidateDecisionStatus.ExactPathMatch;
                        return new SubcategoryCandidateGroup(
                            first.PrimarySubcategoryCode, first.SecondaryCode, first.IsDaggerStar, first.IsIncomplete,
                            first.Category3Prefix, decision, list, Array.Empty<string>(), Array.Empty<string>(),
                            new RuleValidationResultDto(RuleValidationStatus.Passed, Array.Empty<string>(), Array.Empty<string>()),
                            new SpecificityReviewDto(false, "NOT_REQUIRED", null, null),
                            Array.Empty<ClinicalV2CandidateDto>(), 0, !isOverridden,
                            list.Max(x => x.MatchedCoreElementsCount), list.Count, 0.90m, 0m,
                            DiagnosisComponentRole.PrimaryDisease);
                    }).ToList();

                var ruledTree = _ruleValidator.ValidateAndEnrich(grouped, parseResult, extSnap, options.RequireRuleValidation);
                var (drilledTree, alertsTree, unmappedTree) = _clinicalDrillDown.DrillDown(
                    ruledTree, parseResult, snapshot, options.EnableClinicalV2DrillDown, options.EnableClinicalCrossCheckAlert);
                var rankedTree = _ranker.Rank(drilledTree, options.IncludeRejected);
                if (rankedTree.Any(g => g.BucketRank == 1))
                {
                    return Task.FromResult(new StrategyExecutionResult(
                        StrategyCode, rankedTree, alertsTree, unmappedTree, unmappedTree, Array.Empty<string>()));
                }
            }
        }

        // 2. 句级 2-gram 倒排直检外因树实码节点（专门针对外因长句：接触热的取暖器具/暴露于电离辐射下/放射学操作异常反应等）
        var hits = SearchExternalCauseBySentence(parseResult.NormalizedText, extSnap);
        return Task.FromResult(SpecializedStrategyHelper.FinalizeCandidates(
            StrategyCode, hits, parseResult, snapshot, options, _ruleValidator, _clinicalDrillDown, _ranker));
    }

    private static List<SpecializedStrategyHelper.SpecializedMatchHit> SearchExternalCauseBySentence(
        string text,
        IcdKnowledgeSnapshot extSnap)
    {
        var queryChars = SpecializedStrategyHelper.ExtractHanChars(text);
        var bigrams = SpecializedStrategyHelper.ExtractHanBigrams(text);
        if (queryChars.Count < 2 || extSnap.BigramToCodedNodeIds.Count == 0)
            return new List<SpecializedStrategyHelper.SpecializedMatchHit>();

        var candCounts = new Dictionary<int, int>();
        foreach (var bg in bigrams)
        {
            if (extSnap.BigramToCodedNodeIds.TryGetValue(bg, out var nodeIds))
            {
                foreach (var sid in nodeIds)
                    candCounts[sid] = candCounts.GetValueOrDefault(sid) + 1;
            }
        }

        var scored = new List<(IndexNodeRuntime Node, InvertedIndexNodeEntry Entry, double Score)>();
        foreach (var (sid, bgHits) in candCounts)
        {
            if (!extSnap.CodedNodesForInverted.TryGetValue(sid, out var inv) ||
                !extSnap.NodesBySourceId.TryGetValue(sid, out var node) ||
                node.Codes.IsDefaultOrEmpty)
            {
                continue;
            }

            var nodeChars = inv.DistinctHanChars;
            var intersect = nodeChars.Count(c => queryChars.Contains(c));
            var nodeCoverage = nodeChars.Length > 0 ? (double)intersect / nodeChars.Length : 0;
            var queryCoverage = (double)intersect / queryChars.Count;
            if (nodeCoverage < 0.50 && queryCoverage < 0.45) continue;

            var union = queryChars.Union(nodeChars).Count();
            var jaccard = union > 0 ? (double)intersect / union : 0;
            var score = (nodeCoverage * 0.45 + queryCoverage * 0.35 + jaccard * 0.20) * 90.0 + bgHits * 2.5;
            scored.Add((node, inv, score));
        }

        var hits = new List<SpecializedStrategyHelper.SpecializedMatchHit>();
        foreach (var (node, inv, score) in scored.OrderByDescending(s => s.Score).Take(5))
        {
            var code = node.Codes[0].SubcategoryPrefix;
            var chain = BuildNodeAncestorsChain(node, extSnap);
            hits.Add(new SpecializedStrategyHelper.SpecializedMatchHit(
                code,
                inv.RootCleanName,
                chain,
                new List<string> { inv.RootCleanName },
                new List<string> { $"命中损伤外部原因索引[{inv.CleanPathText}] → {node.Codes[0].RawGroupCode}" },
                "ExternalCauseIndex",
                Math.Min(0.95m, Math.Max(0.72m, (decimal)(score / 100.0))),
                CandidateDecisionStatus.ExactPathMatch,
                IsSpecialized: true));
        }

        return hits;
    }

    private static List<PathNodeStep> BuildNodeAncestorsChain(IndexNodeRuntime leaf, IcdKnowledgeSnapshot extSnap)
    {
        var list = new List<PathNodeStep>();
        var cur = leaf;
        var guard = 0;
        while (cur is not null && guard++ < 10)
        {
            list.Add(new PathNodeStep(
                cur.SourceId, cur.ParentSourceId, cur.Level,
                cur.CleanNameZh, cur.OriginalNameEn, cur.RawCode, cur.NodeType,
                new[] { cur.CleanNameZh }, cur.OriginalNameZh));
            if (cur.ParentSourceId == 0) break;
            extSnap.NodesBySourceId.TryGetValue(cur.ParentSourceId, out cur);
        }
        list.Reverse();
        return list;
    }
}
