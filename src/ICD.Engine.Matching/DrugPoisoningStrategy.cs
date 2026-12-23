using System.Text.RegularExpressions;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Matching;

/// <summary>
/// Phase 2 药物与化学制剂表匹配策略（支持第19章中毒 T36-T65、外因 X40-X69/Y10-Y19、治疗有害效应 Y40-Y59 五列场景路由）。
/// </summary>
public sealed class DrugPoisoningStrategy : IMatchingStrategy
{
    private enum DrugScenario
    {
        Poisoning = 0,
        AccidentalExternal = 1,
        SelfHarm = 2,
        UndeterminedIntent = 3,
        AdverseEffect = 4
    }

    private readonly IClassificationRuleValidator _ruleValidator;
    private readonly IClinicalCodeDrillDownService _clinicalDrillDown;
    private readonly ICandidateRanker _ranker;

    public string StrategyCode => "DRUG_POISONING";

    public DrugPoisoningStrategy(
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
        if (snapshot.DrugEntriesByRow.Count == 0)
        {
            return Task.FromResult(SpecializedStrategyHelper.FinalizeCandidates(
                StrategyCode, Array.Empty<SpecializedStrategyHelper.SpecializedMatchHit>(),
                parseResult, snapshot, options, _ruleValidator, _clinicalDrillDown, _ranker));
        }

        var text = parseResult.NormalizedText;
        var scenario = DetectScenario(text);
        var rawSubstance = ExtractSubstanceQueryRaw(text);
        var substanceQuery = Regex.Replace(rawSubstance, @"[、，,\s和及与或]+", "").Trim();

        if (string.IsNullOrWhiteSpace(substanceQuery) || substanceQuery is "药物" or "未特指药物" or "药")
        {
            // 对过泛“药物过量 / 药物中毒”等保留安全回退或精确映射，不抢夺普通树已有路径
            return Task.FromResult(SpecializedStrategyHelper.FinalizeCandidates(
                StrategyCode, Array.Empty<SpecializedStrategyHelper.SpecializedMatchHit>(),
                parseResult, snapshot, options, _ruleValidator, _clinicalDrillDown, _ranker));
        }

        var matches = SearchDrugEntries(substanceQuery, rawSubstance, snapshot);
        // 普通索引已识别疾病或完整限定时，共享字片不能替代药物表中的物质证据。
        // 治疗有害效应、毒性效应及明确药理/化学制剂结构（不含“中毒性”疾病修饰与“急性中毒”精神障碍语境）
        // 不应因药名内部包含靶点或修饰词子串而被压制。
        var hasToxicAdjective = text.Contains("中毒性", StringComparison.Ordinal);
        var hasAcutePoisoning = text.Contains("急性中毒", StringComparison.Ordinal);
        var isExplicitToxicEffect = text.Contains("毒性效应", StringComparison.Ordinal) && !hasToxicAdjective;
        var isExplicitDrugStructure = !hasToxicAdjective && !hasAcutePoisoning &&
            Regex.IsMatch(text, @"(药|剂|品|制剂|药物|毒液|毒素|抑制剂|拮抗剂|阻滞剂|激动剂|治疗性.{0,4})中毒|制剂的");
        bool IsPharmacologicTarget(string surface)
        {
            if (string.IsNullOrEmpty(surface) || hasToxicAdjective) return false;
            var idx = text.IndexOf(surface, StringComparison.Ordinal);
            if (idx < 0) return false;
            while (idx >= 0)
            {
                var after = idx + surface.Length;
                var beforeChar = idx > 0 ? text[idx - 1] : '\0';
                var tail = after < text.Length ? text.AsSpan(after) : ReadOnlySpan<char>.Empty;
                var inDrugFrame = beforeChar == '抗' ||
                                  (tail.Length > 0 && tail[0] == '药') ||
                                  surface.EndsWith("抑制剂", StringComparison.Ordinal) ||
                                  surface.EndsWith("拮抗剂", StringComparison.Ordinal) ||
                                  surface.EndsWith("阻滞剂", StringComparison.Ordinal) ||
                                  surface.EndsWith("激动剂", StringComparison.Ordinal) ||
                                  tail.StartsWith("抑制剂", StringComparison.Ordinal) ||
                                  tail.StartsWith("拮抗剂", StringComparison.Ordinal) ||
                                  tail.StartsWith("阻滞剂", StringComparison.Ordinal) ||
                                  tail.StartsWith("激动剂", StringComparison.Ordinal);
                if (!inDrugFrame) return false;
                idx = text.IndexOf(surface, after, StringComparison.Ordinal);
            }
            return true;
        }
        var competingTerm = scenario == DrugScenario.Poisoning && !isExplicitToxicEffect &&
            parseResult.Entities.Any(e =>
                (e.Dimension == "CoreDisease" &&
                 substanceQuery.Contains(e.SurfaceText, StringComparison.Ordinal) &&
                 !isExplicitDrugStructure &&
                 !IsPharmacologicTarget(e.SurfaceText)) ||
                (e.Dimension == "IndexModifier" && e.SurfaceText == substanceQuery));
        var exactRows = competingTerm ? BuildQueryVariants(substanceQuery, snapshot)
            .SelectMany(qv => qv.Length >= 3 && qv.EndsWith("类", StringComparison.Ordinal) ? new[] { qv, qv[..^1] } : [qv])
            .Where(snapshot.DrugNameToRows.ContainsKey)
            .SelectMany(q => snapshot.DrugNameToRows[q]).ToHashSet() : null;
        var hits = new List<SpecializedStrategyHelper.SpecializedMatchHit>();

        foreach (var (entry, score) in matches.Take(5))
        {
            if (exactRows != null && !exactRows.Contains(entry.RowSeq) &&
                !entry.FullPathText.Replace("$", "", StringComparison.Ordinal).Equals(substanceQuery, StringComparison.Ordinal))
                continue;
            var (rawCode, scenarioLabel) = PickCode(entry, scenario);
            if (string.IsNullOrWhiteSpace(rawCode))
                continue;

            var hints = new List<string>
            {
                $"命中药物与化学制剂表[{entry.FullPathText}] → 场景[{scenarioLabel}] = {rawCode}"
            };
            if (scenario == DrugScenario.Poisoning && !string.IsNullOrWhiteSpace(entry.AccidentalCode))
            {
                hints.Add($"伴随外因参考编码(意外中毒): {entry.AccidentalCode}.-");
            }
            if (!string.IsNullOrWhiteSpace(entry.NameEn))
            {
                hints.Add($"英文药名参考: {entry.NameEn}");
            }

            var nodes = new List<PathNodeStep>
            {
                new(800000 + entry.RowSeq, 0, 0, entry.FullPathText, entry.NameEn, rawCode,
                    IndexNodeType.LeadTerm, new[] { substanceQuery }, entry.RawNameZh)
            };

            hits.Add(new SpecializedStrategyHelper.SpecializedMatchHit(
                rawCode,
                entry.CleanNameZh,
                nodes,
                new List<string> { substanceQuery },
                hints,
                "DrugTable",
                Math.Min(0.97m, Math.Max(0.75m, (decimal)(score / 100.0))),
                CandidateDecisionStatus.ExactPathMatch,
                IsSpecialized: true));
        }

        var deduped = hits
            .GroupBy(h => h.SubcategoryCode, StringComparer.OrdinalIgnoreCase)
            .Select(g => g.OrderByDescending(x => x.Confidence).First())
            .Take(3)
            .ToList();

        return Task.FromResult(SpecializedStrategyHelper.FinalizeCandidates(
            StrategyCode, deduped, parseResult, snapshot, options, _ruleValidator, _clinicalDrillDown, _ranker));
    }

