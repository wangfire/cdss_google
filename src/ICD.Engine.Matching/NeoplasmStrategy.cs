using System.Text.RegularExpressions;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Matching;

/// <summary>
/// Phase 2 肿瘤匹配策略：融合《肿瘤索引表》5列性态定位 + 《肿瘤形态学字典表》M码推理。
/// </summary>
public sealed class NeoplasmStrategy : IMatchingStrategy
{
    private enum NeoplasmBehavior
    {
        Uncertain = 0,
        MalignantPrimary = 1,
        MalignantSecondary = 2,
        InSitu = 3,
        Benign = 4
    }

    private static readonly string[] SecondaryKeywords =
        ["继发性", "继发恶性", "继发", "转移性", "转移癌", "转移瘤", "转移至", "远处转移", "广泛转移"];

    private static readonly string[] InSituKeywords =
        ["原位癌", "原位", "上皮内癌", "上皮内瘤变III", "上皮内瘤变Ⅲ", "CIN3", "CINⅢ", "VIN3", "VAIN3", "HSIL"];

    private static readonly string[] MalignantKeywords =
        ["恶性肿瘤", "恶性", "肉瘤", "母细胞瘤", "恶变", "癌", "生殖细胞瘤", "神经内分泌瘤"];

    private static readonly string[] BenignKeywords =
        ["良性肿瘤", "良性", "腺瘤", "平滑肌瘤", "纤维瘤", "错构瘤", "软骨瘤", "乳头状瘤", "脑膜瘤", "神经鞘瘤", "神经纤维瘤", "畸胎瘤", "囊腺瘤", "脂肪肌瘤", "血管平滑肌脂肪瘤"];

    private static readonly string[] UncertainKeywords =
        ["动态未定", "动态未知", "交界性", "性质未定", "良恶性未定", "潜在恶性"];

    private readonly IClassificationRuleValidator _ruleValidator;
    private readonly IClinicalCodeDrillDownService _clinicalDrillDown;
    private readonly ICandidateRanker _ranker;

    public string StrategyCode => "NEOPLASM";

    public NeoplasmStrategy(
        IClassificationRuleValidator ruleValidator,
        IClinicalCodeDrillDownService clinicalDrillDown,
        ICandidateRanker ranker)
    {
        _ruleValidator = ruleValidator;
        _clinicalDrillDown = clinicalDrillDown;
        _ranker = ranker;
    }

    public Task<StrategyExecutionResult> ExecuteAsync(
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        MatchOptionsDto options,
        CancellationToken ct)
    {
        if (snapshot.NeoplasmEntriesByRow.Count == 0)
        {
            return Task.FromResult(SpecializedStrategyHelper.FinalizeCandidates(
                StrategyCode, Array.Empty<SpecializedStrategyHelper.SpecializedMatchHit>(),
                parseResult, snapshot, options, _ruleValidator, _clinicalDrillDown, _ranker));
        }

        var text = parseResult.NormalizedText;
        var (behavior, morphHit, siteQuery) = AnalyzeBehaviorAndSite(text, snapshot);

        var siteCandidates = SearchNeoplasmEntries(siteQuery, text, snapshot);
        var hits = new List<SpecializedStrategyHelper.SpecializedMatchHit>();

        foreach (var (entry, score) in siteCandidates.Take(5))
        {
            var resolved = ResolveRedirectIfNeeded(entry, snapshot);
            var (rawCode, behaviorLabel) = PickCodeByBehavior(resolved, behavior);
            if (string.IsNullOrWhiteSpace(rawCode))
                continue;

            var chainNodes = BuildEntryChainNodes(entry, resolved, rawCode);
            var hints = new List<string>
            {
                $"命中肿瘤索引表[{resolved.FullSitePath}] → 性态列[{behaviorLabel}] = {rawCode}"
            };
            if (morphHit is not null)
            {
                hints.Add($"肿瘤形态学参考编码: {morphHit.MorphologyCode} ({morphHit.TermNameZh})");
            }

            var consumed = new List<string>();
            if (!string.IsNullOrWhiteSpace(siteQuery)) consumed.Add(siteQuery);
            consumed.Add(behaviorLabel);

            hits.Add(new SpecializedStrategyHelper.SpecializedMatchHit(
                rawCode,
                "肿瘤，肿瘤性",
                chainNodes,
                consumed,
                hints,
                "NeoplasmTable",
                Math.Min(0.97m, Math.Max(0.72m, (decimal)(score / 100.0))),
                CandidateDecisionStatus.ExactPathMatch,
                IsSpecialized: true));
        }

        // 去重保留同亚目最高置信证据
        var deduped = hits
            .GroupBy(h => h.SubcategoryCode, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.Confidence).First())
            .Take(4)
            .ToList();

