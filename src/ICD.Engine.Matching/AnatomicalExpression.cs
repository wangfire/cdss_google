using ICD.Engine.Application.Models;
using ICD.Engine.Application.Services;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Matching;

/// <summary>仅在常规检索没有路径时，根据部位和限定词恢复真实索引节点。</summary>
internal static class AnatomicalExpression
{
    public static bool TryResolve(string text, IcdKnowledgeSnapshot snapshot, out int id)
    {
        id = 0;
        if (text.Length is < 2 or > 32 || text.StartsWith('未') || text.StartsWith('无') ||
            text.Contains("否认", StringComparison.Ordinal) || text.Contains("不伴", StringComparison.Ordinal))
            return false;

        if (TryContextPath(text, snapshot, out id) || TryAgeList(text, snapshot, out id) ||
            TrySiblingTerms(text, snapshot, out id)) return true;
        var comma = text.LastIndexOf(',');
        if (comma > 0 && text[(comma + 1)..] is "其他的" or "其他特指的" or "不可归类在他处者")
            return TrySpecified(text[..comma], snapshot, out id);

        return TryAliasSite(text, snapshot, out id) || TrySiteAndNature(text, snapshot, out id) ||
            TryQualifiedTerm(text, snapshot, out id) || TryAliasSubtype(text, snapshot, out id);
    }

    // 两个并列的完整表现可以共同指向省略的主词。不能凭单项或不同父链合并。
    private static bool TrySiblingTerms(string text, IcdKnowledgeSnapshot snapshot, out int id)
    {
        id = 0;
        if (!text.Contains('和') || text.Split('和') is not [var first, var second] ||
            first.Length < 2 || second.Length < 2 || first == second ||
            !snapshot.BigramToCodedNodeIds.TryGetValue(first[..2], out var ids)) return false;
        foreach (var source in ids)
        {
            var node = snapshot.NodesBySourceId[source];
            if (node.Level != 1 || node.CleanNameZh != first ||
                !TryChild(snapshot, node.ParentSourceId, second, out var sibling)) continue;
            var other = snapshot.NodesBySourceId[sibling];
            if (id != 0 || node.RawCode != other.RawCode || other.DataQualityStatus != "Normal" ||
                other.Codes.Any(c => c.IsIncomplete) || snapshot.GetSemanticTags(sibling).Any(t => t.TagCategory == "TestConstraint"))
                return false;
            id = source;
        }
        return id != 0;
    }

    // 并列年龄修饰同一主词时，逐项核对直接分支。不得只取首项或忽略未知年龄。
    private static bool TryAgeList(string text, IcdKnowledgeSnapshot snapshot, out int id)
    {
        id = 0;
        if (!text.Contains('、')) return false;
        var parts = text.Split(['、', '和']);
        if (parts.Length < 2 || parts.Any(string.IsNullOrEmpty)) return false;
        string? Age(string s) => s switch
        {
            "婴儿" => "婴儿", "幼年" => "幼年性", "老年前期" => "早老性",
            "老年" => "老年性", "新生儿" => "新生儿", _ => null
        };
        for (var cut = 2; cut <= parts[^1].Length - 2; cut++)
        {
            var head = parts[^1][cut..];
            if (Age(parts[^1][..cut]) is null || !snapshot.RootNodesByTerm.TryGetValue(head, out var roots) ||
                roots.Length != 1 || roots[0].CleanNameZh != head) continue;
            parts[^1] = parts[^1][..cut];
            foreach (var part in parts)
            {
                if (Age(part) is not { } age || !TryChild(snapshot, roots[0].SourceId, age, out var child)) return false;
                var node = snapshot.NodesBySourceId[child];
                if (node.DataQualityStatus != "Normal" || node.Codes.Any(c => c.IsIncomplete) ||
                    (id != 0 && snapshot.NodesBySourceId[id].RawCode != node.RawCode)) return false;
                id = child;
            }
            return id != 0;
        }
        return false;
    }