    private static DrugScenario DetectScenario(string text)
    {
        if (text.Contains("有害效应", StringComparison.Ordinal) ||
            text.Contains("不良反应", StringComparison.Ordinal) ||
            text.Contains("治疗中", StringComparison.Ordinal))
            return DrugScenario.AdverseEffect;

        if (text.Contains("故意自害", StringComparison.Ordinal) ||
            text.Contains("自杀", StringComparison.Ordinal) ||
            text.Contains("自服", StringComparison.Ordinal))
            return DrugScenario.SelfHarm;

        if (text.Contains("意图不确定", StringComparison.Ordinal) ||
            text.Contains("意图不明", StringComparison.Ordinal))
            return DrugScenario.UndeterminedIntent;

        if ((text.Contains("意外", StringComparison.Ordinal) &&
             !text.Contains("中毒", StringComparison.Ordinal) &&
             !text.Contains("毒性效应", StringComparison.Ordinal)) ||
            text.Contains("意外暴露", StringComparison.Ordinal))
            return DrugScenario.AccidentalExternal;

        return DrugScenario.Poisoning;
    }

    private static string ExtractSubstanceQueryRaw(string text)
    {
        var q = text;
        // 保留“主要影响”后的真实药理系统名（如自主神经系统/心血管系统/胃肠系统），仅剥离动作修饰词
        var removeTokens = new[]
        {
            "在治疗中使用的有害效应", "不可归类在他处者", "的有害效应", "有害效应",
            "的毒性效应", "毒性效应", "急性中毒", "慢性中毒", "意外中毒",
            "药物中毒", "不良反应", "中毒", "过量", "误服", "吸入", "摄入", "接触",
            "故意自害", "意图不确定", "其他的", "其他和未特指的", "其他", "未特指的", "未特指",
            "主要影响", "引起的", "所致", "意外", "急性", "慢性", "的"
        };
        foreach (var tok in removeTokens)
            q = q.Replace(tok, " ", StringComparison.OrdinalIgnoreCase);

        return q.Trim();
    }

