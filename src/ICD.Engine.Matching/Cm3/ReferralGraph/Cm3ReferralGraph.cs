using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using ICD.Engine.Domain.Cm3.Models;

namespace ICD.Engine.Matching.Cm3.ReferralGraph;

/// <summary>全量转引图对账统计（用于离线审计与单元测试校验）。</summary>
public sealed record Cm3ReferralGraphSummary(
    int TotalDirectives,
    int SeeCount,
    int SeeAlsoCount,
    int OmitCodeCount,
    int CodeAlsoCount,
    int SubcategoryCount,
    int ResolvedReferralEdges,
    int AmbiguousReferralEdges,
    int UnresolvedReferralEdges);

/// <summary>
/// 冻结快照对应的不可变全量指引与转引有向图（V1.0 §6.2）。
/// 严禁多目标默认选首项；仅 ParseStatus=Resolved 且唯一同版本目标才建立有效 TargetNodeId。
/// </summary>
public sealed class Cm3ReferralGraph
{
    public string VersionId { get; }
    public FrozenDictionary<int, ImmutableArray<Cm3ReferralEdge>> EdgesBySourceNode { get; }
    public FrozenDictionary<(int FromNodeId, int EdgeSeq), ImmutableArray<int>> BySiteTargetRootsByEdge { get; }
    public FrozenSet<int> OmitCodeNodeIds { get; }
    public FrozenSet<int> SubcategoryNodeIds { get; }
    public FrozenDictionary<int, ImmutableArray<string>> CodeAlsoNotesByNode { get; }
    public Cm3ReferralGraphSummary Summary { get; }

    public Cm3ReferralGraph(
        string versionId,
        FrozenDictionary<int, ImmutableArray<Cm3ReferralEdge>> edgesBySourceNode,
        FrozenSet<int> omitCodeNodeIds,
        FrozenSet<int> subcategoryNodeIds,
        FrozenDictionary<int, ImmutableArray<string>> codeAlsoNotesByNode,
        Cm3ReferralGraphSummary summary,
        FrozenDictionary<(int FromNodeId, int EdgeSeq), ImmutableArray<int>>? bySiteTargetRootsByEdge = null)
    {
        VersionId = versionId;
        EdgesBySourceNode = edgesBySourceNode;
        BySiteTargetRootsByEdge = bySiteTargetRootsByEdge
            ?? FrozenDictionary<(int FromNodeId, int EdgeSeq), ImmutableArray<int>>.Empty;
        OmitCodeNodeIds = omitCodeNodeIds;
        SubcategoryNodeIds = subcategoryNodeIds;
        CodeAlsoNotesByNode = codeAlsoNotesByNode;
        Summary = summary;
    }

    public ImmutableArray<Cm3ReferralEdge> GetEdges(int nodeId) =>
        EdgesBySourceNode.TryGetValue(nodeId, out var edges) ? edges : [];

    /// <summary>获取“见/另见 &lt;主导词&gt;, 按部位”类泛转引对应的目标主导词真实根节点集合（供遍历器携带当前事实解剖部位继续探索）。</summary>
    public bool TryGetBySiteTargetRoots(Cm3ReferralEdge edge, out ImmutableArray<int> targetRootIds) =>
        BySiteTargetRootsByEdge.TryGetValue((edge.FromNodeId, edge.EdgeSeq), out targetRootIds) && !targetRootIds.IsEmpty;

    public bool IsOmitCode(int nodeId) => OmitCodeNodeIds.Contains(nodeId);

    public bool HasSubcategoryDirective(int nodeId) => SubcategoryNodeIds.Contains(nodeId);

    public ImmutableArray<string> GetCodeAlsoNotes(int nodeId) =>
        CodeAlsoNotesByNode.TryGetValue(nodeId, out var notes) ? notes : [];
}

/// <summary>
/// 数据驱动的 CM3 全量转引图构建器：按快照缓存，一次性解析全部 See/SeeAlso/OmitCode/CodeAlso/Subcategory。
/// </summary>
public static class Cm3ReferralGraphBuilder
{
    private static readonly ConditionalWeakTable<Cm3KnowledgeSnapshot, Cm3ReferralGraph> Cache = new();

