using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text;
using System.Text.RegularExpressions;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Application.Options;
using ICD.Engine.Application.Services;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Matching;

/// <summary>
/// Stage 1 真实索引树多路径检索、乱序修饰词消费与防环转引展开器。
/// </summary>
public sealed partial class IndexTreeMatcher : IIndexTreeMatcher
{
    private static readonly Lazy<FrozenDictionary<string, ImmutableArray<string>>> DefaultConditionalNodes =
        new(DefaultMedicalDictionarySeed.GetDefaultConditionalNodes);

    private static readonly string[] RelationStripPrefixes = ["伴有", "并发", "由于", "见于", "伴"];
    private static readonly string[] HeterogeneousOrgans = ["胃部", "泌尿", "肾", "肝", "脑", "心", "眼", "耳", "肺", "产科", "产褥"];
    private static readonly System.Buffers.SearchValues<char> SegmentSplitHintChars =
        System.Buffers.SearchValues.Create(",，、;；/和及或");

    private static readonly HashSet<string> SingleCharSiteSet = new(StringComparer.Ordinal)
    {
        "鼻", "眼", "耳", "喉", "咽", "肺", "心", "肝", "胃", "肠", "肾", "脑", "脾", "胰", "胆",
        "骨", "唇", "舌", "牙", "颈", "胸", "腹", "背", "腰", "手", "足", "指", "趾", "阴", "肛"
    };
    private readonly record struct NodeTokenMatchResult(List<string> HardConsumed, List<string> SoftConsumed)
    {
        public bool Any => HardConsumed.Count > 0 || SoftConsumed.Count > 0;
        public List<string> Combined()
        {
            if (SoftConsumed.Count == 0) return HardConsumed;
            var res = new List<string>(HardConsumed.Count + SoftConsumed.Count);
            res.AddRange(HardConsumed);
            foreach (var s in SoftConsumed)
            {
                if (!res.Contains(s, StringComparer.OrdinalIgnoreCase))
                    res.Add(s);
            }
            return res;
        }
    }

    public IReadOnlyList<IndexMatchPath> SearchAndExpand(
        IReadOnlyList<LeadTermCandidate> leadTerms,
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        MatchingLimitsOptions limits)
    {
        var allPaths = new List<IndexMatchPath>(64);
        var pathSeq = 1;
        var visitedGlobal = 0;

        // 1. 构建诊断要素可消费池（传入 parse 供上下文判定）
        var allConsumableTokens = BuildConsumableTokens(parseResult);
        var hasNonOldBridgeDeepPath = false;
        var hasNonOldBridgeAnyPath = false;
        // 记录当前节点的转引边（如有），供下方展开
        var pendingRedirects = new List<(List<PathNodeStep> Chain, HashSet<string> Remaining, HashSet<string> SoftConsumed, IndexNodeRuntime Node, List<string> Warnings, List<RedirectStepDto> RedirChain)>();

        foreach (var lead in leadTerms)
        {
            if (!lead.AnchorSourceId.HasValue || !snapshot.NodesBySourceId.TryGetValue(lead.AnchorSourceId.Value, out var rootNode))
                continue;

            var initRemaining = new HashSet<string>(allConsumableTokens, StringComparer.OrdinalIgnoreCase);
            var initSoft = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var rootBaseName = rootNode.CleanNameZh;
            var enDashIdx = rootBaseName.IndexOf(" – ", StringComparison.Ordinal);
            if (enDashIdx > 0) rootBaseName = rootBaseName[..enDashIdx].Trim();
            var isNonSynonymCommaRoot = !IndexTermSplitter.IsSynonymCommaNode(rootBaseName);
            var isExactFullTextRoot = string.Equals(lead.SourceType, "ExactFullTextRoot", StringComparison.Ordinal);
            var isEpiphysisRedirect = string.Equals(lead.SourceType, "EpiphysisFractureRedirect", StringComparison.Ordinal);
            var rootMatch = MatchNodeTokens(rootNode, parseResult, initRemaining, snapshot);
            if (!rootMatch.Any && !isExactFullTextRoot && !isEpiphysisRedirect && isNonSynonymCommaRoot)
            {
                var rootSegs = IndexTermSplitter.SplitCommaSegments(rootBaseName);
                // 跳过未通过“首段主词必中”校验的非同义倒装根（孤立叶节点，或英文主词区明确带小写倒装限定词的多级根，
                // 如 Stiffness, joint / Mouse, joint / Craniotomy, fetus），保留中文多译名同义根（如 Erosion / Asthenia / Herniation）。
                if (rootNode.IsLeaf ||
                    (rootSegs.Length >= 2 &&
                     !string.Equals(lead.LeadTerm, rootSegs[0], StringComparison.OrdinalIgnoreCase) &&
                     HasEnglishInvertedQualifier(rootNode.OriginalNameEn)))
                {
                    continue;
                }
            }
            var rootHard = new List<string>(rootMatch.HardConsumed);
            if (isExactFullTextRoot)
            {
                foreach (var t in initRemaining)
                {
                    if (!rootHard.Contains(t, StringComparer.OrdinalIgnoreCase))
                        rootHard.Add(t);
                }
            }
            else if (isEpiphysisRedirect)
            {
                foreach (var t in new[] { "分离", "骨骺" })
                {
                    if (initRemaining.Contains(t) && !rootHard.Contains(t, StringComparer.OrdinalIgnoreCase))
                        rootHard.Add(t);
                }
            }
            if (!rootMatch.Any && rootNode.CleanNameZh == "视神经炎" &&
                (parseResult.NormalizedText.Contains("视神经乳头炎", StringComparison.Ordinal) ||
                 parseResult.NormalizedText.Contains("视乳头炎", StringComparison.Ordinal)))
            {
                foreach (var t in new[] { "视神经", "乳头炎" })
                {
                    if (initRemaining.Contains(t) && !rootHard.Contains(t, StringComparer.OrdinalIgnoreCase))
                        rootHard.Add(t);
                }
            }
            // 多段 L0 复合叶节点（如 [14796] 红斑，口腔上皮和舌 K13.2）若某「和」子段经「上皮 ↔ 黏膜/粘膜」等价匹配剩余词元，补消费以反映完整覆盖
            if (isNonSynonymCommaRoot && rootMatch.Any && rootNode.IsLeaf && rootBaseName.Contains("上皮", StringComparison.Ordinal))
            {
                foreach (var seg in IndexTermSplitter.SplitCommaSegments(rootBaseName).Skip(1))
                {
                    foreach (var part in seg.Split(['和', '及', '、'], StringSplitOptions.RemoveEmptyEntries))
                    {
                        if (part.Length >= 2 && part.Contains("上皮", StringComparison.Ordinal))
                        {
                            foreach (var cand in new[] { part.Replace("上皮", "黏膜", StringComparison.Ordinal), part.Replace("上皮", "粘膜", StringComparison.Ordinal) })
                            {
                                if (initRemaining.Contains(cand) && !rootHard.Contains(cand, StringComparer.OrdinalIgnoreCase))
                                    rootHard.Add(cand);
                            }
                        }
                    }
                }
            }
            if (!rootMatch.Any && !rootNode.CleanNameZh.Contains(lead.LeadTerm, StringComparison.OrdinalIgnoreCase))
            {
                // 对于由广义入口（如 并发症 / 耐药 / 感染 / 中毒）拉入的根节点，标记入口词已消费
                rootHard.Add(lead.LeadTerm);
            }
            foreach (var c in rootHard) initRemaining.Remove(c);
            foreach (var s in rootMatch.SoftConsumed) initSoft.Add(s);

            var rootDisplayConsumed = rootHard.Concat(rootMatch.SoftConsumed).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
            // “已分型主病伴另一完整病名”右侧只有病名，左侧病原体和分型不得带入其子树。
            var standaloneCompanion = parseResult.Entities.Any(e => e.Source is "index-pathogen-disease" or "index-pathogen-subtype") &&
                parseResult.Relations.Any(r => r.RelationType == "ACCOMPANIED_BY" &&
                    parseResult.Entities.Any(e => e.EntityId == r.TargetEntityId &&
                        e.TextStart + e.TextLength == parseResult.NormalizedText.Length &&
                        rootDisplayConsumed.Contains(e.NormalizedValue)));
            var rootStep = ToStep(rootNode, rootDisplayConsumed);
            var rootWarnings = CollectAgeOrNodeConditionWarnings(rootNode, parseResult);
            if (parseResult.Entities.Any(e => e.Source == "index-ending" && e.NormalizedValue == rootNode.CleanNameZh))
                rootWarnings.Add("词尾归一化召回，请核对原始病名与索引术语是否等价。");
            if (rootNode.RedirectType == RedirectType.SeeCondition &&
                parseResult.Entities.Any(e => e.Source == "karyotype-pattern") &&
                parseResult.Entities.Where(e => e.Dimension == "CoreDisease")
                    .All(e => e.NormalizedValue is "核型" or "染色体"))
                rootWarnings.Add("核型表达式归一化召回，请结合具体临床表现复核。");
            var queue = new Queue<(List<PathNodeStep> Chain, HashSet<string> Remaining, HashSet<string> SoftConsumed, List<string> Warnings, List<RedirectStepDto> RedirChain, int RedirectDepth, bool SuppressEmit)>();
            queue.Enqueue((new List<PathNodeStep> { rootStep }, initRemaining, initSoft, rootWarnings, new List<RedirectStepDto>(), 0, false));

            var emittedForLead = 0;

            while (queue.Count > 0 && emittedForLead < limits.MaxPathsPerLeadTerm && visitedGlobal < limits.MaxTotalVisitedNodes)
            {
                var (chain, remaining, softConsumed, warnings, redirChain, redirDepth, suppressEmit) = queue.Dequeue();
                var tailId = chain[^1].SourceId;
                if (!snapshot.NodesBySourceId.TryGetValue(tailId, out var tailNode))
                    continue;

                visitedGlobal++;

                // 收集外部专业表提示（不阻断当前节点已有编码）
                var extHints = CollectExternalTableHints(tailNode, snapshot);

                // 1. 当前节点若有真实编码（且非纯转引节点、且非仅作穿透桥接的异属错挂父节点），产出一条完整真实路径
                // 对于平行双根「X病 -> 病 -> X」，禁止停在 L1 默认泛化码（如 脑 G93.9 / 钩虫 B76.9），仅采纳 L2+ 深层细化路径。
                var skipShallowDiseaseCompound = string.Equals(lead.SourceType, "DiseaseCompoundRoot", StringComparison.Ordinal) && chain.Count <= 2;
                var isMassBySiteRedirect = string.Equals(lead.SourceType, "MassBySiteRedirect", StringComparison.Ordinal);
                var isDeformityAlias = string.Equals(lead.SourceType, "DeformityAlias", StringComparison.Ordinal);
                var skipMassBySite = isMassBySiteRedirect && chain.Count != 2;
                var skipDeformityRoot = isDeformityAlias &&
                    (chain.Count < 2 ||
                     (!parseResult.NormalizedText.Contains("先天性", StringComparison.Ordinal) &&
                      tailNode.Codes.All(c => c.PrimaryCode.StartsWith('Q'))));
                var skipEpiphysisNode = isEpiphysisRedirect && ShouldSkipEpiphysisFractureNode(chain, tailNode, parseResult.NormalizedText, snapshot);
                if (!suppressEmit && !skipShallowDiseaseCompound && !skipMassBySite && !skipDeformityRoot && !skipEpiphysisNode && !tailNode.Codes.IsDefaultOrEmpty && tailNode.NodeType != IndexNodeType.RedirectOnly)
                {
                    var emitWarnings = isMassBySiteRedirect
                        ? (List<string>)[.. warnings, "MassBySiteOfficialRedirect: 依第三卷[49680]肿物->特指的器官NEC-见病，按部位，请核对病变性质。"]
                        : isEpiphysisRedirect
                            ? (List<string>)[.. warnings, "EpiphysisFractureOfficialRedirect: 依第三卷[9429]分离->骨骺(生长)，创伤性-作为骨折，按部位编码，请核对骨折分型与部位。"]
                            : warnings;
                    var built = BuildPath(ref pathSeq, lead.LeadTerm, chain, redirChain, extHints, emitWarnings, allConsumableTokens, remaining, softConsumed, tailNode, parseResult, snapshot, lead.SourceType);
                    allPaths.AddRange(built);
                    emittedForLead += built.Count;
                    if (built.Count > 0 &&
                        !string.Equals(lead.SourceType, "OldLesionSequelaeBridge", StringComparison.Ordinal))
                    {
                        hasNonOldBridgeAnyPath = true;
                        if (chain.Count > 1)
                            hasNonOldBridgeDeepPath = true;
                    }
                }

                if (standaloneCompanion && !tailNode.Codes.IsDefaultOrEmpty) continue;
                if (isMassBySiteRedirect && chain.Count >= 2) continue;
                if (isEpiphysisRedirect && chain.Count >= 3 && !tailNode.Codes.IsDefaultOrEmpty) continue;

                // 记录当前节点的转引边（如有），供下方展开（平行双根 DiseaseCompoundRoot / 官方肿物转引 MassBySiteRedirect / 官方骨骺骨折转引 EpiphysisFractureRedirect 不再向外转引）
                if (!string.Equals(lead.SourceType, "DiseaseCompoundRoot", StringComparison.Ordinal) &&
                    !isMassBySiteRedirect &&
                    !isDeformityAlias &&
                    !isEpiphysisRedirect &&
                    redirDepth < limits.MaxRedirectDepth && !snapshot.GetRedirects(tailNode.SourceId).IsDefaultOrEmpty)
                {
                    pendingRedirects.Add((new List<PathNodeStep>(chain), new HashSet<string>(remaining, StringComparer.OrdinalIgnoreCase), new HashSet<string>(softConsumed, StringComparer.OrdinalIgnoreCase), tailNode, new List<string>(warnings), new List<RedirectStepDto>(redirChain)));
                }

                if (chain.Count >= limits.MaxTreeDepth)
                    continue;

                // 2. 沿真实父子关系向下扩展
                var children = snapshot.GetChildren(tailNode.SourceId);
                foreach (var child in children)
                {
                    if (chain.Any(s => s.SourceId == child.SourceId))
                        continue; // 环路保护

                    // 2a. 空编码关系/结构穿透节点门控
                    if (child.NodeType == IndexNodeType.RelationConnector)
                    {
                        var (pass, consumedByGate) = EvaluateRelationGate(child, parseResult, remaining, snapshot);
                        if (pass)
                        {
                            var nextRem = new HashSet<string>(remaining, StringComparer.OrdinalIgnoreCase);
                            foreach (var tok in consumedByGate) nextRem.Remove(tok);
                            var nextChain = new List<PathNodeStep>(chain) { ToStep(child, consumedByGate) };
                            queue.Enqueue((nextChain, nextRem, new HashSet<string>(softConsumed, StringComparer.OrdinalIgnoreCase), new List<string>(warnings), new List<RedirectStepDto>(redirChain), redirDepth, false));
                        }
                        continue;
                    }

                    // 2b. 检查条件/临床门控 + 词元消费
                    var allowDiseaseCompoundStem = string.Equals(lead.SourceType, "DiseaseCompoundRoot", StringComparison.Ordinal) && redirDepth == 0;
                    if (isMassBySiteRedirect)
                    {
                        var matchMassSite = parseResult.Entities.Any(e =>
                            e.Status == ClinicalAssertionStatus.PresentPositive &&
                            e.Dimension == "AnatomicalSite" &&
                            (string.Equals(child.CleanNameZh, e.NormalizedValue, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(child.CleanNameZh, e.SurfaceText, StringComparison.OrdinalIgnoreCase) ||
                             (e.SurfaceText.EndsWith('部') && e.SurfaceText.Length >= 2 &&
                              string.Equals(child.CleanNameZh, e.SurfaceText[..^1], StringComparison.OrdinalIgnoreCase))));
                        if (matchMassSite && !child.Codes.IsDefaultOrEmpty)
                        {
                            var consumedSite = remaining.Where(t =>
                                string.Equals(t, child.CleanNameZh, StringComparison.OrdinalIgnoreCase) ||
                                (t.EndsWith('部') && t.Length >= 2 && string.Equals(t[..^1], child.CleanNameZh, StringComparison.OrdinalIgnoreCase))).ToList();
                            var nextRem = new HashSet<string>(remaining, StringComparer.OrdinalIgnoreCase);
                            foreach (var tok in consumedSite) nextRem.Remove(tok);
                            var nextChain = new List<PathNodeStep>(chain) { ToStep(child, consumedSite) };
                            queue.Enqueue((nextChain, nextRem, new HashSet<string>(softConsumed, StringComparer.OrdinalIgnoreCase), new List<string>(warnings), new List<RedirectStepDto>(redirChain), redirDepth, false));
                        }
                        continue;
                    }
                    if (isEpiphysisRedirect)
                    {
                        var consumedEpi = MatchEpiphysisFractureChild(child, chain, parseResult.NormalizedText, remaining);
                        if (consumedEpi is not null)
                        {
                            var nextRem = new HashSet<string>(remaining, StringComparer.OrdinalIgnoreCase);
                            foreach (var tok in consumedEpi) nextRem.Remove(tok);
                            var nextChain = new List<PathNodeStep>(chain) { ToStep(child, consumedEpi) };
                            queue.Enqueue((nextChain, nextRem, new HashSet<string>(softConsumed, StringComparer.OrdinalIgnoreCase), new List<string>(warnings), new List<RedirectStepDto>(redirChain), redirDepth, false));
                        }
                        continue;
                    }
                    var childMatch = MatchChildNode(child, chain, parseResult, remaining, snapshot, allowDiseaseCompoundStem);
                    if (childMatch.Matched)
                    {
                        var nextRem = new HashSet<string>(remaining, StringComparer.OrdinalIgnoreCase);
                        foreach (var tok in childMatch.ConsumedTokens) nextRem.Remove(tok);
                        var nextSoft = new HashSet<string>(softConsumed, StringComparer.OrdinalIgnoreCase);
                        foreach (var st in childMatch.SoftTokens) nextSoft.Add(st);
                        var nextWarn = new List<string>(warnings);
                        nextWarn.AddRange(childMatch.Warnings);
                        nextWarn.AddRange(CollectAgeOrNodeConditionWarnings(child, parseResult));
                        var stepDisplay = childMatch.ConsumedTokens.Concat(childMatch.SoftTokens).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                        var nextChain = new List<PathNodeStep>(chain) { ToStep(child, stepDisplay) };
                        queue.Enqueue((nextChain, nextRem, nextSoft, nextWarn, new List<RedirectStepDto>(redirChain), redirDepth, childMatch.SuppressEmit));
                    }
                }
            }
        }

        // 3. 展开队列中收集到的转引节点（见 / 另见 / 另见情况 / 现译名），并按目标树尾链折叠去重
        var expandedFromRedirects = ExpandRedirectTriggers(ref pathSeq, pendingRedirects, allPaths, parseResult, snapshot, limits, allConsumableTokens);
        var deduplicatedRedirects = DeduplicateRedirectPaths(allPaths, expandedFromRedirects);
        // 仅当 See 转引落地在非叶泛化根（如 裂伤 -> 撕裂伤 T14.1）且仍存在未消费修饰/部位词时，不以 Bucket 1 压过已召回的特异/产科路径。
        var hasObstetricLacerationContext = parseResult.NormalizedText.Contains("分娩", StringComparison.Ordinal)
                                             || parseResult.NormalizedText.Contains("产科", StringComparison.Ordinal)
                                             || parseResult.NormalizedText.Contains("产后", StringComparison.Ordinal)
                                             || (parseResult.NormalizedText.Contains("会阴裂伤", StringComparison.Ordinal)
                                                 && parseResult.NormalizedText.Contains("累及", StringComparison.Ordinal));
        var diagIsFocalOnly = parseResult.NormalizedText.Contains("局灶", StringComparison.Ordinal)
                              && !parseResult.NormalizedText.Contains("弥漫", StringComparison.Ordinal);
        deduplicatedRedirects = deduplicatedRedirects.Select(rp =>
        {
            if (rp.RedirectChain.Count >= 1 &&
                rp.RedirectChain[0].RedirectType is RedirectType.See or RedirectType.SeeAlso)
            {
                if (rp.Nodes.Count >= 2 && rp.Nodes[^1].Level == 0 &&
                    rp.PrimarySubcategoryCode.StartsWith("T14", StringComparison.OrdinalIgnoreCase) &&
                    allConsumableTokens.Any(t => !rp.ConsumedTokens.Contains(t, StringComparer.OrdinalIgnoreCase)) &&
                    snapshot.NodesBySourceId.TryGetValue(rp.Nodes[^1].SourceId, out var landingNode) &&
                    !landingNode.IsLeaf)
                {
                    return rp with
                    {
                        InitialSemanticStatus = PathSemanticStatus.Conditional,
                        ConditionWarnings = [.. rp.ConditionWarnings, "GeneralizedRedirectRoot: 转引仅停在泛化根码且仍有未消费临床要素，让位给更具体或倒排候选复核。"]
                    };
                }
                if (hasObstetricLacerationContext && rp.PrimarySubcategoryCode is "S31.0" or "S31.4" or "S31.8")
                {
                    return rp with
                    {
                        InitialSemanticStatus = PathSemanticStatus.Conditional,
                        ConditionWarnings = [.. rp.ConditionWarnings, "ObstetricContextPreferred: 含产科/分娩语境，普通创伤裂伤路径降级待核验。"]
                    };
                }
                if (diagIsFocalOnly && rp.Nodes.Count > 0 &&
                    snapshot.NodesBySourceId.TryGetValue(rp.Nodes[^1].SourceId, out var tailN) &&
                    (tailN.OriginalNameZh.Contains("弥漫性", StringComparison.Ordinal) ||
                     (rp.PrimarySubcategoryCode.Equals("S06.2", StringComparison.OrdinalIgnoreCase) &&
                      !tailN.OriginalNameZh.Contains("局灶", StringComparison.Ordinal) &&
                      !tailN.OriginalNameZh.Contains("局部", StringComparison.Ordinal))))
                {
                    return rp with
                    {
                        InitialSemanticStatus = PathSemanticStatus.Conditional,
                        ConditionWarnings = [.. rp.ConditionWarnings, "FocalDiffuseConflict: 诊断明确为局灶性而索引节点标示弥漫性，降级待核验。"]
                    };
                }
            }
            return rp;
        }).ToList();
        allPaths.AddRange(deduplicatedRedirects);

        // 优先使用已验证的组织定位，缺失时从带码节点逆向核验。两者共用原语义、规则及排序管线。
        var source = parseResult.OriginalText.Trim();
        List<IndexNodeRuntime[]> tissuePaths = [];
        if (source.AsSpan().IndexOfAny('肌', '脉') >= 0 || source.Contains("神经") || source.Contains("血管"))
            tissuePaths = MatchAnatomicalLevel(leadTerms, parseResult, snapshot, limits, ref visitedGlobal);
        if (tissuePaths.Count == 0)
            tissuePaths = MatchReverseChains(leadTerms, parseResult, snapshot, limits, ref visitedGlobal);
        if (tissuePaths.Count != 0)
        {
            foreach (var chain in tissuePaths)
            {
                var end = chain[^1];
                var translated = chain.Skip(2).FirstOrDefault(n =>
                    TissueHead(n, chain[1].CleanNameZh, snapshot) != n.CleanNameZh.TrimEnd(')') &&
                    source.Contains(TissueHead(n, chain[1].CleanNameZh, snapshot), StringComparison.Ordinal));
                var boundary = source.IndexOf("水平", StringComparison.Ordinal);
                var combinedOther = boundary > 0 &&
                    source.Contains("其他") && (source[..boundary].Contains('、') ||
                        source[..boundary].Contains('和') && tissuePaths.Count == 1 && end.HasNec);
                var review = translated != null
                    ? $"按{chain[1].CleanNameZh}分支英文节点「{translated.OriginalNameEn}」核对中文索引「{translated.CleanNameZh.TrimEnd(')')}」，仅限本父链，不作全局同义。"
                    : combinedOther || source.Contains("肌群的其他") ? "请核实第一卷组合区域和其他组织的限定范围。" : null;
                hasNonOldBridgeAnyPath = hasNonOldBridgeDeepPath = true;
                // 索引倒装和父级默认值不一定出现在原文，不能把它们记作已消费的诊断词。
                var steps = chain.Select(n => ToStep(n, n == chain[0] ? [n.CleanNameZh] : [])).ToList();
                steps[^1] = ToStep(end, [parseResult.OriginalText.Trim()[..^chain[0].CleanNameZh.Length]]);
                var paths = BuildPath(ref pathSeq, chain[0].CleanNameZh, steps, [],
                    CollectExternalTableHints(end, snapshot), [], allConsumableTokens, [], [], end, parseResult, snapshot);
                foreach (var path in paths)
                {
                    var index = allPaths.FindIndex(p => p.RedirectChain.Count == 0 &&
                        p.Nodes.Select(n => n.SourceId).SequenceEqual(chain.Select(n => n.SourceId)));
                    var complete = (index >= 0 ? allPaths[index] : path) with
                        { HasFullRelationEvidence = true, TissueReview = review };
                    if (index >= 0) allPaths[index] = complete;
                    else allPaths.Add(complete);
                }
            }
        }

        // 常规分词可能把重叠词识别为另一主导词，或已在上层消耗。仅补缺失的完整父链。
        if (snapshot.OverlappingTerms.TryGetValue(parseResult.OriginalText.Trim(), out var overlap) &&
            snapshot.NodesBySourceId.TryGetValue(overlap.TargetId, out var endNode) &&
            endNode.Level < limits.MaxTreeDepth &&
            // 带转引前缀的路径和直接父链是两份证据。仅当每一级父子关系都相同时才跳过。
            !allPaths.Any(p => p.Nodes.Count == endNode.Level + 1 && p.Nodes[^1].SourceId == endNode.SourceId &&
                p.Nodes[0].ParentSourceId == 0 && p.Nodes.Skip(1).Select((n, i) => n.ParentSourceId == p.Nodes[i].SourceId).All(ok => ok)) &&
            parseResult.Entities.All(e => e.Status == ClinicalAssertionStatus.PresentPositive) &&
            parseResult.Ambiguities.Count == 0 &&
            // 不从病原体名称内部抽取疾病，也不覆盖已有异码完整词条。
            !parseResult.Entities.Any(e => e.Dimension is "Pathogen" or "PathogenSubtype" &&
                e.SurfaceText.Contains(overlap.RootTerm, StringComparison.Ordinal) &&
                !parseResult.NormalizedText.EndsWith(e.SurfaceText + overlap.RootTerm, StringComparison.Ordinal)) &&
            (!snapshot.ExactExpressionNodes.TryGetValue(parseResult.NormalizedText, out var existingId) ||
             snapshot.NodesBySourceId[existingId].RawCode == endNode.RawCode))
        {
            var steps = MatchOverlappingTerms(overlap, endNode, parseResult, snapshot);
            if (steps.Count > 0)
            {
                hasNonOldBridgeAnyPath = hasNonOldBridgeDeepPath = true;
                allPaths.AddRange(BuildPath(ref pathSeq, overlap.RootTerm, steps, [],
                    CollectExternalTableHints(endNode, snapshot), overlap.RequiredExclusion is { } condition
                        ? [$"需核实是否不伴有{condition}，不得推定排除条件成立。"] : [],
                    allConsumableTokens, [], [], endNode, parseResult, snapshot)
                    .Select(p => p with { HasFullRelationEvidence = overlap.Surfaces != null && overlap.RequiredExclusion == null }));
            }
        }

        // 4. 全库 2-gram 倒排兜底召回（仅在无候选，或全部停留在深度=1的泛化根且存在未下钻正向前置词时触发）
        var fallbackPaths = RunInvertedFallbackSearch(ref pathSeq, allPaths, parseResult, snapshot, allConsumableTokens, hasNonOldBridgeAnyPath, hasNonOldBridgeDeepPath);
        if (fallbackPaths.Count > 0)
            allPaths.AddRange(fallbackPaths);

        // 独立病因或年龄词可能已生成路径。仅在原文可完整还原疾病根及两层限定时补入竞争路径。
        if (parseResult.Entities.Any(e => e.Dimension == "DiseaseMention") &&
            TryMentionBranch(parseResult, snapshot, out var branch) &&
            !allPaths.Any(p => p.Nodes.LastOrDefault()?.SourceId == branch.SourceId ||
                branch.Codes.Any(c => c.PrimaryCode == p.PrimarySubcategoryCode && c.SecondaryCode == p.SecondaryCode)))
        {
            var chain = BacktrackChainFromRoot(branch, snapshot);
            if (chain.Count == 3 && chain.All(step => snapshot.NodesBySourceId[step.SourceId].DataQualityStatus == "Normal" &&
                !snapshot.GetSemanticTags(step.SourceId).Any(t => t.TagCategory == "TestConstraint")))
                allPaths.AddRange(BuildPath(ref pathSeq, chain[0].CleanNameZh, chain, [],
                    CollectExternalTableHints(branch, snapshot), ["疾病与限定完整匹配，请核实病因方向或其他特指条件。"],
                    allConsumableTokens, [], [], branch, parseResult, snapshot));
        }

        // 1) 无路径且无核心疾病时走完整表述回查；
        // 2) 若整句命中经双语人工核准的 VerifiedExpressionNodes / BroaderExpressionNodes（无否定），
        //    或当前仅命中单层 .9 未特指泛化裸根且 TryResolveExpression 可命中 Level>=1 非 .9 完整节点时，同样允许回查补充证据与复核提示。
        var allPositiveEntities = parseResult.Entities.All(e => e.Status == ClinicalAssertionStatus.PresentPositive);
        var hasExactVerifiedOrBroader = allPositiveEntities &&
            (snapshot.VerifiedExpressionNodes.ContainsKey(parseResult.NormalizedText) ||
             snapshot.BroaderExpressionNodes.ContainsKey(parseResult.NormalizedText));
        var onlyBareUnspecifiedRoots = allPaths.Count > 0 &&
            allPaths.All(p => p.Nodes.Count == 1 && p.PrimarySubcategoryCode.EndsWith(".9", StringComparison.Ordinal));
        var hasMultipleRootsCoveringFullText = MultipleRootsCoverFullText(allPaths, parseResult.NormalizedText);
        var hasExactFullTextBareRoot = onlyBareUnspecifiedRoots &&
            allPaths.Any(p =>
                p.Nodes[0].CleanNameZh.Equals(parseResult.NormalizedText, StringComparison.OrdinalIgnoreCase) ||
                IndexTermSplitter.SplitCommaSegments(p.Nodes[0].CleanNameZh)
                    .Any(seg => seg.Equals(parseResult.NormalizedText, StringComparison.OrdinalIgnoreCase)));
        var allowExpressionFallback =
            (allPaths.Count == 0 && parseResult.Entities.All(e => e.Dimension != "CoreDisease")) ||
            hasExactVerifiedOrBroader ||
            (onlyBareUnspecifiedRoots && !hasMultipleRootsCoveringFullText && allPositiveEntities);
        if (allowExpressionFallback &&
            (allPositiveEntities
                ? TryResolveExpression(parseResult, snapshot, out var targetId)
                : TryExplicitNegative(parseResult, snapshot, out targetId)) &&
            snapshot.NodesBySourceId.TryGetValue(targetId, out var target) &&
            target.NodeType != IndexNodeType.RedirectOnly && !target.Codes.IsDefaultOrEmpty &&
            target.Codes.All(c => !c.IsIncomplete) && !HasUnmentionedObstetricContext(target, parseResult) &&
            (allPaths.Count == 0 || hasExactVerifiedOrBroader ||
             (target.Level >= 1 &&
              target.Codes.All(c => !c.PrimaryCode.EndsWith(".9", StringComparison.Ordinal)) &&
              !(hasExactFullTextBareRoot && target.OriginalNameZh.Contains('[', StringComparison.Ordinal)))))
        {
            var chain = BacktrackChainFromRoot(target, snapshot);
            var targetHasUnmentionedStrongPremise =
                !hasExactVerifiedOrBroader &&
                onlyBareUnspecifiedRoots &&
                HasUnmentionedStrongPremise(chain, parseResult.NormalizedText, snapshot, checkLeaf: true);
            if (targetHasUnmentionedStrongPremise)
            {
                chain = [];
            }
            else if (onlyBareUnspecifiedRoots && target.Level >= 1 && target.Codes.All(c => !c.PrimaryCode.EndsWith(".9", StringComparison.Ordinal)))
            {
                allPaths.Clear();
            }
            if (chain.Count == target.Level + 1 && chain.All(step =>
                snapshot.NodesBySourceId[step.SourceId].DataQualityStatus == "Normal" &&
                !snapshot.GetSemanticTags(step.SourceId).Any(tag => tag.TagCategory == "TestConstraint")))
            {
                // 展示原始英文证据，避免仅看中文译名把不同分型合并。
                var text = parseResult.NormalizedText;
                var warning = "索引表述回查，请复核原文、状态和父链限定条件。";
                if (snapshot.BroaderExpressionNodes.TryGetValue(text, out var broaderId) && broaderId == targetId)
                    warning = $"仅匹配上位概念，请核对「{text}」与「{string.Join("→", chain.Select(step => step.CleanNameZh))}」的分型和适用前提，不能据此推断病因。";
                else if (snapshot.VerifiedExpressionNodes.TryGetValue(text, out var verifiedId) && verifiedId == targetId)
                {
                    var english = chain.Select(step => snapshot.NodesBySourceId[step.SourceId].OriginalNameEn?.Trim().TrimStart('－', '-'));
                    warning = $"双语术语「{text}」对应索引「{string.Join(" → ", english)}」，请复核中英文分型及全部限定。";
                    // 原始索引仍如实展示，不能将并列项的附加限定写回诊断。
                    if (target.OriginalNameEn?.Contains(',') == true && target.CleanNameZh.Length > text.Length &&
                        target.CleanNameZh.Contains(text, StringComparison.Ordinal))
                        warning += $"中文索引「{target.CleanNameZh}」有额外文字，仅按原诊断「{text}」复核，不得补入其他并列项的限定。";
                }
                // 提示只随核准的完整名称展示，不改变路径或裁决。
                if (snapshot.TermReviewNotes.TryGetValue(text, out var note) &&
                    (snapshot.VerifiedExpressionNodes.GetValueOrDefault(text) == targetId ||
                     snapshot.BroaderExpressionNodes.GetValueOrDefault(text) == targetId))
                    warning += note;
                var existingSameTargetIdx = hasExactVerifiedOrBroader
                    ? allPaths.FindIndex(p => p.Nodes.Count > 0 && p.Nodes[^1].SourceId == targetId)
                    : -1;
                if (existingSameTargetIdx >= 0)
                {
                    var existing = allPaths[existingSameTargetIdx];
                    if (!existing.ConditionWarnings.Contains(warning, StringComparer.Ordinal))
                    {
                        allPaths[existingSameTargetIdx] = existing with
                        {
                            ConditionWarnings = [.. existing.ConditionWarnings, warning]
                        };
                    }
                }
                else
                {
                    allPaths.AddRange(BuildPath(ref pathSeq, chain[0].CleanNameZh, chain, [],
                        CollectExternalTableHints(target, snapshot), [warning],
                        allConsumableTokens, new HashSet<string>(allConsumableTokens), [], target, parseResult, snapshot));
                }
            }
        }

        // 仅列病原体时，不允许从名称内部截取疾病根，再以整段病原名称证明该疾病。
        var raw = parseResult.NormalizedText;
        if (raw.EndsWith('菌') || raw.EndsWith("病毒", StringComparison.Ordinal))
            allPaths.RemoveAll(p => p.Nodes.Count > 0 &&
                IndexTermSplitter.SplitCommaSegments(p.Nodes[0].CleanNameZh)
                    .Any(root => root.Length < raw.Length && raw.Contains(root, StringComparison.Ordinal)) &&
                (p.Nodes[^1].CleanNameZh == raw && p.Nodes.Count > 1 ||
                 snapshot.GetChildren(p.Nodes[0].SourceId).Any(child => child.CleanNameZh == raw)));

        RemoveCoveredProblemChoiceParents(allPaths, snapshot);
        return allPaths;
    }

    private static bool TryMentionBranch(DiagnosisParseResult parse, IcdKnowledgeSnapshot snapshot, out IndexNodeRuntime branch)
    {
        branch = null!;
        if (parse.Entities.Any(e => e.Status != ClinicalAssertionStatus.PresentPositive) ||
            parse.Entities.Where(e => e.Dimension == "DiseaseMention").ToArray() is not [var disease] ||
            !snapshot.RootNodesByTerm.TryGetValue(disease.SurfaceText, out var roots)) return false;
        var text = parse.NormalizedText;
        foreach (var root in roots.Where(r => r.CleanNameZh == disease.SurfaceText))
        foreach (var modifier in snapshot.GetChildren(root.SourceId))
        {
            var cause = modifier.CleanNameZh is "见于" or "由于";
            if (!cause && text != modifier.CleanNameZh + disease.SurfaceText + ",其他的") continue;
            foreach (var leaf in snapshot.GetChildren(modifier.SourceId))
            {
                // 范围码、星剑组合交给现有专门路径处理，避免把病因主码与表现码合并排序。
                if (leaf.NodeType == IndexNodeType.RedirectOnly || leaf.Codes.Length != 1 ||
                    leaf.Codes[0].IsIncomplete || !string.IsNullOrEmpty(leaf.Codes[0].SecondaryCode) ||
                    HasUnmentionedObstetricContext(leaf, parse)) continue;
                if (cause)
                {
                    if (leaf.HasNec || leaf.CleanNameZh.Length < 3 ||
                        text != leaf.CleanNameZh + "性" + disease.SurfaceText &&
                        text != leaf.CleanNameZh + "引起的" + disease.SurfaceText) continue;
                }
                else if (!leaf.HasNec || leaf.CleanNameZh != "特指的" || modifier.CleanNameZh.Length < 2) continue;
                if (branch != null) return false;
                branch = leaf;
            }
        }
        return branch != null;
    }

    private static bool TryExplicitNegative(DiagnosisParseResult parse, IcdKnowledgeSnapshot snapshot, out int id)
    {
        id = 0;
        // 否定整个诊断、多处否定、非句末否定均不适用。前半句必须独立还原为完整父子边。
        if (parse.Entities is not [{ Dimension: "NegatedFeature", Status: ClinicalAssertionStatus.PresentNegative } neg] ||
            neg.TextStart < 2 || neg.TextStart + neg.TextLength != parse.NormalizedText.Length ||
            !neg.SurfaceText.StartsWith("不伴", StringComparison.Ordinal) ||
            !snapshot.NormalizedExpressionNodes.TryGetValue(parse.NormalizedText[..neg.TextStart], out var parent) ||
            snapshot.NodesBySourceId[parent].Level != 1) return false;
        var term = neg.SurfaceText.StartsWith("不伴有", StringComparison.Ordinal)
            ? neg.SurfaceText : "不伴有" + neg.SurfaceText[2..];
        foreach (var child in snapshot.GetChildren(parent))
        {
            if (child.CleanNameZh != term) continue;
            if (id != 0) return false;
            id = child.SourceId;
        }
        return id != 0;
    }

    private static bool TryResolveExpression(DiagnosisParseResult parse, IcdKnowledgeSnapshot snapshot, out int id)
    {
        var text = parse.NormalizedText;
        if (snapshot.ExactExpressionNodes.TryGetValue(text, out id)) return true;
        // 仅在保留医学限定的原文上使用双语术语表。
        if (snapshot.VerifiedExpressionNodes.TryGetValue(text, out id)) return true;
        // 上位召回不拆词、不删除限定，也不用于否定分支。
        if (snapshot.BroaderExpressionNodes.TryGetValue(text, out id)) return true;
        if (AnatomicalExpression.TryResolve(text, snapshot, out id)) return true;
        // R6.5 只对完整短语回查；二字简称补“症”时要求命中独立疾病根。
        var key = IndexExpression.Normalize(text);
        if (snapshot.NormalizedExpressionNodes.TryGetValue(key, out id)) return true;
        if (TryBilingualName(key, snapshot, out id)) return true;
        if (TryCompoundExpression(key, snapshot, out id)) return true;
        // 数字与拉丁字母间的逗号可能来自半角输入或旧字库。只在完整索引键存在时接受，
        // 不删符号、不改变数字与字母顺序，也不把任意私用区字符视为分隔符。
        var separator = key.IndexOfAny([',', '\uE00F']);
        if (separator > 0 && separator + 1 < key.Length && char.IsAsciiDigit(key[separator - 1]) &&
            char.IsAsciiLetter(key[separator + 1]) &&
            snapshot.NormalizedExpressionNodes.TryGetValue(key[..separator] + "，" + key[(separator + 1)..], out id))
            return true;
        var form = IndexExpression.SearchForm(key);
        if (form != key && snapshot.NormalizedExpressionNodes.TryGetValue(form, out id)) return true;
        key = form;
        if (key.Length == 2 && !key.EndsWith('症') &&
            snapshot.NormalizedExpressionNodes.TryGetValue(key + "症", out var full) &&
            snapshot.NodesBySourceId[full].Level == 0)
        {
            id = full;
            return true;
        }
        if (text.Length < 3 || text.Any(c => c is < '一' or > '龥') ||
            text.StartsWith('未') || text.StartsWith('无') || text.Contains("否认", StringComparison.Ordinal))
            return false;

        // 强限定只用于验证已经存在的索引路径。与语义校验器一致，不能把后天性路径提升为先天性。
        if (text.StartsWith("先天性", StringComparison.Ordinal) && text.Length > 4 &&
            snapshot.NormalizedExpressionNodes.TryGetValue(text[3..], out var congenital) &&
            snapshot.NodesBySourceId[congenital].Codes.All(c => c.PrimaryCode.StartsWith('Q')))
        {
            id = congenital;
            return true;
        }

        if (TryResolveRemoval(text, snapshot, out id) || TryResolveReconstruction(text, snapshot, out id) ||
            TryDeviceEvent(text, snapshot, out id)) return true;

        // 仅有时间关系及部位/操作的短语：把句末关系的规范值还原为状态根，不推断并发症。
        var time = parse.Entities.FirstOrDefault(e => e.Dimension == "TemporalRelation" &&
            e.TextStart > 0 && e.TextStart + e.TextLength == text.Length);
        if (time is not null && parse.Entities.All(e => e == time || e.Dimension is "AnatomicalSite" or "Procedure") &&
            snapshot.RootNodesByTerm.TryGetValue(time.NormalizedValue + "状态", out var states) &&
            states.Length == 1 && !states[0].Codes.IsDefaultOrEmpty)
        {
            id = states[0].SourceId;
            return true;
        }

        // 只在目的和对象均明确时走预防接种分支，不能从疾病名本身推断接种意图。
        var combined = text.EndsWith("采取必要的联合免疫", StringComparison.Ordinal);
        var purpose = combined ? "采取必要的联合免疫" : "采取必要的免疫";
        if (text.StartsWith("为抗", StringComparison.Ordinal) && text.EndsWith(purpose, StringComparison.Ordinal) &&
            text.Length > 2 + purpose.Length && snapshot.RootNodesByTerm.TryGetValue("接种", out var vaccines))
        {
            var subject = text[2..^purpose.Length];
            // 单一、复合和特指分别对应独立层级，联合意图与对象数量必须一致。
            var specified = subject is "其他多种传染病" or "其他特指的单一的传染病";
            var multiple = subject is "多种传染病" or "其他多种传染病";
            if (combined != multiple) return false;
            var generic = subject == "传染病" || multiple || specified;
            foreach (var root in vaccines)
            foreach (var branch in snapshot.GetChildren(root.SourceId))
            {
                if (branch.CleanNameZh != "预防") continue;
                foreach (var item in snapshot.GetChildren(branch.SourceId))
                {
                    if (item.CleanNameZh != (generic ? "疾病" : subject)) continue;
                    var target = item;
                    if (multiple)
                    {
                        var variants = snapshot.GetChildren(item.SourceId).Where(c => c.CleanNameZh == "复合的").ToArray();
                        if (variants.Length != 1) return false;
                        target = variants[0];
                    }
                    if (specified)
                    {
                        var options = snapshot.GetChildren(target.SourceId).Where(c => c.HasNec && c.CleanNameZh == "特指的").ToArray();
                        if (options.Length != 1) return false;
                        target = options[0];
                    }
                    if (id != 0) return false;
                    id = target.SourceId;
                }
            }
            return id != 0;
        }

        // “动词 + 对象 + 者”还原为角色根和对象子节点。简称仅接受唯一的两字展开。
        if (!text.EndsWith('者') || !snapshot.RootNodesByTerm.TryGetValue(text[0] + "者", out var roles) ||
            roles.Length != 1) return false;
        var obj = text[1..^1];
        foreach (var child in snapshot.GetChildren(roles[0].SourceId))
        {
            if (child.Codes.IsDefaultOrEmpty || child.NodeType == IndexNodeType.RedirectOnly) continue;
            if (child.CleanNameZh != obj && !(obj.Length == 1 && child.CleanNameZh.Length == 2 &&
                child.CleanNameZh[0] == obj[0])) continue;
            if (id != 0) return false;
            id = child.SourceId;
        }
        return id != 0;
    }

    // 双人名可交换顺序，但必须由原索引完整方括号别名证实，禁止模糊音译。
    private static bool TryCompoundExpression(string text, IcdKnowledgeSnapshot snapshot, out int id)
    {
        id = 0;
        // 仅接受完整的疼痛表述或索引父子词，保留全部部位与性质。
        if (text.EndsWith('疼') && snapshot.NormalizedExpressionNodes.TryGetValue(text[..^1] + "痛", out id))
            return true;
        if (text.StartsWith("被描述为", StringComparison.Ordinal) && text[4..].Split('性') is [var site, var nature] &&
            site.Length >= 2 && nature.Length >= 2 &&
            snapshot.NormalizedExpressionNodes.TryGetValue(site + nature, out var described) &&
            snapshot.NodesBySourceId[described] is { Level: 1 } child && child.CleanNameZh == nature &&
            snapshot.NodesBySourceId[child.ParentSourceId].CleanNameZh.Split(" - ")[0] == site)
        {
            id = described;
            return true;
        }
        // 配戴状态只接受“具有”根下同名的完整对象，不允许删掉取除、术后等附加限定。
        if (text.Length > 3 && text[..2] is "配戴" or "佩戴" or "戴用" &&
            snapshot.NormalizedExpressionNodes.TryGetValue("具有" + text[2..], out var worn) &&
            snapshot.NodesBySourceId[worn] is { Level: 1, ParentSourceId: int parent } item &&
            item.CleanNameZh == text[2..] && snapshot.NodesBySourceId[parent].CleanNameZh == "具有")
        {
            id = worn;
            return true;
        }
        if (text.EndsWith('病') && text.Contains('-') &&
            text[..^1].Split('-') is [var a, var b] && a.Length >= 3 && b.Length >= 3 &&
            a.All(char.IsLetter) && b.All(char.IsLetter))
        {
            var reversed = b + "-" + a;
            if (snapshot.ExactExpressionNodes.TryGetValue(reversed, out var match) &&
                snapshot.NodesBySourceId[match] is { Level: 0 } node && node.BracketSynonyms.Contains(reversed))
            {
                id = match;
                return true;
            }
        }
        // 部位与炎性性质必须同时出现；不把带“包块”等附加性质的描述压缩为炎。
        if (text.Length > 5 && text.EndsWith("的炎性情况", StringComparison.Ordinal))
            return snapshot.NormalizedExpressionNodes.TryGetValue(text[..^5] + "炎", out id);
        // “副”结构只补部位通名，不扩大到其他形态或方位。
        if (text.Length == 2 && text.StartsWith('副') &&
            snapshot.NormalizedExpressionNodes.TryGetValue(text + "骨", out var bone) &&
            snapshot.NodesBySourceId[bone].CleanNameZh == text[1..] + "骨")
        {
            id = bone;
            return true;
        }
        return false;
    }

    // 中外文并列时，外文必须是同一索引根的完整人名。拒绝已知中文异码或无关说明。
    private static bool TryBilingualName(string text, IcdKnowledgeSnapshot snapshot, out int id)
    {
        id = 0;
        var open = text.IndexOf('[');
        if (open >= 3 && text.EndsWith(']') && text[..open].All(c => c is >= '一' and <= '龥'))
        {
            var chinese = text[..open];
            var foreign = text[(open + 1)..^1];
            if (foreign.Length < 4 || !char.IsAsciiLetterUpper(foreign[0]) ||
                !snapshot.NormalizedExpressionNodes.TryGetValue(foreign, out var match)) return false;
            var node = snapshot.NodesBySourceId[match];
            var suffix = foreign.EndsWith('病') ? "病" : "综合征";
            if (node.Level != 0 || !foreign.EndsWith(suffix, StringComparison.Ordinal) ||
                !chinese.EndsWith(suffix, StringComparison.Ordinal) ||
                !node.CleanNameZh.StartsWith(chinese[0]) ||
                node.OriginalNameEn?.Replace('’', '\'').StartsWith(foreign[..^suffix.Length] + "'s ", StringComparison.Ordinal) != true ||
                (snapshot.NormalizedExpressionNodes.TryGetValue(chinese, out var other) && other != match) ||
                (snapshot.ExactExpressionNodes.TryGetValue(chinese, out other) && other != match)) return false;
            id = match;
            return true;
        }

        // 药物缩写和应答型只作复核限定。病与综合征互查要求同名英文人名根及中文括注。
        var split = text.IndexOf("无应答型", StringComparison.Ordinal);
        if (split is < 2 or > 10 || !text[..split].All(char.IsAsciiLetterUpper) ||
            !text.EndsWith('病') || text.Length < split + 7) return false;
        var disease = text[(split + 4)..];
        if (!snapshot.RootNodesByTerm.TryGetValue(disease[..^1] + "综合征", out var roots) || roots.Length != 1 ||
            snapshot.RootNodesByTerm.ContainsKey(disease) || snapshot.ExactExpressionNodes.ContainsKey(disease) ||
            snapshot.NormalizedExpressionNodes.ContainsKey(disease)) return false;
        var root = roots[0];
        if (root.CleanNameZh != disease[..^1] + "综合征" || root.BracketSynonyms.IsDefaultOrEmpty ||
            root.OriginalNameEn?.Replace('’', '\'').Contains("'s syndrome ", StringComparison.Ordinal) != true) return false;
        id = root.SourceId;
        return true;
    }

    // 必须同时给出部位、器械和事件。复合部位要求所有分支完整且同码。
    private static bool TryDeviceEvent(string text, IcdKnowledgeSnapshot snapshot, out int id)
    {
        id = 0;
        if (text.Length < 6) return false;
        var action = text[^2..] switch
        {
            "渗漏" or "漏出" => "漏出",
            "错位" or "移位" or "损坏" or "阻塞" => text[^2..],
            _ => null
        };
        if (action is null || !snapshot.RootNodesByTerm.TryGetValue(action, out var roots)) return false;
        var device = text[..^2];
        var site = device switch
        {
            _ when device.EndsWith("装置", StringComparison.Ordinal) => device[..^2],
            _ when device.EndsWith("封堵器", StringComparison.Ordinal) ||
                   device.EndsWith("植入物", StringComparison.Ordinal) ||
                   device.EndsWith("移植物", StringComparison.Ordinal) => device[..^3],
            _ => ""
        };
        if (site.Length < 2) return false;
        var sites = site == "心血管" ? new[] { "心脏", "血管" } : site.Split('和');
        foreach (var root in roots.Where(r => r.CleanNameZh == action))
        foreach (var branch in snapshot.GetChildren(root.SourceId))
        {
            if (branch.CleanNameZh is not ("装置、植入物或移植物" or "装置、移植物或植入物")) continue;
            foreach (var part in sites)
            {
                var matches = snapshot.GetChildren(branch.SourceId).Where(c => c.CleanNameZh == part).ToArray();
                if (part.Length < 2 || matches.Length != 1) return false;
                var node = matches[0];
                if (!node.HasNec || node.DataQualityStatus != "Normal" || node.Codes.IsDefaultOrEmpty ||
                    node.Codes.Any(c => c.IsIncomplete) || node.NodeType == IndexNodeType.RedirectOnly ||
                    (id != 0 && snapshot.NodesBySourceId[id].RawCode != node.RawCode)) return false;
                id = node.SourceId;
            }
        }
        return id != 0;
    }

    // 取除操作只能落到完整对象根下明确列举“取出”的分支，不从器械推断造口或并发症。
    private static bool TryResolveRemoval(string text, IcdKnowledgeSnapshot snapshot, out int id)
    {
        id = 0;
        if (text.Length < 5) return false;
        var device = text[..2] is "取除" or "取出" or "拔除" ? text[2..] :
            text[^2..] is "取除" or "取出" or "拔除" ? text[..^2] : "";
        if (device.Length == 0) return false;
        if (device.EndsWith("节育器", StringComparison.Ordinal))
            device = device[..^3] + "避孕装置";
        if (!snapshot.RootNodesByTerm.TryGetValue(device, out var roots)) return false;
        foreach (var root in roots.Where(r => r.CleanNameZh == device))
        foreach (var child in snapshot.GetChildren(root.SourceId))
        {
            if (!child.CleanNameZh.Split('、').Contains("取出")) continue;
            if (id != 0) return false;
            id = child.SourceId;
        }
        return id != 0;
    }

    // 残端修整只接受明确的肢体部位；不把普通修整、残端状态或疼痛解释为再建。
    private static bool TryResolveReconstruction(string text, IcdKnowledgeSnapshot snapshot, out int id)
    {
        id = 0;
        var revision = text.EndsWith("残端修整", StringComparison.Ordinal) ||
            text.EndsWith("残端成形", StringComparison.Ordinal);
        if (!revision && !text.EndsWith("后整形", StringComparison.Ordinal)) return false;
        var prefix = revision ? text[..^4] : text[..^3];
        if (revision && prefix is not ("上肢" or "下肢")) return false;
        var site = prefix switch
        {
            _ when revision => prefix,
            _ when prefix.EndsWith("外伤", StringComparison.Ordinal) => prefix[..^2],
            _ when prefix.EndsWith("再造术", StringComparison.Ordinal) ||
                   prefix.EndsWith("矫形术", StringComparison.Ordinal) => prefix[..^3],
            _ when prefix.EndsWith('术') => prefix[..^1],
            _ => ""
        };
        var region = site switch
        {
            "颌面" or "面部" or "头皮" or "耳" or "头部" or "颈部" => "头和颈",
            "胸部" or "腹部" or "背部" or "腰部" => "躯干",
            "上肢" or "下肢" or "乳房" or "躯干" => site,
            _ => null
        };
        if (region is null || !snapshot.RootNodesByTerm.TryGetValue("外科手术", out var roots)) return false;
        foreach (var root in roots)
        foreach (var branch in snapshot.GetChildren(root.SourceId))
        {
            if (branch.CleanNameZh != "再建") continue;
            foreach (var child in snapshot.GetChildren(branch.SourceId))
            {
                if (child.CleanNameZh != region) continue;
                if (id != 0) return false;
                id = child.SourceId;
            }
        }
        return id != 0;
    }

    private static List<IndexMatchPath> ExpandRedirectTriggers(
        ref int pathSeq,
        List<(List<PathNodeStep> Chain, HashSet<string> Remaining, HashSet<string> SoftConsumed, IndexNodeRuntime Node, List<string> Warnings, List<RedirectStepDto> RedirChain)> triggers,
        List<IndexMatchPath> directPaths,
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        MatchingLimitsOptions limits,
        HashSet<string> allConsumableTokens)
    {
        var results = new List<IndexMatchPath>();
        var visitedEdgeTargets = new HashSet<(int FromId, int ToId)>();
        var triggerQueue = new Queue<(List<PathNodeStep> Chain, HashSet<string> Remaining, HashSet<string> SoftConsumed, IndexNodeRuntime Node, List<string> Warnings, List<RedirectStepDto> RedirChain)>(triggers);
        var processedTriggers = 0;

        while (triggerQueue.Count > 0 && processedTriggers < 64)
        {
            processedTriggers++;
            var (baseChain, baseRem, baseSoft, srcNode, baseWarnings, baseRedir) = triggerQueue.Dequeue();
            if (baseRedir.Count >= limits.MaxRedirectDepth) continue;

            foreach (var edge in snapshot.GetRedirects(srcNode.SourceId))
            {
                if (edge.TargetKind != "InternalNode" || !edge.TargetSourceId.HasValue)
                    continue;
                // 受控两跳约束：上一跳为 See 时仅允许跟随运行时热兼容注入的 SeeAlso 边（如 裂伤 -> See -> 撕裂伤 -> SeeAlso -> 伤口，开放性），防止多跳漂移。
                if (baseRedir.Count > 0 && baseRedir[^1].RedirectType == RedirectType.See &&
                    !(edge.RedirectType == RedirectType.SeeAlso && edge.Id < -1000000))
                    continue;

                var isSeeAlso = edge.RedirectType == RedirectType.SeeAlso;
                var effectiveRemaining = baseRem
                    .Where(t => !baseSoft.Contains(t))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);
                var hasExplicitTestEvidence = parseResult.TestEvidences.Any(te =>
                    te.Status is ClinicalAssertionStatus.PresentPositive or ClinicalAssertionStatus.PresentNegative);
                var hasUnresolvedModifiers = parseResult.UnmappedModifiers.Count > 0;

                // 另见(SeeAlso)收缩 1A：已在当前主导词下钻至明确修饰词子节点(Level>=1)、带真实编码，
                // 且扣除软消费后已无未消费词元、无未映射修饰词、无显式检验阴阳性证据时，不必再跳转另见
                if (isSeeAlso && srcNode.Level >= 1 && !srcNode.Codes.IsDefaultOrEmpty &&
                    effectiveRemaining.Count == 0 && !hasUnresolvedModifiers && !hasExplicitTestEvidence)
                    continue;

                // 另见(SeeAlso)收缩 1B：同一起点主导词下的直接路径（无转引）已同时覆盖当前链已消费词元与全部剩余词元
                if (isSeeAlso && srcNode.Level >= 1 && !srcNode.Codes.IsDefaultOrEmpty &&
                    effectiveRemaining.Count > 0 && !hasExplicitTestEvidence && baseChain.Count > 0)
                {
                    var leadRootId = baseChain[0].SourceId;
                    var baseConsumed = allConsumableTokens
                        .Where(t => !baseRem.Contains(t) || baseSoft.Contains(t))
                        .ToList();
                    var solvedInSameLeadTree = directPaths.Any(dp =>
                        dp.RedirectChain.Count == 0 &&
                        dp.InitialSemanticStatus == PathSemanticStatus.Valid &&
                        dp.Nodes.Count > 0 &&
                        dp.Nodes[0].SourceId == leadRootId &&
                        baseConsumed.All(t => dp.ConsumedTokens.Contains(t, StringComparer.OrdinalIgnoreCase)) &&
                        effectiveRemaining.All(t => dp.ConsumedTokens.Contains(t, StringComparer.OrdinalIgnoreCase)));
                    if (solvedInSameLeadTree)
                        continue;
                }

                if (!visitedEdgeTargets.Add((srcNode.SourceId, edge.TargetSourceId.Value)))
                    continue;
                if (!snapshot.NodesBySourceId.TryGetValue(edge.TargetSourceId.Value, out var targetNode))
                    continue;

                // 若目标节点不是根节点，先构造其从根到目标的真实父链，保证完整可追溯
                var targetPrefix = BacktrackChainFromRoot(targetNode, snapshot);
                if (targetPrefix.Count == 0) continue;

                // 防环：仅阻断直接跳回已走过节点或构成循环的边（如 21647→21697→21647），
                // 允许同一主导词树下不同兄弟分支间的合法转引（如 18793→18960 见 结核，肺 → 18843）
                if (baseChain.Any(b => b.SourceId == targetNode.SourceId))
                    continue;

                var newRedirChain = new List<RedirectStepDto>(baseRedir)
                {
                    new(srcNode.SourceId, edge.RedirectType, edge.RawTargetText, targetNode.SourceId, null)
                };

                var rem = isSeeAlso
                    ? new HashSet<string>(effectiveRemaining, StringComparer.OrdinalIgnoreCase)
                    : new HashSet<string>(baseRem, StringComparer.OrdinalIgnoreCase);
                var soft = new HashSet<string>(baseSoft, StringComparer.OrdinalIgnoreCase);
                foreach (var tn in targetPrefix)
                {
                    if (!snapshot.NodesBySourceId.TryGetValue(tn.SourceId, out var rt)) continue;
                    var tm = MatchNodeTokens(rt, parseResult, rem, snapshot);
                    foreach (var c in tm.HardConsumed) rem.Remove(c);
                    foreach (var sc in tm.SoftConsumed) soft.Add(sc);
                }

                // 在转引目标节点及其子节点继续做一次受控扩展
                var q = new Queue<(List<PathNodeStep> Chain, HashSet<string> Rem, HashSet<string> Soft, List<string> Warn, bool SuppressEmit)>();
                var combinedSteps = new List<PathNodeStep>(baseChain);
                combinedSteps.AddRange(targetPrefix);
                q.Enqueue((combinedSteps, rem, soft, new List<string>(baseWarnings), false));

                var emitted = 0;
                while (q.Count > 0 && emitted < 20)
                {
                    var (curChain, curRem, curSoft, curWarn, suppressEmit) = q.Dequeue();
                    var tailId = curChain[^1].SourceId;
                    if (!snapshot.NodesBySourceId.TryGetValue(tailId, out var tail)) continue;

                    // 只有当尾节点确实消费了诊断要素，或是 See/CurrentTranslation 等强制等价转引目标时才允许直接产码并展开子节点
                    var isRootRedirectLanding = curChain.Count == combinedSteps.Count;
                    var isMandatoryRedirect = edge.RedirectType is RedirectType.See or RedirectType.CurrentTranslation;
                    var tailConsumed = isMandatoryRedirect
                        || MatchNodeTokens(tail, parseResult, allConsumableTokens, snapshot).Any
                        || tail.Level == 0;
                    var seeAlsoGainedToken = !isSeeAlso ||
                        srcNode.Level == 0 ||
                        srcNode.Codes.IsDefaultOrEmpty ||
                        curChain.Count > combinedSteps.Count ||
                        effectiveRemaining.Any(t => !curRem.Contains(t) || (!baseSoft.Contains(t) && curSoft.Contains(t))) ||
                        tail.DataQualityStatus == "Suspect" ||
                        curChain.Any(s => snapshot.NodesBySourceId.TryGetValue(s.SourceId, out var sn) && sn.DataQualityStatus == "Suspect");
                    var extHints = CollectExternalTableHints(tail, snapshot);
                    // SeeAlso 落地在泛化 T14.x 非叶 L0 大树（如 伤口，开放性 T14.1）时禁止停在根码产码，必须继续下钻到具体部位/多处子节点；
                    // SeeAlso 子节点仅携带不完整范围码（如 S05.-）时亦不产码，避免压过精确亚目。
                    var skipGenericSeeAlsoRoot = isSeeAlso && isRootRedirectLanding && !tail.IsLeaf && tail.Level == 0 &&
                                                   tail.Codes.All(c => c.PrimaryCode.StartsWith("T14", StringComparison.OrdinalIgnoreCase));
                    var skipIncompleteSeeAlsoChild = isSeeAlso && !isRootRedirectLanding && tail.Codes.All(c => c.IsIncomplete);
                    if (!suppressEmit && !skipGenericSeeAlsoRoot && !skipIncompleteSeeAlsoChild &&
                        !tail.Codes.IsDefaultOrEmpty && tail.NodeType != IndexNodeType.RedirectOnly &&
                        (!isRootRedirectLanding || tailConsumed) && seeAlsoGainedToken)
                    {
                        var leadName = baseChain[0].CleanNameZh;
                        var built = BuildPath(ref pathSeq, leadName, curChain, newRedirChain, extHints, curWarn, allConsumableTokens, curRem, curSoft, tail, parseResult, snapshot);
                        results.AddRange(built);
                        emitted += built.Count;
                    }

                    // 受控多跳转引：
                    // 1) 「现译名(CurrentTranslation)」等价更名入口落地且无码/纯转引时允许续跳；
                    // 2) 「见(See)」落地节点携带运行时热兼容注入的 SeeAlso 边（如 裂伤 -> 撕裂，撕裂伤 – 另见 伤口，开放性）时允许续跳一层。
                    if (newRedirChain.Count < limits.MaxRedirectDepth && isRootRedirectLanding)
                    {
                        var tailRedirects = snapshot.GetRedirects(tail.SourceId);
                        var allowCurrentTransHop = edge.RedirectType == RedirectType.CurrentTranslation &&
                                                   (tail.NodeType == IndexNodeType.RedirectOnly || tail.Codes.IsDefaultOrEmpty) &&
                                                   !tailRedirects.IsDefaultOrEmpty;
                        var allowSeeToRuntimeSeeAlsoHop = edge.RedirectType == RedirectType.See &&
                                                          !tailRedirects.IsDefaultOrEmpty &&
                                                          tailRedirects.Any(e => e.RedirectType == RedirectType.SeeAlso && e.Id < -1000000);
                        if (allowCurrentTransHop || allowSeeToRuntimeSeeAlsoHop)
                        {
                            triggerQueue.Enqueue((new List<PathNodeStep>(curChain), new HashSet<string>(curRem, StringComparer.OrdinalIgnoreCase), new HashSet<string>(curSoft, StringComparer.OrdinalIgnoreCase), tail, new List<string>(curWarn), newRedirChain));
                        }
                    }

                    foreach (var ch in snapshot.GetChildren(tail.SourceId))
                    {
                        if (curChain.Any(s => s.SourceId == ch.SourceId)) continue;

                        if (ch.NodeType == IndexNodeType.RelationConnector)
                        {
                            var (pass, gateConsumed) = EvaluateRelationGate(ch, parseResult, curRem, snapshot);
                            if (pass)
                            {
                                var nextRem = new HashSet<string>(curRem, StringComparer.OrdinalIgnoreCase);
                                foreach (var tok in gateConsumed) nextRem.Remove(tok);
                                q.Enqueue((new List<PathNodeStep>(curChain) { ToStep(ch, gateConsumed) }, nextRem, new HashSet<string>(curSoft, StringComparer.OrdinalIgnoreCase), new List<string>(curWarn), false));
                            }
                            continue;
                        }

                        var m = MatchChildNode(ch, curChain, parseResult, curRem, snapshot);
                        if (m.Matched)
                        {
                            var nextRem = new HashSet<string>(curRem, StringComparer.OrdinalIgnoreCase);
                            foreach (var tok in m.ConsumedTokens) nextRem.Remove(tok);
                            var nextSoft = new HashSet<string>(curSoft, StringComparer.OrdinalIgnoreCase);
                            foreach (var st in m.SoftTokens) nextSoft.Add(st);
                            var nw = new List<string>(curWarn);
                            nw.AddRange(m.Warnings);
                            var stepDisp = m.ConsumedTokens.Concat(m.SoftTokens).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                            q.Enqueue((new List<PathNodeStep>(curChain) { ToStep(ch, stepDisp) }, nextRem, nextSoft, nw, m.SuppressEmit));
                        }
                    }
                }
            }
        }

        return results;
    }

