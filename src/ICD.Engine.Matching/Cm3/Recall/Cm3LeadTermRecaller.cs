using System.Collections.Frozen;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Domain.Cm3.Models;
using ICD.Engine.Matching.Cm3.ReferralGraph;

namespace ICD.Engine.Matching.Cm3.Recall;

/// <summary>一条带证据来源标注的索引召回入口。</summary>
public sealed record Cm3RecallEntry(
    int NodeId,
    int RootId,
    Cm3MatchSourceKind SourceKind,
    string MatchedTerm,
    IReadOnlyList<string> SupportingEvidenceIds,
    double RecallPriority);

/// <summary>
/// 多源主导词与真实节点召回器（V1.0 §6.1）。
/// 支持：① 精确倒排 ② B/C 双语词项 ③ 版本化只读术语词证库 ④ 受控 LLM 闭集对齐。
/// 严禁通用修饰词脱离术式/部位单独触发，严禁接收不存在于当前快照的幻觉节点 ID。
/// </summary>
public sealed class Cm3LeadTermRecaller
{
    private static readonly ConditionalWeakTable<Cm3KnowledgeSnapshot, SnapshotRecallIndex> IndexCache = new();
    private static readonly Regex ParenRegex = new(@"[（(][^（）()]*[）)]", RegexOptions.CultureInvariant);
    private static readonly Regex TrailingCodeRegex = new(
        @"\s+[0-9]{2}\.[0-9]{1,2}(?:[-‐–—][0-9]{2}\.[0-9]{1,2})?(?:\s*\[[0-9]{2}\.[0-9]{1,2}\])*\s*\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex TrailingResidualTagRegex = new(
        @"(?:\s+|[,，]\s*)(?:NEC|NOS)\s*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly string[] LateralityPrefixes = ["双侧", "两侧", "左侧", "右侧", "单侧", "患侧", "对侧", "同侧"];
    private static readonly string[] ExtentActionPrefixes = ["根治性", "次全", "大部", "部分", "全部", "完全", "全", "局部", "楔形", "节段性", "节段", "广泛", "扩大"];

    private static readonly FrozenSet<string> GenericModifierOnlyTerms = new[]
    {
        "左", "右", "双", "单", "左侧", "右侧", "双侧", "两侧", "单侧", "患侧", "对侧", "同侧",
        "部分", "全部", "完整", "局部", "广泛", "次全", "大部", "完全", "根治", "根治性",
        "开放", "开放式", "开放性", "腹腔镜", "腹腔镜下", "胸腔镜", "关节镜", "宫腔镜", "内镜", "内镜下", "经皮", "经皮的", "显微镜", "机器人",
        "其他", "其它", "未特指", "未指明", "伴", "不伴", "经", "术", "手术",
        "left", "right", "bilateral", "unilateral", "partial", "total", "complete", "open", "laparoscopic", "endoscopic", "percutaneous", "other", "unspecified"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    private readonly ICm3TerminologyAliasStore? _aliasStore;

    public Cm3LeadTermRecaller(ICm3TerminologyAliasStore? aliasStore = null)
    {
        _aliasStore = aliasStore;
    }

    public IReadOnlyList<Cm3RecallEntry> Recall(
        Cm3OperationFact fact,
        IReadOnlyList<Cm3OperationEvidence> verifiedEvidences,
        Cm3KnowledgeSnapshot snapshot,
        Cm3ClosedSetAlignment? closedSetAlignment = null)
    {
        ArgumentNullException.ThrowIfNull(fact);
        ArgumentNullException.ThrowIfNull(snapshot);

        var idx = IndexCache.GetValue(snapshot, BuildRecallIndex);
        var entries = new Dictionary<(int NodeId, Cm3MatchSourceKind SourceKind), Cm3RecallEntry>();

        var verifiedIdsByField = verifiedEvidences
            .Where(e => e.FactId == fact.FactId &&
                        e.VerificationStatus is Cm3EvidenceVerification.Verified or Cm3EvidenceVerification.SpanAmbiguous)
            .GroupBy(e => e.Field, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(g => g.Key, g => (IReadOnlyList<string>)g.Select(x => x.EvidenceId).Distinct().ToArray(),
                StringComparer.OrdinalIgnoreCase);

        var allVerifiedIds = verifiedEvidences
            .Where(e => e.FactId == fact.FactId &&
                        e.VerificationStatus is Cm3EvidenceVerification.Verified or Cm3EvidenceVerification.SpanAmbiguous)
            .Select(e => e.EvidenceId)
            .Distinct(StringComparer.Ordinal)
            .ToArray();

        IReadOnlyList<string> EvidenceFor(params string[] fields)
        {
            var list = new List<string>();
            foreach (var f in fields)
            {
                if (verifiedIdsByField.TryGetValue(f, out var ids)) list.AddRange(ids);
            }
            return list.Count > 0 ? list.Distinct(StringComparer.Ordinal).ToArray() : allVerifiedIds;
        }

        // 1. 完整术名/组合词精确召回（仅在有验证证据支持时）
        if (!string.IsNullOrWhiteSpace(fact.SourceTitleText))
        {
            TryAddTermHits(fact.SourceTitleText, Cm3MatchSourceKind.DirectEvidence, EvidenceFor("title", "action"), 1.0, idx, snapshot, entries);
        }

        // 组合动作+对象（如 "胆囊" + "切除术" -> "胆囊切除术"；兼容带侧别前缀、联合顿号靶器官及带范围前缀的动作词）
        var actionRaw = fact.Action.Raw?.Trim() ?? string.Empty;
        var targetRaw = fact.Target?.Raw?.Trim() ?? fact.AnatomicalSite?.Trim() ?? string.Empty;
        var strippedAction = StripExtentActionPrefix(actionRaw);
        var strippedTarget = StripLateralityPrefix(targetRaw);
        var compactTarget = CompactJoinedAnatomy(strippedTarget);

        if (!string.IsNullOrEmpty(actionRaw) && !string.IsNullOrEmpty(targetRaw))
        {
            var evIds = EvidenceFor("action", "target", "anatomicalSite");
            var actionVariants = new[] { actionRaw, strippedAction }
                .Where(s => !string.IsNullOrEmpty(s))
                .Distinct(StringComparer.Ordinal)
                .ToArray();
            var targetVariants = new[] { targetRaw, strippedTarget, compactTarget }
                .Where(s => !string.IsNullOrEmpty(s))
                .Distinct(StringComparer.Ordinal)
                .ToArray();

            foreach (var t in targetVariants)
            {
                foreach (var a in actionVariants)
                {
                    var aWithShu = a.EndsWith('术') ? a : a + "术";
                    TryAddTermHits(t + a, Cm3MatchSourceKind.DirectEvidence, evIds, 0.98, idx, snapshot, entries);
                    TryAddTermHits(t + aWithShu, Cm3MatchSourceKind.DirectEvidence, evIds, 0.98, idx, snapshot, entries);
                    TryAddTermHits(a + t, Cm3MatchSourceKind.DirectEvidence, evIds, 0.95, idx, snapshot, entries);
                    TryAddTermHits(aWithShu + t, Cm3MatchSourceKind.DirectEvidence, evIds, 0.95, idx, snapshot, entries);
                }
            }
        }

        // 2. 动作主导词精确召回（如 "切除术" / "活组织检查" / "松解术" / "切开术"）
        if (!string.IsNullOrEmpty(actionRaw))
        {
            var evIds = EvidenceFor("action");
            var actionHeads = new[] { actionRaw, strippedAction }
                .Where(s => !string.IsNullOrEmpty(s))
                .Distinct(StringComparer.Ordinal);
            foreach (var head in actionHeads)
            {
                TryAddRootOrTermHits(head, Cm3MatchSourceKind.DirectEvidence, evIds, 0.85, idx, snapshot, entries, rootOnly: false);
                if (!head.EndsWith('术'))
                    TryAddRootOrTermHits(head + "术", Cm3MatchSourceKind.DirectEvidence, evIds, 0.85, idx, snapshot, entries, rootOnly: true);
                else if (head.Length > 2)
                    TryAddRootOrTermHits(head[..^1], Cm3MatchSourceKind.DirectEvidence, evIds, 0.82, idx, snapshot, entries, rootOnly: true);
            }
            // 复合引流动作短语（如 "放置引流" / "置管引流" / "放置乳胶片引流"）回退召回标准主导词 "引流"
            if (actionRaw.Length > 2 && actionRaw.EndsWith("引流", StringComparison.Ordinal))
                TryAddRootOrTermHits("引流", Cm3MatchSourceKind.DirectEvidence, evIds, 0.84, idx, snapshot, entries, rootOnly: true);

            // 引流物放置动作（如 actionRaw="放置" + device/target="乳胶片/引流管"，且已验证原文 quote 字面包含“引流”）-> 凭原文证据召回主导词“引流”
            if ((actionRaw.Contains("放置", StringComparison.Ordinal) ||
                 actionRaw.Contains("置入", StringComparison.Ordinal) ||
                 actionRaw.Contains("留置", StringComparison.Ordinal)) &&
                verifiedEvidences.Any(e =>
                    e.FactId == fact.FactId &&
                    e.VerificationStatus is Cm3EvidenceVerification.Verified or Cm3EvidenceVerification.SpanAmbiguous &&
                    e.Quote.Contains("引流", StringComparison.Ordinal)))
            {
                TryAddRootOrTermHits("引流", Cm3MatchSourceKind.DirectEvidence, evIds, 0.84, idx, snapshot, entries, rootOnly: true);
            }
        }

        // 2b. 通用内镜探查/检查召回（如 腹腔镜 + 腹腔探查 -> 腹腔镜检查 54.21；严格排除局部创面/切口/残端核查）
        if (!string.IsNullOrWhiteSpace(fact.Approach) && IsDiagnosticExplorationAction(actionRaw, fact.Action.Normalized))
        {
            var scopeName = ExtractScopeApproachName(fact.Approach);
            if (!string.IsNullOrEmpty(scopeName) && IsScopeInspectionTargetCompatible(scopeName, actionRaw, targetRaw, fact.AnatomicalSite))
            {
                var evIds = EvidenceFor("approach", "action");
                TryAddRootOrTermHits(scopeName + "检查", Cm3MatchSourceKind.DirectEvidence, evIds, 0.92, idx, snapshot, entries, rootOnly: true);
            }
        }

        // 3. 规范英文双语召回（C 列）：增加与中文事实的一致性门控，防止 7B 错译英文（如 清除术->Decortication）闯入无关主导词根
        if (!string.IsNullOrWhiteSpace(fact.Action.Normalized))
        {
            TryAddEnglishRootHits(fact, fact.Action.Normalized, Cm3MatchSourceKind.DirectEvidence, EvidenceFor("action"), 0.80, idx, snapshot, entries, _aliasStore);
        }

        // 4. 版本化只读术语词证库召回（仅经审核条目，不直接出码）
        if (_aliasStore is { IsActive: true })
        {
            var aliasCandidates = new List<string>();
            if (!string.IsNullOrWhiteSpace(actionRaw))
            {
                aliasCandidates.Add(actionRaw);
                if (actionRaw.EndsWith('术') && actionRaw.Length > 2)
                    aliasCandidates.Add(actionRaw[..^1]);
            }
            if (!string.IsNullOrWhiteSpace(fact.SourceTitleText)) aliasCandidates.Add(fact.SourceTitleText);
            if (!string.IsNullOrEmpty(targetRaw) && !string.IsNullOrEmpty(actionRaw))
            {
                aliasCandidates.Add(targetRaw + actionRaw);
                if (!string.IsNullOrEmpty(strippedAction))
                    aliasCandidates.Add(targetRaw + strippedAction);
                if (actionRaw.EndsWith('术') && actionRaw.Length > 2)
                    aliasCandidates.Add(targetRaw + actionRaw[..^1]);
            }
            // 结合器械/植入物词证触发（如 补片+修补 -> 补片修补；接骨板/钛板+固定 -> 接骨板固定）
            var deviceText = string.Join(' ', fact.DeviceOrMaterial);
            if ((deviceText.Contains("补片", StringComparison.Ordinal) || (fact.SourceTitleText?.Contains("补片", StringComparison.Ordinal) ?? false)) &&
                actionRaw.Contains("修补", StringComparison.Ordinal))
                aliasCandidates.Add("补片修补");
            if ((deviceText.Contains("接骨板", StringComparison.Ordinal) || deviceText.Contains("金属板", StringComparison.Ordinal) || deviceText.Contains("钛板", StringComparison.Ordinal)) &&
                (actionRaw.Contains("固定", StringComparison.Ordinal) || actionRaw.Contains("复位", StringComparison.Ordinal) || actionRaw.Contains("植入", StringComparison.Ordinal) || actionRaw.Contains("放置", StringComparison.Ordinal)))
                aliasCandidates.Add("接骨板固定");
            if ((fact.SourceTitleText?.Contains("保乳", StringComparison.Ordinal) ?? false) ||
                actionRaw.Contains("保乳", StringComparison.Ordinal) ||
                (fact.Extent?.Contains("扩大局部", StringComparison.Ordinal) ?? false))
                aliasCandidates.Add("保乳术");
            // 注意：“解剖”仅在对象涉及淋巴结/腋窝/腹股沟等区域淋巴清扫语境下才映射为切除术，避免误触发常规组织解剖
            var isLymphNodeContext = targetRaw.Contains("淋巴", StringComparison.Ordinal) ||
                                     (fact.AnatomicalSite?.Contains("腋", StringComparison.Ordinal) ?? false) ||
                                     (fact.AnatomicalSite?.Contains("淋巴", StringComparison.Ordinal) ?? false);

            foreach (var alias in aliasCandidates.Where(s => !string.IsNullOrWhiteSpace(s)).Distinct(StringComparer.Ordinal))
            {
                foreach (var rule in _aliasStore.FindByAlias(alias))
                {
                    if (rule.RuleKind is "AnatomyParentAlias" or "DeviceAlias") continue;
                    if (string.Equals(rule.Alias, "解剖", StringComparison.Ordinal) && !isLymphNodeContext) continue;
                    var evIds = EvidenceFor("action", "target", "title", "deviceOrMaterial");
                    TryAddRootOrTermHits(rule.Canonical, Cm3MatchSourceKind.ApprovedAlias, evIds, 0.88, idx, snapshot, entries, rootOnly: true);
                    if (!string.IsNullOrWhiteSpace(rule.English))
                        TryAddEnglishRootHits(fact, rule.English, Cm3MatchSourceKind.ApprovedAlias, evIds, 0.84, idx, snapshot, entries, _aliasStore, bypassConsistencyGate: true);
                }
            }
        }

        // 5. 受控 LLM 闭集词表对齐入口（严格校验必须属于当前快照真实节点，拦拦截一切幻觉节点）
        if (closedSetAlignment is not null && string.Equals(closedSetAlignment.FactId, fact.FactId, StringComparison.Ordinal))
        {
            var evIds = EvidenceFor("action", "target", "anatomicalSite");
            foreach (var nodeId in closedSetAlignment.AlignedNodeIds)
            {
                if (!snapshot.NodesById.TryGetValue(nodeId, out var node)) continue; // 拦截幻觉节点 ID
                if (IsGenericModifierOnly(node.PathSegment)) continue;
                var path = snapshot.GetAncestorPath(nodeId);
                var rootId = path.IsEmpty ? nodeId : path[0];
                AddOrUpgrade(entries, new Cm3RecallEntry(nodeId, rootId, Cm3MatchSourceKind.ClosedSetAlignment, node.PathSegment, evIds, 0.90));
            }
            foreach (var alignedTerm in closedSetAlignment.AlignedTerms)
            {
                if (IsGenericModifierOnly(alignedTerm)) continue;
                TryAddRootOrTermHits(alignedTerm, Cm3MatchSourceKind.ClosedSetAlignment, evIds, 0.86, idx, snapshot, entries, rootOnly: true);
            }
        }

        return entries.Values
            .OrderByDescending(e => e.RecallPriority)
            .ThenBy(e => snapshot.NodesById[e.NodeId].Level)
            .ThenBy(e => snapshot.NodesById[e.NodeId].ExcelRow)
            .ToArray();
    }

    /// <summary>
    /// 为 M1c 受控 LLM 闭集词表对齐提供当前快照中真实存在的候选主导词闭集列表。
    /// </summary>
    public IReadOnlyList<Cm3ClosedSetRecallItem> GetClosedSetCandidates(
        Cm3OperationFact fact,
        Cm3KnowledgeSnapshot snapshot,
        int limit = 25)
    {
        ArgumentNullException.ThrowIfNull(fact);
        ArgumentNullException.ThrowIfNull(snapshot);

        var queryParts = new[]
        {
            fact.SourceTitleText,
            fact.Action.Raw,
            fact.Action.Normalized,
            fact.Target?.Raw,
            fact.Target?.Normalized,
            fact.AnatomicalSite
        }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

        if (queryParts.Length == 0) return Array.Empty<Cm3ClosedSetRecallItem>();

        var scored = new List<(Cm3KnowledgeNode Node, double Score)>();
        foreach (var rootId in snapshot.RootIds)
        {
            var node = snapshot.NodesById[rootId];
            if (IsGenericModifierOnly(node.PathSegment)) continue;

            double score = 0;
            foreach (var q in queryParts)
            {
                if (node.PathSegment.Contains(q, StringComparison.OrdinalIgnoreCase) ||
                    q.Contains(StripParens(node.PathSegment), StringComparison.OrdinalIgnoreCase))
                    score += 3.0;
                else if (!string.IsNullOrWhiteSpace(node.RawEnglish) &&
                         node.RawEnglish.Contains(q, StringComparison.OrdinalIgnoreCase))
                    score += 2.5;
                else
                    score += CharBigramOverlap(q, node.PathSegment) * 2.0;
            }

            if (score > 0.35)
                scored.Add((node, score));
        }

        return scored
            .OrderByDescending(x => x.Score)
            .ThenBy(x => x.Node.ExcelRow)
            .Take(Math.Clamp(limit, 1, 100))
            .Select(x => new Cm3ClosedSetRecallItem(
                x.Node.NodeId, x.Node.ExcelRow, x.Node.PathSegment, x.Node.OriginalPath, x.Node.RawEnglish, IsRoot: true))
            .ToArray();
    }

    private static void TryAddTermHits(
        string term,
        Cm3MatchSourceKind sourceKind,
        IReadOnlyList<string> evidenceIds,
        double priority,
        SnapshotRecallIndex idx,
        Cm3KnowledgeSnapshot snapshot,
        Dictionary<(int, Cm3MatchSourceKind), Cm3RecallEntry> entries)
    {
        var cleaned = term.Trim();
        if (string.IsNullOrEmpty(cleaned) || IsGenericModifierOnly(cleaned)) return;

        foreach (var hit in snapshot.LookupTerm(cleaned))
        {
            var node = snapshot.NodesById[hit.NodeId];
            if (IsGenericModifierOnly(node.PathSegment)) continue;
            AddOrUpgrade(entries, new Cm3RecallEntry(hit.NodeId, hit.RootId, sourceKind, cleaned, evidenceIds, priority));
        }

        var normKey = Cm3ReferralGraphBuilder.NormalizeLookupKey(cleaned, isEnglish: false);
        if (idx.RootsByZhKey.TryGetValue(normKey, out var rootIds))
        {
            foreach (var rootId in rootIds)
            {
                AddOrUpgrade(entries, new Cm3RecallEntry(rootId, rootId, sourceKind, cleaned, evidenceIds, priority));
            }
        }
    }

    private static void TryAddRootOrTermHits(
        string term,
        Cm3MatchSourceKind sourceKind,
        IReadOnlyList<string> evidenceIds,
        double priority,
        SnapshotRecallIndex idx,
        Cm3KnowledgeSnapshot snapshot,
        Dictionary<(int, Cm3MatchSourceKind), Cm3RecallEntry> entries,
        bool rootOnly)
    {
        var cleaned = term.Trim();
        if (string.IsNullOrEmpty(cleaned) || IsGenericModifierOnly(cleaned)) return;

        var normKey = Cm3ReferralGraphBuilder.NormalizeLookupKey(cleaned, isEnglish: false);
        if (idx.RootsByZhKey.TryGetValue(normKey, out var rootIds))
        {
            foreach (var rootId in rootIds)
            {
                AddOrUpgrade(entries, new Cm3RecallEntry(rootId, rootId, sourceKind, cleaned, evidenceIds, priority));
            }
        }

        if (rootOnly) return;

        foreach (var hit in snapshot.LookupTerm(cleaned))
        {
            var node = snapshot.NodesById[hit.NodeId];
            if (node.Level != 0) continue; // 动作词单查只从真实主导词根进入，避免误入无关深层子节点
            AddOrUpgrade(entries, new Cm3RecallEntry(hit.NodeId, hit.RootId, sourceKind, cleaned, evidenceIds, priority));
        }
    }

    private static void TryAddEnglishRootHits(
        Cm3OperationFact fact,
        string englishTerm,
        Cm3MatchSourceKind sourceKind,
        IReadOnlyList<string> evidenceIds,
        double priority,
        SnapshotRecallIndex idx,
        Cm3KnowledgeSnapshot snapshot,
        Dictionary<(int, Cm3MatchSourceKind), Cm3RecallEntry> entries,
        ICm3TerminologyAliasStore? aliasStore,
        bool bypassConsistencyGate = false)
    {
        var key = Cm3ReferralGraphBuilder.NormalizeLookupKey(englishTerm, isEnglish: true);
        if (string.IsNullOrEmpty(key) || IsGenericModifierOnly(key)) return;

        if (idx.RootsByEnKey.TryGetValue(key, out var rootIds))
        {
            foreach (var rootId in rootIds)
            {
                var node = snapshot.NodesById[rootId];
                if (!bypassConsistencyGate && !IsEnglishRootConsistentWithFact(node, fact, aliasStore))
                    continue;
                AddOrUpgrade(entries, new Cm3RecallEntry(rootId, rootId, sourceKind, englishTerm.Trim(), evidenceIds, priority));
            }
        }
    }

    private static bool IsEnglishRootConsistentWithFact(
        Cm3KnowledgeNode rootNode,
        Cm3OperationFact fact,
        ICm3TerminologyAliasStore? aliasStore)
    {
        var actionRaw = fact.Action.Raw?.Trim() ?? string.Empty;
        // 纯英文记录或无中文动作时直接放行
        if (string.IsNullOrEmpty(actionRaw) || !actionRaw.Any(c => c >= '\u4e00' && c <= '\u9fff'))
            return true;

        var nodeZh = StripTrailingCodeAndResidual(StripParens(rootNode.PathSegment));
        if (string.IsNullOrEmpty(nodeZh)) return false;

        var zhContext = $"{actionRaw} {fact.Target?.Raw} {fact.AnatomicalSite} {fact.Subsite} {fact.SourceTitleText}";
        var strippedAction = StripExtentActionPrefix(actionRaw).TrimEnd('术');

        // 1. 节点中文与事实中文动作/部位存在实质重合（如 Cholecystectomy -> 胆囊切除术，Repair -> 修补术，Drainage -> 引流）
        if (strippedAction.Length >= 2 && nodeZh.Contains(strippedAction, StringComparison.Ordinal))
            return true;

        var nodeCore = nodeZh.TrimEnd('术');
        if (nodeCore.Length >= 2 && zhContext.Contains(nodeCore, StringComparison.Ordinal))
            return true;

        // 复合器官术式（如 胆囊切除术 / 甲状腺切除术 / 阑尾切除术）：节点同时包含事实靶器官 + 通用术式后缀
        var targetCore = StripLateralityPrefix(fact.Target?.Raw?.Trim() ?? fact.AnatomicalSite?.Trim() ?? string.Empty);
        if (targetCore.Length >= 2 && nodeZh.Contains(targetCore, StringComparison.Ordinal))
            return true;

        // 2. 核准词证库中存在对应中文别名映射到该节点
        if (aliasStore is { IsActive: true })
        {
            var probeAliases = actionRaw.EndsWith('术') && actionRaw.Length > 2
                ? new[] { actionRaw, actionRaw[..^1] }
                : new[] { actionRaw };
            foreach (var probe in probeAliases)
            {
                foreach (var rule in aliasStore.FindByAlias(probe))
                {
                    var canonCore = StripTrailingCodeAndResidual(StripParens(rule.Canonical)).TrimEnd('术');
                    if (!string.IsNullOrEmpty(canonCore) && nodeZh.Contains(canonCore, StringComparison.Ordinal))
                        return true;
                }
            }
        }

        // 3. 通用医学英文基本动词与常见中文近义动作的一致性允许表（防止 清除术->Decortication 越界，同时允许 放置/置入->Insertion、引流->Drainage、松解->Lysis 等）
        if ((actionRaw.Contains("放置", StringComparison.Ordinal) || actionRaw.Contains("置入", StringComparison.Ordinal) || actionRaw.Contains("植入", StringComparison.Ordinal)) &&
            (nodeZh.Contains("插入", StringComparison.Ordinal) || nodeZh.Contains("植入", StringComparison.Ordinal) || nodeZh.Contains("引流", StringComparison.Ordinal)))
            return true;

        return false;
    }

    private static void AddOrUpgrade(
        Dictionary<(int, Cm3MatchSourceKind), Cm3RecallEntry> entries,
        Cm3RecallEntry candidate)
    {
        var key = (candidate.NodeId, candidate.SourceKind);
        if (!entries.TryGetValue(key, out var existing) || candidate.RecallPriority > existing.RecallPriority)
        {
            entries[key] = candidate;
        }
    }

    internal static bool IsGenericModifierOnly(string text)
    {
        var t = StripParens(text).Trim();
        if (t.Length < 2) return true;
        if (GenericModifierOnlyTerms.Contains(t)) return true;
        if (t.EndsWith('的') && GenericModifierOnlyTerms.Contains(t[..^1])) return true;
        return false;
    }

    private static string StripParens(string text) => ParenRegex.Replace(text, string.Empty).Trim();

    private static double CharBigramOverlap(string a, string b)
    {
        if (a.Length < 2 || b.Length < 2) return 0;
        var setA = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < a.Length - 1; i++) setA.Add(a.Substring(i, 2));
        var hit = 0;
        for (var i = 0; i < b.Length - 1; i++)
            if (setA.Contains(b.Substring(i, 2))) hit++;
        return (2.0 * hit) / (setA.Count + Math.Max(1, b.Length - 1));
    }

    private sealed record SnapshotRecallIndex(
        FrozenDictionary<string, int[]> RootsByZhKey,
        FrozenDictionary<string, int[]> RootsByEnKey);

    private static bool IsDiagnosticExplorationAction(string actionRaw, string? actionNormalized)
    {
        if (actionRaw.Contains("探查", StringComparison.Ordinal) ||
            actionRaw.Contains("镜检", StringComparison.Ordinal) ||
            string.Equals(actionRaw, "检查", StringComparison.Ordinal))
            return true;
        if (!string.IsNullOrWhiteSpace(actionNormalized) &&
            (actionNormalized.Contains("Exploration", StringComparison.OrdinalIgnoreCase) ||
             actionNormalized.Contains("Laparoscopy", StringComparison.OrdinalIgnoreCase) ||
             actionNormalized.Contains("Thoracoscopy", StringComparison.OrdinalIgnoreCase) ||
             actionNormalized.Contains("Arthroscopy", StringComparison.OrdinalIgnoreCase) ||
             actionNormalized.Contains("Hysteroscopy", StringComparison.OrdinalIgnoreCase)))
            return true;
        return false;
    }

    private static bool IsScopeInspectionTargetCompatible(string scopeName, string actionRaw, string targetRaw, string? anatomicalSite)
    {
        var combinedTarget = $"{targetRaw} {anatomicalSite}".Trim();
        // 局部创面/切口/残端/止血检查不属于诊断性内镜检查
        if (combinedTarget.Contains("创面", StringComparison.Ordinal) ||
            combinedTarget.Contains("切口", StringComparison.Ordinal) ||
            combinedTarget.Contains("残端", StringComparison.Ordinal) ||
            combinedTarget.Contains("出血", StringComparison.Ordinal) ||
            combinedTarget.Contains("系膜", StringComparison.Ordinal))
            return false;

        // 对泛词“检查”（不含“探查”/“镜检”），必须指向对应体腔或为空，防止局部核查误召回体腔镜检查编码
        if (!actionRaw.Contains("探查", StringComparison.Ordinal) && !actionRaw.Contains("镜检", StringComparison.Ordinal))
        {
            if (string.IsNullOrWhiteSpace(combinedTarget)) return true;
            return scopeName switch
            {
                "腹腔镜" => combinedTarget.Contains("腹腔", StringComparison.Ordinal) || combinedTarget.Contains("腹膜", StringComparison.Ordinal) || combinedTarget.Contains("盆腔", StringComparison.Ordinal) || combinedTarget.Contains("腹", StringComparison.Ordinal),
                "胸腔镜" => combinedTarget.Contains("胸腔", StringComparison.Ordinal) || combinedTarget.Contains("胸膜", StringComparison.Ordinal) || combinedTarget.Contains("胸", StringComparison.Ordinal),
                "宫腔镜" => combinedTarget.Contains("宫腔", StringComparison.Ordinal) || combinedTarget.Contains("子宫", StringComparison.Ordinal),
                "膀胱镜" => combinedTarget.Contains("膀胱", StringComparison.Ordinal),
                "关节镜" => combinedTarget.Contains("关节", StringComparison.Ordinal),
                _ => true
            };
        }

        return true;
    }

    private static string? ExtractScopeApproachName(string approach)
    {
        string[] scopes = ["腹腔镜", "胸腔镜", "关节镜", "宫腔镜", "膀胱镜", "支气管镜", "结肠镜", "胃镜", "胆道镜", "输尿管镜", "纵隔镜"];
        foreach (var s in scopes)
        {
            if (approach.Contains(s, StringComparison.Ordinal))
                return s;
        }
        return null;
    }

    private static SnapshotRecallIndex BuildRecallIndex(Cm3KnowledgeSnapshot snapshot)
    {
        var zh = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        var en = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);

        foreach (var rootId in snapshot.RootIds)
        {
            var node = snapshot.NodesById[rootId];
            AddZhKey(node.PathSegment, rootId, zh);
            var noParen = StripParens(node.PathSegment);
            if (!string.Equals(noParen, node.PathSegment, StringComparison.Ordinal))
                AddZhKey(noParen, rootId, zh);

            // 全表通用剥离尾部独立 NEC/NOS、转引后缀与编码数字（如 "甲状腺切除术 NEC" -> "甲状腺切除术"）
            var cleanZhRoot = StripTrailingCodeAndResidual(noParen);
            if (!string.IsNullOrEmpty(cleanZhRoot) && !string.Equals(cleanZhRoot, noParen, StringComparison.Ordinal))
                AddZhKey(cleanZhRoot, rootId, zh);

            // 严格防假阳性：带直接编码的复合主导词（如 "冲洗,阴道 96.44"、"缝合,凯利-斯托克尔 59.3"、"开腹术,探查术 54.11"）
            // 绝不可把逗号前后的片段拆开无条件索引；仅对无直接编码的目录/同义聚合根节点（如 "冲洗,灌洗"）才允许按段召回进入子树。
            if (string.IsNullOrWhiteSpace(node.CodeText))
            {
                var segmentSource = !string.IsNullOrEmpty(cleanZhRoot) ? cleanZhRoot : noParen;
                foreach (var seg in segmentSource.Split([',', '，', '、'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    var cleanSeg = StripTrailingCodeAndResidual(seg);
                    if (!string.IsNullOrEmpty(cleanSeg) && !IsGenericModifierOnly(cleanSeg))
                        AddZhKey(cleanSeg, rootId, zh);
                }
            }

            if (!string.IsNullOrWhiteSpace(node.RawEnglish))
            {
                var enTrimmed = StripTrailingCodeAndResidual(StripParens(node.RawEnglish).Trim());
                // 仅当英文主导词不含逗号特指限定（如 "Douche, vagina" / "Stitch, Kelly-Stoeckel"）时才按英文首词索引
                var enParts = enTrimmed.Split([',', ';', '―', '—'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
                if (enParts.Length == 1 || string.IsNullOrWhiteSpace(node.CodeText))
                {
                    var enMain = StripTrailingCodeAndResidual(enParts.FirstOrDefault() ?? string.Empty);
                    var enKey = Cm3ReferralGraphBuilder.NormalizeLookupKey(enMain, isEnglish: true);
                    if (!string.IsNullOrEmpty(enKey) && !IsGenericModifierOnly(enKey))
                    {
                        if (!en.TryGetValue(enKey, out var list)) { list = []; en[enKey] = list; }
                        if (!list.Contains(rootId)) list.Add(rootId);
                    }
                }
            }
        }

        return new SnapshotRecallIndex(
            zh.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.ToArray(), StringComparer.OrdinalIgnoreCase),
            en.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.ToArray(), StringComparer.OrdinalIgnoreCase));
    }

    private static void AddZhKey(string raw, int rootId, Dictionary<string, List<int>> map)
    {
        var key = Cm3ReferralGraphBuilder.NormalizeLookupKey(raw, isEnglish: false);
        if (string.IsNullOrEmpty(key) || IsGenericModifierOnly(key)) return;
        if (!map.TryGetValue(key, out var list)) { list = []; map[key] = list; }
        if (!list.Contains(rootId)) list.Add(rootId);
    }

    private static string StripTrailingCodeAndResidual(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var s = TrailingCodeRegex.Replace(text.Trim(), string.Empty).Trim();
        var prev = string.Empty;
        while (!string.Equals(s, prev, StringComparison.Ordinal))
        {
            prev = s;
            var stripped = TrailingResidualTagRegex.Replace(s, string.Empty).Trim();
            if (string.IsNullOrEmpty(stripped)) break;
            s = stripped;
        }
        return s.Trim(' ', ',', '，', '、', ';', '；', '-', '―', '–');
    }

    private static string StripLateralityPrefix(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return string.Empty;
        foreach (var prefix in LateralityPrefixes)
        {
            if (target.StartsWith(prefix, StringComparison.Ordinal) && target.Length > prefix.Length)
                return target[prefix.Length..].Trim();
        }
        // 兼容临床简称单字前导侧别（如 “双输卵管、卵巢” -> “输卵管、卵巢”、“双附件” -> “附件”）
        if (target.Length >= 3 && target[0] is '双' or '左' or '右')
            return target[1..].Trim();
        return target;
    }

    private static string CompactJoinedAnatomy(string target)
    {
        if (string.IsNullOrWhiteSpace(target)) return string.Empty;
        return target.Replace("、", string.Empty, StringComparison.Ordinal)
            .Replace("，", string.Empty, StringComparison.Ordinal)
            .Replace(",", string.Empty, StringComparison.Ordinal)
            .Replace("及", string.Empty, StringComparison.Ordinal)
            .Replace("和", string.Empty, StringComparison.Ordinal)
            .Trim();
    }

    private static string StripExtentActionPrefix(string action)
    {
        if (string.IsNullOrWhiteSpace(action)) return string.Empty;
        foreach (var prefix in ExtentActionPrefixes)
        {
            if (action.StartsWith(prefix, StringComparison.Ordinal) && action.Length - prefix.Length >= 2)
                return action[prefix.Length..].Trim();
        }
        return action;
    }
}
