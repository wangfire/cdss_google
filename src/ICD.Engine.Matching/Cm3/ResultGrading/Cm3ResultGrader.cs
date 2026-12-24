using ICD.Engine.Application.Cm3.Options;
using ICD.Engine.Domain.Cm3.Models;
using ICD.Engine.Matching.Cm3.OmitCode;
using ICD.Engine.Matching.Cm3.TreeTraversal;

namespace ICD.Engine.Matching.Cm3.ResultGrading;

/// <summary>
/// CM3 四级结果定级器与候选融合器（V1.0 §6.6 & §7.1）：
/// - 严格判定顺序：事实状态闸门 → OmitCode 省略判定 → SearchCompleted 截断保护 → 完整编码归组与四级定级；
/// - 同一编码表达式的多条合法路径折叠为一个候选，保留全部支持路径；
/// - 绝不把截断单结果定为 ExactMatch，绝不把截断零结果定为 Unmatched；
/// - IndexMatchConfidence 与 ExtractionConfidence 彻底分离，不直接覆盖确定性定级。
/// </summary>
public static class Cm3ResultGrader
{
    public static Cm3MatchResult Grade(
        Cm3OperationFact fact,
        Cm3KnowledgeSnapshot snapshot,
        Cm3TraversalOutput traversal,
        Cm3OmitCodeDecision omitDecision,
        Cm3Options options,
        bool aiDegraded,
        Cm3DegradeReason? degradeReason,
        string? routineStepGuardReason = null)
    {
        ArgumentNullException.ThrowIfNull(fact);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(traversal);
        ArgumentNullException.ThrowIfNull(omitDecision);
        ArgumentNullException.ThrowIfNull(options);

        var reviewReasons = new List<string>(omitDecision.ReviewReasons);
        var searchCompleted = traversal.SearchCompleted;
        var incompleteReason = traversal.SearchIncompleteReason;

        if (aiDegraded)
            reviewReasons.Add($"AiDegraded:{degradeReason?.ToString() ?? "Unknown"}");

        foreach (var flag in fact.ReviewFlags)
            reviewReasons.Add($"FactReviewFlag:{flag}");

        foreach (var unres in traversal.UnresolvedReferrals)
            reviewReasons.Add($"Referral{unres.ParseStatus}:节点{unres.FromNodeId}(行{unres.FromExcelRow})指引「{unres.RawDirectiveText}」未唯一解析");

        // 1. 事实非本次已实施状态闸门（取消/拟行/既往/已替代不进入已实施出码清单）
        if (fact.ExecutionStatus is Cm3ExecutionStatus.NotPerformed or Cm3ExecutionStatus.Planned
            or Cm3ExecutionStatus.Historical or Cm3ExecutionStatus.Superseded)
        {
            reviewReasons.Add($"NonPerformedFact:实施状态为 {fact.ExecutionStatus}，排除出已实施编码清单");
            return new Cm3MatchResult(
                FactId: fact.FactId,
                KnowledgeVersionId: snapshot.Version.VersionId,
                KnowledgeSha256: snapshot.Version.Sha256,
                SearchCompleted: true,
                Status: Cm3MatchStatus.ReviewRequired,
                Candidates: Array.Empty<Cm3CodeCandidate>(),
                PartialPaths: Array.Empty<Cm3PathEvidence>(),
                UnresolvedReferrals: Array.Empty<Cm3ReferralEdge>(),
                ReviewReasons: reviewReasons.Distinct(StringComparer.Ordinal).ToArray(),
                IndexMatchConfidence: 0.0,
                VisitedNodeCount: 0,
                ExpandedBranchCount: 0,
                MaxReferralDepthReached: 0,
                SearchIncompleteReason: null,
                AiDegraded: aiDegraded,
                DegradeReason: degradeReason);
        }

        // 1b. 主手术常规组成步骤 / 同场常规非编码步骤护栏（不单独编码，避免将关腹/皮内缝合、标本送检、同器官血管结扎与创面缝合误推独立手术码）
        if (fact.Independence == Cm3Independence.ComponentStep || !string.IsNullOrWhiteSpace(routineStepGuardReason))
        {
            reviewReasons.Add(!string.IsNullOrWhiteSpace(routineStepGuardReason)
                ? routineStepGuardReason
                : "ComponentStep:属于主手术常规组成步骤，不单独编码");
            return new Cm3MatchResult(
                FactId: fact.FactId,
                KnowledgeVersionId: snapshot.Version.VersionId,
                KnowledgeSha256: snapshot.Version.Sha256,
                SearchCompleted: true,
                Status: Cm3MatchStatus.ReviewRequired,
                Candidates: Array.Empty<Cm3CodeCandidate>(),
                PartialPaths: Array.Empty<Cm3PathEvidence>(),
                UnresolvedReferrals: Array.Empty<Cm3ReferralEdge>(),
                ReviewReasons: reviewReasons.Distinct(StringComparer.Ordinal).ToArray(),
                IndexMatchConfidence: 0.0,
                VisitedNodeCount: 0,
                ExpandedBranchCount: 0,
                MaxReferralDepthReached: 0,
                SearchIncompleteReason: null,
                AiDegraded: aiDegraded,
                DegradeReason: degradeReason);
        }

        // 2. 区分完整条件成立的带码路径 vs 缺条件的部分带码路径
        var satisfiedCodedHits = traversal.CodedHits
            .Where(h => h.PathEvidence.MissingConditions.Count == 0)
            .ToList();

        var incompleteCodedPaths = traversal.CodedHits
            .Where(h => h.PathEvidence.MissingConditions.Count > 0)
            .Select(h => h.PathEvidence)
            .ToList();

        // 若某条具体路径完整满足且严格细化了祖先带码节点，或在单一事实内覆盖了其已验证证据集合的严格真超集，
        // 则粗略/漏消费限定的路径退为背景，不与完整解释全部原文限定的具体路径制造伪互斥多候选
        var refinedHits = SuppressDominatedCoarseHits(satisfiedCodedHits);

        // 3. 按原始编码表达式归组：同编码折叠为一个候选，保留全部去重后的合法路径
        var groupedCandidates = GroupByCodeExpression(refinedHits, options.MaxPathsPerCode);

        // 检查候选上限截断保护
        if (groupedCandidates.Count > options.MaxCandidates)
        {
            searchCompleted = false;
            incompleteReason ??= $"完整候选编码数（{groupedCandidates.Count}）超过上限 MaxCandidates={options.MaxCandidates}";
            groupedCandidates = groupedCandidates.Take(options.MaxCandidates).ToList();
        }

        // 合并部分路径（缺失条件的带码路径 + 遍历阶段收集的无码祖先路径）
        var partialPaths = incompleteCodedPaths
            .Concat(traversal.PartialPaths)
            .DistinctBy(p => string.Join(',', p.SourceNodeIds))
            .OrderByDescending(p => p.PathScore)
            .Take(options.MaxCandidates)
            .ToArray();

        var topConfidence = groupedCandidates.Count > 0
            ? groupedCandidates.Max(c => c.IndexMatchConfidence)
            : partialPaths.Length > 0
                ? Math.Round(partialPaths.Max(p => p.PathScore) * 0.6, 4)
                : 0.0;

        // 4. OmitCode 省略编码判定（先检查下级例外，已在 OmitCodeEvaluator 完成）
        if (omitDecision.ShouldOmit && groupedCandidates.Count == 0)
        {
            return new Cm3MatchResult(
                FactId: fact.FactId,
                KnowledgeVersionId: snapshot.Version.VersionId,
                KnowledgeSha256: snapshot.Version.Sha256,
                SearchCompleted: searchCompleted,
                Status: searchCompleted ? Cm3MatchStatus.OmittedByIndexRule : Cm3MatchStatus.SearchIncomplete,
                Candidates: Array.Empty<Cm3CodeCandidate>(),
                PartialPaths: omitDecision.OmittedPaths,
                UnresolvedReferrals: traversal.UnresolvedReferrals,
                ReviewReasons: reviewReasons.Distinct(StringComparer.Ordinal).ToArray(),
                IndexMatchConfidence: topConfidence,
                VisitedNodeCount: traversal.VisitedNodeCount,
                ExpandedBranchCount: traversal.ExpandedBranchCount,
                MaxReferralDepthReached: traversal.MaxReferralDepthReached,
                SearchIncompleteReason: incompleteReason,
                AiDegraded: aiDegraded,
                DegradeReason: degradeReason);
        }

        // 5. SearchCompleted 硬性保护（V1.0 §6.6：截断时严禁 ExactMatch 与 Unmatched）
        if (!searchCompleted)
        {
            reviewReasons.Add($"SearchIncomplete:{incompleteReason}");
            return new Cm3MatchResult(
                FactId: fact.FactId,
                KnowledgeVersionId: snapshot.Version.VersionId,
                KnowledgeSha256: snapshot.Version.Sha256,
                SearchCompleted: false,
                Status: Cm3MatchStatus.SearchIncomplete,
                Candidates: groupedCandidates,
                PartialPaths: partialPaths,
                UnresolvedReferrals: traversal.UnresolvedReferrals,
                ReviewReasons: reviewReasons.Distinct(StringComparer.Ordinal).ToArray(),
                IndexMatchConfidence: topConfidence,
                VisitedNodeCount: traversal.VisitedNodeCount,
                ExpandedBranchCount: traversal.ExpandedBranchCount,
                MaxReferralDepthReached: traversal.MaxReferralDepthReached,
                SearchIncompleteReason: incompleteReason,
                AiDegraded: aiDegraded,
                DegradeReason: degradeReason);
        }

        // 6. 在 SearchCompleted == true 下执行四级定级与人工复核拦截
        var isAuxiliary = fact.Independence == Cm3Independence.AuxiliaryStep;
        if (isAuxiliary)
            reviewReasons.Add("AuxiliaryStep:属于伴随辅助/边界操作，需核实是否独立于主手术编码");

        var factNeedsReview = fact.ExecutionStatus == Cm3ExecutionStatus.Uncertain
                              || fact.Independence is Cm3Independence.Uncertain or Cm3Independence.AuxiliaryStep
                              || fact.ReviewFlags.Count > 0;

        Cm3MatchStatus status;
        if (groupedCandidates.Count == 1)
        {
            var sole = groupedCandidates[0];
            if (!sole.CodeApproved || sole.ReviewReasons.Count > 0 || factNeedsReview || traversal.UnresolvedReferrals.Count > 0)
            {
                reviewReasons.AddRange(sole.ReviewReasons);
                status = Cm3MatchStatus.ReviewRequired;
            }
            else
            {
                status = Cm3MatchStatus.ExactMatch;
            }
        }
        else if (groupedCandidates.Count >= 2)
        {
            status = Cm3MatchStatus.MultiCandidate;
            reviewReasons.Add($"MultiCandidate:存在 {groupedCandidates.Count} 个互斥完整编码结果，不自动指定唯一码");
        }
        else if (partialPaths.Length > 0 || traversal.UnresolvedReferrals.Count > 0)
        {
            status = Cm3MatchStatus.PartialMatch;
            reviewReasons.Add("PartialMatch:已定位可信部分路径或未解析转引，缺少确定最终编码的必要条件");
        }
        else
        {
            status = Cm3MatchStatus.Unmatched;
            reviewReasons.Add("Unmatched:检索完整结束，未在当前 CM3 索引快照中找到可靠路径");
        }

        return new Cm3MatchResult(
            FactId: fact.FactId,
            KnowledgeVersionId: snapshot.Version.VersionId,
            KnowledgeSha256: snapshot.Version.Sha256,
            SearchCompleted: true,
            Status: status,
            Candidates: groupedCandidates,
            PartialPaths: partialPaths,
            UnresolvedReferrals: traversal.UnresolvedReferrals,
            ReviewReasons: reviewReasons.Distinct(StringComparer.Ordinal).ToArray(),
            IndexMatchConfidence: topConfidence,
            VisitedNodeCount: traversal.VisitedNodeCount,
            ExpandedBranchCount: traversal.ExpandedBranchCount,
            MaxReferralDepthReached: traversal.MaxReferralDepthReached,
            SearchIncompleteReason: null,
            AiDegraded: aiDegraded,
            DegradeReason: degradeReason);
    }