    private static List<IndexMatchPath> DeduplicateRedirectPaths(
        List<IndexMatchPath> directPaths,
        List<IndexMatchPath> redirectPaths)
    {
        if (redirectPaths.Count == 0) return redirectPaths;

        var directFingerprints = directPaths
            .Where(p => p.RedirectChain.Count == 0)
            .Select(p => $"{string.Join(">", p.Nodes.Select(n => n.SourceId))}|{p.PrimarySubcategoryCode}|{p.SecondaryCode ?? string.Empty}")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var deduped = new List<IndexMatchPath>(redirectPaths.Count);
        var seenRedirectTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // 优先保留强制等价转引（See / CurrentTranslation）及总节点更短的路径
        var ordered = redirectPaths
            .OrderBy(p => p.RedirectChain.Any(r => r.RedirectType is RedirectType.See or RedirectType.CurrentTranslation) ? 0 : 1)
            .ThenBy(p => p.Nodes.Count);

        foreach (var rp in ordered)
        {
            // 仅对 SeeAlso（另见）跨树套壳路径按目标树尾链折叠；保留 See（见）和 CurrentTranslation（现译名）强制等价入口
            var isSeeAlsoOnly = rp.RedirectChain.Count > 0 &&
                                rp.RedirectChain.All(r => r.RedirectType == RedirectType.SeeAlso);
            if (!isSeeAlsoOnly)
            {
                deduped.Add(rp);
                continue;
            }

            var lastRootIdx = -1;
            for (var i = rp.Nodes.Count - 1; i >= 0; i--)
            {
                if (rp.Nodes[i].Level == 0)
                {
                    lastRootIdx = i;
                    break;
                }
            }
            if (lastRootIdx < 0) lastRootIdx = 0;

            var tailSeq = string.Join(">", rp.Nodes.Skip(lastRootIdx).Select(n => n.SourceId));
            var fp = $"{tailSeq}|{rp.PrimarySubcategoryCode}|{rp.SecondaryCode ?? string.Empty}";
            if (directFingerprints.Contains(fp))
                continue;
            if (!seenRedirectTargets.Add(fp))
                continue;

            deduped.Add(rp);
        }

        return deduped;
    }

    private static List<PathNodeStep> MatchOverlappingTerms(OverlappingIndexTerms match, IndexNodeRuntime target,
        DiagnosisParseResult parse, IcdKnowledgeSnapshot snapshot)
    {
        var text = parse.OriginalText.Trim();
        var used = new bool[text.Length];
        var steps = new List<PathNodeStep>();
        foreach (var step in BacktrackChainFromRoot(target, snapshot))
        {
            var node = snapshot.NodesBySourceId[step.SourceId];
            var term = node.Level == 0 ? match.RootTerm : node.CleanNameZh;
            // 编译表述时只允许完整并列项和受控连接词变体。按原文位置核对，节点本名仍用于门控。
            var surface = node.SourceId == target.SourceId ? match.LeafSurface ?? term : term;
            var start = text.IndexOf(surface, StringComparison.Ordinal);
            var last = text.LastIndexOf(surface, StringComparison.Ordinal);
            if (match.Positions is { } positions)
            {
                start = positions[node.Level];
                if (match.Surfaces != null) surface = match.Surfaces[node.Level];
                else if (node.CleanNameZh == "伴有" && !text.AsSpan(start).StartsWith("伴有")) surface = "伴";
                if (!text.AsSpan(start).StartsWith(surface, StringComparison.Ordinal)) return [];
            }
            else if (start >= 0 && start != last)
            {
                // 病原和继发原因位于前半段时，独立主病必须使用后半段的证据。
                if (match.LeafSurface is { } prefix && text.StartsWith(prefix, StringComparison.Ordinal) &&
                    start < prefix.Length && last >= prefix.Length && start == prefix.IndexOf(surface, StringComparison.Ordinal) &&
                    text.IndexOf(surface, prefix.Length, StringComparison.Ordinal) == last) start = last;
                else if (node.Level == 0 && text == (match.LeafSurface ?? target.CleanNameZh) + term) start = last;
                else if (!target.CleanNameZh.StartsWith("伴有", StringComparison.Ordinal) ||
                         start >= text.IndexOf('伴') || last <= text.IndexOf('伴')) return [];
            }
            if (start < 0 ||
                HasUnmentionedObstetricContext(node, parse) || HasCrossPeriodObstetricConflict(term, parse) ||
                snapshot.GetSemanticTags(node.SourceId).Any(t => t.TagCategory is "TestConstraint" or "ClinicalConstraint") ||
                CollectAgeOrNodeConditionWarnings(node, parse).Count > 0) return [];

            // 每一层仍须通过原有匹配门控；完整词仅供当前节点核对，不能流向兄弟分支。
            if (node.NodeType == IndexNodeType.RelationConnector)
            {
                if (match.Positions == null || !EvaluateRelationGate(node, parse, new() { target.CleanNameZh }, snapshot).Pass) return [];
            }
            else if (node.Level > 0)
            {
                // 倒装的复合末项逐段验证，必须全部出现在已定位的原文中，且全部通过子节点匹配。
                var tokens = match.Surfaces != null && term.Contains('，') && !term.StartsWith("伴有") && node.SourceId == target.SourceId
                    ? IndexTermSplitter.SplitCommaSegments(term) : new[] { term };
                if (tokens.Length > 1 && !tokens.All(t => surface.Contains(t, StringComparison.Ordinal))) return [];
                var check = MatchChildNode(node, steps, parse, new(tokens, StringComparer.OrdinalIgnoreCase), snapshot);
                if (!check.Matched || check.SuppressEmit || check.Warnings.Count > 0 || !tokens.All(check.ConsumedTokens.Contains)) return [];
            }
            // 按原文位置记录新增部分，词中重叠时左右两段可分别消费。
            var added = new List<string>();
            for (var i = start; i < start + surface.Length;)
            {
                if (used[i]) { i++; continue; }
                var from = i;
                while (i < start + surface.Length && !used[i]) used[i++] = true;
                added.Add(text[from..i]);
            }
            // 上级括号和下级并列标题可共同证明同一术语，已经消费的字不重复计数。
            if (added.Count == 0 && !(match.Surfaces != null && node.Level > 0 &&
                (surface == match.RootTerm && term.Split('和').Contains(surface) ||
                 node.SourceId == target.SourceId && (term == surface && text.StartsWith("上下") ||
                    term.StartsWith("另一") && surface == "双" + term[2..])))) return [];
            steps.Add(ToStep(node, added));
        }
        return used.All(x => x) ? steps : [];
    }

    private static List<PathNodeStep> BacktrackChainFromRoot(IndexNodeRuntime node, IcdKnowledgeSnapshot snapshot)
    {
        var stack = new Stack<PathNodeStep>();
        var visited = new HashSet<int>();
        var cur = node;
        while (cur is not null)
        {
            if (!visited.Add(cur.SourceId)) return new List<PathNodeStep>();
            stack.Push(ToStep(cur, Array.Empty<string>()));
            if (cur.ParentSourceId == 0) break;
            snapshot.NodesBySourceId.TryGetValue(cur.ParentSourceId, out cur);
        }
        return stack.ToList();
    }

