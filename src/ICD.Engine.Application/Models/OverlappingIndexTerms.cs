using System.Collections.Frozen;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Application.Models;

// 仅索引整条父链的紧凑表述，不向通用同义词库暴露残片。
public sealed partial record OverlappingIndexTerms(int TargetId, string RootTerm, string? LeafSurface = null, int[]? Positions = null,
    string[]? Surfaces = null, string? RequiredExclusion = null)
{
    public static FrozenDictionary<string, OverlappingIndexTerms> Build(IReadOnlyDictionary<int, IndexNodeRuntime> nodes)
    {
        var map = new Dictionary<string, OverlappingIndexTerms>(StringComparer.Ordinal);
        var conflicts = new HashSet<string>(StringComparer.Ordinal);
        // 同一部位、同一伴随条件的反向分支中明确列出的可选字，不扩展为全局别名。
        var siteAliases = nodes.Values.Where(n => n.DataQualityStatus == "Normal" &&
            n.OriginalNameZh.Contains(")(不伴有", StringComparison.Ordinal))
            .Select(n => (n.CleanNameZh, m: System.Text.RegularExpressions.Regex.Match(n.OriginalNameZh,
                @"^－*([一-龥]+)\(([一-龥])\)\(不伴有([^()]+)\)")))
            .Where(x => x.m.Success && x.m.Groups[1].Value == x.CleanNameZh)
            .ToLookup(x => (x.CleanNameZh, x.m.Groups[3].Value), x => x.CleanNameZh + x.m.Groups[2].Value);
        foreach (var leaf in nodes.Values)
        {
            if (leaf.Level < 1 || leaf.Codes.IsDefaultOrEmpty || leaf.Codes.Length != 1 || leaf.Codes[0].IsIncomplete) continue;
            var chain = new Stack<IndexNodeRuntime>();
            var current = leaf;
            while (current.DataQualityStatus == "Normal" && current.RedirectType is RedirectType.None or RedirectType.SeeAlso &&
                   current.NodeType != IndexNodeType.RedirectOnly &&
                   (current.NodeType != IndexNodeType.RelationConnector || current.CleanNameZh is "伴有" or "由于") &&
                   !current.HasNec && !current.HasNos && current.CleanNameZh.Length > 0)
            {
                chain.Push(current);
                if (current.ParentSourceId == 0 || !nodes.TryGetValue(current.ParentSourceId, out var parent) ||
                    parent.Level != current.Level - 1) break;
                current = parent;
            }
            if (chain.Count != leaf.Level + 1 || chain.Peek().ParentSourceId != 0) continue;
            if (chain.Count >= 3) AddRelationForms(chain.ToArray(), map, conflicts, siteAliases);
            if (chain.Any(n => n.CleanNameZh == "由于")) continue;
            var root = chain.Pop().CleanNameZh;
            if (chain.Any(n => !n.CleanNameZh.All(c => char.IsLetterOrDigit(c) || char.GetUnicodeCategory(c) ==
                    System.Globalization.UnicodeCategory.LetterNumber || c == '-') || n.CleanNameZh.StartsWith('-') || n.CleanNameZh.EndsWith('-'))) continue;

            var segments = IndexTermSplitter.SplitCommaSegments(root);
            var inverted = !IndexTermSplitter.IsSynonymCommaNode(root);
            // 倒装标题的两段必须在主句中一起出现，伴随项不能借用主句部位。
            if (inverted && (segments.Length != 2 || chain.Count != 1 || !leaf.CleanNameZh.StartsWith("伴有", StringComparison.Ordinal) ||
                !leaf.CleanNameZh.Contains(segments[1], StringComparison.Ordinal))) continue;
            foreach (var term in inverted ? new[] { segments[1] + segments[0] } : segments)
            {
                if (term.Length == 0 || !term.All(char.IsLetterOrDigit)) continue;

                var last = leaf.CleanNameZh;
                if (inverted)
                {
                    if (current.BracketSynonyms.IsDefaultOrEmpty && leaf.BracketSynonyms.IsDefaultOrEmpty)
                    {
                        Add(term + last);
                        Add(term + last.Remove(1, 1), last.Remove(1, 1));
                    }
                    continue;
                }
                // 孤立形容词及未给出结果的原因从句不能独立成为诊断。
                if (last.EndsWith('性') && last.Contains(term, StringComparison.Ordinal) ||
                    last.EndsWith("引起的", StringComparison.Ordinal)) continue;

                // 独立复现的祖先必须有单独的原文位置。只编译每层都明写的表述，括号别名不参与替换。
                var parts = chain.Select(n => n.CleanNameZh).Prepend(term).ToArray();
                // 重叠也可能发生在中间层，末层仍然必须保留。
                if (!parts.Where((word, i) => parts.Take(i).Any(w =>
                    word.Length > w.Length && word.Contains(w, StringComparison.Ordinal))).Any()) continue;
                var connector = Array.IndexOf(parts, "伴有");
                if (connector == parts.Length - 2 && connector > 0)
                {
                    var order = Enumerable.Range(0, connector).Reverse().Append(connector).Append(connector + 1).ToArray();
                    AddExplicit(order);
                    parts[connector] = "伴";
                    AddExplicit(order);
                    continue;
                }
                if (connector >= 0 || chain.Any(n => n.NodeType == IndexNodeType.RelationConnector)) continue;
                if (parts.Length >= 5 && parts[^2] == "和" && last.Contains(parts[^4], StringComparison.Ordinal))
                {
                    // 并列两侧各自保留部位，不能将第二项内的部位借给第一项。
                    var k = parts.Length - 4;
                    AddExplicit([k + 1, k, k + 2, k + 3, .. Enumerable.Range(0, k).Reverse()]);
                    continue;
                }
                if (parts.Length >= 3 && !parts.Any(w => w.Contains('伴') || w.Contains('于') || w.Contains('和') || w.Contains('或') || w.EndsWith('后')) &&
                    parts.Skip(1).SkipLast(1).Any(w => last.Contains(w, StringComparison.Ordinal)))
                    AddExplicit(Enumerable.Range(0, parts.Length).Reverse().ToArray());
                if (!current.BracketSynonyms.IsDefaultOrEmpty || chain.Any(n => !n.BracketSynonyms.IsDefaultOrEmpty)) continue;

                void AddExplicit(int[] order)
                {
                    var offsets = new int[parts.Length];
                    var text = "";
                    foreach (var level in order)
                    {
                        offsets[level] = text.Length;
                        text += parts[level];
                    }
                    Add(text, null, offsets);
                }
                // 两个并列项各自必须包含完整主导词和共同前缀。
                if (chain.Count == 1 && last.Split('或') is [var left, var right] &&
                    left.Length >= 3 && right.Length >= 3 && left[..2] == right[..2] &&
                    left.Contains(term, StringComparison.Ordinal) && right.Contains(term, StringComparison.Ordinal))
                {
                    Add(left, left);
                    Add(right, right);
                    continue;
                }
                // “伴有”两侧各有独立语义。保留主病及其部位，禁止把伴随病里的同字当成主病部位。
                if (chain.Count == 2 && last.StartsWith("伴有", StringComparison.Ordinal) &&
                    last.Length > 2 && last[2..].Contains(chain.Peek().CleanNameZh, StringComparison.Ordinal))
                {
                    var primary = chain.Peek().CleanNameZh + term;
                    Add(primary + last);
                    Add(primary + last.Remove(1, 1), last.Remove(1, 1));
                    continue;
                }
                // 继发关系的两侧分别保留完整部位，不能用原因中的部位代替结果部位。
                if (chain.Count == 2 && last.StartsWith("继发于", StringComparison.Ordinal) &&
                    last.Contains(chain.Peek().CleanNameZh, StringComparison.Ordinal))
                {
                    Add(last + "的" + chain.Peek().CleanNameZh + term, last + "的");
                    continue;
                }
                // 病原名称内的字不能单独证明疾病。仅生成病原和疾病均明确出现的组合。
                if (last.EndsWith('菌') || last.EndsWith("病毒", StringComparison.Ordinal))
                {
                    if (chain.Count == 2 && last.Contains(term, StringComparison.Ordinal) &&
                        !last.Contains(chain.Peek().CleanNameZh, StringComparison.Ordinal))
                        Add(last + "性" + chain.Peek().CleanNameZh + term, last + "性");
                    if (chain.Count == 1 && last.Contains(term, StringComparison.Ordinal))
                    {
                        Add(last + term);
                        Add(last + "性" + term, last + "性");
                    }
                    continue;
                }
                // 只合并被后代完整包含的祖先。独立的中间限定必须逐字保留，不能跳层。
                var words = new List<string> { term };
                foreach (var node in chain)
                {
                    var word = node.CleanNameZh;
                    words.RemoveAll(w => word.Length > w.Length && word.Contains(w, StringComparison.Ordinal));
                    words.Add(word);
                }
                if (words.Count == chain.Count + 1) continue;
                Add(string.Concat(words));
                // 后代已包含主导词时，独立修饰语仍按由具体到一般的顺序置于复合词之前。
                if (words.Count >= 2 && words[^1] == last && last.Contains(term, StringComparison.Ordinal) &&
                    words.Take(words.Count - 1).All(w => w.Length <= 3 && !w.Contains("伴") && !w.Contains("由于") && !w.Contains("见于")))
                    Add(string.Concat(words.Take(words.Count - 1).Reverse()) + last);
                // 因果、伴随及时间关系有方向，不倒置这些短语。
                if (words.Count == 1 || words.Any(w => w.StartsWith("伴", StringComparison.Ordinal) ||
                    w.StartsWith("由于", StringComparison.Ordinal) || w.StartsWith("继发", StringComparison.Ordinal) ||
                    w.StartsWith("见于", StringComparison.Ordinal) || w.EndsWith('后'))) continue;
                words.Reverse();
                Add(string.Concat(words));
                void Add(string text, string? surface = null, int[]? positions = null)
                {
                    var entry = new OverlappingIndexTerms(leaf.SourceId, term, surface, positions);
                    // 同一真实父链可由多条语法规则编译，不能因位置数组的引用不同误判冲突。
                    if (!map.TryAdd(text, entry) && map[text].TargetId != entry.TargetId) conflicts.Add(text);
                }
            }
        }
        // 部位后的“性”仅在反向伴随链也明确收录两个完整短语、编码一致时可省。
        // 使用已编译的无冲突链作证，不允许新生成的变体相互证明。
        foreach (var (text, entry) in map.Where(p => p.Value.LeafSurface == null && p.Key.Contains("伴有")).ToArray())
        {
            var leaf = nodes[entry.TargetId];
            if (leaf.Level != 2 || conflicts.Contains(text)) continue;
            var site = nodes[leaf.ParentSourceId].CleanNameZh;
            var primary = site + entry.RootTerm;
            var last = leaf.CleanNameZh;
            if (!last.StartsWith("伴有" + site + "性", StringComparison.Ordinal) || text != primary + last) continue;
            var other = last.Remove(2 + site.Length, 1)[2..];
            var reverse = other + "伴有" + primary;
            if (conflicts.Contains(reverse) || !map.TryGetValue(reverse, out var proof) ||
                proof.RootTerm != other || nodes[proof.TargetId].RawCode != leaf.RawCode) continue;
            foreach (var surface in new[] { "伴有" + other, "伴" + other })
                if (!map.TryAdd(primary + surface, entry with { LeafSurface = surface }))
                    conflicts.Add(primary + surface);
        }
        foreach (var text in conflicts) map.Remove(text);
        return map.ToFrozenDictionary(StringComparer.Ordinal);
    }
}