    private static List<Cm3CodedPathHit> SuppressDominatedCoarseHits(List<Cm3CodedPathHit> satisfiedHits)
    {
        if (satisfiedHits.Count <= 1) return satisfiedHits;

        var evidenceSets = satisfiedHits
            .Select(h => new HashSet<string>(h.PathEvidence.SupportingEvidenceIds, StringComparer.Ordinal))
            .ToArray();

        var result = new List<Cm3CodedPathHit>(satisfiedHits.Count);
        for (var i = 0; i < satisfiedHits.Count; i++)
        {
            var candidate = satisfiedHits[i];
            var candEvidence = evidenceSets[i];
            var dominated = false;

            for (var j = 0; j < satisfiedHits.Count; j++)
            {
                if (i == j) continue;
                var other = satisfiedHits[j];
                var otherEvidence = evidenceSets[j];

                // 规则 1：同分支严格节点前缀支配（父码退为路径背景）
                if (other.PathEvidence.SourceNodeIds.Count > candidate.PathEvidence.SourceNodeIds.Count &&
                    IsPrefix(candidate.PathEvidence.SourceNodeIds, other.PathEvidence.SourceNodeIds))
                {
                    dominated = true;
                    break;
                }

                // 规则 1b：同祖先分支下，特指解剖部位后再加同语义修饰的更深路径（如 ...->腋的->根治 40.51）
                // 严格支配跳过部位直接落泛修饰的未特指码（如 ...->根治性 40.50）
                if (other.CodeAssessment.IsApprovedForExactMatch &&
                    IsSameParentSpecializedOverGenericModifier(candidate.PathEvidence, other.PathEvidence))
                {
                    dominated = true;
                    break;
                }

                // 规则 1c：完整覆盖联合多器官与伴随/侧别限定的专业路径（如 输卵管卵巢切除术->双侧 / 输卵管切除术->伴卵巢切除术 65.61）
                // 严格支配仅命中单个器官、漏消费伴随器官与侧别的 2 层泛根路径（如 切除术->输卵管 69.19）
                if (!string.Equals(other.CodeAssessment.CodeExpression, candidate.CodeAssessment.CodeExpression, StringComparison.Ordinal) &&
                    other.CodeAssessment.IsApprovedForExactMatch &&
                    IsCombinedOrganPathDominatingSingleOrganStub(candidate.PathEvidence, other.PathEvidence))
                {
                    dominated = true;
                    break;
                }

                // 规则 2：单一事实内已验证证据集合严格真超集支配（且支配方无缺失、码已核准、编码不同）
                // 注意：同码异路不抑制（保留全路径）；证据集相等或互不包含的互斥码绝不抑制（保留 MultiCandidate）
                if (!string.Equals(other.CodeAssessment.CodeExpression, candidate.CodeAssessment.CodeExpression, StringComparison.Ordinal) &&
                    other.CodeAssessment.IsApprovedForExactMatch &&
                    candEvidence.Count > 0 &&
                    otherEvidence.IsProperSupersetOf(candEvidence))
                {
                    dominated = true;
                    break;
                }
            }

            if (!dominated)
                result.Add(candidate);
        }
        return result;
    }

