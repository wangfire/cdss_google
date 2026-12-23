using ICD.Engine.Application.Models;
using ICD.Engine.Application.Options;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Matching;

public sealed partial class IndexTreeMatcher
{
    // 末级命中只能定位父链。按真实根分组，完整表达存在异码竞争时不给任一路径加权。
    private static List<IndexNodeRuntime[]> MatchReverseChains(
        IReadOnlyList<LeadTermCandidate> leads, DiagnosisParseResult parse, IcdKnowledgeSnapshot snapshot,
        MatchingLimitsOptions limits, ref int visited)
    {
        if (snapshot.CodedEndsByRoot.Count == 0 || parse.Ambiguities.Count != 0 ||
            parse.Entities.Any(e => e.Status != ClinicalAssertionStatus.PresentPositive)) return [];
        var text = parse.OriginalText.Trim();
        var matches = new List<IndexNodeRuntime[]>();
        foreach (var id in leads.Select(l => l.AnchorSourceId).OfType<int>().Distinct())
        {
            if (!snapshot.NodesBySourceId.TryGetValue(id, out var root) || root.Level != 0 ||
                root.CleanNameZh.Length == 0 || !text.EndsWith(root.CleanNameZh, StringComparison.Ordinal)) continue;
            var body = text[..^root.CleanNameZh.Length];
            if (body.EndsWith('的')) body = body[..^1];
            if (body.Length < 2 || body.Contains("的的")) continue;

            var alternatives = VesselAlternatives(body);
            var region = ReadRegion(body, snapshot, out var role, out var qualifier);
            var embedded = body.EndsWith("动脉") || body.EndsWith("静脉") || body.EndsWith("脉弓") ||
                body.EndsWith("器官") || body.EndsWith('丛');
            if (alternatives.Length == 0 && region.Length == 0 && !embedded) continue;
            // 非词表组合只能由一条完整的关系父链证明，不能将任意两个同码部位拼成新组合。
            var sites = alternatives.Length > 0 ? alternatives :
                snapshot.ExplicitLevelRegions.Contains(region) ? region.Split('和') : [region];
            var candidates = new List<(IndexNodeRuntime[] Chain, string Part)>();
            var keys = body + (qualifier == "其他" ? "特" : "");
            foreach (var initial in keys.Distinct())
            {
                if (!snapshot.CodedEndsByRoot.TryGetValue((id, initial), out var ids)) continue;
                foreach (var endId in ids)
                {
                    if (++visited > limits.MaxTotalVisitedNodes) return [];
                    var end = snapshot.NodesBySourceId[endId];
                    if (end.Level >= limits.MaxTreeDepth) continue;
                    var steps = BacktrackChainFromRoot(end, snapshot);
                    if (steps.Count != end.Level + 1 || steps[0].SourceId != id) continue;
                    var chain = steps.Select(s => snapshot.NodesBySourceId[s.SourceId]).ToArray();
                    if (chain.Where((n, i) => n.Level != i || n.DataQualityStatus != "Normal" ||
                        n.RedirectType != RedirectType.None || n.HasNos || n.NodeType == IndexNodeType.RelationConnector).Any())
                        continue;

                    if (alternatives.Length > 0)
                    {
                        if (chain.Length is 3 or 4 && chain[1].CleanNameZh == "血管")
                            foreach (var term in alternatives)
                                if (MatchesNamedTissue(chain, term, term, snapshot)) candidates.Add((chain, term));
                        continue;
                    }
                    if (embedded && MatchesEmbeddedObject(chain, body))
                    {
                        candidates.Add((chain, region));
                        continue;
                    }
                    if (region.Length == 0) continue;
                    var part = ReadChainRegion(chain, role, qualifier, snapshot);
                    if (part == region || sites.Contains(part)) candidates.Add((chain, part));
                }
            }

            // 组合区域需要整体路径或逐部位同码。“或”要求两项各自有唯一、相同的编码。
            if (candidates.Count == 0) continue;
            if (candidates.Select(c => c.Chain[^1].RawCode).Distinct().Count() != 1) return [];
            var whole = candidates.FirstOrDefault(c => c.Part == region).Chain;
            if (whole != null) matches.Add(whole);
            else if (sites.All(s => candidates.Any(c => c.Part == s)))
                matches.AddRange(sites.Select(s => candidates.First(c => c.Part == s).Chain));
        }
        if (matches.Count == 0 || matches.Count > limits.MaxPathsPerLeadTerm ||
            matches.Any(c => c[^1].RawCode != matches[0][^1].RawCode) ||
            snapshot.ExactExpressionNodes.TryGetValue(parse.NormalizedText, out var exact) &&
            snapshot.NodesBySourceId[exact].RawCode != matches[0][^1].RawCode) return [];
        return matches;
    }

