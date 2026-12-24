using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.RegularExpressions;
using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Application.Cm3.Options;
using ICD.Engine.Domain.Cm3.Models;
using ICD.Engine.Matching.Cm3.CodeExpression;
using ICD.Engine.Matching.Cm3.OmitCode;
using ICD.Engine.Matching.Cm3.Recall;
using ICD.Engine.Matching.Cm3.ReferralGraph;

namespace ICD.Engine.Matching.Cm3.TreeTraversal;

/// <summary>单条带码节点命中记录（用于下游归组与定级）。</summary>
public sealed record Cm3CodedPathHit(
    int TerminalNodeId,
    Cm3NodeCodeAssessment CodeAssessment,
    Cm3PathEvidence PathEvidence,
    IReadOnlyList<string> CodeAlsoNotes);

/// <summary>树遍历与转引探索总产出。</summary>
public sealed record Cm3TraversalOutput(
    bool SearchCompleted,
    string? SearchIncompleteReason,
    int VisitedNodeCount,
    int ExpandedBranchCount,
    int MaxReferralDepthReached,
    IReadOnlyList<Cm3CodedPathHit> CodedHits,
    IReadOnlyList<Cm3PathEvidence> PartialPaths,
    IReadOnlyList<Cm3OmitCodeHit> OmitHits,
    IReadOnlyList<Cm3ReferralEdge> UnresolvedReferrals);

/// <summary>
/// 通用确定性 CM3 索引树与转引图遍历器（V1.0 §6.2–6.4 / §6.6）：
/// - 严格沿真实父子边与合法唯一转引边前进；
/// - 路径级 (FromNodeId, EdgeSeq) 防环，不误删共享合法分支；
/// - OmitCode 节点绝不剪枝，继续探索全部带码下级例外；
/// - 实时监控节点/分支/转引深度预算，触顶且有未查分支时强制 SearchCompleted=false。
/// </summary>
public sealed class Cm3IndexTreeTraverser
{
    private static readonly Regex ParenRegex = new(@"[（(][^（）()]*[）)]", RegexOptions.CultureInvariant);
    private static readonly Regex LeadingDashRegex = new(@"^[―–—−\-]+\s*", RegexOptions.CultureInvariant);
    private static readonly Regex TrailingCodeOrDirectiveRegex = new(
        @"(?:[-‐–—―－(（\s]*(?:另见|参见|见|省略编码|不予编码|另编码|另加编码).*|\s*[0-9]{2}\.[0-9]{1,2}.*)\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex TrailingEnglishDirectiveRegex = new(
        @"(?i)(?:[-‐–—―－(（:;,.\s]+(?:see\s+also|see|omit\s+code|code\s+also)\b.*)\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex TrailingResidualTagRegex = new(
        @"(?:\s+|[,，]\s*)(?:NEC|NOS)\s*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex EponymAsciiTokenRegex = new(
        @"[A-Za-z]{3,}(?:-[A-Za-z]{2,})*",
        RegexOptions.CultureInvariant);
    private static readonly Regex TotalExtentCueRegex = new(
        @"(?<![次不非])全切",
        RegexOptions.CultureInvariant);

    private static readonly string[] ActionNounSuffixes =
    [
        "活组织检查", "切除术", "切开术", "修补术", "造口术", "成形术", "固定术", "缝合术",
        "吻合术", "松解术", "移植术", "探查术", "引流术", "清除术", "摘除术", "剥离术",
        "切除", "切开", "修补", "造口", "成形", "固定", "缝合", "吻合", "松解", "移植", "探查", "引流", "手术", "术"
    ];