    // “又称”根可带分型。只能返回明确的直接子节点，不得以默认根码代替未知分型。
    private static bool TryAliasSubtype(string text, IcdKnowledgeSnapshot snapshot, out int id)
    {
        id = 0;
        for (var split = 2; split <= text.Length - 2; split++)
        {
            var alias = text[split..];
            if (!snapshot.ExactExpressionNodes.TryGetValue(alias, out var anchor)) continue;
            var root = snapshot.NodesBySourceId[anchor];
            // 兼容旧异体字已在快照清洗时归并（如 CleanNameZh 已为「癫痫」而 OriginalNameZh 仍为「癫癎」），仅跳过原字与 alias 完全一致的普通根。
            var origDiffersFromAlias = !root.OriginalNameZh.TrimStart('－', '-').StartsWith(alias, StringComparison.Ordinal);
            if (root.Level != 0 || (root.CleanNameZh == alias && !origDiffersFromAlias) || root.BracketSynonyms.Contains(alias) ||
                !snapshot.RootNodesByTerm.ContainsKey(root.CleanNameZh)) continue;
            var prefix = text[..split];
            // 先核实直接分型。家族性和方位细化留在原文中复核，不据此猜测病因。
            var detail = prefix;
            if (prefix.StartsWith("家族性", StringComparison.Ordinal)) detail = prefix[3..];
            else if (prefix.EndsWith("内侧", StringComparison.Ordinal) ||
                     prefix.EndsWith("外侧", StringComparison.Ordinal)) detail = prefix[..^2];
            if (detail.Length < 2) continue;
            if (TryChild(snapshot, anchor, detail, out var child))
            {
                if (id != 0 && id != child) return false;
                id = child;
                continue;
            }

            // 年龄须在候选节点自身的括注中。借用另一条中英对照中的词义，绝不借用其编码。
            var age = prefix.StartsWith("儿童", StringComparison.Ordinal) ? "儿童期" :
                prefix.StartsWith("青少年", StringComparison.Ordinal) ? "幼年" : null;
            if (age is null) continue;
            var term = prefix[(age == "儿童期" ? 2 : 3)..];
            if (term.Length < 2 || !snapshot.BigramToCodedNodeIds.TryGetValue(term[..2], out var sources)) continue;
            foreach (var sourceId in sources)
            {
                var source = snapshot.NodesBySourceId[sourceId];
                if (source.DataQualityStatus != "Normal" || source.CleanNameZh != term + "，" + root.CleanNameZh + "性" ||
                    source.OriginalNameEn?.TrimStart(' ', '－', '-').Split(", ", 2) is not [var token, var qualifier] ||
                    token.Length < 3 || !token.All(char.IsAsciiLetter) ||
                    root.OriginalNameEn?.Split(", ").Contains(qualifier.Split(' ')[0]) != true) continue;
                foreach (var candidate in snapshot.GetChildren(anchor))
                {
                    if (!candidate.NonEssentialModifiers.Contains(age) ||
                        candidate.OriginalNameEn?.Split('(')[0].Trim().Split('/').Contains(token) != true) continue;
                    if (id != 0 && id != candidate.SourceId) return false;
                    id = candidate.SourceId;
                }
            }
        }
        return id != 0;
    }

    // 仅在全词无路径时检查“部位 + 术语”。强制转引只走一跳，另见不表示同义。
    private static bool TryQualifiedTerm(string text, IcdKnowledgeSnapshot snapshot, out int id)
    {
        id = 0;
        for (var split = 2; split <= text.Length - 2; split++)
        {
            var term = text[split..];
            var site = text[..split];
            if (snapshot.RootNodesByTerm.TryGetValue(term, out var redirects))
            {
                foreach (var source in redirects)
                {
                    if (source.CleanNameZh != term || source.DataQualityStatus != "Normal" ||
                        source.RedirectType is not (RedirectType.See or RedirectType.CurrentTranslation) ||
                        source.RedirectTargetText is not { Length: > 0 } target ||
                        !snapshot.RootNodesByTerm.TryGetValue(target, out var roots)) continue;
                    foreach (var root in roots)
                    {
                        if (!root.CleanNameZh.Split('，').Contains(target) ||
                            !TryChild(snapshot, root.SourceId, site, out var child)) continue;
                        if (id != 0 && id != child) return false;
                        id = child;
                    }
                }
            }
            // 仅允许有“病”括注的独立单字病名接受肿形态词尾，不全局删除“肿”。
            else if (term.Length == 2 && term.EndsWith('肿') &&
                     snapshot.RootNodesByTerm.TryGetValue(term[..1], out var stems) && stems.Length == 1 &&
                     stems[0].CleanNameZh == term[..1] && stems[0].NonEssentialModifiers.Contains("病") &&
                     !stems[0].Codes.IsDefaultOrEmpty && TryChild(snapshot, stems[0].SourceId, site, out var hit))
            {
                if (id != 0 && id != hit) return false;
                id = hit;
            }
        }
        return id != 0;
    }