    private static List<(DrugChemicalEntryRuntime Entry, double Score)> SearchDrugEntries(
        string substanceQuery,
        string rawSubstanceWithSeparators,
        IcdKnowledgeSnapshot snapshot)
    {
        var scores = new Dictionary<int, double>();

        void AddScore(int rowSeq, double s, bool accumulate = false)
        {
            if (accumulate && scores.TryGetValue(rowSeq, out var existing))
                scores[rowSeq] = existing + s;
            else if (!scores.TryGetValue(rowSeq, out var cur) || s > cur)
                scores[rowSeq] = s;
        }

        void RunSingleQuery(string query, double weightScale)
        {
            var qVariants = BuildQueryVariants(query, snapshot);
            foreach (var qv in qVariants)
            {
                if (snapshot.DrugNameToRows.TryGetValue(qv, out var exactRows))
                {
                    foreach (var r in exactRows)
                    {
                        var lvlBonus = snapshot.DrugEntriesByRow.TryGetValue(r, out var e) && e.Level == 0 ? 5.0 : 0.0;
                        AddScore(r, (98.0 + lvlBonus) * weightScale);
                    }
                }
                if (qv.Length >= 3 && qv.EndsWith("类", StringComparison.Ordinal) &&
                    snapshot.DrugNameToRows.TryGetValue(qv[..^1], out var noLei))
                {
                    foreach (var r in noLei)
                    {
                        var lvlBonus = snapshot.DrugEntriesByRow.TryGetValue(r, out var e) && e.Level == 0 ? 5.0 : 0.0;
                        AddScore(r, (92.0 + lvlBonus) * weightScale);
                    }
                }
            }

            var queryChars = SpecializedStrategyHelper.ExtractHanChars(query);
            var bigrams = new List<string>();
            foreach (var qv in qVariants)
            {
                foreach (var bg in SpecializedStrategyHelper.ExtractHanBigrams(qv))
                {
                    if (!bigrams.Contains(bg, StringComparer.Ordinal))
                        bigrams.Add(bg);
                }
            }
            var candCounts = new Dictionary<int, int>();
            foreach (var bg in bigrams)
            {
                if (snapshot.DrugBigramToRows.TryGetValue(bg, out var list))
                {
                    foreach (var r in list)
                        candCounts[r] = candCounts.GetValueOrDefault(r) + 1;
                }
            }

            var normQuery = query.Replace("药", "剂", StringComparison.Ordinal);
            var qChars = SpecializedStrategyHelper.ExtractHanChars(normQuery);
            if (qChars.Count == 0)
                return;

            string[] biologicMarkers = ["抗毒素", "抗蛇毒素", "疫苗", "血清", "免疫球蛋白", "类毒素"];

            void ScoreEntry(DrugChemicalEntryRuntime entry, int bgHits)
            {
                // 生物制剂防错配：诊断未提及抗毒素/疫苗/血清/免疫球蛋白/类毒素时，禁止模糊匹配此类药物条目
                foreach (var bm in biologicMarkers)
                {
                    if ((entry.CleanNameZh.Contains(bm, StringComparison.Ordinal) ||
                         entry.FullPathText.Contains(bm, StringComparison.Ordinal)) &&
                        !query.Contains(bm, StringComparison.Ordinal))
                    {
                        return;
                    }
                }

                // 零分配快剪：全表兜底扫描时，若候选全文与别名均完全不含任意查询汉字，直接跳过后续 HashSet 分配
                var anyCharHit = false;
                foreach (var qc in qChars)
                {
                    if (entry.FullPathText.Contains(qc) ||
                        (qc == '剂' && entry.FullPathText.Contains('药')) ||
                        entry.CleanNameZh.Contains(qc))
                    {
                        anyCharHit = true;
                        break;
                    }
                    if (!entry.Aliases.IsDefaultOrEmpty)
                    {
                        foreach (var al in entry.Aliases)
                        {
                            if (al.Contains(qc) || (qc == '剂' && al.Contains('药')))
                            {
                                anyCharHit = true;
                                break;
                            }
                        }
                        if (anyCharHit) break;
                    }
                }
                if (!anyCharHit)
                    return;

                // 保留主路径与非泛词括号修饰别名的联合覆盖（如 铁(化合物)、收敛药(局部)），仅过滤孤立泛词别名
                var filteredAliases = entry.Aliases.IsDefaultOrEmpty
                    ? string.Empty
                    : string.Concat(entry.Aliases
                        .Select(a => a.Trim())
                        .Where(a => a.Length > 0 && a is not ("药" or "剂" or "制剂" or "药物" or "药品" or "药剂")));
                var rawText = entry.FullPathText.Replace("$", "", StringComparison.Ordinal) + filteredAliases;
                var normText = rawText.Replace("药", "剂", StringComparison.Ordinal);
                var entryChars = SpecializedStrategyHelper.ExtractHanChars(rawText + normText);

                var intersect = qChars.Count(c => entryChars.Contains(c));
                var coverage = (double)intersect / qChars.Count;
                if (coverage < 0.65) return;

                var rawEntryChars = SpecializedStrategyHelper.ExtractHanChars(entry.FullPathText.Replace("$", "", StringComparison.Ordinal));
                var union = qChars.Union(rawEntryChars).Count();
                var jaccard = union > 0 ? (double)intersect / union : 0;

                // 短词防错配护栏：<=2字短物质词要求全覆盖且高 Jaccard 贴合度，防止误撞长词无关毒物
                if (qChars.Count <= 2 && (coverage < 0.99 || jaccard < 0.65))
                    return;

                var score = coverage * 55.0 + jaccard * 32.0 + bgHits * 3.0;
                if (entry.Level == 0) score += 4.0;
                if (normText.Contains(normQuery, StringComparison.OrdinalIgnoreCase) ||
                    normQuery.Contains(entry.CleanNameZh.Replace("药", "剂", StringComparison.Ordinal), StringComparison.OrdinalIgnoreCase))
                {
                    score += 10.0;
                }
                AddScore(entry.RowSeq, score * weightScale);
            }

            foreach (var (rowSeq, bgHits) in candCounts)
            {
                if (snapshot.DrugEntriesByRow.TryGetValue(rowSeq, out var entry))
                    ScoreEntry(entry, bgHits);
            }

            if ((scores.Count == 0 || scores.Values.Max() < 80.0 * weightScale) && queryChars.Count >= 2)
            {
                foreach (var entry in snapshot.DrugEntriesByRow.Values)
                    ScoreEntry(entry, 0);
            }
        }

        // 先对整体词查一次
        RunSingleQuery(substanceQuery, 1.0);

        // 若未找到高置信直击且含有顿号/和/及/与/或分隔的并列药类（如「镇静剂、催眠药和抗焦虑药」），对各子药名做共识检索
        if (scores.Count == 0 || scores.Values.Max() < 85.0)
        {
            var subParts = Regex.Split(rawSubstanceWithSeparators, @"[、，,\s和及与或]+")
                .Select(p => p.Trim())
                .Where(p => p.Length >= 2)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (subParts.Count >= 2)
            {
                for (var idx = 0; idx < subParts.Count; idx++)
                {
                    var scale = idx == 0 ? 0.98 : 0.94;
                    RunSingleQuery(subParts[idx], scale);
                }
            }
        }

        return scores
            .OrderByDescending(kv => kv.Value)
            .ThenBy(kv => snapshot.DrugEntriesByRow[kv.Key].Level)
            .ThenBy(kv => snapshot.DrugEntriesByRow[kv.Key].CleanNameZh.Length)
            .Take(8)
            .Select(kv => (snapshot.DrugEntriesByRow[kv.Key], kv.Value))
            .ToList();
    }