    private static (bool Matched, List<string> ConsumedTokens, List<string> Warnings, bool SuppressEmit) TryMatchAnatomicalParentSite(
        IndexNodeRuntime child,
        List<PathNodeStep> chain,
        DiagnosisParseResult parse,
        HashSet<string> remaining,
        IcdKnowledgeSnapshot snapshot)
    {
        var emptyTokens = new List<string>(0);
        var emptyWarnings = new List<string>(0);
        if (child.Level < 1 || string.IsNullOrWhiteSpace(child.CleanNameZh) || chain.Count == 0 || remaining.Count == 0)
            return (false, emptyTokens, emptyWarnings, false);

        var hasAnyRemainingExplicitSite = false;
        foreach (var e in parse.Entities)
        {
            if (e.Status == ClinicalAssertionStatus.PresentPositive &&
                e.Dimension == "AnatomicalSite" &&
                e.Source != "semantic-inference" &&
                (remaining.Contains(e.SurfaceText) || (!string.IsNullOrWhiteSpace(e.NormalizedValue) && remaining.Contains(e.NormalizedValue))))
            {
                hasAnyRemainingExplicitSite = true;
                break;
            }
        }
        if (!hasAnyRemainingExplicitSite)
            return (false, emptyTokens, emptyWarnings, false);

        var explicitSites = parse.Entities
            .Where(e => e.Status == ClinicalAssertionStatus.PresentPositive &&
                        e.Dimension == "AnatomicalSite" &&
                        e.Source != "semantic-inference")
            .SelectMany(e => new[] { e.SurfaceText, e.NormalizedValue })
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (explicitSites.Count == 0)
            return (false, emptyTokens, emptyWarnings, false);

        static bool NodeMatchesParentSite(IndexNodeRuntime node, string parent)
        {
            if (node.ExpandedVariants.IsDefaultOrEmpty &&
                !node.CleanNameZh.Contains(parent, StringComparison.OrdinalIgnoreCase) &&
                !node.CleanNameZh.Contains('或') &&
                !node.CleanNameZh.Contains('和') &&
                !node.CleanNameZh.Contains('、'))
            {
                return false;
            }

            var headSeg = IndexTermSplitter.SplitCommaSegments(node.CleanNameZh).FirstOrDefault()?.Trim();
            if (!string.IsNullOrWhiteSpace(headSeg))
            {
                if (string.Equals(headSeg, parent, StringComparison.OrdinalIgnoreCase))
                    return true;
                if (IndexTermSplitter.ExpandSegmentsWithSharedPrefix(headSeg)
                    .Any(seg => string.Equals(seg, parent, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }

            if (!node.ExpandedVariants.IsDefaultOrEmpty)
            {
                foreach (var v in node.ExpandedVariants)
                {
                    var vHead = IndexTermSplitter.SplitCommaSegments(v).FirstOrDefault()?.Trim();
                    if (string.IsNullOrWhiteSpace(vHead))
                        continue;
                    if (string.Equals(vHead, parent, StringComparison.OrdinalIgnoreCase) ||
                        IndexTermSplitter.ExpandSegmentsWithSharedPrefix(vHead)
                            .Any(seg => string.Equals(seg, parent, StringComparison.OrdinalIgnoreCase)))
                    {
                        return true;
                    }
                }
            }

            return false;
        }

        var rootId = chain[0].SourceId;
        snapshot.SubtreeModifierTermsByRootId.TryGetValue(rootId, out var rootSubtreeTerms);
        var siblings = snapshot.GetChildren(child.ParentSourceId);

        foreach (var tok in remaining)
        {
            if (!explicitSites.Contains(tok))
                continue;
            if (!AnatomicalSiteHierarchy.TryGetParentSites(tok, out var parentSites) || parentSites.IsDefaultOrEmpty)
                continue;

            // 精确部位优先防线 1：当前主导词子树本身存在精确子部位节点时（如 息肉/麻痹 下有「声带」、结核下有「骶骨」），绝不触发上位回退
            if (rootSubtreeTerms is not null && rootSubtreeTerms.Contains(tok))
                continue;

            // 先判定当前节点是否确实命中某上位部位，命中后再按需检查同级兄弟精确命中（避免对 11051 等大子树每个子节点都扫全兄弟）
            var siblingExactChecked = false;
            var siblingExactMatched = false;

            for (var pIdx = 0; pIdx < parentSites.Length; pIdx++)
            {
                var parent = parentSites[pIdx];
                if (!NodeMatchesParentSite(child, parent))
                    continue;

                if (!siblingExactChecked)
                {
                    siblingExactChecked = true;
                    var singleProbe = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { tok };
                    siblingExactMatched = siblings.Any(sib =>
                        sib.SourceId != child.SourceId &&
                        MatchNodeTokens(sib, parse, singleProbe, snapshot).Any);
                    if (siblingExactMatched)
                        break;
                }

                // 保护：禁止非先天/畸形诊断 via 上位部位回退误坠入 Q 章先天畸形节点（如 39460 脊柱→脊柱裂 Q05.9）
                if (!child.Codes.IsDefaultOrEmpty &&
                    child.Codes.All(c => c.Category3Prefix.StartsWith("Q", StringComparison.OrdinalIgnoreCase)) &&
                    !parse.NormalizedText.Contains("先天", StringComparison.Ordinal) &&
                    !parse.NormalizedText.Contains("畸形", StringComparison.Ordinal) &&
                    !parse.NormalizedText.Contains("发育", StringComparison.Ordinal))
                {
                    continue;
                }

                // 保护：诊断明确包含脊柱内部精细解剖结构词（如 椎管 / 椎间盘）时，禁止「脊柱/脊椎」粗上位回退抢占
                if (parent is "脊柱" or "脊椎" &&
                    (parse.Entities.Any(e => e.Status == ClinicalAssertionStatus.PresentPositive &&
                                             e.NormalizedValue is "椎管" or "椎间盘") ||
                     remaining.Contains("椎管") || remaining.Contains("椎间盘")))
                {
                    continue;
                }

                var excludedByClinicalV2 = !child.Codes.IsDefaultOrEmpty &&
                                           IsParentSiteSubcategoryExcludedByClinicalV2(child, tok, chain, parse, snapshot);
                if (excludedByClinicalV2)
                    continue;

                // 多级上位容器穿透（例如 18885「骨」下挂 18887「脊柱或脊(椎)」）：
                // 存在更细上位子节点时只做容器穿透，不消耗部位词且父节点不产粗略编码（SuppressEmit=true）
                if (pIdx > 0)
                {
                    var hasFinerDescendant = snapshot.GetChildren(child.SourceId).Any(gc =>
                    {
                        for (var fi = 0; fi < pIdx; fi++)
                        {
                            if (NodeMatchesParentSite(gc, parentSites[fi]) &&
                                (gc.Codes.IsDefaultOrEmpty || !IsParentSiteSubcategoryExcludedByClinicalV2(gc, tok, chain, parse, snapshot)))
                            {
                                return true;
                            }
                        }
                        return false;
                    });

                    if (hasFinerDescendant)
                        return (true, emptyTokens, emptyWarnings, true);

                    // 若同级兄弟节点自身已直接匹配更细上位且未被隔离（如「颌」优于「骨」承接「下颌」），抑制较粗上位兄弟
                    var hasFinerSibling = siblings.Any(sib =>
                    {
                        if (sib.SourceId == child.SourceId)
                            return false;
                        for (var fi = 0; fi < pIdx; fi++)
                        {
                            if (NodeMatchesParentSite(sib, parentSites[fi]) &&
                                (sib.Codes.IsDefaultOrEmpty || !IsParentSiteSubcategoryExcludedByClinicalV2(sib, tok, chain, parse, snapshot)))
                            {
                                return true;
                            }
                        }
                        return false;
                    });

                    if (hasFinerSibling)
                        continue;
                }

                var matchWarnings = new List<string>
                {
                    $"解剖上位回退[{tok} → {parent}]命中节点[{child.SourceId}:{child.CleanNameZh}]。"
                };
                if (AnatomicalSiteHierarchy.IsGenderScopedSystemSite(tok) &&
                    !child.CleanNameZh.Contains('男') &&
                    !child.CleanNameZh.Contains('女'))
                {
                    matchWarnings.Add(
                        $"SystemScopeReview: 诊断提及性别限定系统[{tok}]，真实索引按上位类别[{child.CleanNameZh}({child.SourceId})]归类，入库前请结合完整原始诊断、性别及具体受累器官核实。");
                }

                return (
                    true,
                    new List<string> { tok },
                    matchWarnings,
                    false);
            }
        }

        return (false, emptyTokens, emptyWarnings, false);
    }

    /// <summary>
    /// 受控复合条件命名病（Eponym）跨主导词交叉验证：
    /// 当诊断同时明确给定特定病因与特定上位解剖部位（如 脊柱/颈椎/胸椎/腰椎 + 结核 → 波特[Pott]）时，
    /// 允许并发/表现主导词（如 截瘫）进入对应真实命名病子节点，与主病因树路径形成双主导词交叉印证；
    /// 缺少必需解剖部位前提（如未指明脊柱的结核性截瘫或脑结核性截瘫）严禁触发。
    /// </summary>
    private static (bool Matched, List<string> ConsumedTokens, List<string> Warnings) TryMatchContextualEponymNode(
        IndexNodeRuntime child,
        List<PathNodeStep> chain,
        DiagnosisParseResult parse,
        HashSet<string> remaining)
    {
        var emptyTokens = new List<string>(0);
        var emptyWarnings = new List<string>(0);
        if (chain.Count == 0 || child.Level < 1 || string.IsNullOrWhiteSpace(child.CleanNameZh))
            return (false, emptyTokens, emptyWarnings);

        // 规则：波特(Pott) 截瘫/脊柱弯曲 —— 必须同时存在「结核」病因 + 显式「脊柱/椎段」部位 + 剑星双重编码，且非结核主树自身
        if (string.Equals(child.CleanNameZh, "波特", StringComparison.Ordinal) &&
            chain[0].SourceId != 18793 &&
            !child.Codes.IsDefaultOrEmpty &&
            child.Codes.Any(c => c.CodeForm == IcdCodeForm.DaggerStarPair))
        {
            var hasTbCore = parse.Entities.Any(e =>
                e.Status == ClinicalAssertionStatus.PresentPositive &&
                e.Dimension == "CoreDisease" &&
                (e.CanonicalConceptId.StartsWith("TB_", StringComparison.Ordinal) ||
                 string.Equals(e.NormalizedValue, "结核", StringComparison.Ordinal)));
            if (!hasTbCore)
                return (false, emptyTokens, emptyWarnings);

            var spinalSites = parse.Entities
                .Where(e => e.Status == ClinicalAssertionStatus.PresentPositive &&
                            e.Dimension == "AnatomicalSite" &&
                            e.Source != "semantic-inference" &&
                            AnatomicalSiteHierarchy.IsSpinalSite(e.NormalizedValue))
                .ToList();
            if (spinalSites.Count == 0)
                return (false, emptyTokens, emptyWarnings);

            var consumed = new List<string>();
            foreach (var tok in new[] { "结核", "结核性" })
            {
                if (remaining.Contains(tok))
                    consumed.Add(tok);
            }
            foreach (var sp in spinalSites)
            {
                if (remaining.Contains(sp.SurfaceText))
                    consumed.Add(sp.SurfaceText);
                if (!string.Equals(sp.NormalizedValue, sp.SurfaceText, StringComparison.OrdinalIgnoreCase) &&
                    remaining.Contains(sp.NormalizedValue))
                    consumed.Add(sp.NormalizedValue);
            }

            var siteSummary = string.Join("/", spinalSites.Select(s => s.SurfaceText).Distinct(StringComparer.Ordinal));
            var warnings = new List<string>
            {
                $"CrossValidationPathNote: 经[{chain[0].SourceId}:{chain[0].CleanNameZh} → {child.SourceId}:波特]受控复合命名映射（{siteSummary}+结核→Pott）交叉印证相同双重编码，不改写原诊断解剖描述。"
            };
            return (true, consumed, warnings);
        }

        return (false, emptyTokens, emptyWarnings);
    }

    private static bool TryMatchLymphNodeSiteFallback(
        IndexNodeRuntime child,
        DiagnosisParseResult parse,
        HashSet<string> remaining,
        IcdKnowledgeSnapshot snapshot)
    {
        if (child.Level < 1 || string.IsNullOrWhiteSpace(child.CleanNameZh) || !remaining.Contains("淋巴"))
            return false;

        var hasExplicitLymphSite = parse.Entities.Any(e =>
            e.Status == ClinicalAssertionStatus.PresentPositive &&
            e.Dimension == "AnatomicalSite" &&
            e.NormalizedValue.Equals("淋巴", StringComparison.Ordinal));
        if (!hasExplicitLymphSite)
            return false;

        if (child.CleanNameZh.Contains("淋巴管", StringComparison.Ordinal))
            return false;

        var isLymphNodeTarget = IndexTermSplitter.ExpandSegmentsWithSharedPrefix(child.CleanNameZh)
            .Any(seg => seg is "淋巴结" or "淋巴腺");
        if (!isLymphNodeTarget)
            return false;

        var hasSiblingExactLymph = snapshot.GetChildren(child.ParentSourceId).Any(sib =>
            sib.SourceId != child.SourceId &&
            IsDirectOrSegmentMatch(sib.CleanNameZh, "淋巴", parse));
        return !hasSiblingExactLymph;
    }

    /// <summary>
    /// 数据驱动隔离校验：若同一 3 位类目下国临 V2.0 已把精确子部位(如「声带」)专属划归至其他明确亚目(如 J38.3)，
    /// 而当前上位回退落点亚目(如 J38.7 喉其他疾病)在国临 V2.0 中完全不包含该子部位词条，则禁止误降级回退。
    /// 反之若目标亚目(如 A15.5/A16.4/J38.4)本身即包含该子部位词条，则合法放行。
    /// </summary>
    private static bool IsParentSiteSubcategoryExcludedByClinicalV2(
        IndexNodeRuntime child,
        string childSiteToken,
        List<PathNodeStep> chain,
        DiagnosisParseResult parse,
        IcdKnowledgeSnapshot snapshot)
    {
        if (child.Codes.IsDefaultOrEmpty)
            return false;

        var leadHead = chain.Count > 0
            ? IndexTermSplitter.SplitCommaSegments(chain[0].CleanNameZh).FirstOrDefault()?.Trim()
            : null;
        var hasDiagAcquired = parse.NormalizedText.Contains("后天", StringComparison.Ordinal);

        foreach (var code in child.Codes)
        {
            var targetSubcat = code.SubcategoryPrefix;
            var cat3 = code.Category3Prefix;
            if (cat3.Length < 3 || !snapshot.ClinicalByCategory3.TryGetValue(cat3, out var catClinicals))
                continue;

            var siteClinicals = catClinicals
                .Where(c => c.CleanDiseaseName.Contains(childSiteToken, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (siteClinicals.Count == 0)
                continue;

            var targetSubcatHasSite = siteClinicals.Any(c =>
                string.Equals(c.SubcategoryPrefix, targetSubcat, StringComparison.OrdinalIgnoreCase));
            if (!targetSubcatHasSite)
                return true;

            // 主词 + 子部位联合校验（如 M43.0 专属含「颈/胸/腰椎滑脱」，而 M43.1 仅含「前移」或「后天性腰椎滑脱」）：
            // 若诊断未提「后天」且同 3 位类目下已有其他亚目直接匹配「主词+子部位」，禁止越界抢占
            if (!string.IsNullOrWhiteSpace(leadHead) && leadHead.Length >= 2)
            {
                var jointClinicals = siteClinicals
                    .Where(c => c.CleanDiseaseName.Contains(leadHead, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (jointClinicals.Count > 0)
                {
                    var targetJoint = jointClinicals
                        .Where(c => string.Equals(c.SubcategoryPrefix, targetSubcat, StringComparison.OrdinalIgnoreCase))
                        .ToList();
                    if (targetJoint.Count == 0)
                        return true;

                    if (!hasDiagAcquired &&
                        targetJoint.All(c => c.CleanDiseaseName.Contains("后天", StringComparison.Ordinal)) &&
                        jointClinicals.Any(c =>
                            !string.Equals(c.SubcategoryPrefix, targetSubcat, StringComparison.OrdinalIgnoreCase) &&
                            !c.CleanDiseaseName.Contains("后天", StringComparison.Ordinal)))
                    {
                        return true;
                    }
                }
            }
        }

        return false;
    }

    private static List<string> TryMatchCompositeRemainingTokens(
        IndexNodeRuntime child,
        DiagnosisParseResult parse,
        HashSet<string> remaining)
    {
        if (child.NodeType == IndexNodeType.RelationConnector || remaining.Count < 2)
            return new List<string>(0);

        if (child.ExpandedVariants.IsDefaultOrEmpty)
        {
            var directHitCount = 0;
            foreach (var remTok in remaining)
            {
                if (remTok.Length >= 2 && child.CleanNameZh.Contains(remTok, StringComparison.OrdinalIgnoreCase))
                {
                    directHitCount++;
                    if (directHitCount >= 2) break;
                }
            }
            if (directHitCount < 2)
                return new List<string>(0);
        }

        var negatedTokens = parse.Entities
            .Where(e => e.Status == ClinicalAssertionStatus.PresentNegative)
            .SelectMany(e => new[] { e.SurfaceText, e.NormalizedValue })
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        if (negatedTokens.Count > 0 && !child.CleanNameZh.StartsWith("非", StringComparison.Ordinal))
        {
            if (negatedTokens.Any(nt => child.CleanNameZh.Contains(nt, StringComparison.OrdinalIgnoreCase)))
                return new List<string>(0);
        }

        var remList = remaining
            .Where(t => !string.IsNullOrWhiteSpace(t) && t.Length >= 2)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (remList.Count < 2)
            return new List<string>(0);

        var candidateSegs = new List<string>();
        var commaSegs = IndexTermSplitter.SplitCommaSegments(child.CleanNameZh);
        // 若倒装复合节点首段为明确单字解剖部位（如「腰，结核性」的「腰」）且诊断全文未提及该部位，禁止次要段绕过首段拼合
        var blockSecondaryByMissingSingleSiteHead =
            commaSegs.Length >= 2 &&
            SingleCharSiteSet.Contains(commaSegs[0]) &&
            !parse.NormalizedText.Contains(commaSegs[0], StringComparison.Ordinal);
        if (blockSecondaryByMissingSingleSiteHead)
        {
            candidateSegs.Add(commaSegs[0]);
        }
        else
        {
            foreach (var seg in commaSegs)
                candidateSegs.Add(seg);
        }
        if (!child.ExpandedVariants.IsDefaultOrEmpty)
        {
            foreach (var v in child.ExpandedVariants)
                candidateSegs.Add(v);
        }

        foreach (var seg in candidateSegs.Where(s => s.Length is >= 3 and <= 12).Distinct(StringComparer.Ordinal))
        {
            var segHanChars = new HashSet<char>();
            foreach (var ch in seg)
            {
                if (ch >= '\u4e00' && ch <= '\u9fff' && ch != '的')
                    segHanChars.Add(ch);
            }
            if (segHanChars.Count < 3) continue;

            var matched = remList
                .Where(tok => seg.Contains(tok, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (matched.Count < 2) continue;

            var coveredChars = new HashSet<char>();
            foreach (var tok in matched)
            {
                foreach (var ch in tok)
                {
                    if (ch >= '\u4e00' && ch <= '\u9fff' && ch != '的')
                        coveredChars.Add(ch);
                }
            }

            if (segHanChars.IsSubsetOf(coveredChars))
                return matched;
        }

        return new List<string>(0);
    }

    private static (bool Pass, List<string> Consumed) EvaluateRelationGate(
        IndexNodeRuntime node,
        DiagnosisParseResult parse,
        HashSet<string> remaining,
        IcdKnowledgeSnapshot snapshot)
    {
        var tags = snapshot.GetSemanticTags(node.SourceId);
        var relTag = tags.FirstOrDefault(t => t.TagCategory == "RelationConnector")?.TagValue;

        if (relTag == "CausedBy" || node.CleanNameZh is "由于" or "由")
        {
            var hasCause = parse.Relations.Any(r => r.RelationType == "CAUSED_BY")
                           || parse.Entities.Any(e => e.Dimension is "Pathogen" or "PathogenSubtype" or "Etiology");
            if (hasCause)
                return (true, new List<string>());

            // 放宽通用因果连接词：若诊断文本含因果词（引起的/所致的/导致）或仍有未消费修饰词且「由于」子节点可匹配其中要素，允许穿透
            var hasCausalHint = parse.NormalizedText.Contains("引起", StringComparison.Ordinal)
                                || parse.NormalizedText.Contains("所致", StringComparison.Ordinal)
                                || parse.NormalizedText.Contains("导致", StringComparison.Ordinal)
                                || remaining.Count > 0;
            if (hasCausalHint)
            {
                var childHit = snapshot.GetChildren(node.SourceId).Any(ch =>
                    ch.NodeType != IndexNodeType.RelationConnector &&
                    remaining.Any(r => IsDirectOrSegmentMatch(ch.CleanNameZh, r, parse)));
                if (childHit)
                    return (true, new List<string>());
            }
            return (false, new List<string>());
        }

        if (relTag == "With" || node.CleanNameZh is "伴有" or "伴" or "并发")
        {
            var hasWith = parse.Entities.Count >= 2 ||
                          parse.Relations.Any(r => r.RelationType is "CAUSED_BY" or "HAS_RESISTANCE" or "COMPLICATED_BY") ||
                          parse.NormalizedText.Contains("合并", StringComparison.Ordinal) ||
                          parse.NormalizedText.Contains("并发", StringComparison.Ordinal);
            return (hasWith, new List<string>());
        }

        if (relTag == "ConfirmedBy" || node.CleanNameZh == "确定的")
        {
            var hasPosTest = parse.TestEvidences.Any(t => t.Status == ClinicalAssertionStatus.PresentPositive);
            return (hasPosTest, new List<string>());
        }

        return (false, new List<string>());
    }

    private static (bool Matched, List<string> ConsumedTokens, List<string> SoftTokens, List<string> Warnings, bool SuppressEmit) MatchChildNode(
        IndexNodeRuntime child,
        List<PathNodeStep> chain,
        DiagnosisParseResult parse,
        HashSet<string> remaining,
        IcdKnowledgeSnapshot snapshot,
        bool allowDiseaseCompoundStem = false)
    {
        var tags = snapshot.GetSemanticTags(child.SourceId);
        var warnings = new List<string>();
        var emptySoft = new List<string>(0);

        if (chain.Count == 1 && chain[0].CleanNameZh == "问题")
        {
            var support = AssessOrdinaryProblemTopic(child, parse, snapshot);
            if (support == OrdinaryProblemTopicSupport.DeniedOnly &&
                !HasPlainProblemChoiceArm(parse, child, snapshot))
                return (false, [], emptySoft, warnings, false);
            if (support == OrdinaryProblemTopicSupport.ChoiceOnly)
                warnings.Add("原文以「或」并列其他问题的主题，当前上位路径仅供复核，不能确认该主题。");
        }

        // Do not generate a residual child with another topic's explicitly bound “其他”.
        if (chain.Count > 0 && IsProblemOtherNec(child, chain[0].CleanNameZh, snapshot) &&
            !HasOtherProblemEvidence(parse, chain, chain.Count, snapshot))
            return (false, [], emptySoft, warnings, false);

        // 病原体分型只属于对应疾病或病原体，不能在其他父节点下作为同形独立事件使用。
        if (remaining.Contains(child.CleanNameZh) &&
            parse.Entities.Any(e => e.Source == "index-pathogen-subtype" &&
                (e.NormalizedValue == child.CleanNameZh || e.SurfaceText == child.CleanNameZh)) &&
            !parse.Entities.Any(e => e.Dimension == "Pathogen" && e.Status == ClinicalAssertionStatus.PresentPositive &&
                (e.NormalizedValue == chain.LastOrDefault()?.CleanNameZh ||
                 e.NormalizedValue + "病" == chain.LastOrDefault()?.CleanNameZh)))
            return (false, [], emptySoft, warnings, false);

        // 孕产期主干节点交叉隔离：仅在诊断显式涉及「妊娠」或「产褥」且处于「感染(11051)」主树下互相隔离，绝不拦截普通产科节点
        if (chain.Count > 0 && chain[0].SourceId == 11051 &&
            HasCrossPeriodObstetricConflict(child.CleanNameZh, parse))
            return (false, new List<string>(), emptySoft, warnings, false);

        // 检查临床约束标签：WoundSiteRequired（如 手术后伤口 / 手术伤口 / 伤口感染）
        if (tags.Any(t => t.TagCategory == "ClinicalConstraint" && t.TagValue == "WoundSiteRequired"))
        {
            var hasWound = parse.Relations.Any(r => r.RelationType == "LOCATED_AT_WOUND");
            if (!hasWound)
                return (false, new List<string>(), emptySoft, warnings, false);
            if (HasUnmentionedObstetricContext(child, parse))
                return (false, new List<string>(), emptySoft, warnings, false);
            return (true, new List<string> { "手术切口", "手术伤口", "伤口感染", "切口感染" }.Where(remaining.Contains).ToList(), emptySoft, warnings, false);
        }

        // 检查测试约束标签（结核等检查分叉节点）
        var testTag = tags.FirstOrDefault(t => t.TagCategory == "TestConstraint")?.TagValue;
        if (testTag is null && child.CleanNameZh == "伴有细菌学和组织学证实")
        {
            testTag = "BacteriologicalOrHistologicalConfirmed";
        }
        else if (testTag is null && child.CleanNameZh == "被未特指的方法")
        {
            testTag = "UnspecifiedMethodConfirmed";
        }
        if (testTag is not null)
        {
            var tm = MatchTestConstraintNode(child, testTag, parse, remaining);
            return (tm.Matched, tm.ConsumedTokens, emptySoft, tm.Warnings, false);
        }

        // 特殊连接词节点（无 RelationConnector 标签但本身承担路径结构，如 2200 操作后 / 24533 抗生素，按照菌株 / 2668 外科操作 / 11068 对抗生素耐药的菌株）
        if (child.CleanNameZh == "操作后" && parse.Relations.Any(r => r.RelationType == "FOLLOWING_PROCEDURE"))
            return (true, new List<string> { "操作后" }.Where(remaining.Contains).ToList(), emptySoft, warnings, false);

        if (child.CleanNameZh == "外科操作" && parse.Relations.Any(r => r.RelationType is "FOLLOWING_PROCEDURE" or "LOCATED_AT_WOUND" or "CAUSED_BY_PROCEDURE"))
            return (true, new List<string> { "操作后", "手术后" }.Where(remaining.Contains).ToList(), emptySoft, warnings, false);

        if (child.CleanNameZh == "见于" && child.RawCode is null && parse.Entities.Any(e => e.Dimension == "Pathogen"))
            return (true, new List<string>(), emptySoft, warnings, false);

        if (child.CleanNameZh == "传染病" && child.HasNec &&
            parse.Entities.Any(e => e.Dimension == "Pathogen" && remaining.Contains(e.SurfaceText)))
        {
            var hasSpecificSibling = snapshot.GetChildren(child.ParentSourceId)
                .Any(sib => sib.SourceId != child.SourceId && MatchNodeTokens(sib, parse, remaining, snapshot).Any);
            if (!hasSpecificSibling)
            {
                warnings.Add($"节点{child.SourceId}({child.CleanNameZh} NEC)为通用传染病星号占位，可与具体传染病主码对照核验。");
                return (true, new List<string>(), emptySoft, warnings, false);
            }
        }

        if ((child.CleanNameZh.Contains("抗生素耐药", StringComparison.Ordinal) || child.CleanNameZh.Contains("抗生素", StringComparison.Ordinal))
            && parse.Entities.Any(e => e.Dimension == "DrugResistance"))
        {
            return (true, new List<string> { "单耐药", "多耐药", "耐多药", "广泛耐药", "耐药" }.Where(remaining.Contains).ToList(), emptySoft, warnings, false);
        }

        var hasOtherSpecified = parse.Entities.Any(e => e.CanonicalConceptId == "MOD_OTHER_SPECIFIED")
                                && (remaining.Contains("其他特指") || remaining.Contains("其他特指的") || remaining.Contains("其他的") ||
                                    remaining.Contains("其他形式的") || remaining.Contains("其他形式"));
        if (hasOtherSpecified && IsOtherSpecifiedTargetNode(child, snapshot))
        {
            var consumedOther = new[] { "其他特指", "其他特指的", "其他的", "其他形式的", "其他形式" }.Where(remaining.Contains).ToList();
            return (true, consumedOther, emptySoft, warnings, false);
        }
        // 裸「其他」修饰（如「在肩和上臂水平的其他神经损伤」「髋和大腿其他浅表损伤」）：
        // 仅在深层特指 NEC 节点且存在独立「其他」（排除仅出现「和其他」并列定语或「其他未特指/不伴其他/多处/多发/其他并发症」语境）时放行。
        if (chain.Count >= 2 &&
            child.CleanNameZh == "特指的" &&
            child.HasNec &&
            (HasStandaloneOtherQualifier(parse.NormalizedText) ||
             HasExplicitOtherChoiceArm(parse, chain, chain.Count, snapshot)) &&
            !parse.NormalizedText.Contains("不伴其他", StringComparison.Ordinal) &&
            !parse.NormalizedText.Contains("无其他", StringComparison.Ordinal) &&
            !parse.NormalizedText.Contains("其他未特指", StringComparison.Ordinal) &&
            !parse.NormalizedText.Contains("其他和未特指", StringComparison.Ordinal) &&
            !parse.NormalizedText.Contains("其他并发症", StringComparison.Ordinal) &&
            !parse.NormalizedText.Contains("多处", StringComparison.Ordinal) &&
            !parse.NormalizedText.Contains("多发", StringComparison.Ordinal) &&
            !snapshot.GetRedirects(child.SourceId).Any(e => e.TargetKind == "ExternalTable"))
        {
            return (true, new List<string>(), emptySoft, warnings, false);
        }

        // 「不定型/未特指」病原体未分型 → 放行「特指的 NEC」占位分支（如 11843 －－特指的 NEC A03.8）。
        // 必须置于下方通用「特指的 NEC」条件候选分支之前，否则会被其先行拦截。
        // 前提：诊断显式含「不定型」类词元，且存在已识别但未分型的病原体；
        // 命中后消费「不定型」词元，避免其滞留为未映射修饰词。
        if (child.CleanNameZh.StartsWith("特指的", StringComparison.Ordinal) &&
            child.CleanNameZh != "特指的临床表现" &&
            child.HasNec)
        {
            var unspecifiedTokens = new[] { "不定型", "未特指", "未分型" }
                .Where(remaining.Contains).ToList();
            var hasUnspecifiedMarker = parse.Entities.Any(e =>
                e.CanonicalConceptId == "MOD_UNSPECIFIED_TYPE" ||
                e.NormalizedValue is "不定型" or "未特指" or "未分型");
            var hasUntypedPathogen = parse.Entities.Any(e =>
                e.Dimension is "Pathogen" or "PathogenSubtype") &&
                !parse.Entities.Any(x => x.Dimension == "PathogenSubtype" &&
                                         x.CanonicalConceptId.StartsWith("SUB_", StringComparison.Ordinal));

            if (hasUnspecifiedMarker && unspecifiedTokens.Count > 0 && hasUntypedPathogen)
            {
                // 诊断已显式标注菌种未分型（不定型/未特指），且无亚型实体冲突，
                // 该 NEC 占位分支即本诊断的确定性落点，不再按需人工核验的模糊条件处理。
                warnings.Add($"UnspecifiedTypeMatched: 节点{child.SourceId}({child.CleanNameZh})承接诊断显式「{string.Join(",", unspecifiedTokens)}」病原体未分型标注，按未特指占位确定性匹配。");
                return (true, unspecifiedTokens, emptySoft, warnings, false);
            }
        }

        var hasOtherSpec = parse.Entities.Any(e => e.CanonicalConceptId == "MOD_OTHER_SPECIFIED");
        var specificPathogens = PathogenSpecificityHelper.GetSpecificPathogens(parse);

        // 泛化三模式统一门控 A：存在 Tier 1 明确具体病原体、当前节点为病原体语境「特指 NEC」、
        // 且祖先链未专属命中 & 同层兄弟无专属节点 & TaxonClass 一致 → 归类至特指 NEC（软消费病原体以便继续下钻细化大类 NEC 子节点）
        if (!hasOtherSpec &&
            specificPathogens.Count > 0 &&
            PathogenSpecificityHelper.IsPathogenSpecifiedNecNode(child))
        {
            snapshot.NodesBySourceId.TryGetValue(child.ParentSourceId, out var parentNode);
            if (PathogenSpecificityHelper.IsPathogenContextSpecifiedNecNode(child, parentNode, chain, snapshot) &&
                !PathogenSpecificityHelper.HasSpecificPathogenMatchedInAncestors(chain, specificPathogens, snapshot) &&
                !HasSpecificPathogenSibling(child.ParentSourceId, child.SourceId, specificPathogens, parse, snapshot))
            {
                var reqTaxon = PathogenSpecificityHelper.ResolveSpecifiedNecRequiredTaxon(child, parentNode);
                var matchedSpecs = reqTaxon is null
                    ? specificPathogens
                    : specificPathogens
                        .Where(p => string.Equals(p.TaxonClass, reqTaxon, StringComparison.OrdinalIgnoreCase))
                        .ToList();

                if (matchedSpecs.Count > 0)
                {
                    var softSpecs = matchedSpecs
                        .SelectMany(p => new[] { p.SurfaceText, p.NormalizedValue })
                        .Where(t => !string.IsNullOrWhiteSpace(t) && remaining.Contains(t))
                        .Distinct(StringComparer.OrdinalIgnoreCase)
                        .ToList();
                    warnings.Add($"UnlistedPathogenSpecifiedNec: 具体病原体[{string.Join("/", matchedSpecs.Select(p => p.SurfaceText).Distinct(StringComparer.OrdinalIgnoreCase))}]在当前疾病索引树无专属节点，经节点{child.SourceId}({child.CleanNameZh} NEC)归类至特指NEC分支，请核验分类表定义。");
                    return (true, new List<string>(), softSpecs, warnings, false);
                }
            }
        }

        // 泛化门控 B：空编码「特指的/特指」中间桥接节点（覆盖 细菌/病毒/真菌/原虫 NEC 子分支）
        if (child.CleanNameZh is "特指的" or "特指" &&
            string.IsNullOrWhiteSpace(child.RawCode) &&
            !child.HasNec &&
            !hasOtherSpec &&
            !(chain.Count > 0 && chain[0].SourceId == 11051))
        {
            var necChildren = snapshot.GetChildren(child.SourceId)
                .Where(gc => gc.HasNec && PathogenSpecificityHelper.ResolveGenericTaxonNodeClass(gc) is not null)
                .ToList();
            if (necChildren.Count > 0)
            {
                var childTaxons = necChildren
                    .Select(PathogenSpecificityHelper.ResolveGenericTaxonNodeClass)
                    .Where(t => t is not null)
                    .Cast<string>()
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var matchingSpecs = specificPathogens
                    .Where(p => !string.IsNullOrWhiteSpace(p.TaxonClass) && childTaxons.Contains(p.TaxonClass!))
                    .ToList();

                if (matchingSpecs.Count > 0 &&
                    !PathogenSpecificityHelper.HasSpecificPathogenMatchedInAncestors(chain, specificPathogens, snapshot) &&
                    !HasSpecificPathogenSibling(child.ParentSourceId, child.SourceId, matchingSpecs, parse, snapshot))
                {
                    warnings.Add($"UnlistedPathogenSpecifiedNec: 具体病原体[{string.Join("/", matchingSpecs.Select(p => p.SurfaceText).Distinct(StringComparer.OrdinalIgnoreCase))}]在当前疾病索引树无专属节点，经桥接节点{child.SourceId}({child.CleanNameZh})导向特指大类NEC分支，请核验分类表定义。");
                    return (true, new List<string>(), emptySoft, warnings, false);
                }

                var hasGenericMatch = PathogenSpecificityHelper.GetGenericTaxonEntities(parse)
                    .Any(g => !string.IsNullOrWhiteSpace(g.TaxonClass) && childTaxons.Contains(g.TaxonClass!));
                if (hasGenericMatch)
                {
                    warnings.Add($"节点{child.SourceId}({child.CleanNameZh})为NEC特指占位桥接分支，需确认具体菌种是否符合分类表定义。");
                    return (true, new List<string>(), emptySoft, warnings, false);
                }
            }
        }

        // 保留门控 C：Tier 0 泛称病原体或 DrugResistance 在「特指的 NEC」的常规条件探索（如 细菌性肠炎 A04.8、单耐药 U89.8）
        if (child.CleanNameZh.StartsWith("特指的", StringComparison.Ordinal) &&
            child.CleanNameZh != "特指的临床表现" &&
            child.HasNec &&
            !hasOtherSpec)
        {
            var hasGenericOrDrugRes = PathogenSpecificityHelper.GetGenericTaxonEntities(parse).Count > 0 ||
                                      parse.Entities.Any(e => e.Dimension == "DrugResistance");
            if (hasGenericOrDrugRes &&
                !PathogenSpecificityHelper.HasSpecificPathogenMatchedInAncestors(chain, specificPathogens, snapshot))
            {
                warnings.Add($"节点{child.SourceId}({child.CleanNameZh})为NEC特指占位分支，需确认具体菌种或药物是否符合分类表定义。");
                return (true, new List<string>(), emptySoft, warnings, false);
            }
        }
        // 暴露方式节点（如 过量或给错 vs 恰当使用正确药物）：在过量上下文下必须穿透父节点（如 1825 药物、药剂和生物学的）才能到达子节点 1826
        var exposureTag = tags.FirstOrDefault(t => t.TagCategory == "ExposureMode")?.TagValue;
        var isOverdose = parse.Entities.Any(e => e.NormalizedValue == "过量");
        if (exposureTag == "OverdoseOrWrong")
        {
            if (!isOverdose) return (false, new List<string>(), emptySoft, warnings, false);
            return (true, new List<string> { "过量", "药物", "药物过量" }.Where(remaining.Contains).ToList(), emptySoft, warnings, false);
        }

        // 排除包含无关寄生虫/原虫/真菌的节点（例如诊断是厌氧菌，不能命中 "鞭毛虫，肠道" 或 "蠕虫"）
        if (parse.Entities.Any(e => e.TaxonClass == "Bacteria") &&
            (child.CleanNameZh.Contains("鞭毛虫", StringComparison.Ordinal) ||
             child.CleanNameZh.Contains("蠕虫", StringComparison.Ordinal) ||
             child.CleanNameZh.Contains("原虫", StringComparison.Ordinal) ||
             child.CleanNameZh.Contains("阿米巴", StringComparison.Ordinal)))
        {
            return (false, new List<string>(), emptySoft, warnings, false);
        }

        // 部位语义限定词隔离（严禁将“未特指部位”误入“特指部位 NEC”，并受控放行“其他部位/特指部位 → 特指部位 NEC / 二级具体分型下的特指的 NEC”）
        var hasUnspecifiedSite = parse.Entities.Any(e =>
            e.Status == ClinicalAssertionStatus.PresentPositive &&
            e.CanonicalConceptId == "MOD_UNSPECIFIED_SITE");
        var hasOtherSite = parse.Entities.Any(e =>
            e.Status == ClinicalAssertionStatus.PresentPositive &&
            e.CanonicalConceptId == "MOD_OTHER_SITE");
        var hasSpecifiedSiteNec = parse.Entities.Any(e =>
            e.Status == ClinicalAssertionStatus.PresentPositive &&
            e.CanonicalConceptId == "MOD_SPECIFIED_SITE_NEC");
        var isSpecifiedSiteTargetName = child.CleanNameZh is "特指部位" or "特指的部位" or "特指部位或类型" or "特指器官或部位" or "特指器官" or "特指的器官或组织";
        var isGenericSpecifiedChild = child.HasNec && child.CleanNameZh is "特指的" or "特指";

        if (hasUnspecifiedSite && !hasOtherSite &&
            (isSpecifiedSiteTargetName ||
             child.CleanNameZh is "特指单一的部位" or "其他部位" or "身体其他部位" ||
             (isGenericSpecifiedChild && !parse.Entities.Any(e =>
                 e.CanonicalConceptId is "MOD_OTHER_SPECIFIED" or "MOD_UNSPECIFIED_TYPE"))))
        {
            return (false, new List<string>(), emptySoft, warnings, false);
        }

        if ((hasOtherSite || hasSpecifiedSiteNec) && !hasUnspecifiedSite &&
            !child.Codes.IsDefaultOrEmpty &&
            !snapshot.GetRedirects(child.SourceId).Any(e => e.TargetKind == "ExternalTable"))
        {
            var isDirectSpecifiedSiteNec = child.HasNec && isSpecifiedSiteTargetName;
            var isSubBranchSpecifiedNec =
                child.Level >= 2 &&
                isGenericSpecifiedChild &&
                !snapshot.GetChildren(child.ParentSourceId).Any(sib =>
                    sib.SourceId != child.SourceId &&
                    sib.CleanNameZh is "特指部位" or "特指的部位");

            if (isDirectSpecifiedSiteNec || isSubBranchSpecifiedNec)
            {
                var siteQualTokens = parse.Entities
                    .Where(e => e.Status == ClinicalAssertionStatus.PresentPositive &&
                                e.CanonicalConceptId is "MOD_OTHER_SITE" or "MOD_SPECIFIED_SITE_NEC")
                    .SelectMany(e => new[] { e.SurfaceText, e.NormalizedValue })
                    .Where(t => !string.IsNullOrWhiteSpace(t) && remaining.Contains(t))
                    .Distinct(StringComparer.OrdinalIgnoreCase)
                    .ToList();

                if (siteQualTokens.Count > 0)
                {
                    var siteQualifierTokenSet = parse.Entities
                        .Where(e => e.Status == ClinicalAssertionStatus.PresentPositive && e.Dimension == "SiteQualifier")
                        .SelectMany(e => new[] { e.SurfaceText, e.NormalizedValue })
                        .Where(t => !string.IsNullOrWhiteSpace(t))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    var nonSiteQualRemaining = remaining
                        .Where(t => !siteQualifierTokenSet.Contains(t))
                        .ToHashSet(StringComparer.OrdinalIgnoreCase);

                    var siblings = snapshot.GetChildren(child.ParentSourceId);
                    var hasDirectOtherSiteSibling = isDirectSpecifiedSiteNec && siblings.Any(sib =>
                        sib.SourceId != child.SourceId &&
                        (sib.CleanNameZh.Contains("其他部位", StringComparison.Ordinal) ||
                         MatchNodeTokens(sib, parse, remaining, snapshot).Combined().Any(mt => siteQualTokens.Contains(mt))));

                    var hasSpecificNonSiteSibling = nonSiteQualRemaining.Count > 0 && siblings.Any(sib =>
                        sib.SourceId != child.SourceId &&
                        MatchNodeTokens(sib, parse, remaining, snapshot).Combined().Any(mt => nonSiteQualRemaining.Contains(mt)));

                    if (!hasDirectOtherSiteSibling && !hasSpecificNonSiteSibling)
                    {
                        var kindLabel = hasOtherSite ? "其他部位" : "特指部位";
                        warnings.Add($"OtherSiteMatched: 节点{child.SourceId}({child.CleanNameZh} NEC)承接诊断显式「{string.Join(",", siteQualTokens)}」{kindLabel}限定。");
                        return (true, siteQualTokens, emptySoft, warnings, false);
                    }

                    if (hasSpecificNonSiteSibling)
                    {
                        return (false, new List<string>(), emptySoft, warnings, false);
                    }
                }
            }
        }

        // 通用显式解剖部位承接「特指部位 / 特指器官或组织」（全库 381+ 节点）及 31113/25732/8808 真菌/放线菌特指 NEC 收口
        var isFungalOrActinoSpecifiedNec =
            child.HasNec &&
            chain.Count > 0 &&
            chain[0].SourceId is 31113 or 25732 or 8808 &&
            child.CleanNameZh is "特指部位" or "特指的";

        if (isFungalOrActinoSpecifiedNec ||
            child.CleanNameZh is "特指部位" or "特指的部位" or "特指器官或组织" or "特指的器官或组织" or "特指器官")
        {
            var explicitSites = parse.Entities
                .Where(e => e.Status == ClinicalAssertionStatus.PresentPositive &&
                            e.Dimension == "AnatomicalSite" &&
                            (isFungalOrActinoSpecifiedNec
                                ? e.Source != "semantic-inference"
                                : e.Source is not ("semantic-inference" or "site-hierarchy")) &&
                            (remaining.Contains(e.SurfaceText) || remaining.Contains(e.NormalizedValue)))
                .ToList();
            if (explicitSites.Count > 0)
            {
                var siteTokens = explicitSites
                    .SelectMany(e => new[] { e.SurfaceText, e.NormalizedValue })
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .ToHashSet(StringComparer.OrdinalIgnoreCase);

                var siblingMatchedSite = snapshot.GetChildren(child.ParentSourceId).Any(sib =>
                    sib.SourceId != child.SourceId &&
                    (MatchNodeTokens(sib, parse, remaining, snapshot).Combined().Any(mt => siteTokens.Contains(mt)) ||
                     TryMatchAnatomicalParentSite(sib, chain, parse, remaining, snapshot).Matched ||
                     (chain.Count > 0 && chain.Any(s => s.SourceId == 14975) && TryMatchSequelaeBranchNode(sib, chain, parse, remaining, snapshot).Matched)));

                if (!siblingMatchedSite)
                {
                    var consumedSites = siteTokens.Where(remaining.Contains).ToList();
                    warnings.Add($"NodeSpecifiedSiteMatched: 节点{child.SourceId}({child.CleanNameZh})承接诊断显式解剖部位[{string.Join(",", explicitSites.Select(s => s.SurfaceText))}]。");
                    return (true, consumedSites, emptySoft, warnings, false);
                }
            }
            else if (isFungalOrActinoSpecifiedNec)
            {
                // 路径 B：无显式 AnatomicalSite 时，承接未能命中同级专属器官子节点的器官炎症核心词（如 念珠菌性扁桃体炎/髋关节炎/腹膜炎/眼内炎/中耳炎，放线菌脑膜炎）
                var organCores = parse.Entities
                    .Where(e => e.Status == ClinicalAssertionStatus.PresentPositive &&
                                e.Dimension == "CoreDisease" &&
                                e.NormalizedValue is not ("感染" or "败血症" or "脓毒症" or "脓毒血症" or "念珠菌病" or "曲霉病" or "放线菌病") &&
                                (remaining.Contains(e.SurfaceText) || remaining.Contains(e.NormalizedValue)) &&
                                (e.SurfaceText.EndsWith("炎", StringComparison.Ordinal) ||
                                 e.SurfaceText.EndsWith("脓肿", StringComparison.Ordinal) ||
                                 e.SurfaceText.EndsWith("溃疡", StringComparison.Ordinal)))
                    .ToList();

                if (organCores.Count > 0)
                {
                    var probeSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var oc in organCores)
                    {
                        probeSet.Add(oc.SurfaceText);
                        probeSet.Add(oc.NormalizedValue);
                        foreach (var suf in new[] { "炎", "脓肿", "溃疡" })
                        {
                            if (oc.SurfaceText.EndsWith(suf, StringComparison.Ordinal) && oc.SurfaceText.Length > suf.Length + 1)
                                probeSet.Add(oc.SurfaceText[..^suf.Length]);
                        }
                    }

                    var siblingMatchedOrgan = snapshot.GetChildren(child.ParentSourceId).Any(sib =>
                        sib.SourceId != child.SourceId &&
                        MatchNodeTokens(sib, parse, probeSet, snapshot).Any);

                    if (!siblingMatchedOrgan)
                    {
                        var consumedOrgans = probeSet.Where(remaining.Contains).ToList();
                        warnings.Add($"FungalOrganNecMatched: 节点{child.SourceId}({child.CleanNameZh})承接特定器官病变[{string.Join(",", organCores.Select(o => o.SurfaceText))}]。");
                        return (true, consumedOrgans, emptySoft, warnings, false);
                    }
                }
            }
        }

        // 14975 后遗症引导树受控语义对齐（如 结核->结核病、脑梗死->大脑梗死、泌尿生殖器官->泌尿生殖系、脑膜炎->中枢神经系统、肢->上/下）
        if (chain.Count > 0 && chain.Any(s => s.SourceId == 14975))
        {
            var seqMatch = TryMatchSequelaeBranchNode(child, chain, parse, remaining, snapshot);
            if (seqMatch.Matched)
                return (true, seqMatch.ConsumedTokens, emptySoft, warnings, seqMatch.SuppressEmit);
        }

        // 轮 4 三大专项分支：2192 术后呼吸并发症(J95.8)、32670/4761 妊娠合并系统疾病(O99.x)、11051 生殖/泌尿生殖道感染下钻(O23/O86/N49/N73)
        if (chain.Count > 0 && chain[0].SourceId is 2192 or 32670 or 4761 or 11051)
        {
            var r4Match = TryMatchPostopObstetricOrGenitalBranchNode(child, chain, parse, remaining, snapshot, warnings);
            if (r4Match.Matched)
                return (true, r4Match.ConsumedTokens, emptySoft, warnings, r4Match.SuppressEmit);
        }

        // 通用空编码分类中介节点穿透（全库 族/群/型/亚型/组 中间节点：如 924 链球菌 → 930 族(空) → 931 A [A40.0]）：
        // 若当前中介节点无编码，且下级子节点命中诊断任意分型特征，允许穿透继续向下精确落码，绝不在此终止
        if (string.IsNullOrWhiteSpace(child.RawCode) &&
            child.CleanNameZh is "族" or "群" or "型" or "亚型" or "组" &&
            snapshot.GetChildren(child.SourceId).Any(gc => MatchNodeTokens(gc, parse, remaining, snapshot).Any))
        {
            return (true, new List<string>(), emptySoft, warnings, false);
        }

        // 常规节点文本/同义词/可选变体/非必要修饰词消费
        // 仅在真实父链内借用已消费的主导词词尾。仍走标准节点校验，消费记录只记新增前缀。
        var matchRes = MatchNodeTokens(child, parse, remaining, snapshot, allowDiseaseCompoundStem);
        // 逗号并列触发词 L1 节点（如 [30382] 气体 -> [30386] 窒息，吸入，中毒 NEC T59.9）：
        // 严格要求 ≥3 个 2-4 字并列短词段且不含否定词或「先天性/急性/慢性/陈旧性」等倒装限定词，
        // 防止误将 2 段倒装修饰节点（如「弯曲菌，肠道」「关节软骨，陈旧性」「器官，先天性」）当作 OR 触发。
        if (!matchRes.Any && chain.Count == 1 && child.Level == 1 &&
            !string.IsNullOrWhiteSpace(child.RawCode) &&
            !string.IsNullOrWhiteSpace(child.CleanNameZh) &&
            (child.CleanNameZh.Contains('，') || child.CleanNameZh.Contains(',')))
        {
            var cSegs = IndexTermSplitter.SplitCommaSegments(child.CleanNameZh);
            if (cSegs.Length >= 3 && cSegs.All(s => s.Length is >= 2 and <= 4 && !s.Contains(' ') &&
                                                    !s.StartsWith("非", StringComparison.Ordinal) &&
                                                    !s.StartsWith("无", StringComparison.Ordinal) &&
                                                    !s.Contains("不伴", StringComparison.Ordinal) &&
                                                    s is not ("先天性" or "后天性" or "急性" or "慢性" or "亚急性" or
                                                              "陈旧性" or "复发性" or "遗传性" or "特发性" or "原发性" or
                                                              "继发性" or "操作后" or "术后" or "产伤" or "产后" or
                                                              "多发性" or "多处" or "综合征" or "特指的")))
            {
                var hitSeg = cSegs.FirstOrDefault(s =>
                    remaining.Contains(s) &&
                    !parse.NormalizedText.Contains("非" + s, StringComparison.Ordinal) &&
                    !parse.NormalizedText.Contains("无" + s, StringComparison.Ordinal));
                if (hitSeg is not null)
                    matchRes = new NodeTokenMatchResult([hitSeg], emptySoft);
            }
        }
        // 单字部位中介穿透 + 下级方位/大小单字拆分（如 [34151] 多处 -> [34176] 肢(无码) -> [34182] 下 T01.3 匹配「下肢」，
        // 或 [37360] 肠 -> [37362] 小 S36.4 / [37361] 大 S36.5 匹配「小肠/大肠」，兼容解析器已将「小肠」归并为「肠」的情况）：
        if (!matchRes.Any && chain.Count >= 2 &&
            child.CleanNameZh.Length == 1 &&
            (string.IsNullOrWhiteSpace(child.RawCode) || child.CleanNameZh == "肠"))
        {
            var chChar = child.CleanNameZh[0];
            var gChildren = snapshot.GetChildren(child.SourceId);
            if (!gChildren.IsDefaultOrEmpty)
            {
                var foundDir = false;
                foreach (var remTok in remaining)
                {
                    if (remTok.Length == 2 && remTok[1] == chChar &&
                        remTok[0] is '上' or '下' or '左' or '右' or '前' or '后' or '内' or '外' or '中' or '大' or '小')
                    {
                        var dirStr = remTok[0].ToString();
                        if (gChildren.Any(gc => string.Equals(gc.CleanNameZh, dirStr, StringComparison.Ordinal)))
                        {
                            foundDir = true;
                            break;
                        }
                    }
                }
                if (!foundDir)
                {
                    var dtSite = parse.NormalizedText;
                    foreach (var gc in gChildren)
                    {
                        if (gc.CleanNameZh.Length == 1 &&
                            gc.CleanNameZh[0] is '上' or '下' or '左' or '右' or '前' or '后' or '内' or '外' or '中' or '大' or '小')
                        {
                            var comp2 = gc.CleanNameZh + chChar;
                            if (dtSite.Contains(comp2, StringComparison.Ordinal) &&
                                !dtSite.Contains("非" + comp2, StringComparison.Ordinal) &&
                                !dtSite.Contains("无" + comp2, StringComparison.Ordinal))
                            {
                                foundDir = true;
                                break;
                            }
                        }
                    }
                }
                if (foundDir)
                {
                    return (true, new List<string>(), emptySoft, warnings, true);
                }
            }
        }
        // 方位/大小单字节点承接 remaining 或原文中的 2 字复合部位（配合上一条穿透，如 肢 -> 下 消费「下肢」、肠 -> 小 匹配「小肠」）：
        if (!matchRes.Any && chain.Count >= 2 && child.CleanNameZh.Length == 1 &&
            child.CleanNameZh[0] is '上' or '下' or '左' or '右' or '前' or '后' or '内' or '外' or '中' or '大' or '小' &&
            chain[^1].CleanNameZh.Length == 1)
        {
            var comp2 = child.CleanNameZh + chain[^1].CleanNameZh;
            if (remaining.TryGetValue(comp2, out var compTok))
                matchRes = new NodeTokenMatchResult([compTok], emptySoft);
            else if (parse.NormalizedText.Contains(comp2, StringComparison.Ordinal) &&
                     !parse.NormalizedText.Contains("非" + comp2, StringComparison.Ordinal) &&
                     !parse.NormalizedText.Contains("无" + comp2, StringComparison.Ordinal))
                return (true, new List<string>(), emptySoft, warnings, false);
        }
        // 「{单字A}和{单字B}」对称联合节点（如 [30465] 大和小 K57.5 -> [30466] K57.4 匹配「小肠和大肠 / 大肠和小肠」）：
        if (!matchRes.Any && chain.Count >= 2 &&
            child.CleanNameZh.Length == 3 && child.CleanNameZh[1] == '和' &&
            chain[^1].CleanNameZh.Length == 1)
        {
            var pChar = chain[^1].CleanNameZh;
            var pA = child.CleanNameZh[0] + pChar;
            var pB = child.CleanNameZh[2] + pChar;
            var dtJ = parse.NormalizedText;
            if (dtJ.Contains(pA, StringComparison.Ordinal) && dtJ.Contains(pB, StringComparison.Ordinal) &&
                !dtJ.Contains("非" + pA, StringComparison.Ordinal) && !dtJ.Contains("非" + pB, StringComparison.Ordinal) &&
                !dtJ.Contains("无" + pA, StringComparison.Ordinal) && !dtJ.Contains("无" + pB, StringComparison.Ordinal) &&
                (dtJ.Contains('和') || dtJ.Contains('及') || dtJ.Contains('伴')))
            {
                var jToks = new[] { pA, pB }.Where(remaining.Contains).ToList();
                return (true, jToks, emptySoft, warnings, false);
            }
        }
        // 无码单字「视」穿透至含「视神经盘/视乳头」子节点（如 [45772] 异常 -> [46082] 视 -> [46083] 盘[视神经盘] Q14.2）：
        if (!matchRes.Any && chain.Count >= 1 && string.IsNullOrWhiteSpace(child.RawCode) && child.CleanNameZh == "视")
        {
            var dtOpt = parse.NormalizedText;
            if ((dtOpt.Contains("视神经盘", StringComparison.Ordinal) || dtOpt.Contains("视神经乳头", StringComparison.Ordinal) ||
                 dtOpt.Contains("视乳头", StringComparison.Ordinal)) &&
                !dtOpt.Contains("非视神经", StringComparison.Ordinal) && !dtOpt.Contains("无视神经", StringComparison.Ordinal))
            {
                var gChildren = snapshot.GetChildren(child.SourceId);
                if (!gChildren.IsDefaultOrEmpty && gChildren.Any(gc =>
                    gc.OriginalNameZh.Contains("视神经盘", StringComparison.Ordinal) ||
                    gc.OriginalNameZh.Contains("视乳头", StringComparison.Ordinal)))
                {
                    return (true, new List<string>(), emptySoft, warnings, true);
                }
            }
        }
        // 「伴有{主导词尾}」无码中介桥接（如 [8057] 腭裂 -> [21778] 腭 -> [21781] 软 -> [21782] 伴有裂 -> [21785] 硬腭 Q35.5）：
        // 兼容诊断简写「伴」（排除「不伴」）。
        if (!matchRes.Any && chain.Count >= 2 &&
            string.IsNullOrWhiteSpace(child.RawCode) &&
            child.CleanNameZh.StartsWith("伴有", StringComparison.Ordinal) &&
            child.CleanNameZh.Length is 3 or 4 &&
            parse.NormalizedText.Contains('伴') &&
            !parse.NormalizedText.Contains("不伴", StringComparison.Ordinal))
        {
            var reqSuffix = child.CleanNameZh[2..];
            if (chain[0].CleanNameZh.Contains(reqSuffix, StringComparison.Ordinal))
                return (true, new List<string>(), emptySoft, warnings, true);
        }
        // 无码「和/及」并列中介穿透（如 骨折->多发->肢->上->[和]->[另一上肢 T02.4 / 下肢 T02.6]、脱位->多发->肢->上->[和]->[下肢 T03.4]）：
        // 仅当诊断存在并列/双侧线索（和/伴/及/双，排除不伴）且子节点能命中未消费要素或「另一X ↔ 双X」时穿透。
        if (!matchRes.Any && chain.Count >= 3 &&
            string.IsNullOrWhiteSpace(child.RawCode) &&
            child.CleanNameZh is "和" or "及" &&
            !parse.NormalizedText.Contains("不伴", StringComparison.Ordinal) &&
            (parse.NormalizedText.Contains('和') || parse.NormalizedText.Contains('伴') ||
             parse.NormalizedText.Contains('及') || parse.NormalizedText.Contains('双')))
        {
            var gChildren = snapshot.GetChildren(child.SourceId);
            if (!gChildren.IsDefaultOrEmpty && gChildren.Any(gc =>
                (!string.IsNullOrWhiteSpace(gc.CleanNameZh) && remaining.Contains(gc.CleanNameZh)) ||
                (gc.CleanNameZh.StartsWith("另一", StringComparison.Ordinal) && gc.CleanNameZh.Length >= 4 &&
                 parse.NormalizedText.Contains("双" + gc.CleanNameZh[2..], StringComparison.Ordinal))))
            {
                return (true, new List<string>(), emptySoft, warnings, true);
            }
        }
        // 「另一{X}」对应「双{X}」（如 [13352] 另一上肢 T02.4 / [13357] 另一下肢 T02.5）：
        // 要求原文显式含「双{X}」（无否定）且不重复计数。
        if (!matchRes.Any && chain.Count >= 3 &&
            !string.IsNullOrWhiteSpace(child.RawCode) &&
            child.CleanNameZh.StartsWith("另一", StringComparison.Ordinal) &&
            child.CleanNameZh.Length >= 4)
        {
            var pairBody = child.CleanNameZh[2..];
            var dualTerm = "双" + pairBody;
            if (parse.NormalizedText.Contains(dualTerm, StringComparison.Ordinal) &&
                !parse.NormalizedText.Contains("非" + dualTerm, StringComparison.Ordinal))
            {
                matchRes = new NodeTokenMatchResult(
                    remaining.Contains(dualTerm) ? [dualTerm] : new List<string>(),
                    emptySoft);
                return (true, matchRes.HardConsumed, emptySoft, warnings, false);
            }
        }
        // 2 字「单字限定+单字部位」叶节点（如 [21785] 硬腭 Q35.5 / [21792] 软腭 Q35.5）：
        // 仅当诊断原文正向包含该 2 字词且其首字在 remaining 命中时消费首字。
        if (!matchRes.Any && chain.Count >= 3 &&
            !string.IsNullOrWhiteSpace(child.RawCode) &&
            child.CleanNameZh.Length == 2 &&
            parse.NormalizedText.Contains(child.CleanNameZh, StringComparison.Ordinal) &&
            !parse.NormalizedText.Contains("非" + child.CleanNameZh, StringComparison.Ordinal) &&
            !parse.NormalizedText.Contains("无" + child.CleanNameZh, StringComparison.Ordinal))
        {
            var firstStr = child.CleanNameZh[0].ToString();
            if (remaining.TryGetValue(firstStr, out var firstTok))
                matchRes = new NodeTokenMatchResult([firstTok], emptySoft);
        }
        // 复合病原体 L1 无码中介穿透：如 [26651] 疟疾 -> [26673] 疟原虫(无码) -> [26686] 三日 B52.9，
        // 仅当其直接子节点能匹配剥离父词尾后的正向 Pathogen 前缀时穿透，且不提前消费 pVal，留给 L2 精确落码。
        if (!matchRes.Any && chain.Count == 1 && child.Level == 1 &&
            string.IsNullOrWhiteSpace(child.RawCode) &&
            child.CleanNameZh.Length >= 2)
        {
            var pClean = child.CleanNameZh;
            var childrenOfChild = snapshot.GetChildren(child.SourceId);
            if (!childrenOfChild.IsDefaultOrEmpty)
            {
                foreach (var pe in parse.Entities)
                {
                    if (pe.Status != ClinicalAssertionStatus.PresentPositive ||
                        pe.Dimension != "Pathogen" ||
                        pe.Source == "semantic-inference")
                        continue;
                    var pVal = pe.NormalizedValue;
                    if (pVal.Length > pClean.Length + 1 &&
                        pVal.EndsWith(pClean, StringComparison.OrdinalIgnoreCase) &&
                        remaining.Contains(pVal))
                    {
                        var prefixTok = pVal[..^pClean.Length].TrimEnd('性', '的');
                        if (prefixTok.Length >= 2 &&
                            childrenOfChild.Any(gc => !string.IsNullOrWhiteSpace(gc.CleanNameZh) &&
                                IsDirectOrSegmentMatch(gc.CleanNameZh, prefixTok, parse)))
                        {
                            return (true, new List<string>(), emptySoft, warnings, true);
                        }
                    }
                }
            }
        }
        // 复合病原体 L1 同前缀兄弟协同：如 [26651] 疟疾 下同时存在 [26666] 间日(及并发症 B51.8 子节点)
        // 与无码兄弟 [26673] 疟原虫，当诊断含正向 Pathogen「间日疟原虫」且子分支可继续命中诊断其他要素时，
        // 允许拆分消费并下钻（如 2103 B51.8、2108 B52.8）。
        if (!matchRes.Any && chain.Count == 1 && child.Level == 1 &&
            !string.IsNullOrWhiteSpace(child.CleanNameZh) &&
            child.CleanNameZh.Length >= 2)
        {
            var cClean = child.CleanNameZh;
            var childrenOfChild = snapshot.GetChildren(child.SourceId);
            if (!childrenOfChild.IsDefaultOrEmpty)
            {
                var siblings = snapshot.GetChildren(chain[0].SourceId);
                foreach (var pe in parse.Entities)
                {
                    if (pe.Status != ClinicalAssertionStatus.PresentPositive ||
                        pe.Dimension != "Pathogen" ||
                        pe.Source == "semantic-inference")
                        continue;
                    var pVal = pe.NormalizedValue;
                    if (pVal.Length > cClean.Length + 1 &&
                        pVal.StartsWith(cClean, StringComparison.OrdinalIgnoreCase) &&
                        remaining.Contains(pVal))
                    {
                        var suffixTok = pVal[cClean.Length..];
                        var hasNoCodeGenusSibling = siblings.Any(s =>
                            s.SourceId != child.SourceId &&
                            string.IsNullOrWhiteSpace(s.RawCode) &&
                            string.Equals(s.CleanNameZh, suffixTok, StringComparison.OrdinalIgnoreCase));
                        if (!hasNoCodeGenusSibling)
                            continue;
                        var hasExtraChildMatch = childrenOfChild.Any(gc =>
                            !string.IsNullOrWhiteSpace(gc.CleanNameZh) &&
                            gc.CleanNameZh.Length >= 2 &&
                            remaining.Any(t => !string.Equals(t, pVal, StringComparison.OrdinalIgnoreCase) &&
                                               IsDirectOrSegmentMatch(gc.CleanNameZh, t, parse)));
                        if (hasExtraChildMatch)
                        {
                            matchRes = new NodeTokenMatchResult([pVal], emptySoft);
                            break;
                        }
                    }
                }
            }
        }
        // 含「或」的强限定修饰节点（如「陈旧性损伤或撕裂 M23.2」）：要求“XX性”前缀在 remaining 命中且 A 或 B 任一在诊断中出现。
        if (!matchRes.Any && chain.Count >= 2 &&
            !string.IsNullOrWhiteSpace(child.RawCode) &&
            !string.IsNullOrWhiteSpace(child.CleanNameZh) &&
            child.CleanNameZh.Contains('或') &&
            !child.CleanNameZh.Contains('，') && !child.CleanNameZh.Contains(','))
        {
            var cn = child.CleanNameZh;
            var orIdx = cn.IndexOf('或');
            var leftPart = cn[..orIdx];
            var alt2 = cn[(orIdx + 1)..];
            var xingIdx = leftPart.IndexOf('性');
            if (xingIdx >= 1 && xingIdx + 1 < leftPart.Length && alt2.Length >= 2)
            {
                var qualPrefix = leftPart[..(xingIdx + 1)];
                // 若前面带“由于”，要求诊断文本中确实出现“由于”或因果词
                var bareQual = qualPrefix.StartsWith("由于", StringComparison.Ordinal) ? qualPrefix[2..] : qualPrefix;
                var alt1 = leftPart[(xingIdx + 1)..];
                if (bareQual.Length >= 2 && alt1.Length >= 2 &&
                    remaining.TryGetValue(bareQual, out var qTok) &&
                    !parse.NormalizedText.Contains("非" + bareQual, StringComparison.Ordinal) &&
                    !parse.NormalizedText.Contains("无" + bareQual, StringComparison.Ordinal) &&
                    (parse.NormalizedText.Contains(alt1, StringComparison.Ordinal) ||
                     parse.NormalizedText.Contains(alt2, StringComparison.Ordinal)))
                {
                    matchRes = new NodeTokenMatchResult([qTok], emptySoft);
                }
            }
        }
        // 前置「在」+ 父节点部位复用（如 [30704] 肩 -> [30705] 在肩关节 S48.0）：
        // 仅当子节点紧跟「在」复用父节点部位名且剩余后半词（长度 ≥ 2）在 remaining 正向未否定命中时放行。
        if (!matchRes.Any && chain.Count >= 2 && !string.IsNullOrWhiteSpace(child.CleanNameZh) &&
            child.CleanNameZh.StartsWith('在') && child.CleanNameZh.Length >= 4 &&
            !child.CleanNameZh.Contains('，') && !child.CleanNameZh.Contains(','))
        {
            var parentClean = chain[^1].CleanNameZh;
            if (!string.IsNullOrWhiteSpace(parentClean) &&
                child.CleanNameZh.AsSpan(1).StartsWith(parentClean, StringComparison.Ordinal))
            {
                var tailPart = child.CleanNameZh[(1 + parentClean.Length)..];
                if (tailPart.Length >= 2 &&
                    remaining.TryGetValue(tailPart, out var tailTok) &&
                    !parse.NormalizedText.Contains("非" + tailPart, StringComparison.Ordinal) &&
                    !parse.NormalizedText.Contains("无" + tailPart, StringComparison.Ordinal))
                {
                    matchRes = new NodeTokenMatchResult([tailTok], emptySoft);
                }
            }
        }
        // 「肌(腱)(筋膜)」L1 穿透：当诊断含「肌」或「腱」（如 屈肌/伸肌/肌肉/二头肌/四头肌/内在肌/内收肌/冈上肌）
        // 且未命中精确独立词元时，以 SuppressEmit=true 穿透进入肌肉子树，避免提前消费原词或产出垃圾 T14.6 中间码。
        if (!matchRes.Any && chain.Count == 1 && child.CleanNameZh == "肌" &&
            child.OriginalNameZh.Contains("(腱)", StringComparison.Ordinal) &&
            (parse.NormalizedText.Contains('肌') || parse.NormalizedText.Contains('腱')) &&
            !parse.NormalizedText.Contains("非肌", StringComparison.Ordinal) &&
            !parse.NormalizedText.Contains("无肌", StringComparison.Ordinal))
        {
            return (true, new List<string>(), emptySoft, warnings, true);
        }
        // 「肌(腱)(筋膜)」子树通用匹配：覆盖 内↔内在肌、内收↔内收肌、后肌↔后部肌、X水平↔X、
        // 以及 WHO 缩进「手指/拇指，前臂水平(S56.1/4) -> 腕和手水平(S66.1/3)」的穿透与落码。
        if (!matchRes.Any && chain.Count >= 2 && chain[1].CleanNameZh == "肌")
        {
            var mClean = child.CleanNameZh;
            var diagText = parse.NormalizedText;
            var hasForearm = diagText.Contains("前臂", StringComparison.Ordinal);
            var hasWristOrHand = diagText.Contains('腕') || diagText.Contains('手');
            var hasThumb = diagText.Contains("拇指", StringComparison.Ordinal);
            var hasNonThumbFinger = diagText.Contains("手指", StringComparison.Ordinal) ||
                                    (diagText.Contains('指') && !hasThumb);

            if (string.IsNullOrWhiteSpace(child.RawCode) && mClean == "内" &&
                diagText.Contains("内在肌", StringComparison.Ordinal))
            {
                var iList = new[] { "内在肌" }.Where(remaining.Contains).ToList();
                return (true, iList, emptySoft, warnings, true);
            }
            if (string.IsNullOrWhiteSpace(child.RawCode) && mClean == "后肌" &&
                (diagText.Contains("后部肌", StringComparison.Ordinal) || diagText.Contains("后肌", StringComparison.Ordinal)))
            {
                return (true, new List<string>(), emptySoft, warnings, true);
            }
            if (mClean == "内收" && diagText.Contains("内收肌", StringComparison.Ordinal))
            {
                var cList = new[] { "内收" }.Where(remaining.Contains).ToList();
                return (true, cList, emptySoft, warnings, false);
            }
            if (mClean == "手" && diagText.Contains("手指", StringComparison.Ordinal) &&
                remaining.TryGetValue("手指", out var handFingerTok))
            {
                return (true, [handFingerTok], emptySoft, warnings, false);
            }
            if (chain.Count >= 3 && mClean is "腕和手水平" or "在腕和手水平" && hasWristOrHand && !hasForearm)
            {
                var cList = new[] { "腕和手", "腕", "手", "腕部", "手部" }.Where(remaining.Contains).ToList();
                return (true, cList, emptySoft, warnings, false);
            }
            if (chain.Count >= 3 && mClean == "前臂水平" && hasForearm)
            {
                var cList = new[] { "前臂" }.Where(remaining.Contains).ToList();
                return (true, cList, emptySoft, warnings, false);
            }
            if (chain.Count >= 3 && mClean == "大腿水平" && diagText.Contains("大腿", StringComparison.Ordinal))
            {
                var cList = new[] { "大腿" }.Where(remaining.Contains).ToList();
                return (true, cList, emptySoft, warnings, false);
            }
            if (mClean == "前臂水平，特指的" && child.HasNec && hasForearm && !hasThumb && !hasNonThumbFinger)
            {
                var cList = new[] { "前臂" }.Where(remaining.Contains).ToList();
                return (true, cList, emptySoft, warnings, false);
            }
            if (mClean.Contains('，') && (mClean.StartsWith("手指", StringComparison.Ordinal) || mClean.StartsWith("拇指", StringComparison.Ordinal)))
            {
                var fingerOk = mClean.StartsWith("拇指", StringComparison.Ordinal) ? hasThumb : hasNonThumbFinger;
                if (fingerOk)
                {
                    var wantsForearm = mClean.Contains("前臂水平", StringComparison.Ordinal);
                    var wantsWristHand = mClean.Contains("腕和手水平", StringComparison.Ordinal) ||
                                         child.OriginalNameZh.Contains("腕和手水平", StringComparison.Ordinal);
                    var levelOk = (wantsForearm && hasForearm) || (wantsWristHand && hasWristOrHand && !hasForearm);
                    if (levelOk)
                    {
                        var cList = new[] { "拇指", "手指", "指", "前臂", "腕和手", "腕", "手", "腕部", "手部" }
                            .Where(remaining.Contains).ToList();
                        return (true, cList, emptySoft, warnings, false);
                    }
                    if (wantsForearm && hasWristOrHand && !hasForearm &&
                        snapshot.GetChildren(child.SourceId).Any(gc => gc.CleanNameZh is "腕和手水平" or "在腕和手水平"))
                    {
                        // 穿透到腕和手水平子节点时一并消费指/手指/拇指，避免下游 S66.1/S66.3 因缺「指」被泛化 S69.9 反杀。
                        var fList = new[] { "拇指", "手指", "指" }.Where(remaining.Contains).ToList();
                        return (true, fList, emptySoft, warnings, true);
                    }
                }
            }
            if (mClean == "拇指，长" && hasThumb && hasForearm &&
                snapshot.GetChildren(child.SourceId).Any(gc => gc.CleanNameZh == "前臂水平"))
            {
                var fList = new[] { "拇指" }.Where(remaining.Contains).ToList();
                return (true, fList, emptySoft, warnings, true);
            }
        }
        // 通用解剖/病变词形等价（零疾病硬编码）：
        // 回旋套 ↔ 肩袖、胰 ↔ 胰腺（含胰头/胰体/胰尾/胰管）、局部 ↔ 局灶(性)、弥漫(性) ↔ 弥散(性)、双器官解剖隔倒序等价。
        if (!matchRes.Any && chain.Count >= 1 && !string.IsNullOrWhiteSpace(child.CleanNameZh))
        {
            var cn = child.CleanNameZh;
            var dt = parse.NormalizedText;
            if (cn == "回旋套" && dt.Contains("肩袖", StringComparison.Ordinal) &&
                !dt.Contains("非肩袖", StringComparison.Ordinal) && !dt.Contains("无肩袖", StringComparison.Ordinal))
            {
                var rcToks = new[] { "肩袖" }.Where(remaining.Contains).ToList();
                return (true, rcToks, emptySoft, warnings, false);
            }
            if ((cn == "视神经盘" || (cn == "盘" && child.OriginalNameZh.Contains("视神经盘", StringComparison.Ordinal))) &&
                (dt.Contains("视神经盘", StringComparison.Ordinal) || dt.Contains("视神经乳头", StringComparison.Ordinal)) &&
                !dt.Contains("非视神经", StringComparison.Ordinal) && !dt.Contains("无视神经", StringComparison.Ordinal))
            {
                var odToks = new[] { "视神经盘", "视神经乳头", "视神经", "盘", "乳头" }.Where(remaining.Contains).ToList();
                return (true, odToks, emptySoft, warnings, false);
            }
            if (cn == "胰腺" && dt.Contains('胰') && !dt.Contains("非胰", StringComparison.Ordinal))
            {
                var pToks = new[] { "胰", "胰头", "胰体", "胰尾", "胰管" }.Where(remaining.Contains).ToList();
                if (pToks.Count > 0)
                    return (true, pToks, emptySoft, warnings, false);
            }
            if (chain.Count >= 2 && cn is "局部" or "局灶" or "局灶性" &&
                (dt.Contains("局部", StringComparison.Ordinal) || dt.Contains("局灶", StringComparison.Ordinal)) &&
                !dt.Contains("非局灶", StringComparison.Ordinal) && !dt.Contains("非局部", StringComparison.Ordinal))
            {
                var fToks = new[] { "局部", "局灶性", "局灶" }.Where(remaining.Contains).ToList();
                return (true, fToks, emptySoft, warnings, false);
            }
            if (chain.Count >= 2 && cn is "弥漫" or "弥漫性" or "弥散" or "弥散性" &&
                (dt.Contains("弥漫", StringComparison.Ordinal) || dt.Contains("弥散", StringComparison.Ordinal)) &&
                !dt.Contains("非弥漫", StringComparison.Ordinal) && !dt.Contains("非弥散", StringComparison.Ordinal))
            {
                var dToks = new[] { "弥漫性", "弥漫", "弥散性", "弥散" }.Where(remaining.Contains).ToList();
                return (true, dToks, emptySoft, warnings, false);
            }
            if (chain.Count >= 2 && cn is "全身性" or "全面性" &&
                (dt.Contains("全身性", StringComparison.Ordinal) || dt.Contains("全面性", StringComparison.Ordinal)) &&
                !dt.Contains("非全身", StringComparison.Ordinal) && !dt.Contains("非全面", StringComparison.Ordinal))
            {
                var gToks = new[] { "全身性", "全面性" }.Where(remaining.Contains).ToList();
                return (true, gToks, emptySoft, warnings, false);
            }
            if (chain.Count >= 2 && (cn.Contains("简单部分", StringComparison.Ordinal) || cn.Contains("单纯部分", StringComparison.Ordinal)) &&
                (dt.Contains("简单部分", StringComparison.Ordinal) || dt.Contains("单纯部分", StringComparison.Ordinal)) &&
                !dt.Contains("非简单部分", StringComparison.Ordinal) && !dt.Contains("非单纯部分", StringComparison.Ordinal))
            {
                var spToks = new[] { "简单部分发作", "单纯部分发作", "简单部分性", "单纯部分性", "简单部分", "单纯部分" }
                    .Where(remaining.Contains).ToList();
                return (true, spToks, emptySoft, warnings, false);
            }
            if (chain.Count >= 2 && !string.IsNullOrWhiteSpace(child.RawCode) &&
                !cn.Contains('，') && !cn.Contains(',') && !cn.Contains(' ') &&
                (cn.Length == 4 && child.OriginalNameZh.Contains("(隔)", StringComparison.Ordinal) ||
                 cn.Length == 5 && cn.EndsWith('隔')))
            {
                var organA = cn[..2];
                var organB = cn[2..4];
                var rev = organB + organA;
                var fwd = organA + organB;
                if ((dt.Contains(rev, StringComparison.Ordinal) || dt.Contains(fwd, StringComparison.Ordinal)) &&
                    !dt.Contains("非" + rev, StringComparison.Ordinal) && !dt.Contains("非" + fwd, StringComparison.Ordinal) &&
                    !dt.Contains("无" + rev, StringComparison.Ordinal) && !dt.Contains("无" + fwd, StringComparison.Ordinal))
                {
                    var sToks = new List<string>();
                    foreach (var og in new[] { organA, organB })
                    {
                        if (remaining.Contains(og) && !sToks.Contains(og))
                            sToks.Add(og);
                        else if (og.EndsWith('肠') && remaining.Contains("肠道") && !sToks.Contains("肠道"))
                            sToks.Add("肠道");
                    }
                    if (sToks.Count > 0)
                        return (true, sToks, emptySoft, warnings, false);
                }
            }
        }
        // 「创伤后/创伤性」修饰词吸附：当诊断明确含「创伤后/创伤性」（无「非创伤」）时，消费 remaining 中的「创伤/创伤后/创伤性」。
        if (!matchRes.Any && chain.Count >= 1 &&
            child.CleanNameZh is "创伤后" or "创伤性" &&
            parse.NormalizedText.Contains(child.CleanNameZh, StringComparison.Ordinal) &&
            !parse.NormalizedText.Contains("非创伤", StringComparison.Ordinal))
        {
            var tList = new[] { child.CleanNameZh, "创伤" }.Where(remaining.Contains).ToList();
            if (tList.Count > 0)
                return (true, tList, emptySoft, warnings, false);
        }
        // 含「按部位编码，伴有第四位数.」官方规则子树（如 烧伤 / 腐蚀伤，兼容「烫伤->烧伤」转引与「肢->上/下」二层部位）下的部位节点兼容：
        if (!matchRes.Any && chain.Count >= 1 && child.ParentSourceId > 0 &&
            (child.Codes.Any(c => c.PrimaryCode.StartsWith("T2", StringComparison.Ordinal)) ||
             (child.CleanNameZh == "肢" && child.RawCode is null)) &&
            FindFourthDigitBySiteRuleParent(child.ParentSourceId, snapshot) > 0)
        {
            var cn = child.CleanNameZh;
            var dt = parse.NormalizedText;
            var matchedToks = new List<string>();
            if (cn == "肢" && child.RawCode is null)
            {
                if (dt.Contains("上肢", StringComparison.Ordinal) || dt.Contains("下肢", StringComparison.Ordinal) ||
                    dt.Contains('臂') || dt.Contains('腿'))
                    return (true, [], emptySoft, warnings, false);
            }
            else if (cn == "上" && child.OriginalNameZh.Contains("除外仅腕和手", StringComparison.Ordinal))
            {
                if (dt.Contains("上肢", StringComparison.Ordinal) || dt.Contains('臂'))
                {
                    matchedToks.AddRange(remaining.Where(t => t.Contains("上肢", StringComparison.Ordinal) || t.Contains('臂')));
                    if (matchedToks.Count == 0) matchedToks.Add(dt.Contains("上肢", StringComparison.Ordinal) ? "上肢" : "臂");
                }
            }
            else if (cn == "下" && child.OriginalNameZh.Contains("除外仅踝或足", StringComparison.Ordinal))
            {
                if (dt.Contains("下肢", StringComparison.Ordinal) || dt.Contains('腿'))
                {
                    matchedToks.AddRange(remaining.Where(t => t.Contains("下肢", StringComparison.Ordinal) || t.Contains('腿')));
                    if (matchedToks.Count == 0) matchedToks.Add(dt.Contains("下肢", StringComparison.Ordinal) ? "下肢" : "腿");
                }
            }
            else if (cn == "头" && dt.Contains('头') && !dt.Contains("头皮", StringComparison.Ordinal) &&
                     !dt.Contains("非头", StringComparison.Ordinal))
            {
                matchedToks.AddRange(remaining.Where(t => t is "头部" or "头" or "头和颈" or "头和面" or "和颈" or "和面"));
                if (matchedToks.Count == 0 && (dt.Contains("头和", StringComparison.Ordinal) || dt.Contains("头部", StringComparison.Ordinal) || dt.Contains("眼伴头", StringComparison.Ordinal)))
                    matchedToks.Add("头部");
            }
            else if (cn == "面部" && dt.Contains("眼伴面", StringComparison.Ordinal))
            {
                matchedToks.AddRange(remaining.Where(t => t.Contains('面')));
                if (matchedToks.Count == 0) matchedToks.Add("面");
            }
            else if (cn == "颈" && dt.Contains('颈') && !dt.Contains("宫颈", StringComparison.Ordinal) &&
                     !dt.Contains("头和颈", StringComparison.Ordinal) && !dt.Contains("非颈", StringComparison.Ordinal))
            {
                matchedToks.AddRange(remaining.Where(t => t is "颈部" or "颈" or "和颈"));
                if (matchedToks.Count == 0 && (dt.Contains("颈部", StringComparison.Ordinal) || dt.Contains("和颈", StringComparison.Ordinal)))
                    matchedToks.Add("颈部");
            }
            else if (cn == "腹部" && dt.Contains("腹壁", StringComparison.Ordinal) &&
                     child.OriginalNameZh.Contains("(壁)", StringComparison.Ordinal))
            {
                matchedToks.AddRange(remaining.Where(t => t.Contains("腹壁", StringComparison.Ordinal) || t.Contains("腹部", StringComparison.Ordinal)));
                if (matchedToks.Count == 0) matchedToks.Add("腹壁");
            }
            else if (cn == "手指" && dt.Contains("指甲", StringComparison.Ordinal) &&
                     child.OriginalNameZh.Contains("(甲)", StringComparison.Ordinal))
            {
                matchedToks.AddRange(remaining.Where(t => t.Contains("指甲", StringComparison.Ordinal)));
                if (matchedToks.Count == 0) matchedToks.Add("指甲");
            }
            else if (cn == "眼和附器" &&
                     (dt.Contains("眼和附器", StringComparison.Ordinal) ||
                      dt.Contains("眼及附器", StringComparison.Ordinal) ||
                      dt.Contains("眼部", StringComparison.Ordinal) ||
                      dt.Contains("眼球", StringComparison.Ordinal)))
            {
                matchedToks.AddRange(remaining.Where(t => t.Contains('眼') || t.Contains("附器")));
                if (matchedToks.Count == 0) matchedToks.Add("眼和附器");
            }
            // 「烧伤/烫伤/腐蚀伤/灼伤」树下的单字部位通用兼容「{字}部」或直接包含（如 肩部/腋/髋部/腕部/踝部/臂），避让更特指兄弟节点。
            else if (!dt.Contains("非灼伤", StringComparison.Ordinal) &&
                     (dt.Contains("烧伤", StringComparison.Ordinal) ||
                      dt.Contains("烫伤", StringComparison.Ordinal) ||
                      dt.Contains("腐蚀伤", StringComparison.Ordinal) ||
                      dt.Contains("灼伤", StringComparison.Ordinal)) &&
                     cn.Length >= 1 &&
                     !((cn == "头" && dt.Contains("头皮", StringComparison.Ordinal)) ||
                       (cn == "手" && (dt.Contains("手指", StringComparison.Ordinal) || dt.Contains("手掌", StringComparison.Ordinal))) ||
                       (cn == "足" && dt.Contains("脚趾", StringComparison.Ordinal)) ||
                       (cn == "眼" && (dt.Contains("眼睑", StringComparison.Ordinal) || dt.Contains("眼周区", StringComparison.Ordinal) || dt.Contains("眼和附器", StringComparison.Ordinal) || dt.Contains("眼伴", StringComparison.Ordinal))) ||
                       (cn == "腿" && dt.Contains("大腿", StringComparison.Ordinal)) ||
                       (cn == "颈" && dt.Contains("宫颈", StringComparison.Ordinal))))
            {
                var matchedSeg = IndexTermSplitter.SplitCommaSegments(cn)
                    .FirstOrDefault(seg => seg.Length >= 1 &&
                        dt.Contains(seg, StringComparison.Ordinal) &&
                        !dt.Contains("非" + seg, StringComparison.Ordinal));
                if (matchedSeg is not null)
                {
                    matchedToks.AddRange(remaining.Where(t => t.Contains(matchedSeg, StringComparison.Ordinal)));
                    if (matchedToks.Count == 0) matchedToks.Add(matchedSeg);
                }
            }
            if (matchedToks.Count > 0)
                return (true, matchedToks.Distinct(StringComparer.Ordinal).ToList(), emptySoft, warnings, false);
        }
        // 完整复合名词被解析器拆散时的整词回溯（如「组织坏死」「非风湿性」「减数分裂不分离」「严重急性」）：
        // 要求原文正向完整包含目标复合名词（无不伴/无/非否定前缀），并全量消费命中的诊断词元以免少计覆盖度。
        if (!matchRes.Any && chain.Count >= 2 && !string.IsNullOrWhiteSpace(child.CleanNameZh))
        {
            var body = child.CleanNameZh.StartsWith("伴有", StringComparison.Ordinal)
                ? child.CleanNameZh[2..]
                : child.CleanNameZh;
            if (body.Length >= 4 &&
                !body.Contains('，') && !body.Contains(',') && !body.Contains('或') &&
                parse.NormalizedText.Contains(body, StringComparison.Ordinal) &&
                !parse.NormalizedText.Contains("不伴" + body, StringComparison.Ordinal) &&
                !parse.NormalizedText.Contains("不伴有" + body, StringComparison.Ordinal) &&
                !parse.NormalizedText.Contains("无" + body, StringComparison.Ordinal) &&
                !parse.NormalizedText.Contains("非" + body, StringComparison.Ordinal))
            {
                var coreHits = remaining
                    .Where(t => t.Length >= 2 && body.Contains(t, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (coreHits.Count > 0 && coreHits.Any(t => body.EndsWith(t, StringComparison.OrdinalIgnoreCase)))
                    matchRes = new NodeTokenMatchResult(coreHits, emptySoft);
            }
        }
        // 复合病原体父子精确切分：如父节点「疟原虫」下匹配子节点「三日」时，允许从 remaining 的「三日疟原虫」剥离父词尾精确命中（严格排除否定与非病原体）。
        if (!matchRes.Any && chain.Count >= 2 && child.Level >= 2 &&
            chain[^1].CleanNameZh.Length >= 2 &&
            !string.IsNullOrWhiteSpace(child.CleanNameZh) &&
            child.CleanNameZh.Length >= 2)
        {
            var pClean = chain[^1].CleanNameZh;
            foreach (var pe in parse.Entities)
            {
                if (pe.Status != ClinicalAssertionStatus.PresentPositive ||
                    pe.Dimension != "Pathogen" ||
                    pe.Source == "semantic-inference")
                    continue;
                var pVal = pe.NormalizedValue;
                if (pVal.Length > pClean.Length + 1 &&
                    pVal.EndsWith(pClean, StringComparison.OrdinalIgnoreCase) &&
                    remaining.Contains(pVal))
                {
                    var prefixTok = pVal[..^pClean.Length].TrimEnd('性', '的');
                    if (prefixTok.Length >= 2 && IsDirectOrSegmentMatch(child.CleanNameZh, prefixTok, parse))
                    {
                        matchRes = new NodeTokenMatchResult([pVal], emptySoft);
                        break;
                    }
                }
            }
        }
        if (!matchRes.Any && chain.Count == 1 && child.ParentSourceId == chain[0].SourceId &&
            child.CleanNameZh == parse.NormalizedText && parse.Entities.All(e => e.Status == ClinicalAssertionStatus.PresentPositive) &&
            parse.Entities.FirstOrDefault(e => e.Source == "index-child-prefix") is { } prefix &&
            remaining.Contains(prefix.SurfaceText) && chain[0].ConsumedTokens.Contains(child.CleanNameZh[prefix.TextLength..]))
        {
            var local = new HashSet<string>(remaining, remaining.Comparer) { child.CleanNameZh };
            var exact = MatchNodeTokens(child, parse, local, snapshot);
            if (exact.HardConsumed.Contains(child.CleanNameZh))
                matchRes = new NodeTokenMatchResult([prefix.SurfaceText], exact.SoftConsumed);
        }
        // 连字符/「性」归一化分型子串匹配（如「全面性强直-阵挛发作持续状态」命中「强直阵挛性」/「强直性阵挛性」G41.0）。
        // 严格排除命中位置前紧跟「非/无/不」或命中 PresentNegative 否定实体（如「非溶血性疾病引起的胎儿水肿」禁止命中「溶血性疾病」P56.9）。
        if (!matchRes.Any && chain.Count >= 2 && child.Level >= 2 &&
            !string.IsNullOrWhiteSpace(child.CleanNameZh) &&
            !child.CleanNameZh.Contains("除外", StringComparison.Ordinal) &&
            !child.CleanNameZh.Contains("不伴有", StringComparison.Ordinal) &&
            !child.CleanNameZh.Contains("伴有", StringComparison.Ordinal) &&
            !child.CleanNameZh.Contains('和'))
        {
            var cRaw = child.CleanNameZh;
            var dRaw = parse.NormalizedText;
            var cNorm = NormalizeSubtypeChars(cRaw);
            var dNorm = NormalizeSubtypeChars(dRaw);
            var hitIdx = cNorm.Length >= 4 &&
                         (cRaw.Contains('性') || cRaw.Contains('-') || dRaw.Contains('-') || dRaw.Contains('－'))
                ? dNorm.IndexOf(cNorm, StringComparison.Ordinal)
                : -1;
            var precededByNeg = hitIdx > 0 && dNorm[hitIdx - 1] is '非' or '无' or '不';
            var conflictsNegEntity = hitIdx >= 0 && parse.Entities.Any(e =>
                e.Status == ClinicalAssertionStatus.PresentNegative &&
                !string.IsNullOrWhiteSpace(e.NormalizedValue) &&
                cNorm.Contains(NormalizeSubtypeChars(e.NormalizedValue), StringComparison.Ordinal));
            if (hitIdx >= 0 && !precededByNeg && !conflictsNegEntity &&
                (!cRaw.Contains("强直", StringComparison.Ordinal) || dRaw.Contains("强直", StringComparison.Ordinal)) &&
                (!cRaw.Contains("阵挛", StringComparison.Ordinal) || cRaw.Contains("肌阵挛", StringComparison.Ordinal) ||
                 dRaw.Replace("肌阵挛", "", StringComparison.Ordinal).Contains("阵挛", StringComparison.Ordinal)))
            {
                var hits = remaining.Where(t =>
                {
                    var tn = NormalizeSubtypeChars(t);
                    return tn.Length >= 2 && (cNorm.Contains(tn, StringComparison.Ordinal) || tn.Contains(cNorm, StringComparison.Ordinal));
                }).ToList();
                if (hits.Count == 0) hits.Add(cRaw);
                matchRes = new NodeTokenMatchResult(hits, emptySoft);
            }
        }
        if (matchRes.Any)
        {
            // 若当前节点仅为泛称病原体大类且仅靠软承接命中剩余具体病原体，但祖先链已专属命中具体病原体（如 11172 大肠杆菌），禁止再走泛称兜底
            if (matchRes.HardConsumed.Count == 0 &&
                PathogenSpecificityHelper.ResolveGenericTaxonNodeClass(child) is not null &&
                specificPathogens.Count > 0 &&
                PathogenSpecificityHelper.HasSpecificPathogenMatchedInAncestors(chain, specificPathogens, snapshot))
            {
                return (false, new List<string>(), emptySoft, warnings, false);
            }
            // 「肌(腱)(筋膜)」子树内已由常规词元匹配命中（如 [37538] 拇指，长(腕和手水平) / [37528] 拇指，在腕和手水平）时，
            // 若 OriginalNameZh 括号/后缀明确限定「腕和手水平」或「前臂水平」且诊断正向匹配该水平，同步补消费对应部位词元，
            // 避免被消费了「手/腕」的泛化 S69.9 / S66.9 错误压制。
            var hardFinal = matchRes.HardConsumed;
            if (chain.Count >= 2 && chain[1].CleanNameZh == "肌" && !string.IsNullOrWhiteSpace(child.OriginalNameZh))
            {
                var dtM = parse.NormalizedText;
                var hasForearmM = dtM.Contains("前臂", StringComparison.Ordinal);
                var hasWristHandM = dtM.Contains('腕') || dtM.Contains('手');
                List<string>? extra = null;
                if (child.OriginalNameZh.Contains("腕和手水平", StringComparison.Ordinal) && hasWristHandM && !hasForearmM)
                {
                    foreach (var tok in new[] { "腕和手", "腕", "手", "腕部", "手部" })
                    {
                        if (remaining.Contains(tok) && !hardFinal.Contains(tok, StringComparer.OrdinalIgnoreCase))
                        {
                            extra ??= new List<string>(hardFinal);
                            extra.Add(tok);
                        }
                    }
                }
                else if (child.OriginalNameZh.Contains("前臂水平", StringComparison.Ordinal) && hasForearmM)
                {
                    if (remaining.Contains("前臂") && !hardFinal.Contains("前臂", StringComparer.OrdinalIgnoreCase))
                    {
                        extra ??= new List<string>(hardFinal);
                        extra.Add("前臂");
                    }
                }
                if (extra is not null)
                    hardFinal = extra;
            }
            return (true, hardFinal, matchRes.SoftConsumed, warnings, false);
        }

        // 复合病原体没有独立属名词元时，仅沿能重建完整名称的空码父节点下钻。
        // 父层只记录属名，保留原词；到达对应种名时同时消费原文和规范名。
        if (child.NodeType == IndexNodeType.Modifier && child.Codes.IsDefaultOrEmpty &&
            MatchCompoundPathogen(child, null, parse, remaining, snapshot) is { } bridge)
            return (true, [], [bridge.Genus], warnings, true);
        if (child.NodeType == IndexNodeType.CodeTerminal && chain.Count > 0 &&
            child.ParentSourceId == chain[^1].SourceId &&
            snapshot.NodesBySourceId.TryGetValue(child.ParentSourceId, out var genusNode) &&
            genusNode.NodeType == IndexNodeType.Modifier && genusNode.Codes.IsDefaultOrEmpty &&
            MatchCompoundPathogen(genusNode, child, parse, remaining, snapshot) is { } hit &&
            chain[^1].ConsumedTokens.Contains(hit.Genus))
            return (true, new[] { hit.Entity.SurfaceText, hit.Entity.NormalizedValue }.Distinct().ToList(), [], warnings, false);

        // 通用解剖部位上位回退（Exact-First, Parent-Fallback-Only）：
        // 仅当当前主导词子树及同级兄弟节点均不存在精确子部位节点时，按 AnatomicalSiteHierarchy 匹配上位解剖节点（如 声带 -> 声门/喉，颈椎 -> 骨 -> 脊柱或脊椎）
        var parentSiteFallback = TryMatchAnatomicalParentSite(child, chain, parse, remaining, snapshot);
        if (parentSiteFallback.Matched)
        {
            warnings.AddRange(parentSiteFallback.Warnings);
            return (true, parentSiteFallback.ConsumedTokens, emptySoft, warnings, parentSiteFallback.SuppressEmit);
        }

        // 受控复合条件命名病（Eponym）跨主导词交叉验证（如 脊柱+结核 -> 截瘫下的「波特」）
        var eponymMatch = TryMatchContextualEponymNode(child, chain, parse, remaining);
        if (eponymMatch.Matched)
        {
            warnings.AddRange(eponymMatch.Warnings);
            return (true, eponymMatch.ConsumedTokens, emptySoft, warnings, false);
        }

        // 受控「淋巴 → 淋巴腺/淋巴结」部位回退（仅限显式 AnatomicalSite「淋巴」且同级无精确「淋巴」节点，绝不碰「淋巴管」与 FallbackModifier）
        if (TryMatchLymphNodeSiteFallback(child, parse, remaining, snapshot))
        {
            return (true, new List<string> { "淋巴" }, emptySoft, warnings, false);
        }

        // 通用多剩余词拼合消费（例如主树节点为「水疱样疹」，而解析器将其拆为「水疱」+「样疹」两个未消费词）
        var compositeTokens = TryMatchCompositeRemainingTokens(child, parse, remaining);
        if (compositeTokens.Count >= 2)
            return (true, compositeTokens, emptySoft, warnings, false);

        // 若子节点存在下级符合条件的后代（如 42736 传染性 NEC 是 42751/42757 的父节点），允许受控穿透
        if (ShouldAllowSemanticBridge(child, parse, snapshot))
            return (true, new List<string>(), emptySoft, warnings, false);

        // 通用质检 Suspect 桥接穿透：父节点虽与诊断不符，但下挂带有 Suspect 质检标记且符合诊断亚型的错挂子节点，
        // 仅作穿透桥接暴露下挂节点，父节点自身不单独产码（SuppressEmit=true）
        if (HasSuspectMatchingChild(child, parse, snapshot))
        {
            warnings.Add($"节点{child.SourceId}({child.CleanNameZh})与诊断病原体不符，但其下挂有疑似错挂分型节点，将穿透并标记为待核验候选。");
            return (true, new List<string>(), emptySoft, warnings, true);
        }

        // 属级病原体的器官表现分支（通用桥接：不限于固定编码，不补全种级）
        if (HasGenusOrganManifestationChild(child, parse, snapshot))
        {
            warnings.Add($"节点{child.SourceId}({child.CleanNameZh})下挂器官表现分支，诊断已给出属级病原体与对应表现，允许穿透以确定编码（不据此补全具体菌种）。");
            return (true, new List<string>(), emptySoft, warnings, false);
        }

        // 数据驱动的条件候选分支桥接与放行（从 dbo.MedicalTermMapping ConditionalNode 读取，替代硬编码）
        if (HasDataDrivenConditionalChild(child, parse, snapshot))
        {
            warnings.Add($"节点{child.SourceId}({child.CleanNameZh})下挂非感染/药物相关条件分支，诊断未明确感染性质，保留条件候选待临床核验。");
            return (true, new List<string>(), emptySoft, warnings, false);
        }

        if (IsDataDrivenConditionalNode(child, parse, snapshot))
        {
            warnings.Add($"节点{child.SourceId}({child.CleanNameZh})为条件候选分支，保留为待临床核验的条件候选。");
            return (true, new List<string>(), emptySoft, warnings, false);
        }

        return (false, new List<string>(), emptySoft, warnings, false);
    }

    private static IEnumerable<string> GetMatchedConditionalNodeNames(DiagnosisParseResult parse, IcdKnowledgeSnapshot snapshot)
    {
        var hasExplicitPathogen = parse.Entities.Any(e =>
            e.Status == ClinicalAssertionStatus.PresentPositive &&
            e.Dimension is "Pathogen" or "PathogenSubtype" &&
            e.Source != "semantic-inference");
        if (hasExplicitPathogen)
            yield break;

        var map = snapshot.ConditionalNodesByConcept.Count > 0
            ? snapshot.ConditionalNodesByConcept
            : DefaultConditionalNodes.Value;

        foreach (var ent in parse.Entities.Where(e => e.Status == ClinicalAssertionStatus.PresentPositive))
        {
            if (string.IsNullOrWhiteSpace(ent.CanonicalConceptId)) continue;
            if (map.TryGetValue(ent.CanonicalConceptId, out var nodeNames) && !nodeNames.IsDefaultOrEmpty)
            {
                foreach (var n in nodeNames)
                    yield return n;
            }
        }
    }

    private static bool HasAnyConditionalConcept(DiagnosisParseResult parse, IcdKnowledgeSnapshot snapshot)
    {
        foreach (var e in parse.Entities)
        {
            if (e.Status == ClinicalAssertionStatus.PresentPositive &&
                e.Dimension is "Pathogen" or "PathogenSubtype" &&
                e.Source != "semantic-inference")
                return false;
        }

        var map = snapshot.ConditionalNodesByConcept.Count > 0
            ? snapshot.ConditionalNodesByConcept
            : DefaultConditionalNodes.Value;

        foreach (var ent in parse.Entities)
        {
            if (ent.Status == ClinicalAssertionStatus.PresentPositive &&
                !string.IsNullOrWhiteSpace(ent.CanonicalConceptId) &&
                map.TryGetValue(ent.CanonicalConceptId, out var nodeNames) &&
                !nodeNames.IsDefaultOrEmpty)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsDataDrivenConditionalNode(
        IndexNodeRuntime child,
        DiagnosisParseResult parse,
        IcdKnowledgeSnapshot snapshot)
    {
        if (!HasAnyConditionalConcept(parse, snapshot))
            return false;
        var allowedNames = GetMatchedConditionalNodeNames(parse, snapshot).ToHashSet(StringComparer.Ordinal);
        return allowedNames.Count > 0 && allowedNames.Contains(child.CleanNameZh);
    }

    private static bool HasDataDrivenConditionalChild(
        IndexNodeRuntime child,
        DiagnosisParseResult parse,
        IcdKnowledgeSnapshot snapshot)
    {
        if (!HasAnyConditionalConcept(parse, snapshot))
            return false;
        var allowedNames = GetMatchedConditionalNodeNames(parse, snapshot).ToHashSet(StringComparer.Ordinal);
        if (allowedNames.Count == 0) return false;

        foreach (var gc in snapshot.GetChildren(child.SourceId))
        {
            if (allowedNames.Contains(gc.CleanNameZh))
                return true;
        }
        return false;
    }

    /// <summary>
    /// 属级病原体的器官表现分支通用桥接（不硬编码具体编码前缀，严禁据此补全种级）。
    /// </summary>
    private static bool HasGenusOrganManifestationChild(
        IndexNodeRuntime child,
        DiagnosisParseResult parse,
        IcdKnowledgeSnapshot snapshot)
    {
        var anyGenusMatchesNode = false;
        foreach (var e in parse.Entities)
        {
            if (e.Status == ClinicalAssertionStatus.PresentPositive &&
                e.Dimension == "Pathogen" &&
                e.Source != "semantic-inference" &&
                !string.IsNullOrWhiteSpace(e.NormalizedValue) &&
                (child.CleanNameZh.Contains(e.NormalizedValue, StringComparison.OrdinalIgnoreCase) ||
                 child.OriginalNameZh.Contains(e.NormalizedValue, StringComparison.OrdinalIgnoreCase)))
            {
                anyGenusMatchesNode = true;
                break;
            }
        }
        if (!anyGenusMatchesNode)
            return false;

        var siteTokens = parse.Entities
            .Where(e => e.Status == ClinicalAssertionStatus.PresentPositive && e.Dimension == "AnatomicalSite")
            .SelectMany(e => IndexMatchSynonymHelper.ExpandForIndexSearch(e.NormalizedValue, snapshot))
            .Where(s => s.Length >= 2)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (parse.Entities.Any(e => e.Dimension == "CoreDisease" && e.NormalizedValue is "肠炎" or "小肠炎" or "胃肠炎" or "腹泻"))
        {
            siteTokens.Add("肠道");
            siteTokens.Add("肠的");
        }
        if (siteTokens.Count == 0)
            return false;

        foreach (var gc in snapshot.GetChildren(child.SourceId))
        {
            if (string.IsNullOrWhiteSpace(gc.RawCode))
                continue;

            var hitsSite = siteTokens.Any(s =>
                gc.CleanNameZh.Contains(s, StringComparison.OrdinalIgnoreCase) ||
                gc.NonEssentialModifiers.Any(m => m.Contains(s, StringComparison.OrdinalIgnoreCase)));
            if (hitsSite)
                return true;
        }

        return false;
    }

    /// <summary>
    /// 通用质检 Suspect 错挂子节点发现：检查子节点中是否有标记为 Suspect 且被诊断亚型（含词典同义词）命中的节点。
    /// </summary>
    private static bool HasSuspectMatchingChild(
        IndexNodeRuntime child,
        DiagnosisParseResult parse,
        IcdKnowledgeSnapshot snapshot)
    {
        if (snapshot.ParentIdsWithSuspectChild.Count > 0 &&
            !snapshot.ParentIdsWithSuspectChild.Contains(child.SourceId))
        {
            return false;
        }

        var hasPathogenSubtype = false;
        foreach (var e in parse.Entities)
        {
            if (e.Status == ClinicalAssertionStatus.PresentPositive &&
                e.Dimension == "PathogenSubtype" &&
                e.Source != "semantic-inference")
            {
                hasPathogenSubtype = true;
                break;
            }
        }
        if (!hasPathogenSubtype)
            return false;

        var subTokens = parse.Entities
            .Where(e => e.Status == ClinicalAssertionStatus.PresentPositive && e.Dimension == "PathogenSubtype" && e.Source != "semantic-inference")
            .SelectMany(e => new[] { e.SurfaceText, e.NormalizedValue })
            .SelectMany(t => IndexMatchSynonymHelper.ExpandForIndexSearch(t, snapshot))
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        if (subTokens.Count == 0)
            return false;

        foreach (var gc in snapshot.GetChildren(child.SourceId))
        {
            if (gc.DataQualityStatus != "Suspect")
                continue;

            if (subTokens.Any(tok => IsDirectOrSegmentMatch(gc.CleanNameZh, tok, parse)))
                return true;
        }

        return false;
    }

    private static (bool Matched, List<string> ConsumedTokens, List<string> Warnings) MatchTestConstraintNode(
        IndexNodeRuntime child,
        string testTag,
        DiagnosisParseResult parse,
        HashSet<string> remaining)
    {
        var warnings = new List<string>();
        var smear = parse.TestEvidences.FirstOrDefault(t => t.TestType == "SputumSmear")?.Status ?? ClinicalAssertionStatus.NotMentioned;
        var hasSmearPos = smear == ClinicalAssertionStatus.PresentPositive;
        var hasCulturePos = parse.TestEvidences.Any(t => t.TestType == "SputumCulture" && t.Status == ClinicalAssertionStatus.PresentPositive);
        var hasHistoCytoPos = parse.TestEvidences.Any(t =>
            TestEvidenceTaxonomy.GetCategory(t.TestType) == TestEvidenceCategories.HistologyCytology &&
            t.Status == ClinicalAssertionStatus.PresentPositive);
        var hasHistoCytoExplicit = parse.TestEvidences.Any(t =>
            TestEvidenceTaxonomy.GetCategory(t.TestType) == TestEvidenceCategories.HistologyCytology &&
            t.Status != ClinicalAssertionStatus.NotMentioned);
        var hasBactGenericPos = parse.TestEvidences.Any(t => t.TestType == "Bacteriology" && t.Status == ClinicalAssertionStatus.PresentPositive);
        var hasMicroUnspecPos = parse.TestEvidences.Any(t => t.TestType == "MicroscopyUnspecified" && t.Status == ClinicalAssertionStatus.PresentPositive);
        var hasConfirmUnspecPos = parse.TestEvidences.Any(t => t.TestType == "ConfirmationUnspecified" && t.Status == ClinicalAssertionStatus.PresentPositive);

        static string FormatEvidenceStatus(ClinicalAssertionStatus st) => st switch
        {
            ClinicalAssertionStatus.PresentPositive => "阳性/证实",
            ClinicalAssertionStatus.PresentNegative => "阴性",
            ClinicalAssertionStatus.NotPerformed => "未做",
            _ => st.ToString()
        };

        (bool Matched, List<string> ConsumedTokens, List<string> Warnings) BuildConfirmResult(IEnumerable<ParsedTestEvidence> evs)
        {
            var list = evs
                .OrderBy(t => t.TextStart)
                .ToList();
            if (list.Count == 0)
                return (true, new List<string>(), warnings);

            var tokens = new List<string>();
            var seenTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var descParts = new List<string>();
            foreach (var ev in list)
            {
                var evName = string.IsNullOrWhiteSpace(ev.SurfaceText) ? ev.TestType : ev.SurfaceText;
                var tok = $"[确认状态链]{evName}";
                if (seenTokens.Add(tok))
                    tokens.Add(tok);
                descParts.Add($"{evName} → {ev.TestType}({FormatEvidenceStatus(ev.Status)})");
            }
            warnings.Add($"确认状态链路[{string.Join("；", descParts)}]与索引节点[{child.SourceId}:{child.CleanNameZh}]汇合落码。");
            return (true, tokens, warnings);
        }

        switch (testTag)
        {
            case "SputumSmearPositive": // 18849 A15.0
                if (hasSmearPos)
                {
                    var smearEvs = parse.TestEvidences.Where(t =>
                        (t.TestType == "SputumSmear" && t.Status == ClinicalAssertionStatus.PresentPositive) ||
                        (t.TestType == "SputumCulture" && t.Status != ClinicalAssertionStatus.NotMentioned));
                    return BuildConfirmResult(smearEvs);
                }
                if (hasMicroUnspecPos && smear == ClinicalAssertionStatus.NotMentioned)
                {
                    warnings.Add("诊断仅写“显微镜检证实”，未明确为痰显微镜检查，A15.0作为有条件候选保留。");
                    return BuildConfirmResult(parse.TestEvidences.Where(t => t.TestType == "MicroscopyUnspecified" && t.Status == ClinicalAssertionStatus.PresentPositive));
                }
                return (false, new List<string>(), warnings); // 涂阴(TC-STD-008)或仅培阳且未提显微镜(TC-STD-010)时拦截

            case "HistologyPositive": // 18850 A15.2
                if (hasHistoCytoPos)
                {
                    return BuildConfirmResult(parse.TestEvidences.Where(t =>
                        TestEvidenceTaxonomy.GetCategory(t.TestType) == TestEvidenceCategories.HistologyCytology &&
                        t.Status == ClinicalAssertionStatus.PresentPositive));
                }
                if (hasMicroUnspecPos && !hasHistoCytoExplicit)
                {
                    warnings.Add("诊断仅写“显微镜检证实”，可能为组织学显微镜检查，A15.2作为并列有条件候选保留。");
                    return BuildConfirmResult(parse.TestEvidences.Where(t => t.TestType == "MicroscopyUnspecified" && t.Status == ClinicalAssertionStatus.PresentPositive));
                }
                return (false, new List<string>(), warnings);

            case "CultureOnly": // 18851 A15.1
                if (!hasCulturePos)
                    return (false, new List<string>(), warnings);
                if (hasSmearPos)
                    return (false, new List<string>(), warnings); // 涂阳培阳归入 A15.0，严禁与「仅被培养」A15.1 并列
                if (smear == ClinicalAssertionStatus.NotMentioned)
                {
                    warnings.Add("索引节点18851要求[仅被培养]，但诊断未提及痰镜检结果(NotMentioned)，不能确认非涂阳，标为ConditionalCandidate。");
                }
                return BuildConfirmResult(parse.TestEvidences.Where(t =>
                    (t.TestType == "SputumCulture" && t.Status == ClinicalAssertionStatus.PresentPositive) ||
                    (t.TestType == "SputumSmear" && t.Status == ClinicalAssertionStatus.PresentNegative)));

            case "UnspecifiedMethodConfirmed": // 18848 A15.3
                if ((hasBactGenericPos || hasConfirmUnspecPos) &&
                    !hasSmearPos &&
                    !hasCulturePos &&
                    !hasHistoCytoPos &&
                    !hasMicroUnspecPos)
                {
                    return BuildConfirmResult(parse.TestEvidences.Where(t =>
                        t.Status == ClinicalAssertionStatus.PresentPositive &&
                        t.TestType is "Bacteriology" or "ConfirmationUnspecified"));
                }
                return (false, new List<string>(), warnings);

            case "AllTestsNegative": // 18853 A16.0
                var allMentionedNeg = parse.TestEvidences.Any(t =>
                                          t.Status == ClinicalAssertionStatus.PresentNegative &&
                                          TestEvidenceTaxonomy.IsSpecificMethod(t.TestType))
                                      && parse.TestEvidences.All(t => t.Status != ClinicalAssertionStatus.PresentPositive);
                if (!allMentionedNeg)
                    return (false, new List<string>(), warnings);
                return BuildConfirmResult(parse.TestEvidences.Where(t => t.Status == ClinicalAssertionStatus.PresentNegative));

            case "NotPerformed": // 18852 A16.1
                var notDone = parse.TestEvidences.Any(t => t.Status == ClinicalAssertionStatus.NotPerformed);
                if (!notDone)
                    return (false, new List<string>(), warnings);
                return BuildConfirmResult(parse.TestEvidences.Where(t => t.Status == ClinicalAssertionStatus.NotPerformed));

            case "BacteriologicalOrHistologicalConfirmed": // 全库 92 个 "伴有细菌学和组织学证实" 节点
                var posEvidence = parse.TestEvidences.FirstOrDefault(t =>
                    t.Status == ClinicalAssertionStatus.PresentPositive &&
                    TestEvidenceTaxonomy.GetCategory(t.TestType) is
                        TestEvidenceCategories.Bacteriology or
                        TestEvidenceCategories.HistologyCytology or
                        TestEvidenceCategories.MicroscopyAmbiguous);
                if (posEvidence is not null)
                {
                    return BuildConfirmResult(parse.TestEvidences.Where(t =>
                        (t.Status == ClinicalAssertionStatus.PresentPositive &&
                         TestEvidenceTaxonomy.GetCategory(t.TestType) is
                             TestEvidenceCategories.Bacteriology or
                             TestEvidenceCategories.HistologyCytology or
                             TestEvidenceCategories.MicroscopyAmbiguous) ||
                        (t.TestType == "SputumSmear" && t.Status == ClinicalAssertionStatus.PresentNegative)));
                }
                return (false, new List<string>(), warnings);

            default:
                return (false, new List<string>(), warnings);
        }
    }

    private static readonly HashSet<string> PrimaryOtherSpecifiedNodeNames = new(StringComparer.Ordinal)
    {
        "特指的", "特指", "特指的临床表现", "特指类型", "特指型", "特指形式", "特指的情况",
        "特指的并发症", "特指的效应", "特指的原因", "特指的病原体", "特指的器官或组织",
        "其他特指的", "其他特指", "其他"
    };

    /// <summary>
    /// 依据 ICD-10 第三卷英文排版规则识别倒装修饰根：剥离转引尾缀、括号说明与编码后，
    /// 若主词区含逗号且末段以小写 ASCII 字母开头（如 "Stiffness, joint" / "Mouse, joint"），则为倒装限定而非并列同义词。
    /// </summary>
    private static bool HasStandaloneOtherQualifier(string text)
    {
        var idx = 0;
        while ((idx = text.IndexOf("其他", idx, StringComparison.Ordinal)) >= 0)
        {
            var precededByCoord = idx > 0 && text[idx - 1] is '和' or '及' or '与' or '或';
            if (!precededByCoord)
                return true;
            idx += 2;
        }
        return false;
    }


    [GeneratedRegex(@"(?:\A|(?<=[,;、。+和及或但 \t\r\n])|(?<=另有)|(?<=还有)|(?<=同时有)|(?<=并有))与(?<topic>(?:(?!有关|问题)[^,;。+\r\n]){1,64})有关的(?<other>其他)(?:的|特指的?)?问题")]
    private static partial Regex RelatedOtherProblemRegex();

    [GeneratedRegex(@"(?<other>其他)(?:的|特指的?)?(?<topic>(?:(?!有关|问题|其他)[^,;、。+和及与\r\n]){0,64})问题")]
    private static partial Regex AttachedOtherProblemRegex();

    [GeneratedRegex(@"(?:\A|(?<=[,;、。+\r\n]))[ \t]*其他(?:的|特指的?)?[ \t]*(?=\z|[,;、。+\r\n])")]
    private static partial Regex UnattachedOtherProblemRegex();

    private static bool IsProblemOtherNec(IndexNodeRuntime child, string root, IcdKnowledgeSnapshot snapshot) =>
        root == "问题" && child.HasNec && IsOtherSpecifiedTargetNode(child, snapshot);

    private static bool HasOtherProblemEvidence(
        DiagnosisParseResult parse, IReadOnlyList<PathNodeStep> path, int ancestorCount, IcdKnowledgeSnapshot snapshot)
    {
        var text = parse.NormalizedText;
        if (!text.Contains("其他", StringComparison.Ordinal))
            return true;

        if (HasExplicitOtherChoiceArm(parse, path, ancestorCount, snapshot))
            return true;

        var linked = text.Contains("有关的其他", StringComparison.Ordinal)
            ? RelatedOtherProblemRegex().Matches(text) : null;
        var attached = AttachedOtherProblemRegex().Matches(text);
        if (linked is not { Count: > 0 } &&
            !attached.Any(match => AtOtherProblemStart(text, match.Index, allowConjunction: true) || IsDenied(match)) &&
            !UnattachedOtherProblemRegex().IsMatch(text))
            return true; // no definite sentence structure; keep legacy single-topic matching

        if (linked is not null)
            foreach (Match relation in linked)
                if (!HasAdjacentOtherDenial(text, relation.Index) &&
                    TopicSupportsAncestry(relation.Groups["topic"], parentMustBeWhole: false))
                    return true;

        // A denial still owns its own marker. Do not borrow it from any other phrase.
        foreach (Match phrase in attached)
        {
            if (linked?.Any(relation => relation.Groups["other"].Index == phrase.Groups["other"].Index) == true ||
                IsDenied(phrase))
                continue;
            var topic = phrase.Groups["topic"];
            if (topic.Length > 0 && AtOtherProblemStart(text, phrase.Index, allowConjunction: true) &&
                TopicSupportsAncestry(topic, parentMustBeWhole: true))
                return true;
            if (topic.Length == 0 && TopicImmediatelyPrecedesOther(phrase.Index))
                return true;
        }
        return false;

        bool IsDenied(Match phrase) =>
            HasAdjacentOtherDenial(text, phrase.Index) || IsExplicitNotOtherProblem(text, phrase);

        IEnumerable<string> TopicForms(PathNodeStep step)
        {
            var forms = step.ConsumedTokens.Prepend(step.CleanNameZh).Where(term => term.Length > 0);
            return snapshot.NodesBySourceId.TryGetValue(step.SourceId, out var node) &&
                   !node.BracketSynonyms.IsDefaultOrEmpty
                ? forms.Concat(node.BracketSynonyms.Where(term => term.Length > 0))
                : forms;
        }

        bool TopicImmediatelyPrecedesOther(int marker)
        {
            var cursor = marker > 0 && text[marker - 1] == '的' ? marker - 1 : marker;
            var found = false;
            for (var i = ancestorCount - 1; i >= 1; i--)
            {
                if (path[i].NodeType == IndexNodeType.RelationConnector) continue;
                var form = TopicForms(path[i])
                    .Where(term => text.AsSpan(0, cursor).EndsWith(term, StringComparison.Ordinal))
                    .MaxBy(term => term.Length);
                if (form is null) return false;
                cursor -= form.Length;
                found = true;
            }
            return found && AtOtherProblemStart(text, cursor, allowConjunction: true) &&
                !HasAdjacentOtherDenial(text, cursor);
        }

        bool TopicSupportsAncestry(Group topic, bool parentMustBeWhole)
        {
            var end = topic.Index + topic.Length;
            if (parse.Entities.Any(e => e.Status == ClinicalAssertionStatus.PresentNegative &&
                e.TextStart < end && e.TextStart + e.TextLength > topic.Index))
                return false;
            var cursor = topic.Index;
            var foundTopic = false;
            for (var i = 1; i < ancestorCount; i++)
            {
                var step = path[i];
                if (step.NodeType == IndexNodeType.RelationConnector) continue;
                foundTopic = true;
                var forms = TopicForms(step);
                if (parentMustBeWhole)
                {
                    var next = forms
                        .Where(term => text.AsSpan(cursor, end - cursor).StartsWith(term, StringComparison.Ordinal))
                        .MaxBy(term => term.Length);
                    if (next is null) return false;
                    cursor += next.Length;
                }
                else if (!forms.Contains(topic.Value, StringComparer.Ordinal) &&
                         !parse.Entities.Any(e =>
                             e.Status == ClinicalAssertionStatus.PresentPositive && e.Source != "semantic-inference" &&
                             e.TextStart >= topic.Index && e.TextLength > 0 && e.TextStart + e.TextLength <= end &&
                             (forms.Contains(e.SurfaceText, StringComparer.Ordinal) ||
                              forms.Contains(e.NormalizedValue, StringComparer.Ordinal))))
                {
                    return false;
                }
            }
            return foundTopic && (!parentMustBeWhole || cursor == end);
        }
    }


    private static bool AtOtherProblemStart(string text, int start, bool allowConjunction = false)
    {
        var prefix = text.AsSpan(0, start).TrimEnd(" \t".AsSpan());
        return prefix.IsEmpty || prefix[^1] is ',' or ';' or '、' or '。' or '+' or '\r' or '\n' ||
            allowConjunction && prefix[^1] is ('和' or '及' or '但' or '并') ||
            prefix.EndsWith("另有", StringComparison.Ordinal) ||
            prefix.EndsWith("还有", StringComparison.Ordinal) ||
            prefix.EndsWith("并有", StringComparison.Ordinal) ||
            prefix.EndsWith("同时有", StringComparison.Ordinal);
    }

    private static bool AtOtherProblemEnd(string text, int end)
    {
        var tail = text.AsSpan(end).TrimStart(" \t".AsSpan());
        return tail.IsEmpty || tail[0] is ',' or ';' or '、' or '。' or '+' or '\r' or '\n' or '.';
    }

    // The established related-clause guard keeps its previous denial vocabulary and boundary.
    private static bool HasAdjacentOtherDenial(string text, int start)
    {
        var prefix = text.AsSpan(0, start).TrimEnd(" \t".AsSpan());
        var length = prefix.EndsWith("不涉及", StringComparison.Ordinal) ? 3 :
            prefix.EndsWith("否认", StringComparison.Ordinal) ? 2 : 0;
        if (length == 0) return false;
        var preceding = prefix[..^length].TrimEnd(" \t".AsSpan());
        return preceding.IsEmpty || preceding[^1] is ',' or ';' or '、' or '。' or '+' or '和' or '及' or '或' or '但' or '并' or '\r' or '\n';
    }

    private static bool IsExplicitNotOtherProblem(string text, Match phrase)
    {
        var prefix = text.AsSpan(0, phrase.Index).TrimEnd(" \t".AsSpan());
        return prefix.EndsWith("不是", StringComparison.Ordinal) &&
               AtOtherProblemStart(text, prefix.Length - 2) &&
               AtOtherProblemEnd(text, phrase.Index + phrase.Length);
    }

    private static bool MayContainOtherProblemDenial(string text) =>
        text.Contains("不是", StringComparison.Ordinal) ||
        text.Contains("否认", StringComparison.Ordinal) ||
        text.Contains("不涉及", StringComparison.Ordinal);

    private static bool IsCompleteOtherProblemDenial(string text, Match phrase) =>
        IsExplicitNotOtherProblem(text, phrase) ||
        (HasAdjacentOtherDenial(text, phrase.Index) && AtOtherProblemEnd(text, phrase.Index + phrase.Length));

    private enum OrdinaryProblemTopicSupport { Usual, DeniedOnly, ChoiceOnly }

    // Only assess a real branch under “问题”; never infer a new topic from an “other” phrase.
    private static OrdinaryProblemTopicSupport AssessOrdinaryProblemTopic(
        IndexNodeRuntime node, DiagnosisParseResult parse, IcdKnowledgeSnapshot snapshot)
    {
        var text = parse.NormalizedText;
        if (node.CleanNameZh.Length == 0 || !text.Contains("其他", StringComparison.Ordinal) ||
            (!MayContainOtherProblemDenial(text) && !text.Contains('或')))
            return OrdinaryProblemTopicSupport.Usual;

        var forms = node.BracketSynonyms.IsDefaultOrEmpty
            ? new[] { node.CleanNameZh }
            : node.BracketSynonyms.Prepend(node.CleanNameZh).Where(s => s.Length > 0).ToArray();
        var mentions = AttachedOtherProblemRegex().Matches(text);
        var denied = mentions.Any(m => forms.Contains(m.Groups["topic"].Value, StringComparer.Ordinal) &&
            IsCompleteOtherProblemDenial(text, m));
        var choice = mentions.Any(m =>
        {
            var body = m.Groups["topic"];
            var split = body.Value.IndexOf('或');
            var end = body.Index + body.Length;
            return split > 0 && split < body.Length - 1 &&
                AtOtherProblemStart(text, m.Index) && AtOtherProblemEnd(text, m.Index + m.Length) &&
                !forms.Contains(body.Value, StringComparer.Ordinal) &&
                (body.Value.Split('或').Any(part => forms.Contains(part.Trim(), StringComparer.Ordinal)) ||
                 parse.Entities.Any(e =>
                     e.Status == ClinicalAssertionStatus.PresentPositive && e.Source != "semantic-inference" &&
                     e.TextStart >= body.Index && e.TextLength > 0 && e.TextStart + e.TextLength <= end &&
                     (forms.Contains(e.SurfaceText, StringComparer.Ordinal) ||
                      forms.Contains(e.NormalizedValue, StringComparer.Ordinal))));
        });
        if (!denied && !choice)
            return OrdinaryProblemTopicSupport.Usual;

        // A separate, complete affirmative topic can preserve this branch. A bare word hit
        // outside the scope or a simple “和” after the denied phrase cannot turn it positive.
        if (mentions.Any(m => AtOtherProblemStart(text, m.Index) && AtOtherProblemEnd(text, m.Index + m.Length) &&
                             !HasAdjacentOtherDenial(text, m.Index) && !IsExplicitNotOtherProblem(text, m) &&
                             forms.Contains(m.Groups["topic"].Value, StringComparer.Ordinal)) ||
            (text.Contains("有关的其他", StringComparison.Ordinal) &&
             RelatedOtherProblemRegex().Matches(text).Any(m =>
                 AtOtherProblemStart(text, m.Index) && !HasAdjacentOtherDenial(text, m.Index) &&
                 forms.Contains(m.Groups["topic"].Value, StringComparer.Ordinal))) ||
            forms.Any(form => form.Length > 0 &&
                (HasAffirmative(form) || snapshot.GetChildren(node.SourceId).Any(child =>
                    !child.HasNec && !child.HasNos && child.RedirectType == RedirectType.None &&
                    child.DataQualityStatus == "Normal" && !child.Codes.IsDefaultOrEmpty &&
                    child.CleanNameZh.Length > 0 && HasAffirmative(form + child.CleanNameZh)))))
            return OrdinaryProblemTopicSupport.Usual;

        return choice ? OrdinaryProblemTopicSupport.ChoiceOnly : OrdinaryProblemTopicSupport.DeniedOnly;

        bool HasAffirmative(string term) =>
            HasCompleteAffirmative(term + "问题") ||
            HasCompleteAffirmative(term + "其他问题") ||
            HasCompleteAffirmative(term + "其他的问题");

        bool HasCompleteAffirmative(string complete)
        {
            for (var start = text.IndexOf(complete, StringComparison.Ordinal); start >= 0;
                 start = text.IndexOf(complete, start + complete.Length, StringComparison.Ordinal))
                if (AtOtherProblemStart(text, start) && AtOtherProblemEnd(text, start + complete.Length))
                    return true;
            return false;
        }
    }

    private static bool HasEnglishInvertedQualifier(string? originalNameEn)
    {
        if (string.IsNullOrWhiteSpace(originalNameEn))
            return false;
        var s = System.Text.RegularExpressions.Regex.Split(
            originalNameEn,
            @"\s+[-–]\s*see|\(see\s",
            System.Text.RegularExpressions.RegexOptions.IgnoreCase)[0];
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\([^)]*\)", string.Empty);
        s = System.Text.RegularExpressions.Regex.Replace(s, @"\s+[A-Z]\d[\dA-Z.\-*+]*.*$", string.Empty).Trim();
        var lastComma = s.LastIndexOf(',');
        if (lastComma < 0 || lastComma + 1 >= s.Length)
            return false;
        var tail = s[(lastComma + 1)..].TrimStart();
        return tail.Length > 0 && tail[0] is >= 'a' and <= 'z';
    }

    private static bool IsOtherSpecifiedTargetNode(IndexNodeRuntime child, IcdKnowledgeSnapshot snapshot)
    {
        if (snapshot.GetRedirects(child.SourceId).Any(e => e.TargetKind == "ExternalTable"))
            return false;
        if (PrimaryOtherSpecifiedNodeNames.Contains(child.CleanNameZh))
            return true;
        if (child.CleanNameZh is "特指部位" or "特指单一的部位")
            return !snapshot.GetChildren(child.ParentSourceId).Any(s => PrimaryOtherSpecifiedNodeNames.Contains(s.CleanNameZh));
        return false;
    }

    private static (string Genus, ParsedEntity Entity)? MatchCompoundPathogen(
        IndexNodeRuntime parent, IndexNodeRuntime? leaf, DiagnosisParseResult parse,
        HashSet<string> remaining, IcdKnowledgeSnapshot snapshot)
    {
        var genus = parent.CleanNameZh;
        if (genus.StartsWith("由于", StringComparison.Ordinal)) genus = genus[2..];
        if (genus.Length < 2 || parent.HasNec || parent.HasNos) return null;

        foreach (var e in parse.Entities)
        {
            if (e.Dimension is not ("Pathogen" or "PathogenSubtype") ||
                e.Status != ClinicalAssertionStatus.PresentPositive || e.Source == "semantic-inference" ||
                !remaining.Contains(e.NormalizedValue) || !remaining.Contains(e.SurfaceText) ||
                e.NormalizedValue.Length <= genus.Length || !e.NormalizedValue.EndsWith(genus, StringComparison.Ordinal))
                continue;

            // 只承接原文中直接修饰主病的病原体，避免跨分句、否定前缀或病原体内部借词。
            var text = parse.OriginalText.Trim();
            if (!text.StartsWith(e.NormalizedValue, StringComparison.Ordinal)) continue;
            var rest = text[e.NormalizedValue.Length..];
            if (!parse.Entities.Any(d => d.Dimension == "CoreDisease" && d.Status == ClinicalAssertionStatus.PresentPositive &&
                rest.EndsWith(d.SurfaceText, StringComparison.Ordinal) &&
                rest[..^d.SurfaceText.Length] is "性" or "引起的" or "所致的" or "导致的"))
                continue;
            var species = e.NormalizedValue[..^genus.Length];
            var matches = snapshot.GetChildren(parent.SourceId).Where(n =>
                n.NodeType == IndexNodeType.CodeTerminal && !n.HasNec && !n.HasNos &&
                n.CleanNameZh == species).Take(2).ToArray();
            if (matches.Length == 1 && (leaf == null || matches[0].SourceId == leaf.SourceId))
                return (genus, e);
        }
        return null;
    }

    private static bool IsPathogenGenusSuffixMatch(IndexNodeRuntime node, string nodeStr, string tok, DiagnosisParseResult parse)
    {
        if (string.IsNullOrWhiteSpace(nodeStr) || string.IsNullOrWhiteSpace(tok) || nodeStr.Length < 3 || tok.Length <= nodeStr.Length)
            return false;
        if (node.NonEssentialModifiers.IsDefaultOrEmpty)
            return false;
        if (!tok.EndsWith(nodeStr, StringComparison.OrdinalIgnoreCase))
            return false;

        var isPathogenTok = parse.Entities.Any(e =>
            e.Status == ClinicalAssertionStatus.PresentPositive &&
            e.Source != "semantic-inference" &&
            e.Dimension is "Pathogen" or "PathogenSubtype" &&
            (e.SurfaceText.Equals(tok, StringComparison.OrdinalIgnoreCase) ||
             e.NormalizedValue.Equals(tok, StringComparison.OrdinalIgnoreCase)));
        if (!isPathogenTok)
            return false;

        // 仅当修饰前缀可由节点自身括号非必要修饰词完全拼合覆盖时才允许属名匹配（如 11458 念珠菌(白色)(热带) 匹配 热带白色念珠菌），
        // 严禁把具体种名（如 堪萨斯分枝杆菌 / 肺炎链球菌）截胡到泛化属节点。
        var prefix = tok[..^nodeStr.Length].TrimEnd('性', '的');
        if (prefix.Length == 0)
            return false;

        var mods = node.NonEssentialModifiers
            .Where(m => !string.IsNullOrWhiteSpace(m))
            .OrderByDescending(m => m.Length)
            .ToList();
        var rem = prefix;
        var progressed = true;
        while (rem.Length > 0 && progressed)
        {
            progressed = false;
            foreach (var mod in mods)
            {
                if (rem.StartsWith(mod, StringComparison.OrdinalIgnoreCase))
                {
                    rem = rem[mod.Length..];
                    progressed = true;
                    break;
                }
            }
        }
        return rem.Length == 0;
    }

    private static bool IsGramPolarityMatch(string nodeStr, string tok, DiagnosisParseResult parse)
    {
        if (nodeStr is not ("革兰氏阴性" or "革兰阴性" or "革兰氏阳性" or "革兰阳性"))
            return false;

        var isGramEntity = parse.Entities.Any(e =>
            e.Status == ClinicalAssertionStatus.PresentPositive &&
            e.CanonicalConceptId.StartsWith("PATH_GRAM_", StringComparison.Ordinal) &&
            (e.SurfaceText.Equals(tok, StringComparison.OrdinalIgnoreCase) ||
             e.NormalizedValue.Equals(tok, StringComparison.OrdinalIgnoreCase)));
        if (!isGramEntity)
            return false;

        return (nodeStr.Contains("阴性", StringComparison.Ordinal) && tok.Contains("阴性", StringComparison.Ordinal)) ||
               (nodeStr.Contains("阳性", StringComparison.Ordinal) && tok.Contains("阳性", StringComparison.Ordinal));
    }

    /// <summary>
    /// 兄弟专属病原体检查（红线 3）：判断同一父节点下是否存在直接命中目标具体病原体的非泛称兄弟节点
    /// （支持「由于」等关系连接词下 1 层子节点直查），避免在有专属节点时错入泛称或「特指 NEC」分支。
    /// </summary>
    private static bool HasSpecificPathogenSibling(
        int parentSourceId,
        int selfSourceId,
        IReadOnlyList<ParsedEntity> specificPathogens,
        DiagnosisParseResult parse,
        IcdKnowledgeSnapshot snapshot)
    {
        if (specificPathogens.Count == 0 || parentSourceId <= 0)
            return false;

        bool MatchesSpecificNode(IndexNodeRuntime candNode)
        {
            if (candNode.SourceId == selfSourceId)
                return false;
            if (PathogenSpecificityHelper.ResolveGenericTaxonNodeClass(candNode) is not null)
                return false;
            if (PathogenSpecificityHelper.IsPathogenSpecifiedNecNode(candNode) ||
                candNode.CleanNameZh is "特指的" or "特指")
                return false;

            var nameCandidates = new List<string> { candNode.CleanNameZh };
            if (!candNode.BracketSynonyms.IsDefaultOrEmpty)
                nameCandidates.AddRange(candNode.BracketSynonyms);
            if (!candNode.ExpandedVariants.IsDefaultOrEmpty)
                nameCandidates.AddRange(candNode.ExpandedVariants);

            foreach (var sp in specificPathogens)
            {
                var tokens = new[] { sp.SurfaceText, sp.NormalizedValue }
                    .Where(t => !string.IsNullOrWhiteSpace(t))
                    .Distinct(StringComparer.OrdinalIgnoreCase);
                foreach (var tok in tokens)
                {
                    var expanded = IndexMatchSynonymHelper.ExpandForIndexSearch(tok, snapshot);
                    foreach (var nodeStr in nameCandidates)
                    {
                        if (string.IsNullOrWhiteSpace(nodeStr) || nodeStr.Equals("NEC", StringComparison.OrdinalIgnoreCase))
                            continue;
                        if (expanded.Any(c => IsDirectOrSegmentMatch(nodeStr, c, parse)) ||
                            IsGramPolarityMatch(nodeStr, tok, parse) ||
                            IsPathogenSpeciesSemanticMatch(nodeStr, tok, parse) ||
                            IsGenusSpeciesSplitMatch(nodeStr, tok, parse, snapshot) ||
                            IsPathogenGenusSuffixMatch(candNode, nodeStr, tok, parse))
                        {
                            return true;
                        }
                    }
                }
            }
            return false;
        }

        foreach (var sib in snapshot.GetChildren(parentSourceId))
        {
            if (sib.SourceId == selfSourceId)
                continue;
            if (sib.NodeType == IndexNodeType.RelationConnector)
            {
                if (snapshot.GetChildren(sib.SourceId).Any(MatchesSpecificNode))
                    return true;
                continue;
            }
            if (MatchesSpecificNode(sib))
                return true;
        }

        return false;
    }

    private static bool ShouldAllowSemanticBridge(IndexNodeRuntime child, DiagnosisParseResult parse, IcdKnowledgeSnapshot snapshot)
    {
        // 42736 "传染性 NEC" 下面挂着 "由于 -> 大肠杆菌/耶尔森菌/葡萄球菌/细菌"，允许 Pathogen 或 PathogenSubtype 穿透
        if (child.CleanNameZh == "传染性" && parse.Entities.Any(e => e.Dimension is "Pathogen" or "PathogenSubtype"))
            return true;

        return false;
    }

    /// <summary>
    /// 通用属种两级拆分匹配：将「种+属」复合病原体（如「艰难梭状芽孢杆菌」「金黄色葡萄球菌」）
    /// 结合诊断中的属级实体拆分为 (种名, 属名)，以匹配「属节点 → 种节点」两级索引结构。
    /// </summary>
    private static bool IsGenusSpeciesSplitMatch(string nodeName, string token, DiagnosisParseResult parse, IcdKnowledgeSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(nodeName) || string.IsNullOrWhiteSpace(token))
            return false;

        var tokenIsSpecies = false;
        foreach (var e in parse.Entities)
        {
            if (e.Status == ClinicalAssertionStatus.PresentPositive &&
                e.Dimension == "PathogenSubtype" &&
                e.Source != "semantic-inference" &&
                (string.Equals(e.SurfaceText, token, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(e.NormalizedValue, token, StringComparison.OrdinalIgnoreCase)))
            {
                tokenIsSpecies = true;
                break;
            }
        }
        if (!tokenIsSpecies)
            return false;

        var genusCandidates = parse.Entities
            .Where(e => e.Status == ClinicalAssertionStatus.PresentPositive && e.Dimension == "Pathogen")
            .SelectMany(e => new[] { e.NormalizedValue, e.SurfaceText })
            .SelectMany(g => new[] { g, g.Replace('孢', '胞'), g.Replace('胞', '孢') })
            .Where(g => g.Length >= 2)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        foreach (var g in genusCandidates)
        {
            if (token.Length <= g.Length || !token.EndsWith(g, StringComparison.OrdinalIgnoreCase))
                continue;

            var species = token[..^g.Length].TrimEnd('性', '的');
            if (species.Length == 0) continue;

            var speciesVariants = new List<string> { species };
            foreach (var syn in IndexMatchSynonymHelper.ExpandForIndexSearch(species, snapshot))
            {
                if (!speciesVariants.Contains(syn, StringComparer.OrdinalIgnoreCase))
                    speciesVariants.Add(syn);
            }

            if (speciesVariants.Any(sv => nodeName.Equals(sv, StringComparison.OrdinalIgnoreCase) ||
                                          nodeName.Contains(sv, StringComparison.OrdinalIgnoreCase)))
                return true;
        }

        return nodeName.Contains(token, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 病原体种级名称的语义等价匹配。
    /// 第一卷索引与国临 V2.0 临床病名对同一菌种的中文写法常有细微差异，
    /// 例如「小肠结肠炎耶尔森菌」(索引) vs「小肠结肠耶尔森菌」(国临 A04.600)。
    /// 通过剥离「炎/性/病/的」等尾部修饰后比较核心词来判断二者是否指同一菌种。
    /// </summary>
    private static bool IsPathogenSpeciesSemanticMatch(string nodeName, string token, DiagnosisParseResult parse)
    {
        if (string.IsNullOrWhiteSpace(nodeName) || string.IsNullOrWhiteSpace(token))
            return false;

        // 仅对种级亚型实体（PathogenSubtype）启用。
        // 属级病原体（Pathogen）不得参与，避免「钩端螺旋体的」[11258] 这类
        // 「属名+的」节点被属名 token 误命中，进而拉出冗余的转引路径。
        var tokenIsSpecies = false;
        foreach (var e in parse.Entities)
        {
            if (e.Status == ClinicalAssertionStatus.PresentPositive &&
                e.Dimension == "PathogenSubtype" &&
                e.Source != "semantic-inference" &&
                (string.Equals(e.SurfaceText, token, StringComparison.OrdinalIgnoreCase) ||
                 string.Equals(e.NormalizedValue, token, StringComparison.OrdinalIgnoreCase)))
            {
                tokenIsSpecies = true;
                break;
            }
        }
        if (!tokenIsSpecies)
            return false;

        var nodeCore = NormalizePathogenSpeciesCore(nodeName);
        var tokenCore = NormalizePathogenSpeciesCore(token);
        if (nodeCore.Length < 3 || tokenCore.Length < 3)
            return false;

        if (!nodeCore.Equals(tokenCore, StringComparison.OrdinalIgnoreCase))
            return false;

        // 节点名必须确实是以该菌种结尾（避免「肠的」「肠道」等泛词被误判）
        return nodeName.Contains(tokenCore, StringComparison.OrdinalIgnoreCase) ||
               tokenCore.Contains(nodeCore, StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 病原体种名的核心词归一：剥离「炎/性/病/的/菌(属名保留)」等不影响菌种识别的尾部修饰。
    /// 例：「小肠结肠炎耶尔森菌」→「小肠结肠耶尔森菌」。
    /// </summary>
    private static string NormalizePathogenSpeciesCore(string name)
    {
        var s = name.Trim();
        // 「属名+的」只是语法后缀，不构成种级变体，直接剥离后即视为与属名等同
        if (s.Length > 2 && s.EndsWith("的", StringComparison.Ordinal))
            return s[..^1];

        foreach (var suffix in new[] { "性", "病" })
        {
            if (s.Length > 3 && s.EndsWith(suffix, StringComparison.Ordinal))
                s = s[..^suffix.Length];
        }
        // 「X炎Y菌」→「XY菌」（去掉夹在中间的「炎」字）
        if (s.Length > 4 && s.Contains("炎", StringComparison.Ordinal))
        {
            var idx = s.IndexOf("炎", StringComparison.Ordinal);
            if (idx > 0 && idx < s.Length - 1)
                s = s.Remove(idx, 1);
        }
        return s;
    }

    private static bool HasUnmentionedObstetricContext(IndexNodeRuntime node, DiagnosisParseResult parse)
    {
        var obstetricMarkers = new[] { "产科", "产褥", "剖宫产", "分娩", "妊娠" };
        var text = (node.OriginalNameZh ?? string.Empty) + "|" + node.CleanNameZh;
        return obstetricMarkers.Any(m =>
            text.Contains(m, StringComparison.Ordinal) &&
            !parse.NormalizedText.Contains(m, StringComparison.Ordinal));
    }

    private static bool HasCrossPeriodObstetricConflict(string? cleanPathText, DiagnosisParseResult parse)
    {
        if (string.IsNullOrWhiteSpace(cleanPathText))
            return false;
        var diag = parse.NormalizedText;
        var hasPregnancy = diag.Contains("妊娠", StringComparison.Ordinal);
        var hasPuerperium = diag.Contains("产褥", StringComparison.Ordinal) || diag.Contains("产后", StringComparison.Ordinal);
        var hasDelivery = diag.Contains("分娩", StringComparison.Ordinal);

        if (hasPregnancy && !hasPuerperium && !hasDelivery &&
            cleanPathText.Contains("产褥", StringComparison.Ordinal))
        {
            return true;
        }

        if (hasPuerperium && !hasPregnancy &&
            cleanPathText.Contains("妊娠", StringComparison.Ordinal))
        {
            return true;
        }

        return false;
    }

    private static NodeTokenMatchResult MatchNodeTokens(IndexNodeRuntime node, DiagnosisParseResult parse, HashSet<string> remaining, IcdKnowledgeSnapshot snapshot, bool allowDiseaseCompoundStem = false)
    {
        var matched = new List<string>();
        var softMatched = new List<string>();
        HashSet<string>? allDiagTokensLazy = null;
        HashSet<string> GetAllDiagTokens() => allDiagTokensLazy ??= BuildConsumableTokens(parse);

        // 通用否定特征阻断：先零分配检查是否存在否定实体，避免对全部正向节点分配 HashSet
        var hasNegatedEntity = false;
        foreach (var e in parse.Entities)
        {
            if (e.Status == ClinicalAssertionStatus.PresentNegative)
            {
                hasNegatedEntity = true;
                break;
            }
        }
        if (hasNegatedEntity)
        {
            var negatedTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var ne in parse.Entities.Where(e => e.Status == ClinicalAssertionStatus.PresentNegative))
            {
                if (!string.IsNullOrWhiteSpace(ne.NormalizedValue))
                    negatedTokens.Add(ne.NormalizedValue);
                if (!string.IsNullOrWhiteSpace(ne.SurfaceText))
                    negatedTokens.Add(ne.SurfaceText);
                if (ne.SurfaceText is { Length: >= 3 } && (ne.SurfaceText[0] == '非' || ne.SurfaceText[0] == '无'))
                {
                    var posCore = ne.SurfaceText[1..];
                    negatedTokens.Add(posCore);
                    foreach (var syn in IndexMatchSynonymHelper.ExpandForIndexSearch(posCore, snapshot))
                    {
                        if (!string.IsNullOrWhiteSpace(syn))
                        {
                            negatedTokens.Add(syn);
                            if (syn.Length > 2 && syn[^1] is '性' or '的')
                                negatedTokens.Add(syn[..^1]);
                        }
                    }
                }
            }
            if (negatedTokens.Count > 0)
            {
                var nodeIsNegated = node.CleanNameZh.StartsWith("非", StringComparison.Ordinal) ||
                                    node.CleanNameZh.StartsWith("无", StringComparison.Ordinal) ||
                                    node.CleanNameZh.Contains("不伴", StringComparison.Ordinal);

                if (!nodeIsNegated)
                {
                    var headSeg = IndexTermSplitter.SplitCommaSegments(node.CleanNameZh).FirstOrDefault() ?? node.CleanNameZh;
                    var strippedHead = headSeg.Length > 2 && headSeg[^1] is '性' or '的' ? headSeg[..^1] : headSeg;
                    if (negatedTokens.Contains(headSeg) || negatedTokens.Contains(strippedHead))
                    {
                        return new NodeTokenMatchResult(matched, softMatched);
                    }
                }
                else
                {
                    // 节点本身为显式否定描述（如「非痢疾性结肠炎」「非传染性」）：检查诊断否定词及其同义展开是否匹配否定前缀词面与剩余主体
                    ParsedEntity? negEnt = null;
                    string? matchedNegSyn = null;
                    foreach (var ne in parse.Entities.Where(e => e.Status == ClinicalAssertionStatus.PresentNegative))
                    {
                        foreach (var syn in IndexMatchSynonymHelper.ExpandForIndexSearch(ne.SurfaceText, snapshot))
                        {
                            if (!string.IsNullOrWhiteSpace(syn) && node.CleanNameZh.StartsWith(syn, StringComparison.OrdinalIgnoreCase))
                            {
                                negEnt = ne;
                                matchedNegSyn = syn;
                                break;
                            }
                        }
                        if (negEnt is not null) break;
                    }
                    if (negEnt is not null && matchedNegSyn is not null)
                    {
                        var tail = node.CleanNameZh[matchedNegSyn.Length..].TrimStart('的', ' ');
                        if (tail.Length == 0 ||
                            remaining.Any(r => IsDirectOrSegmentMatch(tail, r, parse)) ||
                            parse.NormalizedText.Contains(node.CleanNameZh, StringComparison.OrdinalIgnoreCase))
                        {
                            matched.Add(negEnt.SurfaceText);
                            foreach (var r in remaining)
                            {
                                if (tail.Length > 0 && IsDirectOrSegmentMatch(tail, r, parse))
                                    matched.Add(r);
                            }
                            return new NodeTokenMatchResult(matched, softMatched);
                        }
                    }
                }
            }
        }

        bool TryMatchSingleCandidate(string nodeStr, string tok)
        {
            if (nodeStr.Equals("NEC", StringComparison.OrdinalIgnoreCase))
                return false;

            if (tok == "甲" &&
                node.CleanNameZh == "甲" &&
                parse.Entities.Any(e => e.SurfaceText == "甲" && e.Dimension == "ClinicalSubtype") &&
                parse.Entities.All(e => !(e.SurfaceText == "甲" && e.Dimension == "AnatomicalSite")) &&
                (node.OriginalNameZh.Contains("淋巴管炎", StringComparison.Ordinal) ||
                 node.OriginalNameZh.Contains("指甲下的", StringComparison.Ordinal) ||
                 node.OriginalNameZh.Contains("(指)(趾)", StringComparison.Ordinal)))
            {
                return false;
            }

            bool MatchSingleCand(string cand)
            {
                if (IsDirectOrSegmentMatch(nodeStr, cand, parse))
                    return true;

                if (node.Level >= 1)
                {
                    var isPathogenTok = false;
                    foreach (var e in parse.Entities)
                    {
                        if (e.Status == ClinicalAssertionStatus.PresentPositive &&
                            e.Dimension == "Pathogen" &&
                            (string.Equals(e.SurfaceText, tok, StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(e.NormalizedValue, tok, StringComparison.OrdinalIgnoreCase)))
                        {
                            isPathogenTok = true;
                            break;
                        }
                    }
                    if (isPathogenTok &&
                        (IsDirectOrSegmentMatch(nodeStr, cand + "感染", parse) || IsDirectOrSegmentMatch(nodeStr, cand + "性感染", parse)))
                    {
                        return true;
                    }
                }

                if (tok == "葡萄球菌" && nodeStr.Contains("葡萄球菌", StringComparison.Ordinal))
                    return true;
                if (IsGramPolarityMatch(nodeStr, tok, parse))
                    return true;
                if (IsPathogenSpeciesSemanticMatch(nodeStr, tok, parse))
                    return true;
                if (IsGenusSpeciesSplitMatch(nodeStr, tok, parse, snapshot))
                    return true;
                if (node.Level >= 1 && IsPathogenGenusSuffixMatch(node, nodeStr, tok, parse))
                    return true;
                // 中文第三卷常将英文 "-ic" 病因形容词（如 alcoholic）译作「<病因>中毒性」，
                // 当诊断明确表达「<病因>所致/引起/性」且无「非<病因>」否定时允许对齐。
                if (node.Level >= 1 && tok.Length >= 2 &&
                    nodeStr.Equals(tok + "中毒性", StringComparison.OrdinalIgnoreCase) &&
                    !parse.NormalizedText.Contains("非" + tok, StringComparison.OrdinalIgnoreCase) &&
                    (parse.NormalizedText.Contains(tok + "所致", StringComparison.OrdinalIgnoreCase) ||
                     parse.NormalizedText.Contains(tok + "引起", StringComparison.OrdinalIgnoreCase) ||
                     parse.NormalizedText.Contains(tok + "性", StringComparison.OrdinalIgnoreCase)))
                {
                    return true;
                }
                // 平行双根「X病 ↔ 病 -> X」：仅限直接从 DiseaseCompoundRoot 进入（排除转引链）且位于「病」的直接 L1 子节点上。
                if (allowDiseaseCompoundStem &&
                    node.Level == 1 && tok.Length is >= 2 and <= 4 &&
                    tok.EndsWith("病", StringComparison.Ordinal) &&
                    nodeStr.Equals(tok[..^1], StringComparison.OrdinalIgnoreCase) &&
                    snapshot.NodesBySourceId.TryGetValue(node.ParentSourceId, out var disParent) &&
                    disParent.CleanNameZh.StartsWith("病", StringComparison.Ordinal))
                {
                    return true;
                }
                if (cand is "手术后" or "操作后" && IsPostproceduralTokenMatch(nodeStr, cand, parse, GetAllDiagTokens()))
                    return true;

                return false;
            }

            if (IndexMatchSynonymHelper.TryGetExpandedSynonyms(tok, snapshot, out var expandedSyn))
            {
                foreach (var cand in expandedSyn)
                {
                    if (MatchSingleCand(cand))
                        return true;
                }
            }
            else if (MatchSingleCand(tok))
            {
                return true;
            }

            // 具体疾病树下的单字解剖部位节点「－肠」（如 98 阿米巴病 → 103 －肠 A06.0）：
            // 仅在诊断具备显式「肠道」部位或明确肠道器官疾病（肠炎/结肠炎/痢疾等）时允许「肠道」下钻，
            // 且排除带 SeeAlso 的泛化转引过渡节点（如 11051 感染 → 11163 －肠(另见 小肠炎，传染性)），
            // 避免非肠炎感染诊断经 semantic-inference「肠道」误拉起 42714 小肠炎树。
            if (node.Level >= 1 &&
                node.RedirectType == RedirectType.None &&
                nodeStr == "肠" &&
                tok == "肠道" &&
                !(node.OriginalNameEn?.Contains("virus", StringComparison.OrdinalIgnoreCase) ?? false))
            {
                var hasExplicitIntestinalContext = parse.Entities.Any(e =>
                    e.Status == ClinicalAssertionStatus.PresentPositive &&
                    ((e.Dimension == "AnatomicalSite" && e.NormalizedValue == "肠道" && e.Source != "semantic-inference") ||
                     (e.Dimension == "CoreDisease" && e.NormalizedValue is "肠炎" or "小肠炎" or "胃肠炎" or "结肠炎" or "小肠结肠炎" or "痢疾" or "细菌性痢疾")));
                if (hasExplicitIntestinalContext)
                    return true;
            }

            // 显式「肠道 + 感染」诊断允许命中 11051 感染 → 11163 肠(另见 小肠炎，传染性) A09.0，
            // 以保留真实的部位路径及其官方 SeeAlso → 42736 交叉转引证据链。
            if (node.Level >= 1 &&
                node.ParentSourceId == 11051 &&
                node.RedirectType == RedirectType.SeeAlso &&
                nodeStr == "肠" &&
                tok == "肠道")
            {
                var hasExplicitIntestineAndInfection =
                    parse.Entities.Any(e =>
                        e.Status == ClinicalAssertionStatus.PresentPositive &&
                        e.Dimension == "AnatomicalSite" &&
                        e.NormalizedValue == "肠道" &&
                        e.Source != "semantic-inference") &&
                    parse.Entities.Any(e =>
                        e.Status == ClinicalAssertionStatus.PresentPositive &&
                        e.Dimension == "CoreDisease" &&
                        e.NormalizedValue == "感染" &&
                        e.Source != "semantic-inference");
                if (hasExplicitIntestineAndInfection)
                    return true;
            }

            return false;
        }

        bool TryMatchCommaCompositeHeadRequired(string compositeStr, out List<string> matchedInComposite)
        {
            matchedInComposite = new List<string>();
            var segs = IndexTermSplitter.SplitCommaSegments(compositeStr);
            if (segs.Length == 0) return false;

            var hitTokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var head = segs[0];
            var headStrongHit = false;
            var headWeakSuffixHit = false;

            foreach (var remTok in remaining)
            {
                if (TryMatchSingleCandidate(head, remTok))
                {
                    headStrongHit = true;
                    hitTokens.Add(remTok);
                }
            }

            if (!headStrongHit)
            {
                foreach (var anyTok in GetAllDiagTokens())
                {
                    if (TryMatchSingleCandidate(head, anyTok))
                    {
                        headStrongHit = true;
                        break;
                    }
                }
            }

            if (!headStrongHit &&
                head is "细菌" or "细菌性" or "病毒" or "病毒性" or "真菌" or "真菌性" or "霉菌" or "霉菌性" or "原虫" or "原虫性" or "寄生虫" or "寄生虫性")
            {
                var expectedTaxon = head[0] switch
                {
                    '细' => "Bacteria",
                    '病' => "Virus",
                    '真' or '霉' => "Fungus",
                    _ => "Parasite"
                };
                var matchingSpecs = PathogenSpecificityHelper.GetSpecificPathogens(parse)
                    .Where(p => string.Equals(p.TaxonClass, expectedTaxon, StringComparison.OrdinalIgnoreCase) &&
                                (remaining.Contains(p.SurfaceText) || remaining.Contains(p.NormalizedValue)))
                    .ToList();
                if (matchingSpecs.Count > 0 &&
                    !HasSpecificPathogenSibling(node.ParentSourceId, node.SourceId, matchingSpecs, parse, snapshot))
                {
                    headStrongHit = true;
                    foreach (var sp in matchingSpecs)
                    {
                        var spTok = remaining.Contains(sp.SurfaceText) ? sp.SurfaceText : sp.NormalizedValue;
                        if (!softMatched.Contains(spTok, StringComparer.OrdinalIgnoreCase))
                            softMatched.Add(spTok);
                    }
                }
            }

            if (!headStrongHit && head.Length >= 2 && parse.NormalizedText.Contains(head, StringComparison.OrdinalIgnoreCase))
            {
                headStrongHit = true;
            }

            if (!headStrongHit && IsGenericOrCompositeSuffixSatisfied(head, parse, GetAllDiagTokens()))
            {
                headWeakSuffixHit = true;
            }

            // 铁律 1：首段主词必中（直接拦住 弯曲菌，肠道 / 泌尿生殖系统，操作后 / 不保留，食物 / 悬浮物，玻璃体）
            if (!headStrongHit && !headWeakSuffixHit)
                return false;

            // 铁律 2：次段检查——若首段仅靠弱后缀命中，或次段为强场景/人群/时间/媒介限定词，则该次段也必须被诊断满足
            for (var i = 1; i < segs.Length; i++)
            {
                var seg = segs[i];
                var segHit = false;

                foreach (var remTok in remaining)
                {
                    if (TryMatchSingleCandidate(seg, remTok))
                    {
                        segHit = true;
                        hitTokens.Add(remTok);
                    }
                }

                if (!segHit)
                {
                    foreach (var anyTok in GetAllDiagTokens())
                    {
                        if (TryMatchSingleCandidate(seg, anyTok))
                        {
                            segHit = true;
                            break;
                        }
                    }
                }

                if (!segHit && seg.Length >= 2 && parse.NormalizedText.Contains(seg, StringComparison.OrdinalIgnoreCase))
                {
                    segHit = true;
                }

                if (!segHit && (headWeakSuffixHit || IsStrictContextQualifier(seg)))
                {
                    if (!IsGenericOrCompositeSuffixSatisfied(seg, parse, GetAllDiagTokens()) || headWeakSuffixHit || IsStrictContextQualifier(seg))
                        return false;
                }
            }

            matchedInComposite.AddRange(hitTokens);
            return matchedInComposite.Count > 0 || (node.Level == 0 && headStrongHit);
        }

        // 1. 先校验节点主名 CleanNameZh（若整串精确命中如「47，XXX」则短路，避免被逗号复合词规则劈开）
        if (remaining.TryGetValue(node.CleanNameZh, out var exactCleanTok))
        {
            if (!matched.Contains(exactCleanTok, StringComparer.OrdinalIgnoreCase))
                matched.Add(exactCleanTok);
        }
        var primaryCommaBlock = !IndexTermSplitter.IsSynonymCommaNode(node.CleanNameZh);
        if (primaryCommaBlock)
        {
            if (TryMatchCommaCompositeHeadRequired(node.CleanNameZh, out var andHits))
            {
                foreach (var h in andHits)
                {
                    if (!matched.Contains(h, StringComparer.OrdinalIgnoreCase))
                        matched.Add(h);
                }
            }
        }
        else
        {
            foreach (var tok in remaining)
            {
                if (TryMatchSingleCandidate(node.CleanNameZh, tok))
                    matched.Add(tok);
            }
        }

        // 1b. 同义词 BracketSynonyms 与自动括号可选字拼合变体 ExpandedVariants 匹配
        void MatchVariantList(ImmutableArray<string> variants)
        {
            if (variants.IsDefaultOrEmpty) return;
            foreach (var v in variants)
            {
                if (!IndexTermSplitter.IsSynonymCommaNode(v))
                {
                    if (TryMatchCommaCompositeHeadRequired(v, out var synHits))
                    {
                        foreach (var h in synHits)
                        {
                            if (!matched.Contains(h, StringComparer.OrdinalIgnoreCase))
                                matched.Add(h);
                        }
                    }
                }
                else
                {
                    foreach (var tok in remaining)
                    {
                        if (!matched.Contains(tok, StringComparer.OrdinalIgnoreCase) && TryMatchSingleCandidate(v, tok))
                            matched.Add(tok);
                    }
                }
            }
        }
        MatchVariantList(node.BracketSynonyms);
        MatchVariantList(node.ExpandedVariants);

        // 2. 全微生物大类（细菌/病毒/真菌/原虫）泛化承接：
        // 若节点为纯泛称病原体大类且当前尚未命中、同层也无专属病原体兄弟节点，允许以 SoftConsumed 方式承接同 TaxonClass 的 Tier 1 具体病原体
        // （绝不硬消费，保留具体病原体词元以便下游「由于 → 葡萄球菌」等专属节点继续下钻）
        if (matched.Count == 0 && softMatched.Count == 0 && (node.HasNec || !node.IsLeaf))
        {
            var genericNodeTaxon = PathogenSpecificityHelper.ResolveGenericTaxonNodeClass(node);
            if (genericNodeTaxon is not null)
            {
                var allTaxonSpecs = PathogenSpecificityHelper.GetSpecificPathogens(parse)
                    .Where(p => string.Equals(p.TaxonClass, genericNodeTaxon, StringComparison.OrdinalIgnoreCase))
                    .ToList();
                var matchingTaxonSpecs = allTaxonSpecs
                    .Where(p => remaining.Contains(p.SurfaceText) || remaining.Contains(p.NormalizedValue))
                    .ToList();
                if (matchingTaxonSpecs.Count > 0 &&
                    !HasSpecificPathogenSibling(node.ParentSourceId, node.SourceId, allTaxonSpecs, parse, snapshot))
                {
                    foreach (var p in matchingTaxonSpecs)
                    {
                        if (remaining.Contains(p.SurfaceText)) softMatched.Add(p.SurfaceText);
                        else if (remaining.Contains(p.NormalizedValue)) softMatched.Add(p.NormalizedValue);
                    }
                }
            }
        }

        // 3. 仅当节点主名已命中（或属于非叶/同义的 L0 根节点）时，才允许 NonEssentialModifiers 顺带消费诊断中的可选修饰词
        // 核心修复：对非叶节点 (!node.IsLeaf)，NonEssentialModifiers 计入 SoftConsumed（不从 remaining 删除），
        // 避免 L0 括号修饰词（如 喉炎(急性)）提前吞掉下级实质区分节点（急性 J04.0）所需修饰词。
        if ((matched.Count > 0 || (node.Level == 0 && (!node.IsLeaf || !primaryCommaBlock))) && !node.NonEssentialModifiers.IsDefaultOrEmpty)
        {
            var isNonLeafPathogenNode = !node.IsLeaf &&
                parse.Entities.Any(e => e.Dimension == "Pathogen" &&
                    (matched.Contains(e.SurfaceText, StringComparer.OrdinalIgnoreCase) ||
                     matched.Contains(e.NormalizedValue, StringComparer.OrdinalIgnoreCase)));
            HashSet<string>? coreDiseaseTokens = isNonLeafPathogenNode
                ? parse.Entities
                    .Where(e => e.Dimension == "CoreDisease")
                    .SelectMany(e => new[] { e.SurfaceText, e.NormalizedValue })
                    .ToHashSet(StringComparer.OrdinalIgnoreCase)
                : null;

            foreach (var tok in remaining)
            {
                if (matched.Contains(tok, StringComparer.OrdinalIgnoreCase) ||
                    softMatched.Contains(tok, StringComparer.OrdinalIgnoreCase))
                    continue;
                if (isNonLeafPathogenNode && coreDiseaseTokens is not null && coreDiseaseTokens.Contains(tok)) continue;
                if (node.NonEssentialModifiers.Any(mod => TryMatchSingleCandidate(mod, tok)))
                {
                    if (!node.IsLeaf)
                        softMatched.Add(tok);
                    else
                        matched.Add(tok);
                }
            }
        }

        // 保护：避免已落码的“细菌性”节点继续凭 semantic-inference 的“志贺菌”重复下钻到 21683；保留给 [11051 感染 -> 11837 志贺菌] 交叉分支
        if (node.ParentSourceId == 21675 && node.CleanNameZh == "志贺菌" &&
            parse.Entities.Any(e => e.NormalizedValue == "志贺菌" && e.Source == "semantic-inference") &&
            parse.Entities.All(e => !(e.NormalizedValue == "志贺菌" && e.Source != "semantic-inference")))
        {
            matched.Clear();
            softMatched.Clear();
        }

        return new NodeTokenMatchResult(matched, softMatched);
    }

    private static bool IsPostproceduralTokenMatch(
        string nodeStr,
        string query,
        DiagnosisParseResult parse,
        HashSet<string> allDiagTokens)
    {
        if (query is not ("手术后" or "操作后"))
            return false;

        if (nodeStr is "手术后" or "操作后" or "外科手术后" or "操作后或手术后" or "手术后状态" or "操作后状态")
            return true;

        var idx = nodeStr.IndexOf("手术后", StringComparison.Ordinal);
        if (idx < 0) idx = nodeStr.IndexOf("操作后", StringComparison.Ordinal);
        if (idx <= 0)
            return false;

        var prefix = nodeStr[..idx].TrimEnd('的', ' ', '\t');
        if (prefix.Length < 2)
            return false;

        if (parse.NormalizedText.Contains(prefix, StringComparison.OrdinalIgnoreCase))
            return true;

        return allDiagTokens.Any(t => t.Equals(prefix, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsStrictContextQualifier(string seg)
        => IndexTermSplitter.IsExplicitQualifierSegment(seg)
           || seg is "产褥期" or "妊娠" or "分娩" or "先天性" or "遗传性";

    private static bool IsGenericOrCompositeSuffixSatisfied(
        string seg,
        DiagnosisParseResult parse,
        HashSet<string> allDiagTokens)
    {
        if (seg is "按媒介物" or "任何部位" or "未特指" or "特指的" or "一般的")
            return true;

        // 兼容如 "肠原性中毒，葡萄球菌性" 中的 "肠原性中毒"：含核心诊断词缀且不带异质具体器官词
        foreach (var org in HeterogeneousOrgans)
        {
            if (seg.Contains(org, StringComparison.Ordinal) &&
                !parse.NormalizedText.Contains(org, StringComparison.Ordinal))
                return false;
        }

        return allDiagTokens.Any(t => t.Length >= 2 && seg.EndsWith(t, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsDirectOrSegmentMatch(string nodeStr, string query, DiagnosisParseResult parse)
    {
        if (string.IsNullOrWhiteSpace(nodeStr) || string.IsNullOrWhiteSpace(query)) return false;
        if (IsSingleTokenMatch(nodeStr, query, parse)) return true;
        if (IsIntestinitisNodeMatch(nodeStr, query)) return true;

        // 通用介词「对」剥离（全库仅 30 节点，如「对儿童」Z62.3；排除「对称性」「对立」）
        if (nodeStr.Length >= 3 && nodeStr[0] == '对' && nodeStr[1] is not ('称' or '立'))
        {
            var body = nodeStr[1..].TrimStart(' ', '的');
            if (body.Length >= 2 && IsSingleTokenMatch(body, query, parse))
                return true;
        }

        // 通用复合关系前缀剥离（如 伴有甲状腺肿 / 并发感染 / 由于外源性物质 / 见于克兰费尔特综合征）
        if (nodeStr[0] is '伴' or '并' or '由' or '见')
        {
            foreach (var prefix in RelationStripPrefixes)
            {
                if (nodeStr.StartsWith(prefix, StringComparison.Ordinal) && nodeStr.Length >= prefix.Length + 2)
                {
                    var body = nodeStr[prefix.Length..].TrimStart(' ', '的');
                    if (body.Length >= 2 && IsSingleTokenMatch(body, query, parse))
                        return true;
                    if (prefix == "见于" && body.Length >= 4 &&
                        parse.NormalizedText.Contains(body, StringComparison.OrdinalIgnoreCase) &&
                        !parse.NormalizedText.Contains("非" + body, StringComparison.OrdinalIgnoreCase) &&
                        body.Contains(query, StringComparison.OrdinalIgnoreCase) &&
                        query.Length >= 2)
                    {
                        return true;
                    }
                }
            }
        }

        if (nodeStr.AsSpan().IndexOfAny(SegmentSplitHintChars) >= 0)
        {
            foreach (var seg in IndexTermSplitter.ExpandSegmentsWithSharedPrefix(nodeStr))
            {
                if (IsSingleTokenMatch(seg, query, parse)) return true;
            }
        }
        return false;
    }

    private static bool IsSingleTokenMatch(string candidate, string query, DiagnosisParseResult parse)
    {
        if (candidate.Length > 0 && query.Length > 0 &&
            !char.IsWhiteSpace(candidate[0]) && !char.IsWhiteSpace(query[0]) &&
            char.ToUpperInvariant(candidate[0]) != char.ToUpperInvariant(query[0]))
        {
            return false;
        }

        if (candidate.Equals(query, StringComparison.OrdinalIgnoreCase)) return true;
        if (query.Length >= 2 && candidate.Length == query.Length + 1 && candidate[^1] == '性' &&
            candidate.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return true;
        if (candidate.Length >= 2 && query.Length == candidate.Length + 1 && query[^1] == '性' &&
            query.StartsWith(candidate, StringComparison.OrdinalIgnoreCase))
            return true;

        // 属级病原体保护：如 [11258]「钩端螺旋体的」不因剥去「的」而与属名「钩端螺旋体」混同，避免拉出冗余转引
        if (candidate.EndsWith("的", StringComparison.Ordinal) &&
            parse.Entities.Any(e => e.Dimension == "Pathogen" && e.NormalizedValue.Equals(query, StringComparison.OrdinalIgnoreCase)))
            return false;

        var normCand = StripSafeChineseSuffix(candidate);
        var normQuery = StripSafeChineseSuffix(query);
        if (normCand.Length > 0 && normQuery.Length > 0 &&
            normCand.Equals(normQuery, StringComparison.OrdinalIgnoreCase))
            return true;

        return false;
    }

    private static string StripSafeChineseSuffix(string s)
    {
        if (string.IsNullOrWhiteSpace(s)) return string.Empty;
        var trimmed = s.Trim();
        if (trimmed.EndsWith("部位", StringComparison.Ordinal) && trimmed.Length >= 3)
        {
            if (trimmed is "其他部位" or "特指部位" or "未特指部位" or "其他特指部位" or "其他和未特指部位" or "特指的部位" or "未特指的部位")
                return trimmed;
            return trimmed[..^2];
        }
        if (trimmed.EndsWith("的", StringComparison.Ordinal) && trimmed.Length >= 3)
            return trimmed[..^1];
        if (trimmed.EndsWith("性", StringComparison.Ordinal) && trimmed.Length >= 3)
            return trimmed[..^1];
        if (trimmed.EndsWith("部", StringComparison.Ordinal) && (trimmed.Length >= 3 || SingleCharSiteSet.Contains(trimmed[..^1])))
            return trimmed[..^1];
        if (trimmed.EndsWith("氏", StringComparison.Ordinal) && trimmed.Length >= 3)
            return trimmed[..^1];
        return trimmed;
    }

    private static bool IsIntestinitisNodeMatch(string candidate, string query)
    {
        if (!candidate.Equals("小肠结肠炎", StringComparison.OrdinalIgnoreCase))
            return false;
        return query.Equals("肠炎", StringComparison.OrdinalIgnoreCase) ||
               query.Equals("小肠炎", StringComparison.OrdinalIgnoreCase) ||
               query.Equals("胃肠炎", StringComparison.OrdinalIgnoreCase);
    }

    private static HashSet<string> BuildConsumableTokens(DiagnosisParseResult parse)
    {
        var set = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var positive = parse.Entities.Where(e => e.Status != ClinicalAssertionStatus.PresentNegative).ToList();
        var genusList = positive
            .Where(e => e.Dimension == "Pathogen")
            .SelectMany(e => new[] { e.NormalizedValue, e.SurfaceText })
            .Where(g => g.Length >= 2)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        foreach (var e in positive)
        {
            set.Add(e.SurfaceText);
            set.Add(e.NormalizedValue);

            // 通用属种剥离：对「种加词+属名」复合病原体（如 金黄色葡萄球菌 / 凝固酶阴性葡萄球菌 / 无乳链球菌），
            // 自动产出纯种加词（金黄色 / 凝固酶阴性 / 无乳）供二级精细节点独立匹配
            if (e.Dimension == "PathogenSubtype" && e.Source != "semantic-inference")
            {
                foreach (var genus in genusList)
                {
                    if (e.NormalizedValue.Length > genus.Length + 1 &&
                        e.NormalizedValue.EndsWith(genus, StringComparison.OrdinalIgnoreCase))
                    {
                        var epithet = e.NormalizedValue[..^genus.Length].TrimEnd('性', '的');
                        if (epithet.Length >= 2)
                            set.Add(epithet);
                    }
                }
            }
        }
        return set;
    }

    private static List<string> CollectExternalTableHints(IndexNodeRuntime node, IcdKnowledgeSnapshot snapshot)
    {
        var hints = new List<string>();
        foreach (var ch in snapshot.GetChildren(node.SourceId))
        {
            foreach (var edge in snapshot.GetRedirects(ch.SourceId))
            {
                if (edge.TargetKind == "ExternalTable" && !string.IsNullOrEmpty(edge.TargetExternalTable))
                    hints.Add($"子节点[{ch.SourceId}:{ch.CleanNameZh}]指示转引至专业表[{edge.TargetExternalTable}]");
            }
        }
        foreach (var edge in snapshot.GetRedirects(node.SourceId))
        {
            if (edge.TargetKind == "ExternalTable" && !string.IsNullOrEmpty(edge.TargetExternalTable))
                hints.Add($"节点[{node.SourceId}:{node.CleanNameZh}]指示转引至专业表[{edge.TargetExternalTable}]");
        }
        return hints;
    }

    private static List<string> CollectAgeOrNodeConditionWarnings(IndexNodeRuntime node, DiagnosisParseResult parse)
    {
        var list = new List<string>();
        var orig = node.OriginalNameZh ?? string.Empty;
        if ((orig.Contains("15岁及以上", StringComparison.Ordinal) || orig.Contains("l5岁及以上", StringComparison.Ordinal)) &&
            parse.MissingDimensions.TryGetValue("AgeGroup", out var ageSt) && ageSt == ClinicalAssertionStatus.NotMentioned)
        {
            list.Add($"索引节点[{node.SourceId}]限定(15岁及以上)，当前未提供患者年龄及急慢性（15岁以下需另见急性或亚急性支气管炎J20.-），请核实年龄与急慢性。");
        }
        return list;
    }

    private static List<IndexMatchPath> BuildPath(
        ref int pathSeq,
        string leadTerm,
        List<PathNodeStep> chain,
        List<RedirectStepDto> redirChain,
        List<string> extHints,
        List<string> warnings,
        HashSet<string> allConsumables,
        HashSet<string> remaining,
        HashSet<string> softConsumed,
        IndexNodeRuntime tailNode,
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        string? leadSourceType = null)
    {
        if (IsOnlyDeniedProblemPathInChoice(parseResult, chain, tailNode, snapshot))
            return [];

        var consumed = allConsumables
            .Where(t => !remaining.Contains(t) || softConsumed.Contains(t))
            .Concat(chain.SelectMany(s => s.ConsumedTokens))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        var list = new List<IndexMatchPath>(tailNode.Codes.Length);

        var pathChannel = ResolvePathChannel(redirChain, consumed, parseResult);
        var effectiveWarnings = warnings.ToList();
        if (ProblemAlternativeReview(parseResult, chain, tailNode, snapshot) is { } choiceReview)
            effectiveWarnings.Add(choiceReview);

        var hasExplicitEnteritisOrDiarrhea =
            parseResult.Entities.Any(e => e.Dimension == "CoreDisease" &&
                e.NormalizedValue is "肠炎" or "小肠炎" or "胃肠炎" or "结肠炎" or "小肠结肠炎" or "腹泻") ||
            parseResult.NormalizedText.Contains("肠炎", StringComparison.Ordinal) ||
            parseResult.NormalizedText.Contains("腹泻", StringComparison.Ordinal);

        var isCrossLeadIntestinal =
            string.Equals(leadSourceType, "IntestinalInfection", StringComparison.Ordinal) &&
            redirChain.Count == 0 &&
            !hasExplicitEnteritisOrDiarrhea;

        var isRedirectedToEnteritis =
            redirChain.Any(r => r.FromSourceId == 11163 && r.ToSourceId == 42736) &&
            !hasExplicitEnteritisOrDiarrhea;

        if (isCrossLeadIntestinal)
            pathChannel = "CrossLeadInferred";

        if (isCrossLeadIntestinal || isRedirectedToEnteritis)
        {
            var lacksSpecificSpecies =
                parseResult.MissingDimensions.TryGetValue("SpecificPathogenSpecies", out var spStatus) &&
                spStatus == ClinicalAssertionStatus.NotMentioned;
            var hasExplicitOtherSpec = parseResult.Entities.Any(e => e.CanonicalConceptId == "MOD_OTHER_SPECIFIED");
            if (lacksSpecificSpecies && !hasExplicitOtherSpec)
            {
                effectiveWarnings.Add("CrossLeadInference: 诊断未明确肠炎或腹泻，系由肠道感染跨主导词推导至[小肠炎]子树，且缺少具体菌种，需临床确认疾病性质。");
            }
        }
        if (chain.Count >= 2 &&
            chain[0].SourceId == 35324 &&
            !parseResult.NormalizedText.Contains("肾盂肾炎", StringComparison.Ordinal) &&
            tailNode.Codes.Any(c => c.CodeForm == IcdCodeForm.DaggerStarPair))
        {
            pathChannel = "CrossValidationLead";
            effectiveWarnings.Add("CrossValidationPathNote: 经[35324:肾盂肾炎]交叉验证路径佐证相同双重编码，原文未提及肾盂肾炎，不改写诊断性质。");
        }

        if (effectiveWarnings.Any(w => w.StartsWith("CrossValidationPathNote:", StringComparison.Ordinal)))
        {
            pathChannel = "CrossValidationLead";
        }

        var hasBlockingCondWarning = effectiveWarnings.Any(w =>
            !w.Contains("15岁及以上", StringComparison.Ordinal) &&
            !w.StartsWith("CrossValidationPathNote:", StringComparison.Ordinal) &&
            !w.StartsWith("NodeSpecifiedSiteMatched:", StringComparison.Ordinal) &&
            !w.StartsWith("FungalOrganNecMatched:", StringComparison.Ordinal) &&
            !w.StartsWith("UnspecifiedTypeMatched:", StringComparison.Ordinal) &&
            !w.StartsWith("OtherSiteMatched:", StringComparison.Ordinal) &&
            !w.StartsWith("确认状态链路[", StringComparison.Ordinal) &&
            !w.StartsWith("解剖上位回退[", StringComparison.Ordinal) &&
            !w.StartsWith("RedirectConceptReview:", StringComparison.Ordinal) &&
            !w.StartsWith("SystemScopeReview:", StringComparison.Ordinal) &&
            !w.StartsWith("SequelaeFromOldLesion:", StringComparison.Ordinal) &&
            !w.StartsWith("PostproceduralSpecificManifestation:", StringComparison.Ordinal) &&
            !w.StartsWith("FourthDigitBySiteRule:", StringComparison.Ordinal));

        var hasSuspectNode = tailNode.DataQualityStatus == "Suspect" ||
                             chain.Any(s => snapshot.NodesBySourceId.TryGetValue(s.SourceId, out var sn) && sn.DataQualityStatus == "Suspect");

        foreach (var c in tailNode.Codes)
        {
            var effPrimary = c.PrimaryCode;
            var effIncomplete = c.IsIncomplete;
            var codeWarnings = effectiveWarnings;
            var codeConsumed = consumed;
            var codeBlocking = hasBlockingCondWarning;

            if (c.IsIncomplete && c.PrimaryCode.EndsWith(".-", StringComparison.Ordinal) && tailNode.ParentSourceId > 0 &&
                TrySynthesizeFourthDigitBySite(
                    c.PrimaryCode,
                    tailNode.ParentSourceId,
                    parseResult.NormalizedText,
                    snapshot,
                    out var synthCode,
                    out var synthTok,
                    out var synthWarning,
                    out var isDefaultDepth))
            {
                effPrimary = synthCode;
                effIncomplete = false;
                codeWarnings = [.. effectiveWarnings, synthWarning];
                if (!string.IsNullOrEmpty(synthTok) && !consumed.Contains(synthTok, StringComparer.OrdinalIgnoreCase))
                    codeConsumed = [.. consumed, synthTok];
                if (isDefaultDepth)
                    codeBlocking = true;
            }

            var initStatus = codeBlocking ? PathSemanticStatus.Conditional : PathSemanticStatus.Valid;
            if (hasSuspectNode)
                initStatus = PathSemanticStatus.Suspect;

            var isSpecialized = chain.Count >= 3 || (chain.Count >= 2 && chain[0].CleanNameZh != "并发症");
            list.Add(new IndexMatchPath(
                $"P-{pathSeq++:D3}",
                leadTerm,
                chain.ToList(),
                redirChain.ToList(),
                extHints,
                effPrimary,
                c.SecondaryCode,
                c.CodeForm == IcdCodeForm.DaggerStarPair,
                effIncomplete,
                c.Category3Prefix,
                codeConsumed,
                codeWarnings,
                isSpecialized,
                initStatus,
                pathChannel));
        }
        return list;
    }

    private const string FourthDigitBySiteMarker = "按部位编码，伴有第四位数.";

    private static int FindFourthDigitBySiteRuleParent(int startParentId, IcdKnowledgeSnapshot snapshot)
    {
        var curId = startParentId;
        for (var depth = 0; depth < 2 && curId > 0; depth++)
        {
            var siblings = snapshot.GetChildren(curId);
            for (var i = 0; i < siblings.Length; i++)
            {
                if (siblings[i].OriginalNameZh.Contains(FourthDigitBySiteMarker, StringComparison.Ordinal))
                    return curId;
            }
            if (!snapshot.NodesBySourceId.TryGetValue(curId, out var curNode))
                break;
            curId = curNode.ParentSourceId;
        }
        return 0;
    }

    private static bool TrySynthesizeFourthDigitBySite(
        string incompletePrimaryCode,
        int parentSourceId,
        string normalizedDiag,
        IcdKnowledgeSnapshot snapshot,
        out string synthesizedCode,
        out string? matchedToken,
        out string warning,
        out bool isDefaultDepth)
    {
        synthesizedCode = incompletePrimaryCode;
        matchedToken = null;
        warning = string.Empty;
        isDefaultDepth = false;

        var ruleParentId = FindFourthDigitBySiteRuleParent(parentSourceId, snapshot);
        if (ruleParentId <= 0)
            return false;

        var siblings = snapshot.GetChildren(ruleParentId);
        var rules = new List<(int SourceId, string Term, int Digit)>(12);
        var digitSet = new HashSet<int>();
        for (var i = 0; i < siblings.Length; i++)
        {
            var s = siblings[i];
            var idx = s.OriginalNameZh.IndexOf(FourthDigitBySiteMarker, StringComparison.Ordinal);
            if (idx < 0) continue;
            var pos = idx + FourthDigitBySiteMarker.Length;
            if (pos >= s.OriginalNameZh.Length || !char.IsAsciiDigit(s.OriginalNameZh[pos])) continue;
            var digit = s.OriginalNameZh[pos] - '0';
            digitSet.Add(digit);

            var cleanTerm = s.CleanNameZh;
            var dashIdx = cleanTerm.IndexOf(" - ", StringComparison.Ordinal);
            if (dashIdx > 0) cleanTerm = cleanTerm[..dashIdx].Trim();
            if (cleanTerm.Length < 2) continue;
            rules.Add((s.SourceId, cleanTerm, digit));
        }
        if (rules.Count == 0)
            return false;

        var basePrefix = incompletePrimaryCode[..^2]; // e.g. "T20"
        // 若诊断含多个深度描述（如「一度和二度」），依 ICD 烧伤/腐蚀伤原则取数字更大（更重）的第四位数。
        (int SourceId, string Term, int Digit, string Surface)? best = null;
        foreach (var r in rules)
        {
            string? hitSurface = null;
            if (normalizedDiag.Contains(r.Term, StringComparison.Ordinal) &&
                !normalizedDiag.Contains("非" + r.Term, StringComparison.Ordinal) &&
                !normalizedDiag.Contains("无" + r.Term, StringComparison.Ordinal))
            {
                hitSurface = r.Term;
            }
            else if (r.Term == "一度" &&
                     (normalizedDiag.Contains("Ⅰ度", StringComparison.Ordinal) ||
                      normalizedDiag.Contains("I度", StringComparison.Ordinal) ||
                      normalizedDiag.Contains("1度", StringComparison.Ordinal)))
            {
                hitSurface = normalizedDiag.Contains("Ⅰ度", StringComparison.Ordinal) ? "Ⅰ度"
                    : normalizedDiag.Contains("I度", StringComparison.Ordinal) ? "I度" : "1度";
            }
            else if (r.Term == "二度" &&
                     (normalizedDiag.Contains("Ⅱ度", StringComparison.Ordinal) ||
                      normalizedDiag.Contains("II度", StringComparison.Ordinal) ||
                      normalizedDiag.Contains("2度", StringComparison.Ordinal)))
            {
                hitSurface = normalizedDiag.Contains("Ⅱ度", StringComparison.Ordinal) ? "Ⅱ度"
                    : normalizedDiag.Contains("II度", StringComparison.Ordinal) ? "II度" : "2度";
            }
            else if (r.Term == "三度" &&
                     (normalizedDiag.Contains("Ⅲ度", StringComparison.Ordinal) ||
                      normalizedDiag.Contains("III度", StringComparison.Ordinal) ||
                      normalizedDiag.Contains("3度", StringComparison.Ordinal)))
            {
                hitSurface = normalizedDiag.Contains("Ⅲ度", StringComparison.Ordinal) ? "Ⅲ度"
                    : normalizedDiag.Contains("III度", StringComparison.Ordinal) ? "III度" : "3度";
            }
            else if (r.Term == "四度" &&
                     (normalizedDiag.Contains("Ⅳ度", StringComparison.Ordinal) ||
                      normalizedDiag.Contains("IV度", StringComparison.Ordinal) ||
                      normalizedDiag.Contains("4度", StringComparison.Ordinal)))
            {
                hitSurface = normalizedDiag.Contains("Ⅳ度", StringComparison.Ordinal) ? "Ⅳ度"
                    : normalizedDiag.Contains("IV度", StringComparison.Ordinal) ? "IV度" : "4度";
            }

            if (hitSurface is not null &&
                (best is null || r.Digit > best.Value.Digit ||
                 (r.Digit == best.Value.Digit && r.Term.Length > best.Value.Term.Length)))
            {
                best = (r.SourceId, r.Term, r.Digit, hitSurface);
            }
        }

        if (best is not null)
        {
            synthesizedCode = $"{basePrefix}.{best.Value.Digit}";
            matchedToken = best.Value.Surface;
            warning = $"FourthDigitBySiteRule: 依同父官方指令节点[{best.Value.SourceId}]{best.Value.Term}(第四位数.{best.Value.Digit})由{incompletePrimaryCode}合成{synthesizedCode}。";
            isDefaultDepth = false;
            return true;
        }

        // 未提及深度时，直接由同父规则集合推导「未特指深度」默认第四位数（{1,2,3}->.0；{5,6,7}->.4）
        int? defaultDigit = null;
        if (digitSet.Contains(1) && digitSet.Contains(2) && digitSet.Contains(3) && !digitSet.Contains(5))
            defaultDigit = 0;
        else if (digitSet.Contains(5) && digitSet.Contains(6) && digitSet.Contains(7) && !digitSet.Contains(1))
            defaultDigit = 4;

        if (defaultDigit.HasValue)
        {
            synthesizedCode = $"{basePrefix}.{defaultDigit.Value}";
            warning = $"FourthDigitBySiteDefault: 未提及深度，依同父第四位数规则集合推导未特指深度码{synthesizedCode}（原范围码{incompletePrimaryCode}），请临床复核深度。";
            isDefaultDepth = false;
            return true;
        }

        return false;
    }

    private static (bool Matched, List<string> ConsumedTokens, bool SuppressEmit) TryMatchSequelaeBranchNode(
        IndexNodeRuntime child,
        List<PathNodeStep> chain,
        DiagnosisParseResult parse,
        HashSet<string> remaining,
        IcdKnowledgeSnapshot snapshot)
    {
        var empty = new List<string>(0);
        if (child.Level < 1)
            return (false, empty, false);

        // 15068 结核病(的)：承接「结核 / 肺结核 / 结核性」
        if (child.SourceId == 15068)
        {
            var tbTok = remaining.FirstOrDefault(t => t is "结核" or "肺结核" or "结核性");
            if (tbTok is not null)
                return (true, new List<string> { tbTok }, false);
            if (parse.Entities.Any(e => e.Status == ClinicalAssertionStatus.PresentPositive &&
                                        e.NormalizedValue is "结核" or "肺结核"))
            {
                return (true, empty, false);
            }
        }

        // 15007 大脑梗死(的)：承接「脑梗死 / 脑梗塞」或「脑 + 梗死/梗塞」
        if (child.SourceId == 15007)
        {
            var infTok = remaining.FirstOrDefault(t => t is "脑梗死" or "脑梗塞" or "大脑梗死");
            if (infTok is not null)
                return (true, new List<string> { infTok }, false);
            if (remaining.Contains("脑") && (remaining.Contains("梗死") || remaining.Contains("梗塞")))
            {
                var hit = new List<string> { "脑", remaining.Contains("梗死") ? "梗死" : "梗塞" };
                return (true, hit, false);
            }
        }

        // 15046 肌肉(和肌腱)损伤(的)：须同时包含肌肉/肌腱与损伤/粘连/断裂特征，防止裂伤等误入
        if (child.SourceId == 15046 &&
            (parse.NormalizedText.Contains("肌肉", StringComparison.Ordinal) ||
             parse.NormalizedText.Contains("肌腱", StringComparison.Ordinal)) &&
            (parse.NormalizedText.Contains("损伤", StringComparison.Ordinal) ||
             parse.NormalizedText.Contains("粘连", StringComparison.Ordinal) ||
             parse.NormalizedText.Contains("断裂", StringComparison.Ordinal) ||
             parse.NormalizedText.Contains("撕裂", StringComparison.Ordinal)))
        {
            var hits = remaining.Where(t => t is "肌肉" or "肌腱" or "肌肉损伤" or "肌腱损伤" or "损伤" or "粘连").ToList();
            return (true, hits, false);
        }

        // 15074 开放性伤口(的)：兼容「开放性损伤 / 开放性伤口」
        if (child.SourceId == 15074 &&
            parse.NormalizedText.Contains("开放性", StringComparison.Ordinal) &&
            (parse.NormalizedText.Contains("伤口", StringComparison.Ordinal) ||
             parse.NormalizedText.Contains("损伤", StringComparison.Ordinal)))
        {
            var hits = remaining.Where(t => t is "开放性" or "伤口" or "损伤" or "开放性伤口" or "开放性损伤").ToList();
            return (true, hits, false);
        }

        // 15009/15117 等下的「肢 -> 上 / 下」穿透匹配（上肢 T92.x/T95.2、下肢 T93.x/T95.3）
        if (child.CleanNameZh == "肢" && child.Codes.IsDefaultOrEmpty &&
            (parse.NormalizedText.Contains("上肢", StringComparison.Ordinal) ||
             parse.NormalizedText.Contains("下肢", StringComparison.Ordinal)))
        {
            return (true, empty, true);
        }

        if (child.CleanNameZh is "上" or "下" &&
            snapshot.NodesBySourceId.TryGetValue(child.ParentSourceId, out var pNode) &&
            pNode.CleanNameZh == "肢")
        {
            var targetLimb = child.CleanNameZh == "上" ? "上肢" : "下肢";
            if (remaining.Contains(targetLimb) || parse.NormalizedText.Contains(targetLimb, StringComparison.Ordinal))
            {
                var hits = remaining.Where(t => t == targetLimb || t == child.CleanNameZh).ToList();
                return (true, hits, false);
            }
        }

        // 面部、头和颈部 (15010 / 15119 T95.0) 匹配「头和颈」
        if ((child.SourceId is 15010 or 15119 || child.CleanNameZh.Contains("头和颈", StringComparison.Ordinal) || child.CleanNameZh.Contains("头部和颈部", StringComparison.Ordinal)) &&
            (parse.NormalizedText.Contains("头和颈", StringComparison.Ordinal) ||
             (parse.NormalizedText.Contains('头') && parse.NormalizedText.Contains('颈'))))
        {
            var hits = remaining.Where(t => t is "头和颈" or "头" or "颈" or "头部" or "颈部").ToList();
            return (true, hits, false);
        }

        // 身体多个部位 (15012 / 15034 / 15050 / 15078 / 15097 / 15121 / 15167 / 15201 T94.0/T95.8)
        if (child.CleanNameZh == "身体多个部位" &&
            (parse.NormalizedText.Contains("多个身体部位", StringComparison.Ordinal) ||
             parse.NormalizedText.Contains("多个部位", StringComparison.Ordinal) ||
             parse.NormalizedText.Contains("多部位", StringComparison.Ordinal)))
        {
            var hits = remaining.Where(t => t is "多个身体部位" or "多个部位" or "多部位" or "多个" or "身体").ToList();
            return (true, hits, false);
        }

        // 15068 结核病(的) 下属 5 大解剖部位分支协同匹配
        if (chain.Any(s => s.SourceId == 15068))
        {
            switch (child.SourceId)
            {
                case 15069: // 肺(呼吸道) B90.9
                {
                    var respTok = remaining.FirstOrDefault(t =>
                        t is "肺" or "肺结核" or "呼吸道" or "呼吸系统" ||
                        AnatomicalSiteHierarchy.IsRespiratoryOrgan(t));
                    if (respTok is not null)
                        return (true, new List<string> { respTok }, false);
                    if (parse.NormalizedText.Contains("肺结核", StringComparison.Ordinal))
                        return (true, empty, false);
                    break;
                }
                case 15070: // 骨和关节 B90.2
                {
                    var boneTok = remaining.FirstOrDefault(t =>
                        t is "骨" or "关节" or "骨关节" ||
                        t.EndsWith("关节", StringComparison.Ordinal) ||
                        AnatomicalSiteHierarchy.IsSpinalSite(t) ||
                        (AnatomicalSiteHierarchy.TryGetParentSites(t, out var ps) && ps.Contains("骨")));
                    if (boneTok is not null)
                        return (true, new List<string> { boneTok }, false);
                    break;
                }
                case 15071: // 泌尿生殖系 B90.1
                {
                    var guTok = remaining.FirstOrDefault(t =>
                        t is "泌尿生殖系" or "泌尿生殖系统" or "泌尿生殖道" or "泌尿生殖" or
                             "泌尿系统" or "泌尿系" or "泌尿道" or "生殖系统" or "生殖系" or "生殖器官" or "生殖道" ||
                        AnatomicalSiteHierarchy.IsGenitourinaryOrgan(t));
                    if (guTok is not null)
                        return (true, new List<string> { guTok }, false);
                    break;
                }
                case 15073: // 中枢神经系统 B90.0
                {
                    var cnsTok = remaining.FirstOrDefault(t =>
                        t is "中枢神经系统" or "脑" or "脊髓" or "脑膜" or "脑膜炎" or "结核性脑膜炎");
                    if (cnsTok is not null)
                        return (true, new List<string> { cnsTok }, false);
                    if (parse.NormalizedText.Contains("脑膜炎", StringComparison.Ordinal) ||
                        parse.NormalizedText.Contains("中枢神经系统", StringComparison.Ordinal))
                        return (true, empty, false);
                    break;
                }
            }
        }

        // 15087 脑膜炎(的)：仅限非结核性脑膜炎（结核性脑膜炎归 15068->15073 B90.0）
        if (child.SourceId == 15087 &&
            parse.NormalizedText.Contains("结核", StringComparison.Ordinal))
        {
            return (false, empty, false);
        }

        return (false, empty, false);
    }

    private static (bool Matched, List<string> ConsumedTokens, bool SuppressEmit) TryMatchPostopObstetricOrGenitalBranchNode(
        IndexNodeRuntime child,
        List<PathNodeStep> chain,
        DiagnosisParseResult parse,
        HashSet<string> remaining,
        IcdKnowledgeSnapshot snapshot,
        List<string> warnings)
    {
        var empty = new List<string>(0);
        var rootId = chain[0].SourceId;

        // 1. 2192 并发症 -> 外科/医疗操作(2668/2834) -> 呼吸/呼吸道(2688/2837) -> 特指的 NEC (2689/2838 J95.8)
        if (rootId == 2192 && parse.Relations.Any(r => r.RelationType is "FOLLOWING_PROCEDURE" or "CAUSED_BY_PROCEDURE"))
        {
            if (child.SourceId is 2688 or 2837 &&
                !remaining.Contains("呼吸") && !remaining.Contains("呼吸道") && !remaining.Contains("呼吸系统"))
            {
                var respSite = remaining.FirstOrDefault(t =>
                    t is "气管" or "支气管" or "喉" or "肺" or "胸膜" or "气道" or "纵隔");
                if (respSite is not null)
                    return (true, new List<string> { respSite }, true);
            }

            if (child.SourceId is 2689 or 2838 &&
                (chain.Any(s => s.SourceId is 2688 or 2837)))
            {
                var hasSubglottic = parse.NormalizedText.Contains("声门下", StringComparison.Ordinal);
                var specificCore = parse.Entities.FirstOrDefault(e =>
                    e.Status == ClinicalAssertionStatus.PresentPositive &&
                    e.Dimension == "CoreDisease" &&
                    e.NormalizedValue is not ("并发症" or "呼吸" or "呼吸道" or "手术后" or "操作后" or "瘘") &&
                    (remaining.Contains(e.SurfaceText) || remaining.Contains(e.NormalizedValue)));
                if (!hasSubglottic && specificCore is not null)
                {
                    var tok = remaining.Contains(specificCore.SurfaceText)
                        ? specificCore.SurfaceText
                        : specificCore.NormalizedValue;
                    warnings.Add($"PostproceduralSpecificManifestation: 手术/操作后呼吸器官特指表现[{tok}]经[2192→{child.SourceId}]归类至 J95.8。");
                    return (true, new List<string> { tok }, false);
                }
            }
        }

        // 2. 32670 妊娠 / 4761 产褥期 -> 32671 并发 -> 32735 疾病 -> 系统疾病子节点 (O99.x)
        if (rootId is 32670 or 4761)
        {
            if (child.SourceId == 32671 &&
                (parse.NormalizedText.Contains("合并", StringComparison.Ordinal) ||
                 parse.NormalizedText.Contains("并发", StringComparison.Ordinal) ||
                 parse.NormalizedText.Contains("伴", StringComparison.Ordinal) ||
                 parse.Relations.Any(r => r.RelationType == "COMPLICATED_BY")))
            {
                var hits = remaining.Where(t => t is "合并" or "并发").ToList();
                return (true, hits, false);
            }

            if (child.SourceId == 32735 &&
                (remaining.Contains("疾病") || remaining.Contains("疾患") ||
                 parse.NormalizedText.Contains("疾病", StringComparison.Ordinal) ||
                 parse.NormalizedText.Contains("疾患", StringComparison.Ordinal)))
            {
                var hits = remaining.Where(t => t is "疾病" or "疾患").ToList();
                return (true, hits, false);
            }

            if (chain.Any(s => s.SourceId == 32735))
            {
                string? matchedSysTok = child.SourceId switch
                {
                    32737 => remaining.FirstOrDefault(t => t is "呼吸系统" or "呼吸道" || AnatomicalSiteHierarchy.IsRespiratoryOrgan(t)),
                    32742 => remaining.FirstOrDefault(t => t is "消化系统" or "消化道" or "胃肠道" || AnatomicalSiteHierarchy.IsDigestiveOrgan(t)),
                    32739 => remaining.FirstOrDefault(t => t is "泌尿生殖系统" or "泌尿生殖系" or "泌尿系统" or "生殖系统" || AnatomicalSiteHierarchy.IsGenitourinaryOrgan(t)),
                    _ => null
                };
                if (matchedSysTok is not null)
                    return (true, new List<string> { matchedSysTok }, false);
            }
        }

        // 3. 11051 感染 -> 11574 生殖器官或生殖道 / 11436 泌尿生殖道 NEC 下钻
        if (rootId == 11051)
        {
            // 11574 无码中间节点穿透（保留性别与妊娠/产褥限定词给 L2 子节点）
            if (child.SourceId == 11574)
            {
                var hasGenitalSite = remaining.Any(t =>
                    t is "生殖道" or "生殖器官" or "生殖系统" or "生殖系" or "男性生殖道" or "女性生殖道" or "男性生殖系统" or "女性生殖系统" ||
                    AnatomicalSiteHierarchy.TryInferGenitalGender(t) is not null);
                if (hasGenitalSite)
                {
                    var onlyPureGenitalWord = remaining.Where(t => t is "生殖道" or "生殖器官" or "生殖系统" or "生殖系").ToList();
                    return (true, onlyPureGenitalWord, false);
                }
            }

            // 11584 男性 N49.9 / 11587 女性 N73.9（兼容性别词与单性别具体器官）
            if (child.SourceId is 11584 or 11587 &&
                !parse.NormalizedText.Contains("妊娠", StringComparison.Ordinal) &&
                !parse.NormalizedText.Contains("产褥", StringComparison.Ordinal) &&
                !parse.NormalizedText.Contains("产后", StringComparison.Ordinal))
            {
                var targetGender = child.SourceId == 11584 ? "男" : "女";
                var genderTok = remaining.FirstOrDefault(t =>
                    t.StartsWith(targetGender, StringComparison.Ordinal) ||
                    string.Equals(AnatomicalSiteHierarchy.TryInferGenitalGender(t), targetGender, StringComparison.Ordinal));
                if (genderTok is not null || parse.NormalizedText.Contains(targetGender + "性", StringComparison.Ordinal))
                {
                    var consumed = genderTok is not null ? new List<string> { genderTok } : empty;
                    return (true, consumed, false);
                }
            }

            // 11436 泌尿生殖道 NEC：保留「妊娠/产褥」穿透至 11438 O23.9 / 11437 O86.3
            if (child.SourceId == 11436 &&
                (remaining.Contains("泌尿生殖道") || remaining.Contains("泌尿生殖系统") || remaining.Contains("泌尿生殖系")))
            {
                var hits = remaining.Where(t => t is "泌尿生殖道" or "泌尿生殖系统" or "泌尿生殖系").ToList();
                return (true, hits, false);
            }

            // 11438 妊娠中 (O23.9) / 11575 并发于妊娠 (O23.5)
            if (child.SourceId is 11438 or 11575 &&
                parse.NormalizedText.Contains("妊娠", StringComparison.Ordinal))
            {
                var hits = remaining.Where(t => t.Contains("妊娠", StringComparison.Ordinal)).ToList();
                return (true, hits, false);
            }

            // 11437 产褥期 (O86.3) / 11577 产褥期、产后、分娩 NEC (O86.1)
            if (child.SourceId is 11437 or 11577 &&
                (parse.NormalizedText.Contains("产褥", StringComparison.Ordinal) ||
                 parse.NormalizedText.Contains("产后", StringComparison.Ordinal)))
            {
                var hits = remaining.Where(t => t.Contains("产褥", StringComparison.Ordinal) || t.Contains("产后", StringComparison.Ordinal)).ToList();
                return (true, hits, false);
            }
        }

        return (false, empty, false);
    }

    private static string ResolvePathChannel(
        List<RedirectStepDto> redirChain,
        List<string> consumed,
        DiagnosisParseResult parseResult)
    {
        if (redirChain.Count > 0)
            return "RedirectExpanded";

        if (parseResult.StructuredProfile is { Components.Count: > 0 } profile)
        {
            var consumedSet = consumed.ToHashSet(StringComparer.OrdinalIgnoreCase);
            var hitsPrimary = profile.Components.Any(c =>
                c.Role == DiagnosisComponentRole.PrimaryDisease &&
                (consumedSet.Contains(c.SurfaceText) || consumedSet.Contains(c.NormalizedName)));
            var hitsSecondary = profile.Components.Any(c =>
                c.Role is DiagnosisComponentRole.Complication or DiagnosisComponentRole.Manifestation &&
                (consumedSet.Contains(c.SurfaceText) || consumedSet.Contains(c.NormalizedName)));

            if (hitsPrimary && hitsSecondary)
                return "CrossComponentCombination";
            if (!hitsPrimary && hitsSecondary)
                return "ComplicationOrAdditionalStandalone";
        }

        return "PrimaryDirect";
    }

    private static PathNodeStep ToStep(IndexNodeRuntime n, IReadOnlyList<string> consumed)
        => new(n.SourceId, n.ParentSourceId, n.Level, n.CleanNameZh, n.OriginalNameEn, n.RawCode, n.NodeType, consumed, FormatOriginalDisplayName(n));

    private static string FormatOriginalDisplayName(IndexNodeRuntime n)
    {
        var raw = (n.OriginalNameZh ?? string.Empty).TrimStart('－', '-', ' ', '\t').Trim();
        if (!string.IsNullOrWhiteSpace(n.RawCode) && raw.EndsWith(n.RawCode, StringComparison.OrdinalIgnoreCase))
        {
            raw = raw[..^n.RawCode.Length].Trim();
        }
        return string.IsNullOrWhiteSpace(raw) ? n.CleanNameZh : raw;
    }

    /// <summary>
    /// 全库 51,268 节点 2-gram 倒排兜底召回：
    /// 仅当常规树检索无候选，或全部停在 L0 泛化孤根且诊断仍有多个实义要素时触发，
    /// 回溯完整真实父链（Root → ... → Leaf），统一交由后续语义校验与分桶排序仲裁。
    /// </summary>
    private static List<IndexMatchPath> RunInvertedFallbackSearch(
        ref int pathSeq,
        List<IndexMatchPath> existingPaths,
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        HashSet<string> allConsumables,
        bool hasNonOldBridgeAnyPath,
        bool hasNonOldBridgeDeepPath)
    {
        var results = new List<IndexMatchPath>();
        if (snapshot.BigramToCodedNodeIds.Count == 0 || snapshot.CodedNodesForInverted.Count == 0)
            return results;

        var isNoMatch = !hasNonOldBridgeAnyPath;
        var positiveNonInferredCount = parseResult.Entities.Count(e =>
            e.Status == ClinicalAssertionStatus.PresentPositive &&
            e.Source != "semantic-inference");
        var alreadyExactFullTextRoot = existingPaths.Any(p =>
            p.Nodes.Count == 1 &&
            (p.Nodes[0].CleanNameZh.Equals(parseResult.NormalizedText, StringComparison.OrdinalIgnoreCase) ||
             IndexTermSplitter.SplitCommaSegments(p.Nodes[0].CleanNameZh)
                 .Any(seg => seg.Equals(parseResult.NormalizedText, StringComparison.OrdinalIgnoreCase))));
        var multipleRootsCoverFullText = MultipleRootsCoverFullText(existingPaths, parseResult.NormalizedText);
        var onlyBareUnspecifiedRootWithExtraText =
            existingPaths.Count > 0 &&
            !multipleRootsCoverFullText &&
            !parseResult.NormalizedText.Contains("不伴", StringComparison.Ordinal) &&
            !parseResult.NormalizedText.Contains("无并发", StringComparison.Ordinal) &&
            existingPaths.All(p =>
                p.Nodes.Count == 1 &&
                p.PrimarySubcategoryCode.EndsWith(".9", StringComparison.Ordinal) &&
                parseResult.NormalizedText.Length >= p.Nodes[0].CleanNameZh.Length + 3);
        var isShallowRootOnly = !isNoMatch
                                && !alreadyExactFullTextRoot
                                && !hasNonOldBridgeDeepPath
                                && (positiveNonInferredCount >= 2 || onlyBareUnspecifiedRootWithExtraText)
                                && parseResult.NormalizedText.Length >= 4;
        if (!isNoMatch && !isShallowRootOnly)
            return results;

        // 去掉否定病因后只剩已命中的主病，不再从相似字形补入其他具体病因。
        if (existingPaths.Count > 0 && parseResult.Entities.Any(e => e.Source == "index-pathogen-negation") &&
            parseResult.Entities.All(e => e.Status == ClinicalAssertionStatus.PresentNegative || e.Dimension == "CoreDisease"))
            return results;

        // 提取诊断有效汉字与 2-gram（排除否定片段内的文本）
        var cleanedDiag = parseResult.NormalizedText;
        foreach (var neg in parseResult.Entities.Where(e => e.Status == ClinicalAssertionStatus.PresentNegative))
        {
            if (!string.IsNullOrEmpty(neg.SurfaceText))
                cleanedDiag = cleanedDiag.Replace(neg.SurfaceText, " ", StringComparison.Ordinal);
        }

        var diagHanChars = new HashSet<char>();
        var diagBigrams = new HashSet<string>(StringComparer.Ordinal);
        var prevHan = '\0';
        var sawHyphen = false;
        foreach (var ch in cleanedDiag)
        {
            if (ch >= '\u4e00' && ch <= '\u9fff')
            {
                diagHanChars.Add(ch);
                if (prevHan != '\0')
                {
                    diagBigrams.Add(string.Create(2, (prevHan, ch), (span, pair) =>
                    {
                        span[0] = pair.prevHan;
                        span[1] = pair.ch;
                    }));
                    if (sawHyphen)
                    {
                        diagBigrams.Add(string.Create(2, (ch, prevHan), (span, pair) =>
                        {
                            span[0] = pair.ch;
                            span[1] = pair.prevHan;
                        }));
                    }
                }
                prevHan = ch;
                sawHyphen = false;
            }
            else if (ch is '-' or '－' or '·')
            {
                sawHyphen = true;
            }
            else
            {
                prevHan = '\0';
                sawHyphen = false;
            }
        }

        if (diagHanChars.Count < 2 || diagBigrams.Count == 0)
            return results;

        var scores = new Dictionary<int, int>(128);
        foreach (var bg in diagBigrams)
        {
            if (!snapshot.BigramToCodedNodeIds.TryGetValue(bg, out var nodeIds))
                continue;
            foreach (var id in nodeIds)
            {
                scores[id] = scores.TryGetValue(id, out var cur) ? cur + 1 : 1;
            }
        }

        if (scores.Count == 0)
            return results;

        var existingSubcats = existingPaths
            .Select(p => p.PrimarySubcategoryCode)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var negatedTokens = parseResult.Entities
            .Where(e => e.Status == ClinicalAssertionStatus.PresentNegative)
            .Select(e => e.NormalizedValue)
            .Where(s => !string.IsNullOrWhiteSpace(s))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var diagTaxons = parseResult.Entities
            .Where(e => e.Status == ClinicalAssertionStatus.PresentPositive && !string.IsNullOrWhiteSpace(e.TaxonClass))
            .Select(e => e.TaxonClass!)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var minHitChars = isNoMatch ? 3 : 4;
        var minDiagCov = isNoMatch ? 0.60 : 0.72;
        var minPathPrec = isNoMatch ? 0.40 : 0.50;

        // 抽取诊断中去掉高通用词尾（综合征/疾病/感染/损伤）后的核心区分字，用于人名/专病倒排防撞词
        var coreDistinguishChars = new HashSet<char>(diagHanChars);
        foreach (var gc in "综合征疾病损伤感染中毒炎症") coreDistinguishChars.Remove(gc);

        var ranked = new List<(InvertedIndexNodeEntry Entry, double Score, int HitChars)>();
        foreach (var (nodeId, bgHits) in scores.OrderByDescending(kv => kv.Value).Take(40))
        {
            if (!snapshot.CodedNodesForInverted.TryGetValue(nodeId, out var entry))
                continue;
            if (isShallowRootOnly && entry.Level < 1)
                continue;
            if (!snapshot.NodesBySourceId.TryGetValue(nodeId, out var node))
                continue;
            if (existingSubcats.Count > 0 && node.Codes.All(c => existingSubcats.Contains(c.SubcategoryPrefix)))
                continue;

            // 否定词与检查约束过滤
            if (negatedTokens.Any(n => entry.CleanPathText.Contains(n, StringComparison.Ordinal) &&
                                       !entry.CleanPathText.Contains("非" + n, StringComparison.Ordinal)))
                continue;
            if (snapshot.GetSemanticTags(nodeId).Any(t => t.TagCategory == "TestConstraint"))
                continue;
            if (HasUnmentionedObstetricContext(node, parseResult) ||
                (entry.RootCleanName.StartsWith("感染", StringComparison.Ordinal) &&
                 HasCrossPeriodObstetricConflict(entry.CleanPathText, parseResult)))
                continue;

            var hitChars = 0;
            var coreHits = 0;
            foreach (var ch in entry.DistinctHanChars)
            {
                if (diagHanChars.Contains(ch)) hitChars++;
                if (coreDistinguishChars.Contains(ch)) coreHits++;
            }
            if (hitChars < minHitChars)
                continue;

            if (coreDistinguishChars.Count >= 2 && coreHits * 2 < coreDistinguishChars.Count)
                continue;

            var diagCov = (double)hitChars / diagHanChars.Count;
            var pathPrec = (double)hitChars / Math.Max(1, entry.DistinctHanChars.Length);
            if (diagCov < minDiagCov || pathPrec < minPathPrec)
                continue;

            // 粗筛跨属冲突
            if (diagTaxons.Count > 0)
            {
                var nodeTaxons = snapshot.GetSemanticTags(nodeId)
                    .Where(t => t.TagCategory == "TaxonClass")
                    .Select(t => t.TagValue)
                    .ToList();
                if (nodeTaxons.Count > 0 && !nodeTaxons.Any(nt => diagTaxons.Contains(nt)))
                    continue;
            }

            // Filter before ranking so an unrelated/denied leaf does not consume a fallback slot.
            if (entry.RootCleanName == "问题" && parseResult.NormalizedText.Contains("其他", StringComparison.Ordinal))
            {
                var isResidual = IsProblemOtherNec(node, entry.RootCleanName, snapshot);
                if (isResidual || MayContainOtherProblemDenial(parseResult.NormalizedText))
                {
                    var ancestry = BacktrackChainFromRoot(node, snapshot);
                    if (isResidual && !HasOtherProblemEvidence(parseResult, ancestry, ancestry.Count - 1, snapshot))
                        continue;
                    if (ancestry.Count >= 2 && snapshot.NodesBySourceId.TryGetValue(ancestry[1].SourceId, out var topic) &&
                        AssessOrdinaryProblemTopic(topic, parseResult, snapshot) == OrdinaryProblemTopicSupport.DeniedOnly &&
                        (ancestry.Count != 2 || !HasPlainProblemChoiceArm(parseResult, topic, snapshot)))
                        continue;
                }
            }

            // The same closed-choice exclusion applies before a denied path can use a fallback slot.
            if (entry.RootCleanName == "问题" && parseResult.NormalizedText.Contains('或') &&
                MayContainOtherProblemDenial(parseResult.NormalizedText) &&
                IsOnlyDeniedProblemPathInChoice(parseResult, BacktrackChainFromRoot(node, snapshot), node, snapshot))
                continue;

            var coreRatio = coreDistinguishChars.Count > 0 ? (double)coreHits / coreDistinguishChars.Count : 1.0;
            var compositeScore = bgHits * 2.0 + coreRatio * 8.0 + diagCov * 5.0 + pathPrec * 3.0 + entry.Level * 0.25;
            ranked.Add((entry, compositeScore, hitChars));
        }

        foreach (var item in ranked.OrderByDescending(x => x.Score).Take(3))
        {
            if (!snapshot.NodesBySourceId.TryGetValue(item.Entry.SourceId, out var targetNode))
                continue;

            var fullChain = BacktrackChainFromRoot(targetNode, snapshot);
            if (fullChain.Count == 0) continue;

            // 倒排强前提/强病因护栏：原文未提及强病因/时相（如 结核/梅毒/后遗症/晚期效应/脊髓痨）时，
            // 禁止从含对应强前提的祖先或叶节点倒排捞入（如「滑膜炎和腱鞘炎」->「结核 -> 滑膜炎」、「腕腱鞘囊肿」->「腱鞘囊肿 -> 结核性」）。
            // 产科上下文继续由 HasUnmentionedObstetricContext 精准把关，免疫缺陷因常简写为「缺陷」亦不在此一刀切。
            // 同时禁止瓣膜语境下未提及「肺」却穿越「肺(动脉)/肺(心脏)瓣膜」中间节点。
            if (HasUnmentionedStrongPremise(fullChain, cleanedDiag, snapshot, checkLeaf: true))
                continue;

            // 倒排的字符覆盖率不能替代中间限定。重复用词可能让缺一层的诊断仍获得高分。
            // 仅复用根词不代表中间部位缺失，具体解剖名称可能已隐含上位部位。
            var middle = fullChain.Skip(1).SkipLast(1);
            if (middle.Any(s => targetNode.CleanNameZh.Contains(s.CleanNameZh, StringComparison.Ordinal)) &&
                middle.Any(s => !parseResult.NormalizedText.Contains(s.CleanNameZh, StringComparison.Ordinal) &&
                                !allConsumables.Contains(s.CleanNameZh))) continue;

            // 倒排叶节点证据底线：禁止仅凭祖先 bigram 凑分 + Level 加分强行多钻入原文零证据的子节点
            // （如“关节，除外膝 -> 膝”“伴有三日疟原虫 -> 和间日”“硬腭 -> 伴有唇裂(单侧)”）。
            // 同时校验括号可选字拼合变体（ExpandedVariants）与同义词（BracketSynonyms），避免误杀如“脑(脊)膜”。
            if (targetNode.Level >= 1 && !targetNode.HasNec && !targetNode.HasNos)
            {
                var leafClean = targetNode.CleanNameZh.Trim();
                var isGenericLeaf = leafClean is "未特指" or "其他的" or "其他" or "特指的" or "未特指的";
                if (!isGenericLeaf)
                {
                    var leafForms = new List<string> { leafClean };
                    if (!targetNode.ExpandedVariants.IsDefaultOrEmpty)
                        leafForms.AddRange(targetNode.ExpandedVariants);
                    if (!targetNode.BracketSynonyms.IsDefaultOrEmpty)
                        leafForms.AddRange(targetNode.BracketSynonyms);

                    var anyVariantExactInDiag = leafForms.Any(v => v.Length >= 2 && cleanedDiag.Contains(v, StringComparison.Ordinal));
                    if (!anyVariantExactInDiag)
                    {
                        var hasStrictConnector = leafClean.StartsWith("伴有", StringComparison.Ordinal) ||
                                                 leafClean.StartsWith("伴", StringComparison.Ordinal) ||
                                                 leafClean.StartsWith("和", StringComparison.Ordinal) ||
                                                 leafClean.StartsWith("除外", StringComparison.Ordinal);
                        var parentHasExclude = fullChain.Count >= 2 &&
                                               snapshot.NodesBySourceId.TryGetValue(fullChain[^2].SourceId, out var pNode) &&
                                               pNode.CleanNameZh.Contains("除外", StringComparison.Ordinal);
                        var leafCore = leafClean;
                        foreach (var pfx in new[] { "不伴有", "伴有", "伴", "和", "及", "与", "或", "由于", "继发于", "除外" })
                        {
                            if (leafCore.StartsWith(pfx, StringComparison.Ordinal) && leafCore.Length > pfx.Length)
                            {
                                leafCore = leafCore[pfx.Length..];
                                break;
                            }
                        }
                        var ancestorChars = new HashSet<char>();
                        foreach (var anc in fullChain.SkipLast(1))
                        {
                            // 祖先节点中“除外/排除”之后的词属于排他条件，不能视为已被祖先正向覆盖
                            var ancText = anc.CleanNameZh;
                            var excIdx = ancText.IndexOf("除外", StringComparison.Ordinal);
                            if (excIdx > 0) ancText = ancText[..excIdx];
                            foreach (var ch in ancText)
                                if (ch is >= '\u4e00' and <= '\u9fff') ancestorChars.Add(ch);
                        }
                        var leafNewHan = leafCore
                            .Where(ch => ch is >= '\u4e00' and <= '\u9fff' && !ancestorChars.Contains(ch) &&
                                         ch is not ('的' or '性' or '在' or '于' or '中' or '和' or '或' or '与' or '及' or '之' or '侧' or '单' or '双' or '不' or '无' or '非'))
                            .Distinct()
                            .ToList();
                        if ((parentHasExclude || hasStrictConnector) &&
                            ((leafNewHan.Count > 0 && !leafNewHan.Any(ch => diagHanChars.Contains(ch))) ||
                             (parentHasExclude && leafCore.Length == 1 &&
                              leafCore.All(ch => ch is >= '\u4e00' and <= '\u9fff') &&
                              !cleanedDiag.Contains(leafCore, StringComparison.Ordinal)) ||
                             (hasStrictConnector && leafCore.Length == 2 &&
                              leafCore.All(ch => ch is >= '\u4e00' and <= '\u9fff') &&
                              !cleanedDiag.Contains(leafCore, StringComparison.Ordinal))))
                            continue;
                    }
                }
            }

            var consumedByFallback = allConsumables
                .Where(t => t.Length >= 2 &&
                            fullChain.Any(step => step.CleanNameZh.Contains(t, StringComparison.OrdinalIgnoreCase) ||
                                                  (snapshot.NodesBySourceId.TryGetValue(step.SourceId, out var sn) &&
                                                   !sn.ExpandedVariants.IsDefaultOrEmpty &&
                                                   sn.ExpandedVariants.Any(v => v.Contains(t, StringComparison.OrdinalIgnoreCase)))))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();

            var warnings = new List<string>
            {
                $"InvertedFallbackRecall: 经全库索引倒排兜底召回[命中{item.HitChars}字, 综合分{item.Score:F2}]，请结合临床语义核验。"
            };

            var built = BuildPath(
                ref pathSeq,
                fullChain[0].CleanNameZh,
                fullChain,
                new List<RedirectStepDto>(),
                CollectExternalTableHints(targetNode, snapshot),
                warnings,
                allConsumables,
                new HashSet<string>(allConsumables.Except(consumedByFallback, StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase),
                new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                targetNode,
                parseResult,
                snapshot);

            foreach (var p in built)
            {
                results.Add(p with { PathChannel = "InvertedFallback" });
            }
        }

        return results;
    }

    private static readonly string[] StrongFallbackPremises = ["后遗症", "晚期效应", "结核", "梅毒", "脊髓痨"];

    private static bool MultipleRootsCoverFullText(List<IndexMatchPath> existingPaths, string normalizedText)
    {
        if (existingPaths.Count < 2 || !existingPaths.All(p => p.Nodes.Count == 1))
            return false;
        var residual = normalizedText;
        foreach (var seg in existingPaths
            .SelectMany(p => IndexTermSplitter.SplitCommaSegments(p.Nodes[0].CleanNameZh))
            .Where(s => s.Length >= 2)
            .OrderByDescending(s => s.Length))
        {
            residual = residual.Replace(seg, "", StringComparison.Ordinal);
        }
        residual = residual.Replace("以及", "", StringComparison.Ordinal)
            .Replace("伴有", "", StringComparison.Ordinal)
            .Replace("合并", "", StringComparison.Ordinal)
            .Replace("和", "", StringComparison.Ordinal)
            .Replace("及", "", StringComparison.Ordinal)
            .Replace("与", "", StringComparison.Ordinal)
            .Replace("伴", "", StringComparison.Ordinal)
            .Replace("，", "", StringComparison.Ordinal)
            .Replace(",", "", StringComparison.Ordinal)
            .Trim();
        return residual.Length == 0;
    }

    private static bool HasUnmentionedStrongPremise(
        IReadOnlyList<PathNodeStep> chain,
        string cleanedDiag,
        IcdKnowledgeSnapshot snapshot,
        bool checkLeaf)
    {
        var count = checkLeaf ? chain.Count : Math.Max(0, chain.Count - 1);
        for (var i = 0; i < count; i++)
        {
            var step = chain[i];
            var stepClean = step.CleanNameZh;
            foreach (var sp in StrongFallbackPremises)
            {
                if (stepClean.Contains(sp, StringComparison.Ordinal) &&
                    !cleanedDiag.Contains(sp, StringComparison.Ordinal))
                {
                    return true;
                }
            }
            if (i < chain.Count - 1 &&
                stepClean is "肺" or "肺瓣膜" &&
                !cleanedDiag.Contains('肺') &&
                snapshot.NodesBySourceId.TryGetValue(step.SourceId, out var ancNode) &&
                (ancNode.OriginalNameZh.Contains("动脉", StringComparison.Ordinal) ||
                 ancNode.OriginalNameZh.Contains("瓣膜", StringComparison.Ordinal)))
            {
                return true;
            }
        }
        if (checkLeaf && chain.Count > 0)
        {
            var leafClean = chain[^1].CleanNameZh;
            if (leafClean.Contains("强直", StringComparison.Ordinal) &&
                !cleanedDiag.Contains("强直", StringComparison.Ordinal))
            {
                return true;
            }
        }
        return false;
    }

    private static string NormalizeSubtypeChars(string s)
    {
        if (string.IsNullOrEmpty(s)) return s;
        return s.Replace("-", "", StringComparison.Ordinal)
                .Replace("－", "", StringComparison.Ordinal)
                .Replace("性", "", StringComparison.Ordinal);
    }

    private static bool ShouldSkipEpiphysisFractureNode(
        List<PathNodeStep> chain,
        IndexNodeRuntime tailNode,
        string diagText,
        IcdKnowledgeSnapshot snapshot)
    {
        if (chain.Count <= 1) return true;
        if (tailNode.Codes.IsDefaultOrEmpty) return true;
        if (chain.Count != 2) return false;
        var hasPosTerm = diagText.Contains("近端", StringComparison.Ordinal) ||
                         diagText.Contains("远端", StringComparison.Ordinal) ||
                         diagText.Contains("上端", StringComparison.Ordinal) ||
                         diagText.Contains("下端", StringComparison.Ordinal) ||
                         diagText.Contains('头') ||
                         diagText.Contains("鹰嘴", StringComparison.Ordinal);
        if (!hasPosTerm) return false;
        var dummyRem = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ch in snapshot.GetChildren(tailNode.SourceId))
        {
            if (MatchEpiphysisFractureChild(ch, chain, diagText, dummyRem) is not null)
            {
                if (!ch.Codes.IsDefaultOrEmpty) return true;
                var nextChain = new List<PathNodeStep>(chain) { ToStep(ch, []) };
                foreach (var grand in snapshot.GetChildren(ch.SourceId))
                {
                    if (!grand.Codes.IsDefaultOrEmpty &&
                        MatchEpiphysisFractureChild(grand, nextChain, diagText, dummyRem) is not null)
                        return true;
                }
            }
        }
        return false;
    }

    private static List<string>? MatchEpiphysisFractureChild(
        IndexNodeRuntime child,
        List<PathNodeStep> chain,
        string diagText,
        HashSet<string> remaining)
    {
        var cn = child.CleanNameZh;
        if (chain.Count == 1)
        {
            // 尺骨鹰嘴骨骺分离：优先命中 [13570] 鹰嘴(突)(尺骨) S52.0，避免误落尺骨默认 S52.2
            if (diagText.Contains("鹰嘴", StringComparison.Ordinal))
                return cn == "鹰嘴" ? CollectMatchingTokens(remaining, ["尺骨", "鹰嘴"]) : null;

            bool boneHit = cn switch
            {
                "肱骨" => diagText.Contains("肱骨", StringComparison.Ordinal),
                "尺骨" => diagText.Contains("尺骨", StringComparison.Ordinal) && !diagText.Contains("桡骨", StringComparison.Ordinal),
                "桡骨" => diagText.Contains("桡骨", StringComparison.Ordinal),
                "掌骨" => diagText.Contains("掌骨", StringComparison.Ordinal) && !child.OriginalNameZh.Contains("拇指", StringComparison.Ordinal),
                "拇指" => diagText.Contains("拇指", StringComparison.Ordinal),
                "手指" => diagText.Contains("指骨", StringComparison.Ordinal) && !diagText.Contains("拇指", StringComparison.Ordinal),
                "股骨" => diagText.Contains("股骨", StringComparison.Ordinal),
                "胫骨" => diagText.Contains("胫骨", StringComparison.Ordinal) || diagText.Contains("胫腓骨", StringComparison.Ordinal),
                "腓骨" => diagText.Contains("腓骨", StringComparison.Ordinal) && !diagText.Contains("胫腓骨", StringComparison.Ordinal),
                "跖骨" => diagText.Contains("跖骨", StringComparison.Ordinal),
                "脚趾" => diagText.Contains("趾骨", StringComparison.Ordinal) && !diagText.Contains("踇", StringComparison.Ordinal),
                _ => false
            };
            if (!boneHit) return null;
            var hitToks = CollectMatchingTokens(remaining, [cn, cn.Replace("手指", "指骨", StringComparison.Ordinal), cn.Replace("脚趾", "趾骨", StringComparison.Ordinal), "胫腓骨"]);
            if (hitToks.Count == 0) hitToks.Add(cn);
            return hitToks;
        }

        if (cn == "骨骺" && child.RawCode is null)
            return [];

        var hasProx = diagText.Contains("近端", StringComparison.Ordinal) || diagText.Contains("上端", StringComparison.Ordinal);
        var hasDist = diagText.Contains("远端", StringComparison.Ordinal) || diagText.Contains("下端", StringComparison.Ordinal);
        var hasHead = diagText.Contains('头');
        var parentIsEpi = chain[^1].CleanNameZh == "骨骺";

        if (parentIsEpi)
        {
            if (cn == "上" && hasProx) return CollectMatchingTokens(remaining, ["近端", "上端"]);
            if (cn == "下" && hasDist) return CollectMatchingTokens(remaining, ["远端", "下端"]);
            if (cn == "头" && hasHead) return CollectMatchingTokens(remaining, ["头"]);
            return null;
        }

        if (hasProx && (cn.Contains("近端", StringComparison.Ordinal) || cn.Contains("上端", StringComparison.Ordinal)))
            return CollectMatchingTokens(remaining, ["近端", "上端"]);
        if (hasDist && (cn.Contains("远端", StringComparison.Ordinal) || cn.Contains("下端", StringComparison.Ordinal)))
            return CollectMatchingTokens(remaining, ["远端", "下端"]);
        if (hasHead && cn == "头")
            return CollectMatchingTokens(remaining, ["头"]);
        return null;
    }

    private static List<string> CollectMatchingTokens(HashSet<string> remaining, string[] keys)
    {
        var list = new List<string>();
        foreach (var k in keys)
        {
            if (!string.IsNullOrEmpty(k) && remaining.Contains(k) && !list.Contains(k, StringComparer.OrdinalIgnoreCase))
                list.Add(k);
        }
        return list;
    }
}