    // 关系词决定父链。中间节点可以没有编码，末端必须有明确的 NEC 证据。
    private static bool TryContextPath(string text, IcdKnowledgeSnapshot snapshot, out int id)
    {
        id = 0;
        if (text.EndsWith("产伤,其他的", StringComparison.Ordinal))
        {
            var site = text[..^"产伤,其他的".Length].TrimEnd('的');
            if (site.Length < 2 || !snapshot.RootNodesByTerm.TryGetValue("损伤", out var injuries)) return false;
            foreach (var injury in injuries)
            foreach (var organ in snapshot.GetChildren(injury.SourceId).Where(c => c.CleanNameZh == site))
            foreach (var age in snapshot.GetChildren(organ.SourceId).Where(c => c.CleanNameZh == "胎儿或新生儿"))
            {
                if (!TryChild(snapshot, age.SourceId, "特指的", out var child) ||
                    !snapshot.NodesBySourceId[child].HasNec) continue;
                if (id != 0) return false;
                id = child;
            }
            return id != 0;
        }

        if (!text.StartsWith("累及", StringComparison.Ordinal) ||
            !text.EndsWith("的症状和体征", StringComparison.Ordinal)) return false;
        var body = text[2..^"的症状和体征".Length];
        var marker = body.IndexOf("其他", StringComparison.Ordinal);
        if (marker < 2 || body[marker..] is not ("其他特指" or "其他和未特指") ||
            !snapshot.RootNodesByTerm.TryGetValue("特指症状", out var roots) || roots.Length != 1) return false;
        var edges = snapshot.GetChildren(roots[0].SourceId).Where(c => c.CleanNameZh == "涉及").ToArray();
        if (edges.Length != 1) return false;
        var sites = body[..marker].TrimEnd('的').Split('和');
        // 并列系统可以共用末尾的“系统”。任一分支缺失或异码，都不取部分结果。
        foreach (var part in sites)
        {
            if (part.Length < 2) return false;
            if (!TryChild(snapshot, edges[0].SourceId, part, out var child) &&
                !(sites[^1].EndsWith("系统", StringComparison.Ordinal) &&
                  TryChild(snapshot, edges[0].SourceId, part + "系统", out child))) return false;
            var node = snapshot.NodesBySourceId[child];
            if (!node.HasNec || node.Codes.Any(c => c.IsIncomplete) ||
                (id != 0 && node.RawCode != snapshot.NodesBySourceId[id].RawCode)) return false;
            id = child;
        }
        return id != 0;
    }

    // 明确的“其他”限定必须落到真实 NEC 节点，不能直接返回未特指的默认码。
    private static bool TrySpecified(string phrase, IcdKnowledgeSnapshot snapshot, out int id)
    {
        id = 0;
        var key = IndexExpression.Normalize(phrase);
        var anchors = new HashSet<int>();
        if (snapshot.NormalizedExpressionNodes.TryGetValue(key, out var normalized)) anchors.Add(normalized);
        if (snapshot.ExactExpressionNodes.TryGetValue(key, out var exact)) anchors.Add(exact);
        if (TryAliasSite(key, snapshot, out var anchor)) anchors.Add(anchor);
        if (snapshot.RootNodesByTerm.TryGetValue(key, out var roots))
            foreach (var root in roots)
                if (IndexExpression.Normalize(root.CleanNameZh) == key) anchors.Add(root.SourceId);

        foreach (var parent in anchors)
        {
            var node = snapshot.NodesBySourceId[parent];
            var matches = snapshot.GetChildren(parent)
                .Where(c => c.HasNec && c.CleanNameZh is "特指的" or "特指类型" && !c.Codes.IsDefaultOrEmpty)
                .ToList();
            if (matches.Count == 0 && node.HasNec && !node.Codes.IsDefaultOrEmpty) matches.Add(node);
            foreach (var match in matches)
            {
                if (id != 0 && id != match.SourceId) return false;
                id = match.SourceId;
            }
        }
        return id != 0;
    }

