using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Application.Services;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Matching;

/// <summary>
/// V2.1 第 9.4 节：5 级硬性分桶 + 桶内可解释特征元组排序（废除黑盒加权总分）。
/// </summary>
public sealed class CandidateRanker : ICandidateRanker
{
    public IReadOnlyList<SubcategoryCandidateGroup> Rank(IReadOnlyList<SubcategoryCandidateGroup> groups, bool includeRejected)
    {
        var filtered = includeRejected
            ? groups
            : groups.Where(g => g.DecisionStatus != CandidateDecisionStatus.RejectedByRule);

        var withBuckets = filtered.Select(g => g with { BucketRank = ComputeBucketRank(g) });

        return withBuckets
            .OrderBy(g => g.BucketRank)
            // 规则分档优先。同档完整第一卷语义证据优先于局部索引及临床版相似度。
            .ThenByDescending(g => g.ValidatedPaths.Any(v => v.SemanticStatus == PathSemanticStatus.Valid &&
                v.Path.PathChannel == VolumeOneInfectionReview.Channel))
            // 同档保留明确的完整关系，避免多个局部默认分支仅凭路径数占先。
            .ThenByDescending(g => g.ValidatedPaths.Any(v => v.Path.HasFullRelationEvidence &&
                v.SemanticStatus == PathSemanticStatus.Valid && v.OverriddenBySubcategory == null))
            // 同档有同类明确细分码时，未细分的占位码不能凭路径数抢占首位。
            .ThenBy(g => !g.IsDaggerStar && g.SubcategoryCode.EndsWith(".-", StringComparison.Ordinal) &&
                groups.Any(other => !other.IsDaggerStar && other.SubcategoryCode.Length == g.SubcategoryCode.Length &&
                    other.ValidatedPaths.Any(p => p.SemanticStatus == PathSemanticStatus.Valid &&
                        p.Path.Nodes.LastOrDefault()?.CleanNameZh.Any(char.IsNumber) == true) &&
                    other.SubcategoryCode.StartsWith(g.SubcategoryCode[..^1], StringComparison.Ordinal) &&
                    char.IsDigit(other.SubcategoryCode[^1]) && ComputeBucketRank(other) == g.BucketRank))
            .ThenByDescending(g => g.IsSpecializedOverGeneric)
            .ThenByDescending(g => g.ClinicalV2Candidates.Count > 0 ? g.ClinicalDrillDownConfidence : 0m)
            .ThenByDescending(g => g.MatchedCoreElementsCount)
            .ThenBy(g => g.PrimaryComponentRole == DiagnosisComponentRole.PrimaryDisease ? 0 : 1)
            .ThenByDescending(g => g.SupportingPathCount)
            .ThenByDescending(g => g.PathMatchConfidence)
            .ThenBy(g => g.SubcategoryCode, StringComparer.Ordinal)
            .ToList();
    }

    private static int ComputeBucketRank(SubcategoryCandidateGroup g) => g.DecisionStatus switch
    {
        CandidateDecisionStatus.ExactPathMatch or CandidateDecisionStatus.MultiPathSameCode => 1,
        CandidateDecisionStatus.RulePending => 2,
        CandidateDecisionStatus.ConditionalCandidate
            or CandidateDecisionStatus.UnmappedModifierPending
            or CandidateDecisionStatus.MultipleCodeCandidates => 3,
        CandidateDecisionStatus.PartialPathMatch => 4,
        CandidateDecisionStatus.SemanticConflict => 5,
        CandidateDecisionStatus.RejectedByRule => 9,
        _ => 4
    };
}
