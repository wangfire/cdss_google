using ICD.Engine.Application.Models;
using ICD.Engine.Application.Options;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Matching;

public sealed partial class IndexTreeMatcher
{
    // 区域须来自索引或第一卷，不从实体中间截词。部位前置时保留完整组织与限定。
    private static List<IndexNodeRuntime[]> MatchAnatomicalLevel(
        IReadOnlyList<LeadTermCandidate> leads, DiagnosisParseResult parse, IcdKnowledgeSnapshot snapshot,
        MatchingLimitsOptions limits, ref int visited)
    {
        var text = parse.OriginalText.Trim();
        if (parse.Ambiguities.Count != 0 || parse.Entities.Any(e => e.Status != ClinicalAssertionStatus.PresentPositive))
            return [];
        var split = text.IndexOf("水平", StringComparison.Ordinal);
        if (split == 0) return [];
        // 血管名中的内外、前后只有在节点本身提供方向证据时才可消费。
        var directional = split < 0 && new[] { "内", "外", "前", "后" }
            .Any(d => text.Contains(d + "静脉") || text.Contains(d + "动脉"));
        var region = directional || split < 0 && text.Contains("神经根") ? "" :
            split > 0 ? text[(text.StartsWith('在') ? 1 : 0)..split] :
            snapshot.ExplicitLevelRegions.Where(s => text.StartsWith(s, StringComparison.Ordinal))
                .MaxBy(s => s.Length) ?? "";
        // 避免单字区域词（如“足”）将完整血管/神经专名（如“足底动脉”）撕裂为残片；
        // 若完整前置体在对应组织分支下存在精确专名节点，则优先走专名路径（region = ""）。
        if (split < 0 && region.Length == 1)
        {
            var hasNamedExact = leads.Any(lead =>
            {
                if (lead.AnchorSourceId is not int rid || !snapshot.NodesBySourceId.TryGetValue(rid, out var rNode) ||
                    rNode.Level != 0 || !Safe(rNode) || !text.EndsWith(rNode.CleanNameZh, StringComparison.Ordinal))
                    return false;
                var fullBody = text[..^rNode.CleanNameZh.Length];
                if (fullBody.EndsWith('的')) fullBody = fullBody[..^1];
                var tKind = fullBody.EndsWith("动脉") || fullBody.EndsWith("静脉") || fullBody.EndsWith("血管") ? "血管" :
                    fullBody.EndsWith("神经") ? "神经" : "";
                if (tKind.Length == 0 || fullBody.Length <= tKind.Length) return false;
                return snapshot.GetChildren(rid).Any(tNode => tNode.CleanNameZh == tKind && Safe(tNode) &&
                    snapshot.GetChildren(tNode.SourceId).Any(c => Safe(c) &&
                        c.CleanNameZh.Equals(fullBody, StringComparison.Ordinal)));
            });
            if (hasNamedExact)
                region = "";
        }
        var offset = split > 0 ? split + 2 : region.Length;
        // 长短两个区域词都由快照证实时才合并“部”后缀，保留原文已消费的长度。
        if (region.EndsWith('部') && snapshot.ExplicitLevelRegions.Contains(region[..^1])) region = region[..^1];
        else if (split < 0 && region.Length != 0 && text.AsSpan(offset).StartsWith("部")) offset++;
        var sites = region.Split(['和', '、']);
        if (region.Length > 0 && (sites.Any(string.IsNullOrEmpty) || sites.Distinct().Count() != sites.Length)) return [];

        var matches = new List<(IndexNodeRuntime[] Chain, string Site)>();
        var verifiedNecParents = new HashSet<int>();
        foreach (var lead in leads)
        {
            if (lead.AnchorSourceId is not int id || !snapshot.NodesBySourceId.TryGetValue(id, out var root) ||
                root.Level != 0 || !Safe(root) || !text.EndsWith(root.CleanNameZh, StringComparison.Ordinal) ||
                offset >= text.Length - root.CleanNameZh.Length) continue;
            var subject = text[offset..^root.CleanNameZh.Length];
            if (subject.StartsWith('的')) subject = subject[1..];
            if (subject.EndsWith('的')) subject = subject[..^1];
            // “肌群的其他组织”不能按普通肌肉处理，须独立核实第一卷限定范围。
            var scope = subject.Split("的其他", StringSplitOptions.None);
            var nested = scope.Length == 2 && scope[0].EndsWith("肌群") &&
                snapshot.OtherScopes.Contains((region, scope[0], scope[1]));
            if (nested) subject = scope[0] + "和肌腱";
            var qualifier = subject.StartsWith("其他") ? "其他" : subject.StartsWith("多处") ? "多处" :
                subject.StartsWith("多发") ? "多发" : subject.StartsWith('多') ? "多" : "";
            subject = subject[qualifier.Length..];
            var confirmedOther = qualifier == "其他" && snapshot.OtherScopes.Contains((region, "", subject));
            if (region.Length > 0 && !snapshot.ExplicitLevelRegions.Contains(region) && !confirmedOther) continue;
            var tissue = subject.EndsWith("丛神经") || subject.EndsWith("神经丛") ? "丛" :
                subject.EndsWith("神经") || subject.EndsWith("神经根") ? "神经" :
                subject.EndsWith("血管") || subject.EndsWith("动脉") || subject.EndsWith("静脉") ? "血管" :
                subject.EndsWith("肌肉") || subject.EndsWith("肌腱") || subject.EndsWith('肌') ? "肌" : "";
            if (tissue.Length == 0) continue;
            var detail = subject;
            if (tissue == "肌")
            {
                if (detail.EndsWith("和肌腱")) detail = detail[..^3];
                else if (detail.EndsWith("肌腱") || detail.EndsWith("肌肉"))
                {
                    detail = detail[..^2];
                    if (detail.Length > 0 && !detail.EndsWith('肌') && !detail.EndsWith("肌群")) detail += "肌";
                }
                if (detail == "肌肉") detail = "";
                if (detail.EndsWith("部肌群")) detail = detail[..^3] + "肌";
                if (detail.Length != 0 && !detail.EndsWith('肌')) continue;
            }
            else if (tissue == "丛") detail = subject[..^3];
            else if (subject.EndsWith(tissue, StringComparison.Ordinal)) detail = subject[..^tissue.Length];
            if (region.Length == 0 && (detail.Length == 0 || qualifier.Length != 0)) continue;

            var stack = new Stack<IndexNodeRuntime[]>();
            foreach (var node in snapshot.GetChildren(id))
                if (node.CleanNameZh == tissue && Safe(node) &&
                    (!subject.EndsWith("肌腱") || node.OriginalNameZh.Contains("(腱)"))) stack.Push([root, node]);
            while (stack.TryPop(out var chain))
            {
                if (visited >= limits.MaxTotalVisitedNodes) return [];
                visited++;
                var end = chain[^1];
                if (chain.Length > 2 && end.Codes is [{ CodeForm: IcdCodeForm.Single, IsIncomplete: false }])
                {
                    if (region.Length == 0)
                    {
                        if (MatchesNamedTissue(chain, detail, subject, snapshot)) matches.Add((chain, ""));
                    }
                    else if (TryLevelChain(chain, region, sites, detail, qualifier, subject, snapshot, out var site))
                    {
                        if (confirmedOther && split > 0) verifiedNecParents.Add(chain[1].SourceId);
                        matches.Add((chain, site));
                    }
                }
                if (chain.Length >= limits.MaxTreeDepth ||
                    region.Length == 0 && chain.Length >= (subject.EndsWith("神经根") ? 5 : 4)) continue;
                foreach (var child in snapshot.GetChildren(end.SourceId))
                    if (child.Level == chain.Length && Safe(child)) stack.Push([.. chain, child]);
            }
        }

        // 优先保留每一条真实同码父链。只有唯一的局部 NEC 支时，另核对第一卷和各部位默认码。
        if (matches is [(var only, _)] && sites.Length == 2 && only.Length == 4 && only[^1].HasNec &&
            verifiedNecParents.Contains(only[1].SourceId) &&
            sites.All(s => snapshot.GetChildren(only[1].SourceId).Any(n => Safe(n) &&
                (n.CleanNameZh == s || n.CleanNameZh == s + "水平") &&
                n.RawCode != null && n.RawCode == only[2].RawCode)))
            matches[0] = (only, region);

        // 组合区域须有整词依据，或各部位独立同码。竞争编码未消歧时不提升任何路径。
        var groups = matches.GroupBy(m => (m.Chain[1].SourceId, m.Chain[^1].RawCode))
            .Where(g => g.Any(m => m.Site == region) || sites.All(s => g.Any(m => m.Site == s))).ToList();
        if (groups.Count != 1 || (snapshot.ExactExpressionNodes.TryGetValue(parse.NormalizedText, out var exact) &&
            snapshot.NodesBySourceId[exact].RawCode != groups[0].Key.RawCode)) return [];
        var full = groups[0].FirstOrDefault(m => m.Site == region);
        var result = full.Chain != null ? new[] { full.Chain } :
            sites.Select(s => groups[0].First(m => m.Site == s).Chain).ToArray();
        return result.Length <= limits.MaxPathsPerLeadTerm ? [.. result] : [];

        static bool Safe(IndexNodeRuntime n) => n.DataQualityStatus == "Normal" && !n.HasNos &&
            n.RedirectType == RedirectType.None && n.NodeType != IndexNodeType.RelationConnector;
    }