    // 核验部位、组织和嵌在专名中的方向词。每一段都须完整消费，不能靠字符相似度补词。
    private static bool MatchesEmbeddedObject(IndexNodeRuntime[] chain, string body)
    {
        if (chain.Length < 3) return false;
        var first = chain[1];
        var head = first.CleanNameZh;
        var next = chain[2].CleanNameZh;
        if (chain.Length == 3 && (head == "丛" && body == next + head ||
            next == "器官" && body == head + next)) return true;

        // 一个明确器官群内的多处，或两个不同器官群通过实际“伴有”节点相连。
        if (head == "多处" && next.EndsWith("器官") && next.Length > 2)
        {
            if (chain.Length == 3) return body == "多个" + next || body == next[..^2] + "多处器官";
            if (chain.Length != 4) return false;
            var with = chain[3].CleanNameZh;
            return with.StartsWith("伴有") && with.EndsWith("器官") && next != with[2..] &&
                (body == next + with || body == next + "伴" + with[2..]);
        }
        if (head != "血管" || chain.Length > 4) return false;
        var tail = chain[^1].CleanNameZh;
        if (chain.Length == 4 && tail is "动脉" or "静脉" && body.Length == next.Length + 3 &&
            body.StartsWith(next, StringComparison.Ordinal) && body.EndsWith(tail, StringComparison.Ordinal))
            return body[^3] is '上' or '下' or '前' or '后' &&
                chain[2].OriginalNameZh.Contains("(" + body[^3] + ")");
        if (!next.EndsWith("脉弓") || body.Length != next.Length + 1) return false;
        var pos = body.AsSpan().CommonPrefixLength(next);
        if (pos == 0 || pos >= next.Length || body[pos] is not ('浅' or '深') || body.Remove(pos, 1) != next)
            return false;
        return chain.Length == 3 ? chain[2].OriginalNameZh.Contains("(" + body[pos] + ")") : tail == body[pos].ToString();
    }

    // 共享组织尾词只在并列对象都可回到同一血管分支时成立。
    private static string[] VesselAlternatives(string body)
    {
        if (body.Split('或') is not [var a, var b] || a.Length == 0 || b.Length <= 2 ||
            b[^2..] is not ("动脉" or "静脉")) return [];
        if (!a.EndsWith('脉')) a += b[^2..];
        return a != b && a.EndsWith(b[^2..], StringComparison.Ordinal) ? [a, b] : [];
    }