    private static bool IsPrefix(IReadOnlyList<int> prefix, IReadOnlyList<int> full)
    {
        for (var i = 0; i < prefix.Count; i++)
        {
            if (prefix[i] != full[i]) return false;
        }
        return true;
    }

    private static bool IsSameParentSpecializedOverGenericModifier(Cm3PathEvidence genericCand, Cm3PathEvidence specializedOther)
    {
        var gIds = genericCand.SourceNodeIds;
        var sIds = specializedOther.SourceNodeIds;
        if (gIds.Count < 2 || sIds.Count <= gIds.Count) return false;

        // 要求 genericCand 的父链（除终末节点外）是 specializedOther 的严格前缀
        var parentLen = gIds.Count - 1;
        for (var i = 0; i < parentLen; i++)
        {
            if (gIds[i] != sIds[i]) return false;
        }

        // 比较双方终末节点的纯修饰词干（如 “根治性” vs “根治”、“部分的” vs “部分”）
        var gLeaf = NormalizeModifierStem(genericCand.FullIndexPath[^1]);
        var sLeaf = NormalizeModifierStem(specializedOther.FullIndexPath[^1]);
        return gLeaf.Length >= 2 && string.Equals(gLeaf, sLeaf, StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsCombinedOrganPathDominatingSingleOrganStub(Cm3PathEvidence stubCand, Cm3PathEvidence combinedOther)
    {
        // 仅当 candidate 是 2 层无转引的泛动词+单器官粗路径（如 切除术->输卵管）
        if (stubCand.FullIndexPath.Count != 2 || stubCand.ReferralEdges.Count > 0) return false;
        var stubOrgan = NormalizeModifierStem(stubCand.FullIndexPath[1]);
        if (stubOrgan.Length < 2) return false;

        // 要求 other 路径完整包含该器官名，且在路径文本中严格多出了伴随/联合结构或侧别限定（如 伴XXX / 双侧 / 输卵管卵巢）
        var otherJoined = string.Join(" ", combinedOther.FullIndexPath);
        if (!otherJoined.Contains(stubOrgan, StringComparison.Ordinal)) return false;

        var stubJoined = string.Join(" ", stubCand.FullIndexPath);
        var otherHasCompanionOrBilateral =
            (otherJoined.Contains("伴", StringComparison.Ordinal) && !stubJoined.Contains("伴", StringComparison.Ordinal)) ||
            (otherJoined.Contains("双侧", StringComparison.Ordinal) && !stubJoined.Contains("双侧", StringComparison.Ordinal));
        var otherHasMoreDepthOrCombinedLead =
            combinedOther.FullIndexPath.Count > stubCand.FullIndexPath.Count ||
            (combinedOther.FullIndexPath[0].Contains(stubOrgan, StringComparison.Ordinal) &&
             combinedOther.FullIndexPath[0].Length > stubOrgan.Length + 3);

        return otherHasCompanionOrBilateral && otherHasMoreDepthOrCombinedLead;
    }

    private static string NormalizeModifierStem(string segment)
    {
        var s = segment.Trim();
        var parenIdx = s.IndexOfAny(['（', '(']);
        if (parenIdx > 0) s = s[..parenIdx].Trim();
        if (s.Length >= 3 && s.EndsWith('的')) s = s[..^1];
        if (s.Length >= 3 && s.EndsWith('性')) s = s[..^1];
        return s.Trim();
    }

    private static List<Cm3CodeCandidate> GroupByCodeExpression(List<Cm3CodedPathHit> hits, int maxPathsPerCode)
    {
        var groups = hits.GroupBy(h => h.CodeAssessment.CodeExpression, StringComparer.Ordinal);
        var list = new List<Cm3CodeCandidate>();

        foreach (var group in groups)
        {
            // 仅合并节点序列与转引边完全相同的重复路径，保留同码的全部合法异路
            var uniquePaths = group
                .GroupBy(h => BuildPathSignature(h.PathEvidence), StringComparer.Ordinal)
                .Select(g => g.OrderByDescending(x => x.PathEvidence.PathScore).First())
                .OrderByDescending(x => x.PathEvidence.PathScore)
                .ThenBy(x => x.PathEvidence.ExcelRows[^1])
                .Take(Math.Max(1, maxPathsPerCode))
                .ToArray();

            var best = uniquePaths[0];
            var allApproved = uniquePaths.Any(x => x.CodeAssessment.IsApprovedForExactMatch)
                              && uniquePaths.All(x => !x.CodeAssessment.ReviewReasons.Any(r =>
                                  r.StartsWith("CodeConflict:", StringComparison.Ordinal) ||
                                  r.StartsWith("AmbiguousPathCodes:", StringComparison.Ordinal)));

            var combinedReasons = uniquePaths
                .SelectMany(x => x.CodeAssessment.ReviewReasons)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            var combinedCodeAlso = uniquePaths
                .SelectMany(x => x.CodeAlsoNotes)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            var combinedEvidenceIds = uniquePaths
                .SelectMany(x => x.PathEvidence.SupportingEvidenceIds)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            var combinedSources = uniquePaths
                .SelectMany(x => x.PathEvidence.MatchSources)
                .Distinct()
                .ToArray();

            list.Add(new Cm3CodeCandidate(
                CodeExpression: group.Key,
                CodeExpressionType: best.CodeAssessment.ExpressionType,
                CodeApproved: allApproved,
                Paths: uniquePaths.Select(x => x.PathEvidence).ToArray(),
                FullIndexPath: best.PathEvidence.FullIndexPath,
                SourceNodeIds: best.PathEvidence.SourceNodeIds,
                SupportingEvidenceIds: combinedEvidenceIds,
                MatchSources: combinedSources,
                CodeAlsoNotes: combinedCodeAlso,
                ReviewReasons: combinedReasons,
                IndexMatchConfidence: best.PathEvidence.PathScore));
        }

        return list
            .OrderByDescending(c => c.IndexMatchConfidence)
            .ThenBy(c => c.CodeExpression, StringComparer.Ordinal)
            .ToList();
    }

    private static string BuildPathSignature(Cm3PathEvidence path)
    {
        var nodes = string.Join(',', path.SourceNodeIds);
        var refs = string.Join(';', path.ReferralEdges.Select(r => $"{r.FromNodeId}:{r.EdgeSeq}->{r.TargetNodeId}"));
        return $"{nodes}|{refs}";
    }
}