    // 中英双键与组织分支必须同时命中。只在当前节点消费新术语，不改写原文或索引显示。
    private static string TissueHead(IndexNodeRuntime node, string tissue, IcdKnowledgeSnapshot snapshot)
    {
        var zh = node.CleanNameZh.TrimEnd(')').Trim();
        var en = (node.OriginalNameEn ?? "").TrimStart('－', '-', ' ').Split('(')[0].Trim();
        if (node.RawCode is { Length: > 0 } code && en.EndsWith(code, StringComparison.Ordinal))
            en = en[..^code.Length].Trim();
        return snapshot.TissueTerms.TryGetValue((tissue, zh, en), out var term) ? term : zh;
    }

    // 无明示水平时只核对完整专名，禁止从未提供的部位或组织类型推断更细分支。
    private static bool MatchesNamedTissue(IndexNodeRuntime[] chain, string detail, string subject,
        IcdKnowledgeSnapshot snapshot)
    {
        var tissue = chain[1].CleanNameZh;
        var head = TissueHead(chain[2], tissue, snapshot);
        if (head.Length == 0 || chain[2].HasNec || head.Contains('，') || head.Contains("水平")) return false;
        // 必须完整还原脊神经根的节段，禁止略过额外的解剖限定。
        if (subject.EndsWith("神经根"))
        {
            var segment = subject[..^3];
            return tissue == "神经" && chain.Length == 5 && head == "脊" && chain[3].CleanNameZh == "根" &&
                (segment == chain[4].CleanNameZh ||
                segment == chain[4].CleanNameZh + "椎" || segment == chain[4].CleanNameZh + "脊");
        }
        // 方向必须由括注或实际子节点给出，不允许只命中基础动静脉名称。
        if (tissue == "血管" && head.Length > 2 && detail.Length == head.Length + 1 &&
            (head.EndsWith("动脉") || head.EndsWith("静脉")) && detail.Remove(detail.Length - 3, 1) == head &&
            detail[^3] is '前' or '后' or '内' or '外')
            return chain.Length == 3 ? chain[2].OriginalNameZh.Contains("(" + detail[^3] + ")")
                : chain[^1].CleanNameZh == detail[^3].ToString();
        if (chain.Length == 3)
        {
            // 原文明写完整组织名，位置即为真实直属子节点时不补造水平。
            if (tissue == "肌" && (subject == head + "肌肉" || subject == head + "肌腱")) return true;
            if (detail == head) return true;
            // 血管类型只有在索引明确括注时才能参与组合。
            return tissue == "血管" && detail.Length == head.Length + 2 &&
                detail.StartsWith(head, StringComparison.Ordinal) && detail[^2..] is "动脉" or "静脉" &&
                chain[2].OriginalNameZh.Contains("(" + detail[^2..] + ")");
        }
        var tail = chain[^1].CleanNameZh;
        return tissue == "血管" && tail is "动脉" or "静脉" && detail == head + tail ||
               tissue == "神经" && head == "丛" && detail == tail + head;
    }

