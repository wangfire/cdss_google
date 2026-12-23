using System.Text.Json;
using ICD.Engine.Domain.Entities;

namespace ICD.Engine.Infrastructure.Parsing;

public sealed record QualityScanSummary(
    int EmptyLeafCount,
    int SuspectCrossTaxonCount,
    int LevelJumpCount,
    int CycleCount,
    int OrphanCount,
    int RedirectUnresolvedCount,
    int RedirectAmbiguousCount,
    int SemanticTagConflictCount,
    IReadOnlyList<IndexDataQualityIssue> Issues);

/// <summary>
/// 8 项离线质量门禁检查器（严格对应 V2.1 第 4.3 节）。
/// </summary>
public static class KnowledgeQualityChecker
{
    public static QualityScanSummary RunAllChecks(
        long datasetVersionId,
        IReadOnlyList<IcdIndexNode> nodes,
        TreeIntegrityReport treeReport,
        IReadOnlyList<IcdIndexRedirectEdge> redirectEdges,
        IReadOnlyList<IcdIndexNodeSemanticTag> semanticTags)
    {
        var issues = new List<IndexDataQualityIssue>(4096);
        var byId = nodes.ToDictionary(n => n.SourceId);
        var tagsBySource = semanticTags
            .GroupBy(t => t.SourceId)
            .ToDictionary(g => g.Key, g => g.ToList());

        // 1 & 2. 环路与孤儿节点（严重结构错误）
        foreach (var cycId in treeReport.CycleSourceIds)
        {
            issues.Add(new IndexDataQualityIssue
            {
                DatasetVersionId = datasetVersionId,
                SourceId = cycId,
                ParentSourceId = byId.TryGetValue(cycId, out var n) ? n.ParentSourceId : null,
                IssueType = "TreeCycleDetected",
                Severity = "Critical",
                Description = $"节点 {cycId} 回溯父链时检测到循环引用。",
                ResolutionStatus = "Open"
            });
        }

        foreach (var (sid, pid) in treeReport.OrphanNodes)
        {
            issues.Add(new IndexDataQualityIssue
            {
                DatasetVersionId = datasetVersionId,
                SourceId = sid,
                ParentSourceId = pid,
                IssueType = "OrphanNode",
                Severity = "Critical",
                Description = $"节点 {sid} 的父节点 SourceId={pid} 在本版本中不存在。",
                ResolutionStatus = "Open"
            });
        }

        // 3. 空编码叶节点巡检
        var emptyLeafCount = 0;
        foreach (var n in nodes)
        {
            if (n.IsLeaf && string.IsNullOrWhiteSpace(n.RawCode) && n.RedirectType == Domain.Enums.RedirectType.None)
            {
                emptyLeafCount++;
                issues.Add(new IndexDataQualityIssue
                {
                    DatasetVersionId = datasetVersionId,
                    SourceId = n.SourceId,
                    ParentSourceId = n.ParentSourceId,
                    IssueType = "EmptyLeaf",
                    Severity = "Info",
                    Description = $"叶节点 {n.SourceId}({n.CleanNameZh}) 无编码且非转引节点，运行时禁止继承父编码。",
                    ResolutionStatus = "Open"
                });
            }
        }

        // 4. 父子中英文跨属冲突巡检
        // 覆盖：大肠杆菌致病类型分型词（肠病原性/enteropathogenic、肠毒性/enterotoxigenic 等）
        // 被错挂在非大肠杆菌的病原体节点下。
        // 真实案例：
        //   42744 肠病毒 (A08.3, Virus)  -> 42745 肠病原性 (A04.0)   ← 病毒类父节点
        //   10713 产气荚膜梭状芽胞杆菌 (A04.8) -> 10714 肠病原的 (A04.0) ← 梭菌类父节点
        // 两条 A04.0 路径均无法证明「大肠杆菌 → 肠致病性」语义，应标记为 Suspect 待人工核验，
        // 运行时只作为待核验候选，不得提升为真实路径匹配。
        var suspectCrossTaxonCount = 0;
        foreach (var n in nodes)
        {
            if (n.ParentSourceId == 0 || !byId.TryGetValue(n.ParentSourceId, out var parent))
                continue;

            var childEn = (n.OriginalNameEn ?? string.Empty).ToLowerInvariant();
            var childZh = n.CleanNameZh;

            if (!IsEcoliSerotypeTerm(childZh, childEn))
                continue;

            var parentZh = parent.CleanNameZh;
            var parentEn = (parent.OriginalNameEn ?? string.Empty).ToLowerInvariant();

            // 父节点若是大肠杆菌（或含大肠杆菌的合并词），则父子语义自洽，不算异常
            if (parentZh.Contains("大肠杆菌", StringComparison.Ordinal) ||
                parentEn.Contains("escherichia", StringComparison.Ordinal) ||
                parentEn.Contains("e. coli", StringComparison.Ordinal) ||
                parentEn.Contains("e.coli", StringComparison.Ordinal))
            {
                continue;
            }

            // 父节点带 TaxonClass=Virus → 跨属冲突（病毒不可能是肠致病性大肠杆菌的父节点）
            var parentHasVirus = tagsBySource.TryGetValue(parent.SourceId, out var pTags)
                && pTags.Any(t => t.TagCategory == "TaxonClass" && t.TagValue == "Virus");

            // 父节点是其它明确病原体（细菌/病毒/寄生虫）→ 同级病原体错挂
            var parentIsOtherPathogen = parentHasVirus ||
                parentZh.Contains("病毒", StringComparison.Ordinal) ||
                parentZh.Contains("梭状芽胞杆菌", StringComparison.Ordinal) ||
                parentZh.Contains("梭菌", StringComparison.Ordinal) ||
                parentEn.Contains("virus", StringComparison.Ordinal) ||
                parentEn.Contains("clostridium", StringComparison.Ordinal);

            if (!parentIsOtherPathogen)
                continue;

            suspectCrossTaxonCount++;
            n.DataQualityStatus = "Suspect";
            issues.Add(new IndexDataQualityIssue
            {
                DatasetVersionId = datasetVersionId,
                SourceId = n.SourceId,
                ParentSourceId = parent.SourceId,
                IssueType = "SuspectCrossTaxonParentChild",
                Severity = "Warning",
                Description = $"父节点 {parent.SourceId}({parent.CleanNameZh} | {parent.OriginalNameEn}) 非大肠杆菌，但子节点 {n.SourceId}({n.CleanNameZh} | {n.OriginalNameEn}, code={n.RawCode}) 为大肠杆菌致病类型分型词，疑属错挂，标记为 Suspect 待人工核验。",
                EvidenceJson = JsonSerializer.Serialize(new { parent.SourceId, ParentName = parent.CleanNameZh, ChildId = n.SourceId, ChildName = n.CleanNameZh, n.RawCode }),
                ResolutionStatus = "Open"
            });
        }

        // 5. 层级跳跃检测
        foreach (var (sid, expected, actual) in treeReport.LevelJumpNodes)
        {
            issues.Add(new IndexDataQualityIssue
            {
                DatasetVersionId = datasetVersionId,
                SourceId = sid,
                ParentSourceId = byId.TryGetValue(sid, out var n) ? n.ParentSourceId : null,
                IssueType = "LevelJump",
                Severity = "Warning",
                Description = $"节点 {sid} 层级跳跃：预期 Level={expected}，实际 Level={actual}。",
                ResolutionStatus = "Open"
            });
        }

        // 7. 转引边断裂与歧义巡检
        var unresolvedCnt = 0;
        var ambiguousCnt = 0;
        foreach (var edge in redirectEdges)
        {
            if (edge.ResolutionStatus == "Unresolved")
            {
                unresolvedCnt++;
                issues.Add(new IndexDataQualityIssue
                {
                    DatasetVersionId = datasetVersionId,
                    SourceId = edge.SourceId,
                    IssueType = "RedirectUnresolved",
                    Severity = "Warning",
                    Description = $"节点 {edge.SourceId} 的转引目标 \"{edge.RawTargetText}\" 无法自动锚定到唯一内部节点或外部专业表，需人工审核绑定。",
                    EvidenceJson = edge.TargetPathTokensJson,
                    ResolutionStatus = "Open"
                });
            }
            else if (edge.ResolutionStatus == "Ambiguous")
            {
                ambiguousCnt++;
                issues.Add(new IndexDataQualityIssue
                {
                    DatasetVersionId = datasetVersionId,
                    SourceId = edge.SourceId,
                    IssueType = "RedirectAmbiguous",
                    Severity = "Info",
                    Description = $"节点 {edge.SourceId} 的转引目标 \"{edge.RawTargetText}\" 命中多个候选节点。",
                    EvidenceJson = edge.CandidateTargetIdsJson,
                    ResolutionStatus = "Open"
                });
            }
        }

        // 8. 节点语义标签互斥冲突巡检
        var tagConflictCount = 0;
        foreach (var kv in tagsBySource)
        {
            var exposureValues = kv.Value.Where(t => t.TagCategory == "ExposureMode").Select(t => t.TagValue).ToHashSet();
            if (exposureValues.Contains("OverdoseOrWrong") && exposureValues.Contains("ProperUseOnly"))
            {
                tagConflictCount++;
                issues.Add(new IndexDataQualityIssue
                {
                    DatasetVersionId = datasetVersionId,
                    SourceId = kv.Key,
                    IssueType = "SemanticTagConflict",
                    Severity = "Warning",
                    Description = $"节点 {kv.Key} 同时命中互斥标签 OverdoseOrWrong 与 ProperUseOnly，需人工裁决。",
                    ResolutionStatus = "Open"
                });
            }
        }

        return new QualityScanSummary(
            emptyLeafCount,
            suspectCrossTaxonCount,
            treeReport.LevelJumpCount,
            treeReport.CycleCount,
            treeReport.OrphanCount,
            unresolvedCnt,
            ambiguousCnt,
            tagConflictCount,
            issues);
    }

    /// <summary>
    /// 判定是否为「大肠杆菌致病类型分型词」（EPEC/ETEC/EHEC/EIEC 等）。
    /// 这些词在官方分类中均属大肠杆菌（Escherichia coli）分支，
    /// 若其父节点不是大肠杆菌，即属索引树错挂。
    /// </summary>
    private static bool IsEcoliSerotypeTerm(string zh, string enLower)
        => zh.Contains("肠病原", StringComparison.Ordinal) ||
           zh.Contains("肠致病", StringComparison.Ordinal) ||
           zh.Contains("肠毒性", StringComparison.Ordinal) ||
           zh.Contains("肠出血", StringComparison.Ordinal) ||
           zh.Contains("肠侵袭", StringComparison.Ordinal) ||
           zh.Contains("肠集合", StringComparison.Ordinal) ||
           zh.Contains("肠粘附", StringComparison.Ordinal) ||
           enLower.Contains("enteropathogenic") ||
           enLower.Contains("enterotoxigenic") ||
           enLower.Contains("enterohemorrhagic") ||
           enLower.Contains("enteroinvasive") ||
           enLower.Contains("enteroaggregative") ||
           enLower.Contains("enteroadhesive");
}