    private static readonly Regex TrailingCodeRegex = new(
        @"(?:\s*[0-9]{2}\.[0-9]{1,2}(?:\s*[-‐–—―－~～至]\s*[0-9]{2}\.[0-9]{1,2}|(?:\s*\[\s*[0-9]{2}\.[0-9]{1,2}\s*\]|\s*[+＋]\s*[0-9]{2}\.[0-9]{1,2})+)?)\s*\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex ZhDirectiveSplitRegex = new(
        @"(?:[-‐–—―－(（:：;,，；\s]+|\A)(?<kind>另见|参见|见)\s*(?<target>.+?)\s*\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex EnDirectiveSplitRegex = new(
        @"(?i)\b(?<kind>see\s+also|see)\s+(?<target>.+?)\s*\z",
        RegexOptions.CultureInvariant);

    private static readonly Regex LeadingHierarchyMarksRegex = new(@"^[―–—−\-]+\s*", RegexOptions.CultureInvariant);
    private static readonly Regex ParenBlockRegex = new(@"[（(][^（）()]*[）)]", RegexOptions.CultureInvariant);
    private static readonly Regex TrailingResidualTagRegex = new(
        @"(?:\s+|[,，]\s*)(?:NEC|NOS)\s*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex GenericQualifierRegex = new(
        @"(?:按部位|按特定部位|按具体部位|按类型|按方式|按入路|特定部位|具体部位|亚目|subcategor|by\s+site|by\s+type|specific\s+site)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex BySiteLeadTermRegex = new(
        @"^\s*(?<lead>[^,，、]+?)\s*[,，、\s]*(?:按部位|按特定部位|按具体部位|by\s+site|by\s+specific\s+site)\s*\z",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    public static Cm3ReferralGraph GetOrBuild(Cm3KnowledgeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        return Cache.GetValue(snapshot, Build);
    }

    public static Cm3ReferralGraph Build(Cm3KnowledgeSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);

        var rootLookupZh = BuildRootLookup(snapshot, useEnglish: false);
        var rootLookupEn = BuildRootLookup(snapshot, useEnglish: true);

        var edgesByNode = new Dictionary<int, List<Cm3ReferralEdge>>();
        var bySiteTargets = new Dictionary<(int FromNodeId, int EdgeSeq), ImmutableArray<int>>();
        var omitNodes = new HashSet<int>();
        var subcategoryNodes = new HashSet<int>();
        var codeAlsoByNode = new Dictionary<int, List<string>>();

        int totalDirectives = 0;
        int seeCount = 0, seeAlsoCount = 0, omitCount = 0, codeAlsoCount = 0, subcategoryCount = 0;
        int resolvedCount = 0, ambiguousCount = 0, unresolvedCount = 0;

        foreach (var (nodeId, directives) in snapshot.DirectivesByNode)
        {
            var node = snapshot.NodesById[nodeId];

            // 同节点同类型指引可能同时在 B/D/C 三列被提取；按类型去重聚合但保留最优先来源列（B > D > C）
            var deduped = directives
                .GroupBy(d => d.Type)
                .Select(g => g.OrderBy(d => ColumnPriority(d.Column)).First())
                .ToArray();

            var seq = 0;
            foreach (var dir in deduped)
            {
                totalDirectives++;
                switch (dir.Type)
                {
                    case Cm3DirectiveType.OmitCode:
                        omitCount++;
                        omitNodes.Add(nodeId);
                        break;
                    case Cm3DirectiveType.Subcategory:
                        subcategoryCount++;
                        subcategoryNodes.Add(nodeId);
                        break;
                    case Cm3DirectiveType.CodeAlso:
                        codeAlsoCount++;
                        if (!codeAlsoByNode.TryGetValue(nodeId, out var notes))
                        {
                            notes = [];
                            codeAlsoByNode.Add(nodeId, notes);
                        }
                        notes.Add(dir.RawText);
                        break;
                    case Cm3DirectiveType.See:
                    case Cm3DirectiveType.SeeAlso:
                        if (dir.Type == Cm3DirectiveType.See) seeCount++;
                        else seeAlsoCount++;

                        seq++;
                        var edge = ResolveReferralDirective(
                            snapshot, node, dir, seq, rootLookupZh, rootLookupEn);

                        if (!edgesByNode.TryGetValue(nodeId, out var list))
                        {
                            list = [];
                            edgesByNode.Add(nodeId, list);
                        }
                        list.Add(edge);

                        if (edge.ParseStatus == Cm3DirectiveParseStatus.Resolved) resolvedCount++;
                        else if (edge.ParseStatus == Cm3DirectiveParseStatus.Ambiguous) ambiguousCount++;
                        else
                        {
                            unresolvedCount++;
                            var bySiteRoots = TryResolveBySiteLeadRoots(snapshot, node, edge, rootLookupZh, rootLookupEn);
                            if (!bySiteRoots.IsEmpty)
                                bySiteTargets[(edge.FromNodeId, edge.EdgeSeq)] = bySiteRoots;
                        }
                        break;
                }
            }
        }

        var summary = new Cm3ReferralGraphSummary(
            TotalDirectives: totalDirectives,
            SeeCount: seeCount,
            SeeAlsoCount: seeAlsoCount,
            OmitCodeCount: omitCount,
            CodeAlsoCount: codeAlsoCount,
            SubcategoryCount: subcategoryCount,
            ResolvedReferralEdges: resolvedCount,
            AmbiguousReferralEdges: ambiguousCount,
            UnresolvedReferralEdges: unresolvedCount);

        return new Cm3ReferralGraph(
            versionId: snapshot.Version.VersionId,
            edgesBySourceNode: edgesByNode.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.ToImmutableArray()),
            omitCodeNodeIds: omitNodes.ToFrozenSet(),
            subcategoryNodeIds: subcategoryNodes.ToFrozenSet(),
            codeAlsoNotesByNode: codeAlsoByNode.ToFrozenDictionary(kv => kv.Key, kv => kv.Value.ToImmutableArray()),
            summary: summary,
            bySiteTargetRootsByEdge: bySiteTargets.ToFrozenDictionary());
    }

    private static ImmutableArray<int> TryResolveBySiteLeadRoots(
        Cm3KnowledgeSnapshot snapshot,
        Cm3KnowledgeNode sourceNode,
        Cm3ReferralEdge edge,
        Dictionary<string, List<int>> rootLookupZh,
        Dictionary<string, List<int>> rootLookupEn)
    {
        if (string.IsNullOrWhiteSpace(edge.TargetText)) return ImmutableArray<int>.Empty;

        // 支持并列复合按部位指引（如 “引流,按部位和切开,按部位” / “Drainage, by site and Incision, by site”）
        var subTargets = Regex.Split(edge.TargetText, @"(?:\s*和\s*|\s+and\s+)", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var leadTerms = new List<string>();
        foreach (var sub in subTargets)
        {
            var m = BySiteLeadTermRegex.Match(sub);
            if (!m.Success) return ImmutableArray<int>.Empty; // 任一段非“按部位”则不盲目解析，保持诚实 Unresolved
            var lead = m.Groups["lead"].Value.Trim();
            if (!string.IsNullOrWhiteSpace(lead)) leadTerms.Add(lead);
        }
        if (leadTerms.Count == 0) return ImmutableArray<int>.Empty;

        var sourceAncestors = snapshot.GetAncestorPath(sourceNode.NodeId);
        var sourceRootId = sourceAncestors.IsEmpty ? sourceNode.NodeId : sourceAncestors[0];

        var candidates = new List<int>();
        foreach (var leadText in leadTerms.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var isEnglish = leadText.All(c => c < 128);
            var lookup = isEnglish ? rootLookupEn : rootLookupZh;
            var key = NormalizeLookupKey(leadText, isEnglish);
            if (string.IsNullOrEmpty(key)) continue;

            var hitCountBefore = candidates.Count;
            if (lookup.TryGetValue(key, out var exactRoots))
                candidates.AddRange(exactRoots);

            // 兼容常见单动词指向带括注的主导词（如 “切开” -> “切开（和引流）” #10318）
            if (!isEnglish && candidates.Count == hitCountBefore && !leadText.EndsWith('术'))
            {
                var withShu = NormalizeLookupKey(leadText + "术", false);
                if (lookup.TryGetValue(withShu, out var shuRoots))
                    candidates.AddRange(shuRoots);
            }
        }

        // 排除当前所在根节点避免自环；优先保留带子节点且无直接模糊编码的目录主根
        var filtered = candidates
            .Where(id => id != sourceRootId && !snapshot.GetChildren(id).IsEmpty)
            .Distinct()
            .OrderBy(id => id)
            .ToImmutableArray();

        return filtered;
    }

    private static Cm3ReferralEdge ResolveReferralDirective(
        Cm3KnowledgeSnapshot snapshot,
        Cm3KnowledgeNode sourceNode,
        Cm3KnowledgeDirective directive,
        int edgeSeq,
        Dictionary<string, List<int>> rootLookupZh,
        Dictionary<string, List<int>> rootLookupEn)
    {
        var isEnglish = string.Equals(directive.Column, "C", StringComparison.OrdinalIgnoreCase);
        var rawTarget = ExtractTargetText(directive.RawText, isEnglish);

        if (string.IsNullOrWhiteSpace(rawTarget))
        {
            return new Cm3ReferralEdge(
                sourceNode.NodeId, sourceNode.ExcelRow, edgeSeq, directive.Type,
                directive.RawText, string.Empty, Cm3DirectiveParseStatus.Unresolved,
                null, Array.Empty<int>(), snapshot.Version.VersionId, "未能从指引原文提取目标文本");
        }

        // 含"按部位/亚目/特定部位"等泛指示的指引不可绑定到单一节点，保持 Unresolved 留待上下文或人工核实
        if (GenericQualifierRegex.IsMatch(rawTarget))
        {
            return new Cm3ReferralEdge(
                sourceNode.NodeId, sourceNode.ExcelRow, edgeSeq, directive.Type,
                directive.RawText, rawTarget, Cm3DirectiveParseStatus.Unresolved,
                null, Array.Empty<int>(), snapshot.Version.VersionId, "指引包含泛条件（如按部位/亚目），需结合具体部位或分类表核验");
        }

        var tokens = SplitTargetPathTokens(rawTarget);
        if (tokens.Length == 0)
        {
            return new Cm3ReferralEdge(
                sourceNode.NodeId, sourceNode.ExcelRow, edgeSeq, directive.Type,
                directive.RawText, rawTarget, Cm3DirectiveParseStatus.Unresolved,
                null, Array.Empty<int>(), snapshot.Version.VersionId, "目标词项拆分结果为空");
        }

        var matched = isEnglish
            ? ResolveTokensInTree(snapshot, tokens, rootLookupEn, useEnglish: true)
            : ResolveTokensInTree(snapshot, tokens, rootLookupZh, useEnglish: false);

        // 若中文直解无命中，尝试用同一节点 C 列英文指引交叉定位（同样必须严格唯一）
        if (matched.Count == 0 && !isEnglish && !string.IsNullOrWhiteSpace(sourceNode.RawEnglish))
        {
            var enTarget = ExtractTargetText(sourceNode.RawEnglish, isEnglish: true);
            if (!string.IsNullOrWhiteSpace(enTarget) && !GenericQualifierRegex.IsMatch(enTarget))
            {
                var enTokens = SplitTargetPathTokens(enTarget);
                if (enTokens.Length > 0)
                {
                    matched = ResolveTokensInTree(snapshot, enTokens, rootLookupEn, useEnglish: true);
                }
            }
        }

        // 严禁自环作为唯一解析目标
        matched = matched.Where(id => id != sourceNode.NodeId).Distinct().OrderBy(id => id).ToList();

        if (matched.Count == 1)
        {
            return new Cm3ReferralEdge(
                sourceNode.NodeId, sourceNode.ExcelRow, edgeSeq, directive.Type,
                directive.RawText, rawTarget, Cm3DirectiveParseStatus.Resolved,
                matched[0], matched, snapshot.Version.VersionId);
        }

        if (matched.Count > 1)
        {
            // V1.0 硬性约束：多目标歧义严禁默认选首项，TargetNodeId 必须为 null
            return new Cm3ReferralEdge(
                sourceNode.NodeId, sourceNode.ExcelRow, edgeSeq, directive.Type,
                directive.RawText, rawTarget, Cm3DirectiveParseStatus.Ambiguous,
                null, matched.Take(16).ToArray(), snapshot.Version.VersionId,
                $"命中 {matched.Count} 个候选目标节点，存在歧义，禁止默认选择首项");
        }

        return new Cm3ReferralEdge(
            sourceNode.NodeId, sourceNode.ExcelRow, edgeSeq, directive.Type,
            directive.RawText, rawTarget, Cm3DirectiveParseStatus.Unresolved,
            null, Array.Empty<int>(), snapshot.Version.VersionId, "未在当前版本索引树中找到唯一匹配目标");
    }

    private static List<int> ResolveTokensInTree(
        Cm3KnowledgeSnapshot snapshot,
        string[] tokens,
        Dictionary<string, List<int>> rootLookup,
        bool useEnglish)
    {
        var firstKey = NormalizeLookupKey(tokens[0], useEnglish);
        if (string.IsNullOrEmpty(firstKey)) return [];

        if (!rootLookup.TryGetValue(firstKey, out var currentLevel) || currentLevel.Count == 0)
        {
            // 允许整串作为单一根名尝试（如带逗号的复合根名）
            if (tokens.Length > 1)
            {
                var joinedKey = NormalizeLookupKey(string.Join(", ", tokens), useEnglish);
                if (rootLookup.TryGetValue(joinedKey, out var joinedRoots))
                    return joinedRoots.ToList();
            }
            return [];
        }

        var frontier = currentLevel.ToList();
        for (var i = 1; i < tokens.Length && frontier.Count > 0; i++)
        {
            var stepKey = NormalizeLookupKey(tokens[i], useEnglish);
            if (string.IsNullOrEmpty(stepKey)) continue;

            var next = new List<int>();
            foreach (var parentId in frontier)
            {
                CollectMatchingDescendants(snapshot, parentId, stepKey, useEnglish, maxHops: 2, next);
            }

            frontier = next.Distinct().ToList();
        }

        return frontier;
    }

    private static void CollectMatchingDescendants(
        Cm3KnowledgeSnapshot snapshot,
        int parentId,
        string targetKey,
        bool useEnglish,
        int maxHops,
        List<int> results)
    {
        var children = snapshot.GetChildren(parentId);
        if (children.IsEmpty) return;

        var directHits = new List<int>();
        foreach (var childId in children)
        {
            var child = snapshot.NodesById[childId];
            if (NodeMatchesKey(child, targetKey, useEnglish))
                directHits.Add(childId);
        }

        if (directHits.Count > 0)
        {
            results.AddRange(directHits);
            return;
        }

        if (maxHops <= 1) return;

        foreach (var childId in children)
        {
            CollectMatchingDescendants(snapshot, childId, targetKey, useEnglish, maxHops - 1, results);
        }
    }

    private static bool NodeMatchesKey(Cm3KnowledgeNode node, string targetKey, bool useEnglish)
    {
        foreach (var candidateKey in EnumerateNodeKeys(node, useEnglish))
        {
            if (string.Equals(candidateKey, targetKey, StringComparison.OrdinalIgnoreCase))
                return true;
        }
        return false;
    }

    private static Dictionary<string, List<int>> BuildRootLookup(Cm3KnowledgeSnapshot snapshot, bool useEnglish)
    {
        var map = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        foreach (var rootId in snapshot.RootIds)
        {
            var node = snapshot.NodesById[rootId];
            foreach (var key in EnumerateNodeKeys(node, useEnglish))
            {
                if (string.IsNullOrEmpty(key)) continue;
                if (!map.TryGetValue(key, out var list))
                {
                    list = [];
                    map.Add(key, list);
                }
                if (!list.Contains(rootId)) list.Add(rootId);
            }
        }
        return map;
    }

    private static IEnumerable<string> EnumerateNodeKeys(Cm3KnowledgeNode node, bool useEnglish)
    {
        var raw = useEnglish ? StripEnglishTail(node.RawEnglish) : node.PathSegment;
        if (string.IsNullOrWhiteSpace(raw)) yield break;

        var cleaned = StripDirectiveAndCodeTail(raw, useEnglish);
        var fullKey = NormalizeLookupKey(cleaned, useEnglish);
        if (!string.IsNullOrEmpty(fullKey)) yield return fullKey;

        var withoutParen = ParenBlockRegex.Replace(cleaned, " ").Trim();
        var noParenKey = NormalizeLookupKey(withoutParen, useEnglish);
        if (!string.IsNullOrEmpty(noParenKey) && !string.Equals(noParenKey, fullKey, StringComparison.OrdinalIgnoreCase))
            yield return noParenKey;

        // 剥离尾部独立 NEC/NOS，使“―另见 甲状腺切除术”可唯一解析到“甲状腺切除术 NEC”等标准主导词根
        var noResidual = TrailingResidualTagRegex.Replace(withoutParen, string.Empty).Trim();
        if (!string.IsNullOrEmpty(noResidual) && !string.Equals(noResidual, withoutParen, StringComparison.Ordinal))
        {
            var noResidualKey = NormalizeLookupKey(noResidual, useEnglish);
            if (!string.IsNullOrEmpty(noResidualKey) &&
                !string.Equals(noResidualKey, fullKey, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(noResidualKey, noParenKey, StringComparison.OrdinalIgnoreCase))
                yield return noResidualKey;
        }
    }

    private static string ExtractTargetText(string rawText, bool isEnglish)
    {
        if (string.IsNullOrWhiteSpace(rawText)) return string.Empty;
        var match = isEnglish ? EnDirectiveSplitRegex.Match(rawText) : ZhDirectiveSplitRegex.Match(rawText);
        if (!match.Success) return string.Empty;

        var target = match.Groups["target"].Value.Trim();
        target = TrailingCodeRegex.Replace(target, string.Empty).Trim();
        target = target.TrimEnd(')', '）', '.', '。', ';', '；', ',', '，');
        return target.Trim();
    }

    private static string[] SplitTargetPathTokens(string rawTarget)
    {
        var stripped = ParenBlockRegex.Replace(rawTarget, " ");
        return stripped
            .Split([',', '，', '、', '→', '>'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToArray();
    }

    private static string StripDirectiveAndCodeTail(string text, bool isEnglish)
    {
        var result = LeadingHierarchyMarksRegex.Replace(text.Trim(), string.Empty);
        result = isEnglish
            ? EnDirectiveSplitRegex.Replace(result, string.Empty)
            : ZhDirectiveSplitRegex.Replace(result, string.Empty);
        result = TrailingCodeRegex.Replace(result, string.Empty);
        return result.Trim();
    }

    private static string StripEnglishTail(string rawEnglish)
    {
        if (string.IsNullOrWhiteSpace(rawEnglish)) return string.Empty;
        var cleaned = LeadingHierarchyMarksRegex.Replace(rawEnglish.Trim(), string.Empty);
        return TrailingCodeRegex.Replace(cleaned, string.Empty).Trim();
    }

    internal static string NormalizeLookupKey(string text, bool isEnglish)
    {
        if (string.IsNullOrWhiteSpace(text)) return string.Empty;
        var normalized = text.Trim()
            .Replace('（', '(')
            .Replace('）', ')')
            .Replace('，', ',')
            .Replace('―', '-')
            .Replace('–', '-')
            .Replace('—', '-')
            .Replace('－', '-');
        normalized = Regex.Replace(normalized, @"\s+", isEnglish ? " " : string.Empty);
        return isEnglish ? normalized.ToLowerInvariant() : normalized;
    }

    private static int ColumnPriority(string column) => column switch
    {
        "B" => 0,
        "D" => 1,
        "C" => 2,
        _ => 3
    };
}