        return Task.FromResult(SpecializedStrategyHelper.FinalizeCandidates(
            StrategyCode, deduped, parseResult, snapshot, options, _ruleValidator, _clinicalDrillDown, _ranker));
    }

    private static (NeoplasmBehavior Behavior, MorphologyTermRuntime? MorphHit, string SiteQuery) AnalyzeBehaviorAndSite(
        string text,
        IcdKnowledgeSnapshot snapshot)
    {
        MorphologyTermRuntime? morphHit = null;
        foreach (var m in snapshot.MorphologyTerms)
        {
            if (m.CleanTermNameZh.Length < 2) continue;
            if (m.CleanTermNameZh is "肿瘤" or "恶性肿瘤" or "良性肿瘤" or "转移性肿瘤" or "动态未定肿瘤" or "交界性肿瘤")
                continue;
            if (text.Contains(m.CleanTermNameZh, StringComparison.OrdinalIgnoreCase))
            {
                morphHit = m;
                break;
            }
        }

        // 默认优先匹配一般形态词以补齐 M 码提示（如 "恶性肿瘤" -> M80000/3）
        if (morphHit is null)
        {
            foreach (var m in snapshot.MorphologyTerms)
            {
                if (m.CleanTermNameZh.Length >= 2 && text.Contains(m.CleanTermNameZh, StringComparison.OrdinalIgnoreCase))
                {
                    morphHit = m;
                    break;
                }
            }
        }

        NeoplasmBehavior behavior;
        if (InSituKeywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase)))
            behavior = NeoplasmBehavior.InSitu;
        else if (SecondaryKeywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase)))
            behavior = NeoplasmBehavior.MalignantSecondary;
        else if (UncertainKeywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase)))
            behavior = NeoplasmBehavior.Uncertain;
        else if (MalignantKeywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase)) &&
                 !text.Contains("非恶性", StringComparison.Ordinal))
            behavior = NeoplasmBehavior.MalignantPrimary;
        else if (BenignKeywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase)))
            behavior = NeoplasmBehavior.Benign;
        else if (morphHit is not null)
        {
            behavior = morphHit.BehaviorDigit switch
            {
                "0" => NeoplasmBehavior.Benign,
                "1" => NeoplasmBehavior.Uncertain,
                "2" => NeoplasmBehavior.InSitu,
                "6" => NeoplasmBehavior.MalignantSecondary,
                "3" => NeoplasmBehavior.MalignantPrimary,
                _ => NeoplasmBehavior.Uncertain
            };
        }
        else
        {
            behavior = NeoplasmBehavior.Uncertain;
        }

        var site = text;
        if (morphHit is not null && site.Contains(morphHit.CleanTermNameZh, StringComparison.OrdinalIgnoreCase))
        {
            site = site.Replace(morphHit.CleanTermNameZh, " ", StringComparison.OrdinalIgnoreCase);
        }

        // 剥离行为词与形态学后缀及方位修饰词
        string[] stripTerms =
        [
            "原位恶性肿瘤", "原位腺癌", "原位癌", "转移性恶性肿瘤", "继发恶性肿瘤", "继发性恶性肿瘤",
            "动态未定或未知的肿瘤", "动态未定肿瘤", "交界性肿瘤", "交界性恶性肿瘤", "性质未定肿瘤",
            "恶性肿瘤", "良性肿瘤", "转移癌", "转移瘤", "恶性", "良性", "继发性", "继发", "转移性",
            "原位", "交界性", "动态未定", "肿瘤样", "肿瘤", "复发", "术后",
            "左侧", "右侧", "双侧", "单侧", "左", "右", "双", "的", "伴"
        ];
        foreach (var t in stripTerms)
            site = site.Replace(t, " ", StringComparison.OrdinalIgnoreCase);

        // 若剥离后末尾仍留 "癌" / "肉瘤" 等单尾词，移除之（注意不要把 "卵巢癌" 的 "巢" 剥掉，只去后缀词）
        site = Regex.Replace(site, @"(腺癌|鳞癌|肉瘤|腺瘤|肌瘤|纤维瘤|癌|瘤)\s*$", " ");
        site = Regex.Replace(site, @"\s+", "").Trim(',', '，', '、', '-', '－');

        return (behavior, morphHit, site);
    }

    private static List<(NeoplasmEntryRuntime Entry, double Score)> SearchNeoplasmEntries(
        string siteQuery,
        string fullText,
        IcdKnowledgeSnapshot snapshot)
    {
        if (string.IsNullOrWhiteSpace(siteQuery))
        {
            if (snapshot.NeoplasmEntriesByRow.TryGetValue(1, out var root))
                return new List<(NeoplasmEntryRuntime, double)> { (root, 75.0) };
            return new List<(NeoplasmEntryRuntime, double)>();
        }

        var scores = new Dictionary<int, double>();

        void AddScore(int rowSeq, double s)
        {
            if (rowSeq == 1) return; // 跳过泛化根行 "肿瘤，肿瘤性"
            if (!scores.TryGetValue(rowSeq, out var cur) || s > cur)
                scores[rowSeq] = s;
        }

        // 1. 精确与子串索引查表（兼容官方 CurrentTranslation / 词典同义词子串等价，如 大唾液腺 -> 大涎腺）
        var queryVariants = new List<string>(4) { siteQuery };
        if (snapshot.IndexSynonymsByTerm.Count > 0)
        {
            foreach (var kv in snapshot.IndexSynonymsByTerm)
            {
                if (kv.Key.Length < 2 || kv.Value.IsDefaultOrEmpty || !siteQuery.Contains(kv.Key, StringComparison.Ordinal))
                    continue;
                foreach (var alt in kv.Value)
                {
                    if (alt.Length >= 2 && !string.Equals(alt, kv.Key, StringComparison.Ordinal))
                    {
                        var replaced = siteQuery.Replace(kv.Key, alt, StringComparison.Ordinal);
                        if (!queryVariants.Contains(replaced, StringComparer.OrdinalIgnoreCase))
                        {
                            queryVariants.Add(replaced);
                            if (queryVariants.Count >= 4) break;
                        }
                    }
                }
                if (queryVariants.Count >= 4) break;
            }
        }

        foreach (var qv in queryVariants)
        {
            var penalty = string.Equals(qv, siteQuery, StringComparison.Ordinal) ? 0.0 : 0.5;
            if (snapshot.NeoplasmNameToRows.TryGetValue(qv, out var exactRows))
            {
                foreach (var r in exactRows) AddScore(r, 98.0 - penalty);
            }

            // 尝试去掉末尾 "部" (如 "盆腔部" -> "盆腔", "头颈部" -> "头颈")
            if (qv.EndsWith("部", StringComparison.Ordinal) && qv.Length >= 2 &&
                snapshot.NeoplasmNameToRows.TryGetValue(qv[..^1], out var noBuRows))
            {
                foreach (var r in noBuRows) AddScore(r, 94.0 - penalty);
            }
        }
        if (queryVariants.Count > 1)
            siteQuery = queryVariants.FirstOrDefault(q => snapshot.NeoplasmNameToRows.ContainsKey(q)) ?? queryVariants[1];

        // 2. 父子部位切分匹配（例如 "髋皮肤" -> 父 "皮肤" + 子 "髋"；"鼻粘膜" -> 父 "鼻" + 子 "粘膜"）
        for (var split = 1; split < siteQuery.Length; split++)
        {
            var left = siteQuery[..split];
            var right = siteQuery[split..];
            if (snapshot.NeoplasmNameToRows.TryGetValue(left, out var leftRows))
            {
                foreach (var pSeq in leftRows)
                {
                    if (snapshot.NeoplasmChildrenByParent.TryGetValue(pSeq, out var children))
                    {
                        foreach (var ch in children)
                        {
                            if (string.Equals(ch.CleanSiteNameZh, right, StringComparison.OrdinalIgnoreCase) ||
                                ch.Aliases.Any(a => string.Equals(a, right, StringComparison.OrdinalIgnoreCase)))
                            {
                                AddScore(ch.RowSeq, 96.0);
                            }
                        }
                    }
                }
            }
            if (snapshot.NeoplasmNameToRows.TryGetValue(right, out var rightRows))
            {
                foreach (var pSeq in rightRows)
                {
                    if (snapshot.NeoplasmChildrenByParent.TryGetValue(pSeq, out var children))
                    {
                        foreach (var ch in children)
                        {
                            if (string.Equals(ch.CleanSiteNameZh, left, StringComparison.OrdinalIgnoreCase) ||
                                ch.Aliases.Any(a => string.Equals(a, left, StringComparison.OrdinalIgnoreCase)))
                            {
                                AddScore(ch.RowSeq, 96.0);
                            }
                        }
                    }
                }
            }
        }

        // 3. 2-gram 倒排召回 + 字符重合打分
        var queryChars = SpecializedStrategyHelper.ExtractHanChars(siteQuery);
        var bigrams = SpecializedStrategyHelper.ExtractHanBigrams(siteQuery);
        var candidateRows = new Dictionary<int, int>();

        foreach (var bg in bigrams)
        {
            if (snapshot.NeoplasmBigramToRows.TryGetValue(bg, out var rList))
            {
                foreach (var r in rList)
                {
                    if (r == 1) continue;
                    candidateRows[r] = candidateRows.GetValueOrDefault(r) + 1;
                }
            }
        }

        // 4. 通用解剖器官父节点（含单字器官如 舌/鼻/肺/胃/肾/脑/唇/耳/骨）子树下钻召回
        // 解决「舌背面」对应表内「舌 → 表面(背的)」或「舌 → 前 → 背侧面」无 2-gram 直击问题
        for (var len = 1; len <= Math.Min(4, siteQuery.Length); len++)
        {
            var prefix = siteQuery[..len];
            var suffix = siteQuery.Length > len ? siteQuery[len..] : string.Empty;
            var rootMatchedRows = new List<int>();
            if (snapshot.NeoplasmNameToRows.TryGetValue(prefix, out var pRows))
                rootMatchedRows.AddRange(pRows);
            if (!string.IsNullOrEmpty(suffix) && snapshot.NeoplasmNameToRows.TryGetValue(suffix, out var sRows))
                rootMatchedRows.AddRange(sRows);

            foreach (var rSeq in rootMatchedRows)
            {
                if (rSeq == 1) continue;
                CollectNeoplasmSubtreeRows(rSeq, snapshot, candidateRows);
            }
        }

        foreach (var (rowSeq, bgCount) in candidateRows)
        {
            if (!snapshot.NeoplasmEntriesByRow.TryGetValue(rowSeq, out var entry)) continue;
            var entryPathChars = SpecializedStrategyHelper.ExtractHanChars(
                entry.FullSitePath.Replace("肿瘤，肿瘤性$", "", StringComparison.Ordinal));
            foreach (var al in entry.Aliases)
            {
                foreach (var c in al)
                {
                    if (c >= '\u4e00' && c <= '\u9fff') entryPathChars.Add(c);
                }
            }

            var intersect = queryChars.Count(c => entryPathChars.Contains(c));
            var coverage = queryChars.Count > 0 ? (double)intersect / queryChars.Count : 0;
            if (coverage < 0.60) continue;

            var cleanSiteChars = SpecializedStrategyHelper.ExtractHanChars(entry.CleanSiteNameZh);
            var unionCount = queryChars.Union(entryPathChars).Count();
            var jaccard = unionCount > 0 ? (double)intersect / unionCount : 0;

            var score = coverage * 55.0 + jaccard * 30.0 + bgCount * 3.0 + entry.Level * 1.5;
            if (entry.CleanSiteNameZh.Equals(siteQuery, StringComparison.OrdinalIgnoreCase)) score += 15.0;
            if (cleanSiteChars.Count > 0 && queryChars.IsSupersetOf(cleanSiteChars)) score += 5.0;

            AddScore(rowSeq, score);
        }

        // 若具体子部位均未命中且至少命中了某器官根节点（如仅 舌 / 胃），回退给器官根节点自身，而非 C80
        if (scores.Count == 0 && siteQuery.Length >= 2)
        {
            for (var len = Math.Min(siteQuery.Length, 4); len >= 1 && scores.Count == 0; len--)
            {
                var sub = siteQuery[..len];
                if (snapshot.NeoplasmNameToRows.TryGetValue(sub, out var subRows))
                {
                    foreach (var r in subRows) AddScore(r, 68.0 + len * 2.0);
                }
                if (scores.Count == 0)
                {
                    var tail = siteQuery[^len..];
                    if (snapshot.NeoplasmNameToRows.TryGetValue(tail, out var tailRows))
                    {
                        foreach (var r in tailRows) AddScore(r, 68.0 + len * 2.0);
                    }
                }
            }
        }

        if (scores.Count == 0 && snapshot.NeoplasmEntriesByRow.TryGetValue(1, out var fallbackRoot))
        {
            return new List<(NeoplasmEntryRuntime, double)> { (fallbackRoot, 60.0) };
        }

        return scores
            .OrderByDescending(kv => kv.Value)
            .ThenByDescending(kv => snapshot.NeoplasmEntriesByRow[kv.Key].Level)
            .Take(8)
            .Select(kv => (snapshot.NeoplasmEntriesByRow[kv.Key], kv.Value))
            .ToList();
    }

    private static void CollectNeoplasmSubtreeRows(int rootSeq, IcdKnowledgeSnapshot snapshot, Dictionary<int, int> target)
    {
        var q = new Queue<int>();
        var visited = new HashSet<int>();
        q.Enqueue(rootSeq);
        while (q.Count > 0)
        {
            var cur = q.Dequeue();
            if (!visited.Add(cur)) continue;
            target.TryAdd(cur, 1);
            if (snapshot.NeoplasmChildrenByParent.TryGetValue(cur, out var children))
            {
                foreach (var ch in children)
                    q.Enqueue(ch.RowSeq);
            }
        }
    }

    private static NeoplasmEntryRuntime ResolveRedirectIfNeeded(NeoplasmEntryRuntime entry, IcdKnowledgeSnapshot snapshot)
    {
        var cur = entry;
        var guard = 0;
        while (!string.IsNullOrWhiteSpace(cur.RedirectTargetText) &&
               string.IsNullOrWhiteSpace(cur.MalignantPrimaryCode) &&
               string.IsNullOrWhiteSpace(cur.BenignCode) &&
               guard++ < 3)
        {
            var target = cur.RedirectTargetText.Replace("肿瘤，", "", StringComparison.Ordinal).Replace("肿瘤,", "", StringComparison.Ordinal).Trim();
            if (snapshot.NeoplasmNameToRows.TryGetValue(target, out var rows) &&
                rows.FirstOrDefault(r => r != cur.RowSeq) is var nextSeq &&
                nextSeq > 0 &&
                snapshot.NeoplasmEntriesByRow.TryGetValue(nextSeq, out var next))
            {
                cur = next;
                continue;
            }
            break;
        }
        return cur;
    }

    private static (string? Code, string Label) PickCodeByBehavior(NeoplasmEntryRuntime entry, NeoplasmBehavior behavior)
    {
        return behavior switch
        {
            NeoplasmBehavior.MalignantPrimary => (entry.MalignantPrimaryCode ?? entry.UncertainCode, "恶性-原发"),
            NeoplasmBehavior.MalignantSecondary => (entry.MalignantSecondaryCode ?? entry.MalignantPrimaryCode, "恶性-继发"),
            NeoplasmBehavior.InSitu => (entry.InSituCode ?? entry.MalignantPrimaryCode, "原位"),
            NeoplasmBehavior.Benign => (entry.BenignCode ?? entry.UncertainCode, "良性"),
            _ => (entry.UncertainCode ?? entry.BenignCode ?? entry.MalignantPrimaryCode, "动态未定或未知")
        };
    }

    private static List<PathNodeStep> BuildEntryChainNodes(
        NeoplasmEntryRuntime matchedEntry,
        NeoplasmEntryRuntime resolvedEntry,
        string code)
    {
        var list = new List<PathNodeStep>();
        if (matchedEntry.RowSeq == resolvedEntry.RowSeq)
        {
            var parts = resolvedEntry.FullSitePath.Split('$', StringSplitOptions.RemoveEmptyEntries);
            for (var i = 0; i < parts.Length; i++)
            {
                var isLast = i == parts.Length - 1;
                list.Add(new PathNodeStep(
                    900000 + resolvedEntry.RowSeq * 10 + i,
                    i == 0 ? 0 : 900000 + resolvedEntry.RowSeq * 10 + i - 1,
                    i,
                    parts[i],
                    null,
                    isLast ? code : null,
                    i == 0 ? IndexNodeType.LeadTerm : IndexNodeType.Modifier,
                    isLast ? new[] { parts[i] } : Array.Empty<string>(),
                    parts[i]));
            }
        }
        else
        {
            list.Add(new PathNodeStep(900000 + matchedEntry.RowSeq, 0, 0, matchedEntry.FullSitePath, null, null, IndexNodeType.RedirectOnly, new[] { matchedEntry.CleanSiteNameZh }, matchedEntry.RawSiteNameZh));
            list.Add(new PathNodeStep(900000 + resolvedEntry.RowSeq, 900000 + matchedEntry.RowSeq, 1, resolvedEntry.FullSitePath, null, code, IndexNodeType.Modifier, new[] { resolvedEntry.CleanSiteNameZh }, resolvedEntry.RawSiteNameZh));
        }
        return list;
    }
}