    private static List<string> BuildQueryVariants(string query, IcdKnowledgeSnapshot snapshot)
    {
        var list = new List<string> { query };
        void Add(string v)
        {
            if (!string.IsNullOrWhiteSpace(v) && !list.Contains(v, StringComparer.OrdinalIgnoreCase))
                list.Add(v);
        }

        if (query.Contains("制剂", StringComparison.Ordinal))
        {
            Add(query.Replace("制剂", "药", StringComparison.Ordinal));
            Add(query.Replace("制剂", "剂", StringComparison.Ordinal));
        }
        if (query.Contains("药物", StringComparison.Ordinal))
        {
            Add(query.Replace("药物", "药", StringComparison.Ordinal));
        }
        if (query.Contains('剂'))
            Add(query.Replace("剂", "药", StringComparison.Ordinal));
        if (query.Contains('药'))
            Add(query.Replace("药", "剂", StringComparison.Ordinal));

        // 通用单字化学气体元素归一化：仅当“X气”无精确词条而单字“X”为 Level 0 有码药物/毒物词条时补充（如 氧气→氧、氮气→氮、氯气→氯）
        if (query.Length == 2 && query.EndsWith('气') &&
            !snapshot.DrugNameToRows.ContainsKey(query) &&
            snapshot.DrugNameToRows.TryGetValue(query[..^1], out var elemRows) &&
            elemRows.Any(r => snapshot.DrugEntriesByRow.TryGetValue(r, out var ee) &&
                              ee.Level == 0 &&
                              !string.IsNullOrWhiteSpace(ee.PoisoningCode)))
        {
            Add(query[..^1]);
        }

        // 通用药理系统后缀归一化：如“自主神经系统”→“自主神经系统药”，“心血管系统药/制剂”→“心血管药”
        foreach (var item in list.ToList())
        {
            if (item.EndsWith("系统药", StringComparison.Ordinal) && item.Length >= 5)
            {
                Add(item[..^3] + "药");
            }
            else if (item.EndsWith("系统", StringComparison.Ordinal) && item.Length >= 4)
            {
                Add(item + "药");
            }
        }
        return list;
    }

    private static (string? Code, string Label) PickCode(DrugChemicalEntryRuntime entry, DrugScenario scenario)
    {
        return scenario switch
        {
            DrugScenario.AdverseEffect => (entry.AdverseEffectCode ?? entry.PoisoningCode, "治疗有害效应"),
            DrugScenario.AccidentalExternal => (entry.AccidentalCode ?? entry.PoisoningCode, "意外中毒外因"),
            DrugScenario.SelfHarm => (entry.SelfHarmCode ?? entry.PoisoningCode, "故意自害"),
            DrugScenario.UndeterminedIntent => (entry.UndeterminedCode ?? entry.PoisoningCode, "意图不确定"),
            _ => (entry.PoisoningCode, "第19章中毒")
        };
    }
}