    private static readonly FrozenSet<string> StructuralBridgeSegments = new[]
    {
        "经", "经由", "通过", "伴", "伴随", "伴有", "用于", "为了", "采用", "使用", "用", "按", "在", "对", "与", "和",
        "by", "via", "with", "for", "through", "using", "of", "in", "to"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly FrozenSet<string> ResidualModifiers = new[]
    {
        "其他", "其它", "其他的", "未特指", "未指明", "NEC", "NOS", "特指的", "指定的",
        "other", "unspecified", "specified"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private static readonly (string[] GroupA, string[] GroupB)[] MutuallyExclusivePairs =
    [
        (["部分", "局部", "楔形", "节段", "次全", "大部", "partial", "subtotal", "local"], ["全部", "完全", "全切", "total", "complete"]),
        (["开放", "开放式", "开放性", "开腹", "开腹术", "剖腹", "剖腹术", "开胸", "切开", "切开术", "open", "laparotomy", "celiotomy"], ["闭合", "闭合性", "经皮", "腹腔镜", "腹腔镜的", "胸腔镜", "关节镜", "宫腔镜", "内镜", "closed", "laparoscopic", "endoscopic", "percutaneous"]),
        (["单侧", "左侧", "右侧", "左", "右", "unilateral", "left", "right"], ["双侧", "两侧", "bilateral"]),
        (["左", "左侧", "left"], ["右", "右侧", "right"]),
        (["伴", "伴有", "同时伴", "with"], ["不伴", "无", "without"])
    ];

    public Cm3TraversalOutput Traverse(
        Cm3OperationFact fact,
        IReadOnlyList<Cm3OperationEvidence> verifiedEvidences,
        Cm3KnowledgeSnapshot snapshot,
        Cm3ReferralGraph referralGraph,
        IReadOnlyList<Cm3RecallEntry> recallEntries,
        Cm3Options options,
        IReadOnlyList<Cm3OperationFact>? coPerformedSessionFacts = null,
        ICm3TerminologyAliasStore? aliasStore = null)
    {
        ArgumentNullException.ThrowIfNull(fact);
        ArgumentNullException.ThrowIfNull(snapshot);
        ArgumentNullException.ThrowIfNull(referralGraph);
        ArgumentNullException.ThrowIfNull(recallEntries);
        ArgumentNullException.ThrowIfNull(options);

        var maxNodes = Math.Max(1, options.MaxSearchNodes);
        var maxBranches = Math.Max(1, options.MaxBranchesPerFact);
        var maxReferralDepth = Math.Max(0, options.MaxReferralDepth);

        var factProfile = BuildFactAttributeProfile(fact, verifiedEvidences, coPerformedSessionFacts, aliasStore);
        var codedHits = new List<Cm3CodedPathHit>();
        var partialPaths = new List<Cm3PathEvidence>();
        var omitHits = new List<Cm3OmitCodeHit>();
        var unresolvedReferrals = new Dictionary<(int From, int Seq), Cm3ReferralEdge>();

        var visitedCount = 0;
        var expandedBranches = 0;
        var maxDepthReached = 0;
        var searchCompleted = true;
        string? incompleteReason = null;

        void MarkIncomplete(string reason)
        {
            if (searchCompleted)
            {
                searchCompleted = false;
                incompleteReason = reason;
            }
        }

        // 记录待探索分支队列：每个分支维护当前节点、已构建步骤、已走转引边与当前路径防环集合
        var queue = new Queue<TraversalState>();
        var seenStateKeys = new HashSet<string>(StringComparer.Ordinal);

        foreach (var entry in recallEntries)
        {
            if (expandedBranches >= maxBranches)
            {
                MarkIncomplete($"入口分支数达到上限 MaxBranchesPerFact={maxBranches}");
                break;
            }

            if (!snapshot.NodesById.ContainsKey(entry.NodeId)) continue;
            var ancestorPath = snapshot.GetAncestorPath(entry.NodeId);
            if (ancestorPath.IsEmpty) continue;

            var initialSteps = EvaluateAncestorChain(ancestorPath, entry, factProfile, snapshot);
            if (initialSteps is null) continue;
            var key = $"{entry.NodeId}|0|";
            if (!seenStateKeys.Add(key)) continue;

            expandedBranches++;
            queue.Enqueue(new TraversalState(
                CurrentNodeId: entry.NodeId,
                Steps: initialSteps.Value,
                ReferralEdges: ImmutableArray<Cm3ReferralEdge>.Empty,
                VisitedReferralEdgeKeys: ImmutableHashSet<(int, int)>.Empty,
                ReferralDepth: 0,
                PassedOmitNodeId: null));
        }

        while (queue.Count > 0)
        {
            if (visitedCount >= maxNodes)
            {
                MarkIncomplete($"访问节点数达到上限 MaxSearchNodes={maxNodes}，尚有 {queue.Count} 个分支未检索");
                break;
            }

            var state = queue.Dequeue();
            visitedCount++;

            var node = snapshot.NodesById[state.CurrentNodeId];
            var passedOmitId = state.PassedOmitNodeId ?? (referralGraph.IsOmitCode(node.NodeId) ? node.NodeId : null);

            // 1. 先检查当前节点的转引指引（See / SeeAlso）
            var edges = referralGraph.GetEdges(node.NodeId);
            var hasResolvedSee = false;

            foreach (var edge in edges)
            {
                if (edge.ParseStatus != Cm3DirectiveParseStatus.Resolved || !edge.TargetNodeId.HasValue)
                {
                    // 纯通用支持 CM3 “见/另见 <主导词>, 按部位” 泛转引：仅当事实有明确解剖部位时，跳转至目标主导词根节点继续沿树按部位匹配
                    var hasAnatomyEvidence = factProfile.Tokens.Any(t => t.Field is "target" or "anatomicalSite" or "subsite");
                    if (hasAnatomyEvidence &&
                        edge.ParseStatus == Cm3DirectiveParseStatus.Unresolved &&
                        referralGraph.TryGetBySiteTargetRoots(edge, out var bySiteRoots))
                    {
                        var edgeKeyBySite = (edge.FromNodeId, edge.EdgeSeq);
                        if (!state.VisitedReferralEdgeKeys.Contains(edgeKeyBySite))
                        {
                            var nextDepthBySite = state.ReferralDepth + 1;
                            if (nextDepthBySite > maxReferralDepth)
                            {
                                MarkIncomplete($"按部位转引深度达到上限 MaxReferralDepth={maxReferralDepth}（节点 {node.NodeId}）");
                                continue;
                            }

                            foreach (var bySiteRootId in bySiteRoots)
                            {
                                if (expandedBranches >= maxBranches)
                                {
                                    MarkIncomplete($"分支扩展数达到上限 MaxBranchesPerFact={maxBranches}");
                                    break;
                                }
                                if (!snapshot.NodesById.ContainsKey(bySiteRootId)) continue;
                                var rootAncestors = snapshot.GetAncestorPath(bySiteRootId);
                                if (rootAncestors.IsEmpty) continue;

                                var resolvedBySiteEdge = edge with
                                {
                                    ParseStatus = Cm3DirectiveParseStatus.Resolved,
                                    TargetNodeId = bySiteRootId,
                                    CandidateTargetNodeIds = bySiteRoots
                                };
                                var bySiteSteps = BuildTargetStepsAfterReferral(rootAncestors, resolvedBySiteEdge, factProfile, snapshot);
                                if (bySiteSteps is null) continue;

                                var combinedStepsBySite = state.Steps.AddRange(bySiteSteps.Value);
                                var combinedReferralsBySite = state.ReferralEdges.Add(resolvedBySiteEdge);
                                var nextVisitedBySite = state.VisitedReferralEdgeKeys.Add(edgeKeyBySite);
                                var stateKeyBySite = $"{bySiteRootId}|{nextDepthBySite}|{string.Join(',', combinedReferralsBySite.Select(r => $"{r.FromNodeId}:{r.EdgeSeq}:{r.TargetNodeId}"))}";

                                if (seenStateKeys.Add(stateKeyBySite))
                                {
                                    maxDepthReached = Math.Max(maxDepthReached, nextDepthBySite);
                                    expandedBranches++;
                                    queue.Enqueue(new TraversalState(
                                        CurrentNodeId: bySiteRootId,
                                        Steps: combinedStepsBySite,
                                        ReferralEdges: combinedReferralsBySite,
                                        VisitedReferralEdgeKeys: nextVisitedBySite,
                                        ReferralDepth: nextDepthBySite,
                                        PassedOmitNodeId: passedOmitId));
                                }
                            }
                        }
                        continue;
                    }

                    unresolvedReferrals.TryAdd((edge.FromNodeId, edge.EdgeSeq), edge);
                    continue;
                }

                if (edge.DirectiveType == Cm3DirectiveType.See)
                    hasResolvedSee = true;

                // 路径级防环：只检查当前路径上已走过的 (FromNodeId, EdgeSeq)
                var edgeKey = (edge.FromNodeId, edge.EdgeSeq);
                if (state.VisitedReferralEdgeKeys.Contains(edgeKey))
                    continue;

                var nextDepth = state.ReferralDepth + 1;
                if (nextDepth > maxReferralDepth)
                {
                    MarkIncomplete($"转引深度达到上限 MaxReferralDepth={maxReferralDepth}（节点 {node.NodeId}→{edge.TargetNodeId.Value}）");
                    continue;
                }

                if (expandedBranches >= maxBranches)
                {
                    MarkIncomplete($"分支扩展数达到上限 MaxBranchesPerFact={maxBranches}");
                    continue;
                }

                var targetId = edge.TargetNodeId.Value;
                if (!snapshot.NodesById.ContainsKey(targetId)) continue;

                var targetAncestors = snapshot.GetAncestorPath(targetId);
                if (targetAncestors.IsEmpty) continue;

                var targetSteps = BuildTargetStepsAfterReferral(targetAncestors, edge, factProfile, snapshot);
                if (targetSteps is null) continue;
                var combinedSteps = state.Steps.AddRange(targetSteps.Value);
                var combinedReferrals = state.ReferralEdges.Add(edge);
                var nextVisited = state.VisitedReferralEdgeKeys.Add(edgeKey);
                var stateKey = $"{targetId}|{nextDepth}|{string.Join(',', combinedReferrals.Select(r => $"{r.FromNodeId}:{r.EdgeSeq}"))}";

                if (seenStateKeys.Add(stateKey))
                {
                    maxDepthReached = Math.Max(maxDepthReached, nextDepth);
                    expandedBranches++;
                    queue.Enqueue(new TraversalState(
                        CurrentNodeId: targetId,
                        Steps: combinedSteps,
                        ReferralEdges: combinedReferrals,
                        VisitedReferralEdgeKeys: nextVisited,
                        ReferralDepth: nextDepth,
                        PassedOmitNodeId: passedOmitId));
                }
            }

            // 2. 评估当前节点的编码表达式（注：带码父节点与子节点均参与评估；纯 See 无码节点不产出编码）
            var codeAssessment = Cm3CodeExpressionEvaluator.Evaluate(node, snapshot, referralGraph);
            var pathEvidence = BuildPathEvidence(state.Steps, state.ReferralEdges, snapshot, factProfile);

            if (referralGraph.IsOmitCode(node.NodeId))
            {
                omitHits.Add(new Cm3OmitCodeHit(
                    OmitNodeId: node.NodeId,
                    ExcelRow: node.ExcelRow,
                    PathEvidence: pathEvidence,
                    HasSatisfiedCodedDescendant: false));
            }
            else if (codeAssessment.HasCodeExpression && (!hasResolvedSee || !string.IsNullOrWhiteSpace(node.CodeText)))
            {
                var codeAlso = CollectCodeAlsoNotes(state.Steps, referralGraph);
                codedHits.Add(new Cm3CodedPathHit(node.NodeId, codeAssessment, pathEvidence, codeAlso));
            }
            else if (state.Steps.Any(s => s.ConditionSatisfied && s.SourceKind != Cm3MatchSourceKind.StructuralContext))
            {
                partialPaths.Add(pathEvidence);
            }

            // 3. 沿真实父子边向下扩展子节点（注意：OmitCode 节点绝不剪枝，必须继续查下级例外！）
            var children = snapshot.GetChildren(node.NodeId);
            if (children.IsEmpty) continue;

            foreach (var childId in children)
            {
                var childNode = snapshot.NodesById[childId];
                var stepEval = EvaluateNodeStep(childNode, factProfile, allowStructuralBridge: true);

                // 若子节点与事实存在明确互斥冲突（如开放 vs 闭合、全切 vs 部分），直接跳过该错误分支
                if (stepEval.HasExplicitConflict) continue;

                // 若子节点不是结构桥接词、也没有任何证据命中，不盲目展开整棵子树
                if (!stepEval.ConditionSatisfied && !stepEval.IsStructuralBridge)
                {
                    // 例外：如果当前节点是 OmitCode，仍检测直接带码子节点是否匹配事实（上面已评）
                    continue;
                }

                if (expandedBranches >= maxBranches)
                {
                    MarkIncomplete($"子节点分支扩展数达到上限 MaxBranchesPerFact={maxBranches}");
                    break;
                }

                var nextStep = new Cm3PathStep(
                    NodeId: childNode.NodeId,
                    ExcelRow: childNode.ExcelRow,
                    PathSegment: childNode.PathSegment,
                    SourceKind: stepEval.SourceKind,
                    ConditionSatisfied: stepEval.ConditionSatisfied,
                    SupportingEvidenceIds: stepEval.EvidenceIds,
                    MissingCondition: stepEval.MissingCondition);

                var nextSteps = state.Steps.Add(nextStep);
                var refKey = string.Join(',', state.ReferralEdges.Select(r => $"{r.FromNodeId}:{r.EdgeSeq}"));
                var stateKey = $"{childId}|{state.ReferralDepth}|{refKey}";
                if (seenStateKeys.Add(stateKey))
                {
                    expandedBranches++;
                    queue.Enqueue(new TraversalState(
                        CurrentNodeId: childId,
                        Steps: nextSteps,
                        ReferralEdges: state.ReferralEdges,
                        VisitedReferralEdgeKeys: state.VisitedReferralEdgeKeys,
                        ReferralDepth: state.ReferralDepth,
                        PassedOmitNodeId: passedOmitId));
                }
            }
        }

        // 回填 OmitCode 命中是否存在带码后代例外
        var resolvedOmitHits = omitHits.Select(hit =>
        {
            var hasDescendant = codedHits.Any(c =>
                c.PathEvidence.SourceNodeIds.Contains(hit.OmitNodeId) &&
                c.TerminalNodeId != hit.OmitNodeId &&
                c.PathEvidence.MissingConditions.Count == 0);
            return hit with { HasSatisfiedCodedDescendant = hasDescendant };
        }).ToArray();

        return new Cm3TraversalOutput(
            SearchCompleted: searchCompleted,
            SearchIncompleteReason: incompleteReason,
            VisitedNodeCount: visitedCount,
            ExpandedBranchCount: expandedBranches,
            MaxReferralDepthReached: maxDepthReached,
            CodedHits: codedHits,
            PartialPaths: partialPaths,
            OmitHits: resolvedOmitHits,
            UnresolvedReferrals: unresolvedReferrals.Values.ToArray());
    }

    private static ImmutableArray<Cm3PathStep>? EvaluateAncestorChain(
        ImmutableArray<int> ancestorPath,
        Cm3RecallEntry entry,
        FactAttributeProfile profile,
        Cm3KnowledgeSnapshot snapshot)
    {
        var builder = ImmutableArray.CreateBuilder<Cm3PathStep>(ancestorPath.Length);
        foreach (var nodeId in ancestorPath)
        {
            var node = snapshot.NodesById[nodeId];
            if (nodeId == entry.NodeId)
            {
                // 入口节点也必须通过入路互斥检查（如腹腔镜不得进入“开腹术,探查术 54.11”或“探查术―另见 切开术”）
                if (HasMutuallyExclusiveConflict(CleanSegment(node.PathSegment), CleanEnglish(node.RawEnglish), profile, node))
                    return null;

                // 复合主导词带码节点防假阳性（如 “冲洗,阴道 96.44”、“缝合,凯利-斯托克尔 59.3”）：逗号后的特指限定段必须有事实证据覆盖
                var missingQualifier = CheckCompoundRootQualifiers(node, profile);

                // 受控 LLM 闭集对齐入口越界保护：拦截原文未提及的前置解剖限定字（如 环甲状腺切除术）与专名术式（如 Sistrunk 手术）
                if (missingQualifier is null && entry.SourceKind == Cm3MatchSourceKind.ClosedSetAlignment)
                    missingQualifier = CheckClosedSetEntryCompatibility(node, profile);

                builder.Add(new Cm3PathStep(
                    NodeId: node.NodeId,
                    ExcelRow: node.ExcelRow,
                    PathSegment: node.PathSegment,
                    SourceKind: entry.SourceKind,
                    ConditionSatisfied: missingQualifier is null,
                    SupportingEvidenceIds: entry.SupportingEvidenceIds,
                    MissingCondition: missingQualifier));
            }
            else
            {
                var eval = EvaluateNodeStep(node, profile, allowStructuralBridge: true);
                if (eval.HasExplicitConflict) return null;
                builder.Add(new Cm3PathStep(
                    NodeId: node.NodeId,
                    ExcelRow: node.ExcelRow,
                    PathSegment: node.PathSegment,
                    SourceKind: eval.SourceKind,
                    ConditionSatisfied: eval.ConditionSatisfied,
                    SupportingEvidenceIds: eval.EvidenceIds,
                    MissingCondition: eval.MissingCondition));
            }
        }
        return builder.ToImmutable();
    }

    private static string? CheckCompoundRootQualifiers(Cm3KnowledgeNode node, FactAttributeProfile profile)
    {
        if (string.IsNullOrWhiteSpace(node.CodeText)) return null;
        var cleanZh = CleanSegment(node.PathSegment);
        if (!cleanZh.Contains(',') && !cleanZh.Contains('，')) return null;

        var parts = cleanZh
            .Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .ToArray();
        if (parts.Length < 2) return null;

        // 对带直接编码的复合主导词（如 “冲洗,阴道”、“缝合,凯利-斯托克尔”、“开腹术,探查术”），
        // 要求逗号后的限定段在事实属性中有真实证据覆盖；若缺失则显式拦下不予落码。
        var missingParts = new List<string>();
        foreach (var part in parts.Skip(1))
        {
            if (ResidualModifiers.Contains(part)) continue;
            var covered = profile.Tokens.Any(t =>
                MatchesTerm(part, t.Text, isAnatomyField: t.Field is "target" or "anatomicalSite" or "subsite"));
            if (!covered)
                missingParts.Add(part);
        }

        return missingParts.Count > 0
            ? $"缺少复合主导词限定条件：{string.Join("、", missingParts)}"
            : null;
    }

    private static string? CheckClosedSetEntryCompatibility(Cm3KnowledgeNode node, FactAttributeProfile profile)
    {
        var cleanZh = CleanSegment(node.PathSegment);
        if (string.IsNullOrWhiteSpace(cleanZh)) return null;

        // 1. 专有名词术式防越界（如 Sistrunk 手术、Kelly-Stoeckel 手术、Whipple 手术）：
        // 若节点中文段包含英文专名（排除 NEC/NOS），事实文本中必须提及该专名
        foreach (Match m in EponymAsciiTokenRegex.Matches(cleanZh))
        {
            var eponym = m.Value;
            if (eponym.Equals("NEC", StringComparison.OrdinalIgnoreCase) ||
                eponym.Equals("NOS", StringComparison.OrdinalIgnoreCase))
                continue;
            var mentioned = profile.Tokens.Any(t => t.Text.Contains(eponym, StringComparison.OrdinalIgnoreCase));
            if (!mentioned)
                return $"闭集对齐专名术式未在原文提及：{eponym}（节点：{node.PathSegment}）";
        }

        // 1b. 闭集入口含括号/正文未提及的“根治 / radical”限定词保护（例如事实为保乳/局部切除，严禁闭集强落 #12001 乳腺部分切除术（根治））
        if ((node.PathSegment.Contains("根治", StringComparison.Ordinal) ||
             node.RawEnglish.Contains("radical", StringComparison.OrdinalIgnoreCase)) &&
            !profile.Tokens.Any(t =>
                t.Text.Contains("根治", StringComparison.Ordinal) ||
                t.Text.Contains("radical", StringComparison.OrdinalIgnoreCase)))
        {
            return $"闭集对齐入口含原文未提及的根治限定词（节点：{node.PathSegment}）";
        }

        // 2. 前置解剖/方式限定字防越界（如事实器官为“甲状腺”，闭集节点却是“环甲状腺切除术”或“偏侧甲状腺切除术”）：
        // 剥离节点末尾动作名词得到节点解剖前缀，若它包含事实解剖词但前置多出了原文未提及的陌生限定字，则拦截落码
        var nodePrefix = StripActionNounSuffix(cleanZh);
        if (nodePrefix.Length >= 3)
        {
            var anatomyTokens = profile.Tokens
                .Where(t => t.Field is "target" or "anatomicalSite" or "subsite" && t.Text.Length >= 2)
                .Select(t => t.Text.TrimStart('左', '右', '双', '单', '两', '患', '对', '同'))
                .Where(t => t.Length >= 2)
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            foreach (var anat in anatomyTokens)
            {
                if (nodePrefix.Length > anat.Length &&
                    nodePrefix.EndsWith(anat, StringComparison.Ordinal))
                {
                    var extraPrefix = nodePrefix[..^anat.Length].Trim();
                    if (!string.IsNullOrEmpty(extraPrefix) &&
                        !profile.Tokens.Any(t => t.Text.Contains(extraPrefix, StringComparison.OrdinalIgnoreCase)))
                    {
                        return $"闭集对齐入口含原文未提及的前置限定词：{extraPrefix}（节点：{node.PathSegment}）";
                    }
                }
            }
        }

        return null;
    }

    private static string StripActionNounSuffix(string text)
    {
        foreach (var suffix in ActionNounSuffixes)
        {
            if (text.EndsWith(suffix, StringComparison.Ordinal) && text.Length > suffix.Length)
                return text[..^suffix.Length].Trim();
        }
        return text;
    }

    private static ImmutableArray<Cm3PathStep>? BuildTargetStepsAfterReferral(
        ImmutableArray<int> targetAncestors,
        Cm3ReferralEdge edge,
        FactAttributeProfile profile,
        Cm3KnowledgeSnapshot snapshot)
    {
        var builder = ImmutableArray.CreateBuilder<Cm3PathStep>(targetAncestors.Length);
        for (var i = 0; i < targetAncestors.Length; i++)
        {
            var node = snapshot.NodesById[targetAncestors[i]];
            var isTargetLeaf = i == targetAncestors.Length - 1;
            var eval = EvaluateNodeStep(node, profile, allowStructuralBridge: true);

            // 若转引目标或祖先与当前事实存在明确入路/范围互斥冲突（如腹腔镜转引至“切开术”），直接拦截该冲突转引分支
            if (eval.HasExplicitConflict)
                return null;

            // 转引目标节点本身由合法唯一转引边证明可达；但若目标父链有额外条件，仍诚实记录其证据或缺失
            var sourceKind = eval.ConditionSatisfied
                ? eval.SourceKind
                : isTargetLeaf ? Cm3MatchSourceKind.ReferralTraversal : Cm3MatchSourceKind.StructuralContext;

            builder.Add(new Cm3PathStep(
                NodeId: node.NodeId,
                ExcelRow: node.ExcelRow,
                PathSegment: node.PathSegment,
                SourceKind: sourceKind,
                ConditionSatisfied: eval.ConditionSatisfied || isTargetLeaf,
                SupportingEvidenceIds: eval.EvidenceIds,
                MissingCondition: (eval.ConditionSatisfied || isTargetLeaf) ? null : eval.MissingCondition));
        }
        return builder.ToImmutable();
    }

    private static NodeStepEvaluation EvaluateNodeStep(
        Cm3KnowledgeNode node,
        FactAttributeProfile profile,
        bool allowStructuralBridge)
    {
        var cleanZh = CleanSegment(node.PathSegment);
        var cleanEn = CleanEnglish(node.RawEnglish);

        if (allowStructuralBridge && (StructuralBridgeSegments.Contains(cleanZh) || StructuralBridgeSegments.Contains(cleanEn)))
        {
            return new NodeStepEvaluation(
                ConditionSatisfied: false,
                IsStructuralBridge: true,
                HasExplicitConflict: false,
                SourceKind: Cm3MatchSourceKind.StructuralContext,
                EvidenceIds: Array.Empty<string>(),
                MissingCondition: null);
        }

        // 1. 先检查是否存在明确互斥冲突（例如节点写"闭合"而事实明确为"开放"，或节点含“另见 切开术/剖腹”而事实为“腹腔镜”）
        if (HasMutuallyExclusiveConflict(cleanZh, cleanEn, profile, node))
        {
            return new NodeStepEvaluation(
                ConditionSatisfied: false,
                IsStructuralBridge: false,
                HasExplicitConflict: true,
                SourceKind: Cm3MatchSourceKind.StructuralContext,
                EvidenceIds: Array.Empty<string>(),
                MissingCondition: $"条件冲突：{node.PathSegment}");
        }

        // 2. 同场伴随手术归并节点匹配（例如 “伴阑尾切除术” / “伴胆囊切除术” / “伴有...”）：仅使用同一场次已实施事实，严禁跨场
        if (TryMatchCoPerformedCompanionNode(cleanZh, profile, out var coEvIds))
        {
            return new NodeStepEvaluation(
                ConditionSatisfied: true,
                IsStructuralBridge: false,
                HasExplicitConflict: false,
                SourceKind: Cm3MatchSourceKind.DirectEvidence,
                EvidenceIds: coEvIds,
                MissingCondition: null);
        }

        // 3. 检查中文核心词（“或”/“/”为 OR；中文逗号分隔的不同限定段如“骨,开放性”“钳,颅骨”必须全满足 AND，同词干如“脑,脑的”自动去重）
        // 或英文主词是否被已验证的事实属性证据覆盖
        var zhMatch = EvaluateChineseSegmentMatch(cleanZh, cleanEn, profile);

        var matchedEvidences = new List<string>(zhMatch.EvidenceIds);
        var bestSource = zhMatch.BestSource;

        // 仅当中文节点不是多段复合限定（如 “钳,颅骨” / “骨,开放性”）时，才允许英文单段同义词回退，防止用英文逗号 OR 绕过中文复合 AND 条件
        if (matchedEvidences.Count == 0 && !zhMatch.IsMultiPartCompound && !string.IsNullOrWhiteSpace(cleanEn))
        {
            var enParts = SplitAlternatives(cleanEn);
            var isDeviceNode = IsDeviceOrMaterialNode(cleanZh, cleanEn);
            foreach (var token in profile.Tokens)
            {
                if (string.Equals(token.Field, "deviceOrMaterial", StringComparison.OrdinalIgnoreCase) && !isDeviceNode)
                {
                    if (!enParts.Any(p => MatchesEnglishTerm(p, token.Text))) continue;
                }
                if (!string.IsNullOrEmpty(token.Text) && enParts.Any(p => MatchesEnglishTerm(p, token.Text)))
                {
                    matchedEvidences.AddRange(token.EvidenceIds);
                    if (token.IsAlias) bestSource = Cm3MatchSourceKind.ApprovedAlias;
                }
            }
        }

        if (matchedEvidences.Count > 0)
        {
            return new NodeStepEvaluation(
                ConditionSatisfied: true,
                IsStructuralBridge: false,
                HasExplicitConflict: false,
                SourceKind: bestSource,
                EvidenceIds: matchedEvidences.Distinct(StringComparer.Ordinal).ToArray(),
                MissingCondition: null);
        }

        // 3. 残余/默认修饰节点（如 NEC / 其他的 / 未特指）不得伪装成直接命中，标为缺失前提待核
        var missingText = ResidualModifiers.Contains(cleanZh)
            ? $"残余类别适用性待核：{node.PathSegment}"
            : $"缺少节点条件证据：{node.PathSegment}";

        return new NodeStepEvaluation(
            ConditionSatisfied: false,
            IsStructuralBridge: false,
            HasExplicitConflict: false,
            SourceKind: Cm3MatchSourceKind.StructuralContext,
            EvidenceIds: Array.Empty<string>(),
            MissingCondition: missingText);
    }

    private static bool TryMatchCoPerformedCompanionNode(
        string cleanZh,
        FactAttributeProfile profile,
        out IReadOnlyList<string> supportingEvidenceIds)
    {
        supportingEvidenceIds = Array.Empty<string>();
        if (cleanZh.Length < 3) return false;

        string? companionReq = null;
        if (cleanZh.StartsWith("同时伴", StringComparison.Ordinal)) companionReq = cleanZh[3..].Trim();
        else if (cleanZh.StartsWith("伴有", StringComparison.Ordinal)) companionReq = cleanZh[2..].Trim();
        else if (cleanZh.StartsWith("伴", StringComparison.Ordinal)) companionReq = cleanZh[1..].Trim();

        if (string.IsNullOrWhiteSpace(companionReq) || companionReq.Length < 2) return false;
        var reqStem = TrimZhFunctionalSuffix(companionReq);

        // 1. 检查同一场次其他已实施伴随手术（如 阑尾粘连松解 + 伴阑尾切除术 -> 47.01）
        foreach (var coFact in profile.CoPerformedSessionFacts)
        {
            if (FactSatisfiesCompanionRequirement(coFact, reqStem, out supportingEvidenceIds))
                return true;
        }

        // 2. 检查当前事实自身是否为联合多器官术式（如 “双输卵管、卵巢切除术” 进入卵巢切除术后自动满足 “伴输卵管切除术” -> 65.61）
        if (profile.CurrentFact is not null &&
            FactSatisfiesCompanionRequirement(profile.CurrentFact, reqStem, out supportingEvidenceIds))
        {
            return true;
        }

        return false;
    }

    private static bool FactSatisfiesCompanionRequirement(
        Cm3OperationFact candidateFact,
        string reqStem,
        out IReadOnlyList<string> supportingEvidenceIds)
    {
        supportingEvidenceIds = Array.Empty<string>();
        var coAction = TrimZhFunctionalSuffix(candidateFact.Action.Raw ?? string.Empty);
        var coTarget = TrimZhFunctionalSuffix(candidateFact.Target?.Raw ?? candidateFact.AnatomicalSite ?? string.Empty);
        var coTitle = TrimZhFunctionalSuffix(candidateFact.SourceTitleText ?? string.Empty);
        var combined = (!string.IsNullOrEmpty(coTarget) && !string.IsNullOrEmpty(coAction))
            ? coTarget + coAction
            : string.Empty;

        var matched =
            (!string.IsNullOrEmpty(coTitle) && (coTitle.Contains(reqStem, StringComparison.OrdinalIgnoreCase) || reqStem.Contains(coTitle, StringComparison.OrdinalIgnoreCase))) ||
            (!string.IsNullOrEmpty(combined) && (combined.Contains(reqStem, StringComparison.OrdinalIgnoreCase) || reqStem.Contains(combined, StringComparison.OrdinalIgnoreCase))) ||
            (!string.IsNullOrEmpty(coTarget) && !string.IsNullOrEmpty(coAction) &&
             reqStem.Contains(coTarget, StringComparison.OrdinalIgnoreCase) &&
             reqStem.Contains(coAction, StringComparison.OrdinalIgnoreCase));

        // 联合器官拆分匹配（如 coTarget="双输卵管、卵巢" + coAction="切除"，分别满足 reqStem="输卵管切除" 与 "卵巢切除"）
        if (!matched && !string.IsNullOrEmpty(coTarget) && !string.IsNullOrEmpty(coAction) &&
            (coTarget.Contains('、') || coTarget.Contains('，') || coTarget.Contains(',') || coTarget.Contains('和') || coTarget.Contains('及')))
        {
            var subTargets = coTarget
                .Split(['、', '，', ',', '和', '及'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Select(s => s.TrimStart('双', '左', '右', '单', '侧'))
                .Where(s => s.Length >= 2);
            matched = subTargets.Any(st =>
                reqStem.Contains(st, StringComparison.OrdinalIgnoreCase) &&
                reqStem.Contains(coAction, StringComparison.OrdinalIgnoreCase));
        }

        if (matched)
        {
            supportingEvidenceIds = candidateFact.EvidenceIds.Count > 0
                ? candidateFact.EvidenceIds
                : [$"co:{candidateFact.FactId}"];
            return true;
        }
        return false;
    }

    private static bool HasMutuallyExclusiveConflict(
        string cleanZh,
        string cleanEn,
        FactAttributeProfile profile,
        Cm3KnowledgeNode? rawNode = null)
    {
        // 同时考察节点原文中的开腹/切开指令（如 “探查术―另见 切开术”、“盆腔（经剖腹手术）”、“by laparotomy”）
        var extraApproachCues = string.Empty;
        if (rawNode is not null)
        {
            if (rawNode.RawChinese.Contains("另见 切开术", StringComparison.Ordinal) ||
                rawNode.RawChinese.Contains("另见切开术", StringComparison.Ordinal) ||
                rawNode.RawChinese.Contains("剖腹", StringComparison.Ordinal) ||
                rawNode.RawChinese.Contains("开腹", StringComparison.Ordinal))
                extraApproachCues += " 开腹 切开术";
            if (rawNode.RawEnglish.Contains("laparotomy", StringComparison.OrdinalIgnoreCase) ||
                rawNode.RawEnglish.Contains("celiotomy", StringComparison.OrdinalIgnoreCase))
                extraApproachCues += " laparotomy";
        }

        var nodeText = $"{cleanZh} {cleanEn}{extraApproachCues}";
        foreach (var (groupA, groupB) in MutuallyExclusivePairs)
        {
            var nodeHasA = groupA.Any(w => ContainsWholeOrZh(nodeText, w));
            var nodeHasB = groupB.Any(w => ContainsWholeOrZh(nodeText, w));
            if (nodeHasA == nodeHasB) continue; // 两者都有或都没有，无法判互斥

            var factHasA = profile.Tokens.Any(t => groupA.Any(w => ContainsWholeOrZh(t.Text, w)));
            var factHasB = profile.Tokens.Any(t => groupB.Any(w => ContainsWholeOrZh(t.Text, w)));

            if (nodeHasA && factHasB && !factHasA) return true;
            if (nodeHasB && factHasA && !factHasB) return true;
        }
        return false;
    }

    private static bool MatchesTerm(string nodePart, string factToken, bool isAnatomyField = false)
    {
        if (string.IsNullOrWhiteSpace(nodePart) || string.IsNullOrWhiteSpace(factToken)) return false;
        var a = TrimZhFunctionalSuffix(nodePart.Trim());
        var b = TrimZhFunctionalSuffix(factToken.Trim());
        if (a.Length == 0 || b.Length == 0) return false;
        if (string.Equals(a, b, StringComparison.OrdinalIgnoreCase)) return true;

        // 单向蕴含：仅允许事实词 b 包含完整的节点要求词 a（a.Length >= 2，如事实"腹腔镜下"满足节点"腹腔镜"）。
        // 严禁反向 a.Contains(b)，防止泛动词"切除"误命中带陌生对象的复合子节点（如"伴增殖腺切除"/"骨软骨炎切除"）。
        if (a.Length >= 2 && b.Contains(a, StringComparison.OrdinalIgnoreCase)) return true;

        // 单字解剖器官（如 "肝"、"胃"、"肠"、"手"、"肺"、"肾"、"脾"、"脑"、"骨"）
        if (a.Length == 1)
        {
            if (b.Length == 1 && string.Equals(a, b, StringComparison.Ordinal)) return true;

            // 仅限解剖定位字段（target/anatomicalSite/subsite）：支持中文“器官+亚部位”或“方位+器官+亚部位”下位包含（如“肝脏右叶”→“肝”、“右肺上叶”→“肺”、“左肾下极”→“肾”），
            // 但严禁将独立的包膜/腔隙/血管/神经/管腔结构（如“脑膜”、“心包”、“腹膜”、“肾动脉”、“脑室”）误判为单字实质脏器！
            if (isAnatomyField && b.Length >= 2 && IsSingleCharAnatomyRoot(a[0]))
            {
                var stripped = b.TrimStart('左', '右', '双', '单', '上', '下', '前', '后', '内', '外');
                if (stripped.Length >= 1 && stripped[0] == a[0] &&
                    !(stripped.Length >= 2 && IsDistinctNonParenchymaSuffix(stripped[1])))
                    return true;
            }
        }

        return false;
    }

    private static bool IsSingleCharAnatomyRoot(char ch) =>
        ch is '肝' or '胆' or '胰' or '脾' or '胃' or '肠' or '肺' or '心' or '肾' or '脑' or '骨' or '皮' or '眼' or '耳' or '鼻' or '喉' or '舌' or '唇' or '手' or '足' or '腕' or '踝' or '膝' or '髋' or '肩' or '肘' or '颈' or '胸' or '腹' or '盆' or '椎' or '肋';

    private static bool IsDistinctNonParenchymaSuffix(char nextChar) =>
        nextChar is '膜' or '包' or '腔' or '室' or '动' or '静' or '血' or '神' or '淋' or '管' or '道' or '囊' or '周' or '瓣';

    private static (List<string> EvidenceIds, Cm3MatchSourceKind BestSource, bool IsMultiPartCompound) EvaluateChineseSegmentMatch(
        string cleanZh,
        string cleanEn,
        FactAttributeProfile profile)
    {
        if (string.IsNullOrWhiteSpace(cleanZh))
            return (new List<string>(), Cm3MatchSourceKind.DirectEvidence, false);

        var isDeviceNode = IsDeviceOrMaterialNode(cleanZh, cleanEn);

        // 先按中文逗号拆分为复合限定子句（如 "骨,开放性"、"钳,颅骨"），去除词干完全重复的同义写法（如 "脑,脑的" -> ["脑"]）
        var rawCommaParts = cleanZh
            .Split([',', '，'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(p => !string.IsNullOrWhiteSpace(p) && !ResidualModifiers.Contains(p) && !StructuralBridgeSegments.Contains(p))
            .ToArray();

        if (rawCommaParts.Length == 0)
            return (new List<string>(), Cm3MatchSourceKind.DirectEvidence, false);

        var distinctRequiredGroups = new List<string>();
        var seenStems = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in rawCommaParts)
        {
            var stem = TrimZhFunctionalSuffix(part);
            if (stem.Length == 2 && stem.EndsWith('的')) stem = stem[..1];
            if (seenStems.Add(stem))
                distinctRequiredGroups.Add(part);
        }

        var isMultiPartCompound = distinctRequiredGroups.Count >= 2;
        var collectedEvidences = new List<string>();
        var bestSource = Cm3MatchSourceKind.DirectEvidence;

        // 每个去重后的逗号限定段必须全部被事实证据覆盖（AND）；段内的 “或” / “/” / “、” 保持 OR 语义
        foreach (var group in distinctRequiredGroups)
        {
            var orBranches = group
                .Split(["或", "/", "、"], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .ToArray();

            var groupMatched = false;
            foreach (var token in profile.Tokens)
            {
                if (string.Equals(token.Field, "deviceOrMaterial", StringComparison.OrdinalIgnoreCase) && !isDeviceNode)
                {
                    if (!orBranches.Any(p => string.Equals(p, token.Text, StringComparison.OrdinalIgnoreCase)))
                        continue;
                }

                var isAnatomyField = token.Field is "target" or "anatomicalSite" or "subsite";
                if (orBranches.Any(p => MatchesTerm(p, token.Text, isAnatomyField)))
                {
                    groupMatched = true;
                    collectedEvidences.AddRange(token.EvidenceIds);
                    if (token.IsAlias) bestSource = Cm3MatchSourceKind.ApprovedAlias;
                }
            }

            if (!groupMatched)
                return (new List<string>(), Cm3MatchSourceKind.DirectEvidence, isMultiPartCompound);
        }

        return (collectedEvidences, bestSource, isMultiPartCompound);
    }

    private static bool IsDeviceOrMaterialNode(string cleanZh, string cleanEn)
    {
        string[] zhCues = ["金属板", "接骨板", "补片", "移植", "植入", "假体", "支架", "导管", "引流管", "螺钉", "钢丝", "网片", "瓣膜", "起搏器", "球囊", "电极", "装置", "器械", "管", "钉", "钳", "夹", "针", "框架", "塞", "泵"];
        string[] enCues = ["plate", "graft", "implant", "prosthesis", "stent", "catheter", "tube", "mesh", "screw", "wire", "valve", "pacemaker", "balloon", "electrode", "device", "tongs", "frame", "pump", "shunt", "patch"];
        return zhCues.Any(c => cleanZh.Contains(c, StringComparison.Ordinal)) ||
               enCues.Any(c => cleanEn.Contains(c, StringComparison.OrdinalIgnoreCase));
    }

    private static bool MatchesEnglishTerm(string nodeEnPart, string factToken)
    {
        if (string.IsNullOrWhiteSpace(nodeEnPart) || string.IsNullOrWhiteSpace(factToken)) return false;
        var a = nodeEnPart.Trim();
        var b = factToken.Trim();
        if (a.Length < 3 || b.Length < 3) return false;
        return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
    }

    private static bool ContainsWholeOrZh(string text, string keyword)
    {
        if (string.IsNullOrEmpty(text) || string.IsNullOrEmpty(keyword)) return false;
        if (string.Equals(keyword, "全切", StringComparison.Ordinal))
            return TotalExtentCueRegex.IsMatch(text);
        if (keyword.All(c => c < 128))
            return Regex.IsMatch(text, $@"\b{Regex.Escape(keyword)}\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return text.Contains(keyword, StringComparison.OrdinalIgnoreCase);
    }

    private static string TrimZhFunctionalSuffix(string text)
    {
        var t = text.Trim();
        // 通用中文实质脏器名归一化（“肝脏→肝”、“肾脏→肾”等），对接 CM3 索引表标准单字脏器节点
        if (t.Length == 2 && t[1] == '脏' && t[0] is '肝' or '心' or '肾' or '脾' or '肺')
            return t[..1];
        if (t.Length >= 3 && t.EndsWith("下", StringComparison.Ordinal)) t = t[..^1];
        if (t.Length >= 3 && t.EndsWith("的", StringComparison.Ordinal)) t = t[..^1];
        if (t.Length >= 3 && t.EndsWith("式", StringComparison.Ordinal)) t = t[..^1];
        if (t.Length >= 3 && t.EndsWith("性", StringComparison.Ordinal)) t = t[..^1];
        if (t.Length >= 3 && t.EndsWith("术", StringComparison.Ordinal)) t = t[..^1];
        return t;
    }

    private static string CleanSegment(string segment)
    {
        if (string.IsNullOrWhiteSpace(segment)) return string.Empty;
        var s = LeadingDashRegex.Replace(segment.Trim(), string.Empty);
        s = TrailingCodeOrDirectiveRegex.Replace(s, string.Empty);
        s = ParenRegex.Replace(s, string.Empty);
        s = s.Trim(' ', ',', '，', '、', ';', '；', '-', '―', '–');
        // 剥离尾部独立 NEC/NOS，但若整个节点本身仅为 "NEC"/"NOS" 则保留以触发残余修饰核验
        var stripped = StripTrailingResidualTagIfNonEmpty(s);
        return stripped.Trim(' ', ',', '，', '、', ';', '；', '-', '―', '–');
    }

    private static string CleanEnglish(string rawEnglish)
    {
        if (string.IsNullOrWhiteSpace(rawEnglish)) return string.Empty;
        var s = LeadingDashRegex.Replace(rawEnglish.Trim(), string.Empty);
        s = TrailingEnglishDirectiveRegex.Replace(s, string.Empty);
        s = TrailingCodeOrDirectiveRegex.Replace(s, string.Empty);
        s = ParenRegex.Replace(s, string.Empty);
        s = s.Trim(' ', ',', ';', '-');
        var stripped = StripTrailingResidualTagIfNonEmpty(s);
        return stripped.Trim(' ', ',', ';', '-');
    }

    private static string StripTrailingResidualTagIfNonEmpty(string text)
    {
        var cur = text;
        var prev = string.Empty;
        while (!string.Equals(cur, prev, StringComparison.Ordinal))
        {
            prev = cur;
            var next = TrailingResidualTagRegex.Replace(cur, string.Empty).Trim();
            if (string.IsNullOrEmpty(next)) break;
            cur = next;
        }
        return cur;
    }

    private static string[] SplitAlternatives(string cleaned)
    {
        if (string.IsNullOrWhiteSpace(cleaned)) return Array.Empty<string>();
        return cleaned
            .Split([",", "，", "、", "或", "/", " or "], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToArray();
    }

    private static Cm3PathEvidence BuildPathEvidence(
        ImmutableArray<Cm3PathStep> steps,
        ImmutableArray<Cm3ReferralEdge> referrals,
        Cm3KnowledgeSnapshot snapshot,
        FactAttributeProfile profile)
    {
        var sourceNodeIds = steps.Select(s => s.NodeId).ToArray();
        var excelRows = steps.Select(s => s.ExcelRow).ToArray();
        var fullIndexPath = steps.Select(s => s.PathSegment).ToArray();
        var supportingIds = steps.SelectMany(s => s.SupportingEvidenceIds).Distinct(StringComparer.Ordinal).ToArray();
        var sources = steps.Select(s => s.SourceKind).Distinct().ToArray();
        var missing = steps.Where(s => !string.IsNullOrWhiteSpace(s.MissingCondition))
            .Select(s => s.MissingCondition!)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        var terminalNode = snapshot.NodesById[steps[^1].NodeId];
        var qualityFlags = steps
            .SelectMany(s => snapshot.NodesById[s.NodeId].QualityFlags)
            .Distinct(StringComparer.Ordinal)
            .OrderBy(x => x, StringComparer.Ordinal)
            .ToArray();

        // 计算路径分（仅用于展示排序与置信度估算，绝不越权删减合理候选）
        var substantiveSteps = steps.Where(s => s.SourceKind != Cm3MatchSourceKind.StructuralContext || !string.IsNullOrWhiteSpace(s.MissingCondition)).ToArray();
        var satisfiedCount = substantiveSteps.Count(s => s.ConditionSatisfied);
        var directCount = steps.Count(s => s.SourceKind == Cm3MatchSourceKind.DirectEvidence && s.ConditionSatisfied);
        var coverage = substantiveSteps.Length == 0 ? 0.0 : (double)satisfiedCount / substantiveSteps.Length;
        var depthBonus = Math.Min(0.25, steps.Length * 0.05);
        var directBonus = Math.Min(0.20, directCount * 0.05);
        var missingPenalty = missing.Length * 0.25;
        var score = Math.Clamp(0.55 * coverage + depthBonus + directBonus - missingPenalty, 0.0, 1.0);
        if (terminalNode.CodeExpression.IsApproved && missing.Length == 0 && profile.Tokens.Count > 0)
            score = Math.Clamp(score + 0.05, 0.0, 1.0);

        return new Cm3PathEvidence(
            SourceNodeIds: sourceNodeIds,
            ExcelRows: excelRows,
            FullIndexPath: fullIndexPath,
            Steps: steps,
            ReferralEdges: referrals,
            SupportingEvidenceIds: supportingIds,
            MatchSources: sources,
            PathScore: Math.Round(score, 4),
            MissingConditions: missing,
            QualityFlags: qualityFlags);
    }

    private static IReadOnlyList<string> CollectCodeAlsoNotes(ImmutableArray<Cm3PathStep> steps, Cm3ReferralGraph graph)
    {
        var notes = new List<string>();
        foreach (var step in steps)
        {
            var n = graph.GetCodeAlsoNotes(step.NodeId);
            if (!n.IsEmpty) notes.AddRange(n);
        }
        return notes.Distinct(StringComparer.Ordinal).ToArray();
    }

    private static FactAttributeProfile BuildFactAttributeProfile(
        Cm3OperationFact fact,
        IReadOnlyList<Cm3OperationEvidence> verifiedEvidences,
        IReadOnlyList<Cm3OperationFact>? coPerformedSessionFacts = null,
        ICm3TerminologyAliasStore? aliasStore = null)
    {
        var evByField = verifiedEvidences
            .Where(e => e.FactId == fact.FactId &&
                        e.VerificationStatus is Cm3EvidenceVerification.Verified or Cm3EvidenceVerification.SpanAmbiguous)
            .GroupBy(e => e.Field, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(
                g => g.Key,
                g => (IReadOnlyList<string>)g.Select(x => x.EvidenceId).Distinct(StringComparer.Ordinal).ToArray(),
                StringComparer.OrdinalIgnoreCase);

        var fallbackEv = verifiedEvidences
            .Where(e => e.FactId == fact.FactId &&
                        e.VerificationStatus is Cm3EvidenceVerification.Verified or Cm3EvidenceVerification.SpanAmbiguous)
            .Select(e => e.EvidenceId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        IReadOnlyList<string> Ev(string field) =>
            evByField.TryGetValue(field, out var ids) && ids.Count > 0 ? ids : fallbackEv;

        var tokens = new List<FactToken>();
        void AddToken(string? text, string field, bool isAlias = false)
        {
            if (string.IsNullOrWhiteSpace(text)) return;
            var t = text.Trim();
            tokens.Add(new FactToken(t, field, Ev(field), isAlias));
        }

        AddToken(fact.Action.Raw, "action");
        AddToken(fact.Action.Normalized, "action");
        AddToken(fact.Target?.Raw, "target");
        AddToken(fact.Target?.Normalized, "target");
        AddToken(fact.AnatomicalSite, "anatomicalSite");
        AddToken(fact.Subsite, "subsite");
        AddToken(fact.AnatomicalLayer, "anatomicalLayer");
        AddToken(fact.Approach, "approach");
        AddToken(fact.Extent, "extent");
        AddToken(fact.SourceTitleText, "title");

        foreach (var dev in fact.DeviceOrMaterial)
            AddToken(dev, "deviceOrMaterial");

        // 侧别标准化词项（仅当侧别有明确值时加入）
        switch (fact.Laterality)
        {
            case Cm3Laterality.Left:
                AddToken("左", "laterality"); AddToken("左侧", "laterality"); AddToken("单侧", "laterality"); AddToken("left", "laterality"); AddToken("unilateral", "laterality");
                break;
            case Cm3Laterality.Right:
                AddToken("右", "laterality"); AddToken("右侧", "laterality"); AddToken("单侧", "laterality"); AddToken("right", "laterality"); AddToken("unilateral", "laterality");
                break;
            case Cm3Laterality.Bilateral:
                AddToken("双侧", "laterality"); AddToken("两侧", "laterality"); AddToken("bilateral", "laterality");
                break;
        }

        // 常见规范范围/入路中英双向桥接（通用医学术语双语桥接，非单病例硬编码）
        void AddExtentAliases(string extentCue, string field)
        {
            if (string.IsNullOrWhiteSpace(extentCue)) return;
            var ext = extentCue.Trim();
            if (ext.Equals("Partial", StringComparison.OrdinalIgnoreCase) || ext.Contains("部分", StringComparison.Ordinal))
            { AddToken("部分", field, isAlias: true); AddToken("partial", field, isAlias: true); }
            if (ext.Equals("Subtotal", StringComparison.OrdinalIgnoreCase) || ext.Contains("次全", StringComparison.Ordinal))
            { AddToken("次全", field, isAlias: true); AddToken("大部", field, isAlias: true); AddToken("subtotal", field, isAlias: true); }
            if (ext.Contains("大部", StringComparison.Ordinal))
            { AddToken("大部", field, isAlias: true); AddToken("subtotal", field, isAlias: true); AddToken("partial", field, isAlias: true); }
            if (ext.Equals("Total", StringComparison.OrdinalIgnoreCase) ||
                ext.Equals("Complete", StringComparison.OrdinalIgnoreCase) ||
                ext.Contains("全部", StringComparison.Ordinal) ||
                ext.Contains("完全", StringComparison.Ordinal) ||
                TotalExtentCueRegex.IsMatch(ext))
            { AddToken("全部", field, isAlias: true); AddToken("完全", field, isAlias: true); AddToken("total", field, isAlias: true); AddToken("complete", field, isAlias: true); }
            if (ext.Equals("Local", StringComparison.OrdinalIgnoreCase) || ext.Contains("局部", StringComparison.Ordinal))
            { AddToken("局部", field, isAlias: true); AddToken("local", field, isAlias: true); }
            if (ext.Contains("楔形", StringComparison.Ordinal))
                AddToken("wedge", field, isAlias: true);
            if (ext.Contains("根治", StringComparison.Ordinal) ||
                ext.Contains("次广泛", StringComparison.Ordinal) ||
                ext.Contains("广泛", StringComparison.Ordinal))
            {
                AddToken("根治", field, isAlias: true);
                AddToken("根治性", field, isAlias: true);
                AddToken("radical", field, isAlias: true);
            }
        }

        if (!string.IsNullOrWhiteSpace(fact.Extent))
        {
            AddExtentAliases(fact.Extent, "extent");
        }
        if (!string.IsNullOrWhiteSpace(fact.SourceTitleText))
        {
            // 已通过原文反查的手术标题若包含范围词（如 "次全"、"大部"、"部分"），同步桥接通用范围同义词
            AddExtentAliases(fact.SourceTitleText, "title");
        }
        if (string.IsNullOrWhiteSpace(fact.Extent) && !string.IsNullOrWhiteSpace(fact.Action.Normalized))
        {
            // 若模型把范围前缀（如 Partial/Subtotal）写入 actionNormalized 而漏填 extent，仅当已验证原文 quote 中字面存在对应范围词时补全，绝不放行幻觉
            var actNorm = fact.Action.Normalized.Trim();
            var verifiedQuotes = verifiedEvidences
                .Where(e => e.FactId == fact.FactId &&
                            e.VerificationStatus is Cm3EvidenceVerification.Verified or Cm3EvidenceVerification.SpanAmbiguous)
                .Select(e => e.Quote)
                .ToArray();

            if (actNorm.Contains("Partial", StringComparison.OrdinalIgnoreCase) &&
                verifiedQuotes.Any(q => q.Contains("部分", StringComparison.Ordinal)))
                AddExtentAliases("部分", "action");
            else if (actNorm.Contains("Subtotal", StringComparison.OrdinalIgnoreCase) &&
                     verifiedQuotes.Any(q => q.Contains("次全", StringComparison.Ordinal)))
                AddExtentAliases("次全", "action");
        }

        if (!string.IsNullOrWhiteSpace(fact.Approach))
        {
            var app = fact.Approach.Trim();
            if (app.Equals("Laparoscopic", StringComparison.OrdinalIgnoreCase))
                AddToken("腹腔镜", "approach", isAlias: true);
            else if (app.Equals("Open", StringComparison.OrdinalIgnoreCase))
                AddToken("开放", "approach", isAlias: true);
            else if (app.Equals("Percutaneous", StringComparison.OrdinalIgnoreCase))
                AddToken("经皮", "approach", isAlias: true);
            else if (app.Equals("Endoscopic", StringComparison.OrdinalIgnoreCase))
                AddToken("内镜", "approach", isAlias: true);

            // 通用中文开放/经腹式入路（开腹/腹式/经腹/开胸/开颅/切开）桥接至 CM3 索引标准入路词“开放”/“腹的”
            if ((app.Contains("开腹", StringComparison.Ordinal) ||
                 app.Contains("腹式", StringComparison.Ordinal) ||
                 app.Contains("经腹", StringComparison.Ordinal) ||
                 app.Contains("开胸", StringComparison.Ordinal) ||
                 app.Contains("开颅", StringComparison.Ordinal) ||
                 app.Contains("切开", StringComparison.Ordinal)) &&
                !app.Contains("腹腔镜", StringComparison.Ordinal) &&
                !app.Contains("胸腔镜", StringComparison.Ordinal) &&
                !app.Contains("闭合", StringComparison.Ordinal))
            {
                AddToken("开放", "approach", isAlias: true);
            }
            if ((app.Contains("腹式", StringComparison.Ordinal) ||
                 app.Contains("经腹", StringComparison.Ordinal)) &&
                !app.Contains("腹腔镜", StringComparison.Ordinal))
            {
                AddToken("腹的", "approach", isAlias: true);
                AddToken("abdominal", "approach", isAlias: true);
            }
        }
        else if (!string.IsNullOrWhiteSpace(fact.SourceTitleText) &&
                 (fact.SourceTitleText.Contains("腹式", StringComparison.Ordinal) ||
                  fact.SourceTitleText.Contains("经腹", StringComparison.Ordinal)) &&
                 !fact.SourceTitleText.Contains("腹腔镜", StringComparison.Ordinal))
        {
            AddToken("腹的", "title", isAlias: true);
            AddToken("abdominal", "title", isAlias: true);
            AddToken("开放", "title", isAlias: true);
        }

        // 通用解剖同域词桥接（如 “腹腔” ↔ CM3 索引标准解剖修饰词 “腹膜的/腹膜”）
        var anatomyCombined = $"{fact.Target?.Raw} {fact.AnatomicalSite} {fact.Subsite} {fact.SourceTitleText}";
        if (anatomyCombined.Contains("腹腔", StringComparison.Ordinal))
        {
            AddToken("腹膜", "anatomicalSite", isAlias: true);
            AddToken("腹膜的", "anatomicalSite", isAlias: true);
        }

        // 数据驱动版本化只读词证库（V1.0 §6.1）：解剖上位词证与器械同义词证（仅标注 ApprovedAlias，绝不直接出码）
        if (aliasStore is { IsActive: true })
        {
            foreach (var entry in aliasStore.Entries)
            {
                if (string.Equals(entry.RuleKind, "AnatomyParentAlias", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(entry.Alias) &&
                        anatomyCombined.Contains(entry.Alias, StringComparison.Ordinal))
                    {
                        AddToken(entry.Canonical, "anatomicalSite", isAlias: true);
                        if (!string.IsNullOrWhiteSpace(entry.English))
                            AddToken(entry.English, "anatomicalSite", isAlias: true);
                    }
                }
                else if (string.Equals(entry.RuleKind, "DeviceAlias", StringComparison.OrdinalIgnoreCase))
                {
                    if (!string.IsNullOrWhiteSpace(entry.Alias) &&
                        fact.DeviceOrMaterial.Any(d => d.Contains(entry.Alias, StringComparison.Ordinal)))
                    {
                        AddToken(entry.Canonical, "deviceOrMaterial", isAlias: true);
                        if (!string.IsNullOrWhiteSpace(entry.English))
                            AddToken(entry.English, "deviceOrMaterial", isAlias: true);
                    }
                }
            }
        }

        return new FactAttributeProfile(
            tokens,
            coPerformedSessionFacts ?? Array.Empty<Cm3OperationFact>(),
            fact);
    }

    private sealed record FactToken(string Text, string Field, IReadOnlyList<string> EvidenceIds, bool IsAlias);
    private sealed record FactAttributeProfile(
        List<FactToken> Tokens,
        IReadOnlyList<Cm3OperationFact> CoPerformedSessionFacts,
        Cm3OperationFact? CurrentFact = null);

    private sealed record NodeStepEvaluation(
        bool ConditionSatisfied,
        bool IsStructuralBridge,
        bool HasExplicitConflict,
        Cm3MatchSourceKind SourceKind,
        IReadOnlyList<string> EvidenceIds,
        string? MissingCondition);

    private sealed record TraversalState(
        int CurrentNodeId,
        ImmutableArray<Cm3PathStep> Steps,
        ImmutableArray<Cm3ReferralEdge> ReferralEdges,
        ImmutableHashSet<(int FromNodeId, int EdgeSeq)> VisitedReferralEdgeKeys,
        int ReferralDepth,
        int? PassedOmitNodeId);
}