    private static bool TryAliasSite(string text, IcdKnowledgeSnapshot snapshot, out int id)
    {
        id = 0;
        // 括号别名也可能是中间节点。只接受完整部位名，不能因为找到了别名就丢掉前缀。
        for (var split = 1; split <= text.Length - 2; split++)
        {
            var alias = text[split..];
            if (!snapshot.ExactExpressionNodes.TryGetValue(alias, out var anchor) ||
                !snapshot.NodesBySourceId[anchor].BracketSynonyms.Contains(alias)) continue;
            var site = text[..split].TrimEnd('的');
            if (site.Length == 0) continue;
            var sites = site.Split(['和', '及', '、']);
            int? selected = null;
            foreach (var part in sites)
            {
                if (part.Length == 0 || !(TryChild(snapshot, anchor, part, out var child) ||
                    (SiteAliases.TryGetValue(part, out var equivalent) && TryChild(snapshot, anchor, equivalent, out child))) ||
                    (selected.HasValue && snapshot.NodesBySourceId[selected.Value].RawCode != snapshot.NodesBySourceId[child].RawCode))
                    return false;
                selected ??= child;
            }
            id = selected.GetValueOrDefault();
            return id != 0;
        }
        return false;
    }

    // 局部检索使用的解剖别称，不改变其他匹配策略的词典或原始实体。
    private static readonly Dictionary<string, string> SiteAliases = new()
    {
        ["眼眶"] = "眶", ["指甲"] = "甲", ["趾甲"] = "甲", ["爪甲"] = "甲", ["耳郭"] = "耳廓",
        ["颅骨"] = "颅", ["颊部"] = "口腔", ["臂丛神经"] = "臂丛"
    };

    private static bool TrySiteAndNature(string text, IcdKnowledgeSnapshot snapshot, out int id)
    {
        id = 0;
        var congenital = text.StartsWith("先天性", StringComparison.Ordinal);
        var phrase = IndexExpression.SearchForm(congenital ? text[3..] : text);
        var candidates = new HashSet<int>();
        void Lookup(string expression)
        {
            if (snapshot.NormalizedExpressionNodes.TryGetValue(expression, out var hit))
                candidates.Add(hit);
        }

        // 单侧、双侧必须在真实子树中独立出现。保留原文中的部位型别供复核。
        if (phrase.StartsWith("单侧", StringComparison.Ordinal) || phrase.StartsWith("双侧", StringComparison.Ordinal))
        {
            var typeEnd = phrase.IndexOf('型', 2);
            if (typeEnd > 2 && typeEnd + 2 < phrase.Length && IsRegion(phrase[2..typeEnd]))
            {
                var head = phrase[(typeEnd + 1)..];
                Lookup(head + phrase[..2]);
                Lookup(head + "症" + phrase[..2]);
            }
        }

        // “部位 + 性质”与“性质 + 部位”只允许一次部位替换，不以单独部位推断疾病。
        for (var i = 1; i < phrase.Length; i++)
        {
            var left = phrase[..i];
            var right = phrase[i..];
            if (SiteAliases.TryGetValue(left, out var site)) Lookup(site + right);
            if (SiteAliases.TryGetValue(right, out site)) Lookup(left + site);
            if (right.Length >= 2 && AnatomicalSiteHierarchy.TryGetParentSites(left, out var parents))
            {
                foreach (var parent in parents)
                {
                    if (parent.Length < 2 || !snapshot.RootNodesByTerm.TryGetValue(parent + right, out var roots)) continue;
                    foreach (var root in roots)
                        if (!root.Codes.IsDefaultOrEmpty && root.CleanNameZh.Split('，').Contains(parent + right))
                            candidates.Add(root.SourceId);
                }
            }
            // 恢复索引中的性质后缀及部位助词，均要求完整父子边。
            if (right.Length == 1) Lookup(left + right + "状");
            if (snapshot.RootNodesByTerm.TryGetValue(right, out var anchors))
                foreach (var root in anchors)
                    if (TryChild(snapshot, root.SourceId, left + "的", out var child)) candidates.Add(child);
        }
        if (congenital)
        {
            Lookup(phrase);
            candidates.RemoveWhere(k => snapshot.NodesBySourceId[k].Codes.Any(c => !c.PrimaryCode.StartsWith('Q')));
        }
        if (candidates.Count == 0 && !congenital)
            return TryLocalizedFinding(text, snapshot, out id);
        if (candidates.Count != 1) return false;
        id = candidates.Single();
        return true;
    }