    // 每个节点只能解释为对象、水平或明确限定。节点中的默认水平仅在下级明写新水平时可替换。
    private static bool TryLevelChain(IndexNodeRuntime[] chain, string region, string[] sites,
        string detail, string qualifier, string subject, IcdKnowledgeSnapshot snapshot, out string site)
    {
        site = "";
        var remaining = detail;
        // 只有第一卷明确写出的组织分解才可用单一部位定位组合水平。
        var component = qualifier + (subject.EndsWith("和肌腱") ? subject[..^3] : subject);
        bool Covers(string value) => value == region ||
            sites.Length == 2 && value == sites[1] + "和" + sites[0] ||
            sites.Length == 1 && value.Contains('和') &&
            (snapshot.LevelComponents.Contains((value, region, component)) ||
             snapshot.LevelComponents.Contains((string.Join("和", value.Split('和').Reverse()), region, component)));
        for (var i = 2; i < chain.Length; i++)
        {
            var node = chain[i];
            var raw = FormatOriginalDisplayName(node);
            var name = TissueHead(node, chain[1].CleanNameZh, snapshot);
            // 别名不自动遗传到子分支。父节点有默认水平时，须逐部位另证新水平仍适用原组织。
            if (i < chain.Length - 1 && name != node.CleanNameZh.TrimEnd(')') && raw.Contains("水平") &&
                !sites.All(s => snapshot.LevelComponents.Any(v => v.Part == s && v.Tissue == component)))
                return false;
            // 索引倒装的部位如“部位 → 方位”，只接受与原文逐字相等的组合。
            if (i + 1 < chain.Length && chain[i + 1].CleanNameZh is "上" or "下" or "大" or "小" &&
                sites.Contains(chain[i + 1].CleanNameZh + node.CleanNameZh))
            {
                if (site.Length != 0) return false;
                site = chain[++i].CleanNameZh + node.CleanNameZh;
                continue;
            }
            if (name.Contains('，') && remaining == name.Replace("，", "") &&
                name.Split('，') is [_, "长" or "短"]) name = remaining;
            foreach (var token in name.Split('，'))
            {
                if (token == "特指的" && node.HasNec && qualifier == "其他" ||
                    token == "多处" && qualifier is "多" or "多处" or "多发")
                {
                    qualifier = "";
                    continue;
                }
                var place = token.EndsWith("水平") ? token[..^2].TrimStart('在') : token;
                // “甲 → 和乙，多处”要同时覆盖两个部位。组织数量不能推导为多个区域。
                if (sites.Length == 2 && site.Length != 0 &&
                    (site == sites[0] && place == "和" + sites[1] || site == sites[1] && place == "和" + sites[0]))
                {
                    site = region;
                    continue;
                }
                if (place.EndsWith('部') && sites.Contains(place[..^1])) place = place[..^1];
                if (sites.Contains(place) || Covers(place))
                {
                    // 同形部位可能另带对象限定，如部位名后括注血管类型，不能只凭部位进入。
                    if (site.Length != 0 || raw.Contains("(动脉)") || raw.Contains("(静脉)")) return false;
                    site = place.Contains('和') ? region : place;
                    continue;
                }
                if (token.EndsWith("水平") && name.Contains('，') && i == chain.Length - 2 &&
                    chain[^1].CleanNameZh.EndsWith("水平") && Covers(chain[^1].CleanNameZh[..^2])) continue;
                // “其他 + 对象”须由索引明载排除项，不能把所有“其他”都当作 NEC。
                if (raw.Contains(token + "(") && raw.Contains("以外)") && remaining == token)
                {
                    if (qualifier != "其他") return false;
                    qualifier = "";
                }
                // 组织名也可拆在父、子两级，如专名在前、血管类型在后。
                if (i + 1 == chain.Length - 1 && remaining == token + chain[^1].CleanNameZh)
                {
                    remaining = chain[^1].CleanNameZh;
                    continue;
                }
                // 长度限定在上一层，末级按“功能、对象、水平”倒装。
                if (token is "长" or "短" && i + 1 == chain.Length - 1 &&
                    chain[^1].CleanNameZh.Split('，') is [var function, var part, _] &&
                    remaining == part + token + function)
                {
                    remaining = part + function;
                    continue;
                }
                if (token.Length == 0 || !remaining.EndsWith(token, StringComparison.Ordinal)) return false;
                remaining = remaining[..^token.Length];
            }
            // 嵌套括号清洗后可能残留右括号。仅用原索引显式水平验证末级默认部位。
            if (i == chain.Length - 1 && site.Length == 0 &&
                (sites.All(s => raw.Contains("(" + s + "水平)") || raw.Contains("(" + s + "(水平))")) ||
                 raw.Split('(').Skip(1).Any(v => v.EndsWith("水平)") && Covers(v[..^3]))))
                site = region;
        }
        return site.Length != 0 && remaining.Length == 0 && qualifier.Length == 0;
    }
}