    private static string ReadRegion(string body, IcdKnowledgeSnapshot snapshot, out string role, out string qualifier)
    {
        // 仅剥离明确的语法连接词和完整限定，保留未知词使整段比对失败。
        role = body.EndsWith("肌肉和肌腱") ? "肌肉和肌腱" :
            body.Length >= 2 && body[^2..] is "浅表" or "血管" or "神经" or "肌腱" or "肌肉" ? body[^2..] : "";
        var region = body[..^role.Length];
        if (region.EndsWith('的')) region = region[..^1];
        qualifier = region.EndsWith("多个部位") ? "多个部位" : region.EndsWith("其他特指") ? "其他特指" :
            region.Length >= 2 && region[^2..] is "多处" or "多发" or "其他" ? region[^2..] : "";
        region = region[..^qualifier.Length];
        if (qualifier is "多发" or "多个部位") qualifier = "多处";
        if (qualifier is "其他特指") qualifier = "其他";
        if (region.EndsWith('的')) region = region[..^1];
        if (region.StartsWith("累及") && (qualifier == "多处" || region.Contains("伴有")))
            region = region[2..];
        if (region.Contains("伴有")) region = region.Replace("伴有", "和");
        if (region == "身体" && body.Contains("身体多个部位") && qualifier == "多处") return region;
        if (region.EndsWith('部') && snapshot.ExplicitLevelRegions.Contains(region[..^1])) region = region[..^1];
        // 两段部位各自保持边界，仅在直接的“伴有”链中核验，禁止把多处猜成单处。
        if (role == "浅表" && body.Contains("伴有") && region.Split('和') is [var first, var second] &&
            first.EndsWith('部') && second.EndsWith('部') && snapshot.ExplicitLevelRegions.Contains(second[..^1]))
            region = first[..^1] + "和" + second[..^1];
        if (region.Length == 0 || region.Contains('或') || region.Contains("水平")) return "";
        // 非词表部位只允许可逐字还原的方向倒装，不凭单个方向字召回。
        return snapshot.ExplicitLevelRegions.Contains(region) || role == "浅表" && region.Contains('和') ||
            region.Length > 1 && region[0] is '上' or '下' or '大' or '小' ? region : "";
    }

    private static string ReadChainRegion(IndexNodeRuntime[] chain, string role, string qualifier, IcdKnowledgeSnapshot snapshot)
    {
        var start = 1;
        var stop = chain.Length;
        if (role != "")
        {
            var tissue = chain[start++];
            if (role.StartsWith('肌'))
            {
                if (tissue.CleanNameZh != "肌" || role.Contains('腱') && !tissue.OriginalNameZh.Contains("(腱)")) return "";
            }
            else if (tissue.CleanNameZh != role) return "";
        }
        if (start >= stop) return "";
        // “多个部位”须明写身体范围，不能把同一区域多条组织解释成跨区域。
        if (qualifier == "多处" && stop - start == 1 && chain[start].CleanNameZh is "多个区域" or "多处")
            return "身体";
        if (chain[start].CleanNameZh == "多处" && role == "浅表" && qualifier != "其他" &&
            chain.Length > start + 2 && chain[^2].OriginalNameZh.Contains("(伴有)"))
        {
            var left = chain[^2].CleanNameZh;
            if (stop - start == 4 && left is "上" or "下") left += chain[start + 1].CleanNameZh;
            else if (stop - start != 3) return "";
            return left + "和" + chain[^1].CleanNameZh;
        }
        if (qualifier == "其他")
        {
            if (chain[^1].CleanNameZh != "特指的" || !chain[^1].HasNec) return "";
            stop--;
        }
        if (qualifier == "多处")
        {
            if (chain[start].CleanNameZh == qualifier) start++;
            else if (chain[^1].CleanNameZh == qualifier) stop--;
            else if (!chain[^1].CleanNameZh.EndsWith("，多处")) return "";
        }
        if (start >= stop) return "";
        var name = chain[start].CleanNameZh;
        if (stop - start == 1) return name;
        if (stop - start != 2) return "";
        var tail = chain[start + 1].CleanNameZh;
        if (tail is "上" or "下" or "大" or "小")
        {
            if (!name.Contains('，')) return tail + name;
            // 逗号后若为独立限定不可丢弃。仅接受共享词干且倒装后的部位另有完整水平依据。
            return name.Split('，') is [var stem, var extended] && extended.StartsWith(stem, StringComparison.Ordinal)
                && snapshot.ExplicitLevelRegions.Contains(tail + stem) ? tail + stem : "";
        }
        if (name is "上" or "下" or "大" or "小") return name + tail;
        if (qualifier == "多处" && tail.StartsWith('和') && tail.EndsWith("，多处"))
            return name + tail[..^3];
        return "";
    }
}