    // 必须有明确区域。无部位的堆积、增多不能自动归为局部性。
    private static bool IsRegion(string value) =>
        value is "胸部" or "腹部" or "腰部" or "背部" or "臀部" or "颈部" or "面部" or "面颊" or
            "下颌" or "上肢" or "下肢" or "大腿" or "小腿" or "腹腔" or "胸腔" or "眼睑" or "眼睑眶隔" ||
        AnatomicalSiteHierarchy.IsKnownHierarchicalSite(value);

    // 受控形态语素仅用于回查“疾病 → 部位 → 特指的”分支，不把任意未知词当成特指。
    private static readonly HashSet<string> Morphology = new(StringComparer.Ordinal)
    {
        "红", "蓝", "灰", "黄", "黑", "褐", "白", "薄", "厚", "软", "硬",
        "凹点", "纵嵴", "横嵴", "条纹", "斑点", "变色", "增厚", "变薄"
    };

    private static bool TryLocalizedFinding(string text, IcdKnowledgeSnapshot snapshot, out int id)
    {
        id = 0;
        var hits = new HashSet<int>();
        for (var i = 1; i < text.Length; i++)
        {
            var left = text[..i];
            var right = text[i..];
            if (IsRegion(left))
            {
                var head = right switch
                {
                    _ when right.StartsWith("局限性", StringComparison.Ordinal) => right[3..],
                    _ when right.EndsWith("堆积", StringComparison.Ordinal) => right[..^2],
                    _ when right.EndsWith("增多症", StringComparison.Ordinal) => right[..^3],
                    _ => ""
                };
                if (head.Length >= 2)
                {
                    foreach (var term in new[] { head, head + "症" })
                        if (snapshot.NormalizedExpressionNodes.TryGetValue(term + "局部性", out var local) &&
                            snapshot.NodesBySourceId[local].CleanNameZh == "局部性") hits.Add(local);
                }
            }

            var site = Morphology.Contains(left) ? right : Morphology.Contains(right) ? left : null;
            if (site is null || !snapshot.RootNodesByTerm.TryGetValue("疾病", out var roots)) continue;
            foreach (var root in roots)
            {
                if (TryChild(snapshot, root.SourceId, site, out var organ) &&
                    TryChild(snapshot, organ, "特指的", out var detail) && snapshot.NodesBySourceId[detail].HasNec)
                    hits.Add(detail);
            }
        }
        if (hits.Count != 1) return false;
        id = hits.Single();
        return true;
    }

    private static bool TryChild(IcdKnowledgeSnapshot snapshot, int parent, string term, out int id)
    {
        id = 0;
        foreach (var node in snapshot.GetChildren(parent))
        {
            if (node.CleanNameZh != term || node.Codes.IsDefaultOrEmpty || node.NodeType == IndexNodeType.RedirectOnly)
                continue;
            if (id != 0) return false;
            id = node.SourceId;
        }
        return id != 0;
    }
}
