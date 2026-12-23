using System.Text.RegularExpressions;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Matching;

/// <summary>
/// Phase 2 流产索引表匹配策略（支持 O03-O06 完全/不完全 + O08 随后发生并发症的第 4 位小数精准拼接）。
/// </summary>
public sealed class AbortionStrategy : IMatchingStrategy
{
    private readonly IClassificationRuleValidator _ruleValidator;
    private readonly IClinicalCodeDrillDownService _clinicalDrillDown;
    private readonly ICandidateRanker _ranker;

    public string StrategyCode => "ABORTION";

    public AbortionStrategy(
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
        var text = parseResult.NormalizedText;

        // 1. 判定 3 位类目（O03/O04/O05/O06/O08）及所选后缀列
        var (cat3, isIncomplete, isSubsequentO08) = ResolveAbortionCategory(text);
        if (string.IsNullOrEmpty(cat3))
        {
            return Task.FromResult(SpecializedStrategyHelper.FinalizeCandidates(
                StrategyCode, Array.Empty<SpecializedStrategyHelper.SpecializedMatchHit>(),
                parseResult, snapshot, options, _ruleValidator, _clinicalDrillDown, _ranker));
        }

        var compQuery = ExtractComplicationText(text);
        var hits = new List<SpecializedStrategyHelper.SpecializedMatchHit>();

        // 2. 明确无并发症或未提及并发症：直接依据 ICD-10 流产表通则拼接
        if (text.Contains("无并发症", StringComparison.Ordinal) || string.IsNullOrWhiteSpace(compQuery))
        {
            var suffix = isSubsequentO08 ? ".9" : (isIncomplete ? ".4" : ".9");
            var fullSubcat = cat3 + suffix;
            var modeDesc = isSubsequentO08 ? "随后发生(O08)" : (isIncomplete ? "不完全流产" : "完全或未特指流产");
            hits.Add(new SpecializedStrategyHelper.SpecializedMatchHit(
                fullSubcat,
                "流产",
                new List<PathNodeStep>
                {
                    new(700001, 0, 0, "流产", null, null, IndexNodeType.LeadTerm, new[] { "流产" }, "流产"),
                    new(700002, 700001, 1, $"{modeDesc}(无并发症)", null, fullSubcat, IndexNodeType.Modifier, new[] { modeDesc }, modeDesc)
                },
                new List<string> { "流产", modeDesc },
                new List<string> { $"流产类型[{cat3}] + 状态[{modeDesc}] → {fullSubcat}" },
                "AbortionTable",
                0.95m,
                CandidateDecisionStatus.ExactPathMatch,
                IsSpecialized: true));
        }
        else if (snapshot.AbortionEntries.Length > 0)
        {
            // 3. 在 67 行流产并发症表中精准检索后缀
            var matchedEntries = MatchComplicationEntries(compQuery, text, snapshot);
            foreach (var (entry, score) in matchedEntries.Take(3))
            {
                var suffix = isSubsequentO08
                    ? (entry.SubsequentO08Suffix ?? ".9")
                    : (isIncomplete ? (entry.IncompleteSuffix ?? ".3") : (entry.CompleteSuffix ?? ".8"));
                if (string.IsNullOrWhiteSpace(suffix))
                    continue;

                var fullSubcat = cat3 + suffix.Trim();
                var colLabel = isSubsequentO08 ? "随后发生(O08)" : (isIncomplete ? "不完全" : "完全或未特指");

                hits.Add(new SpecializedStrategyHelper.SpecializedMatchHit(
                    fullSubcat,
                    "流产",
                    new List<PathNodeStep>
                    {
                        new(700000, 0, 0, "流产", null, null, IndexNodeType.LeadTerm, new[] { "流产" }, "流产"),
                        new(700000 + entry.RowSeq, 700000, 1, entry.FullPathText, null, fullSubcat, IndexNodeType.Modifier, new[] { compQuery }, entry.RawNameZh)
                    },
                    new List<string> { "流产", entry.CleanNameZh },
                    new List<string> { $"命中流产索引表[{entry.FullPathText}] → {cat3} [{colLabel}] 后缀[{suffix}] = {fullSubcat}" },
                    "AbortionTable",
                    Math.Min(0.96m, Math.Max(0.78m, (decimal)(score / 100.0))),
                    CandidateDecisionStatus.ExactPathMatch,
                    IsSpecialized: true));
            }
        }

        return Task.FromResult(SpecializedStrategyHelper.FinalizeCandidates(
            StrategyCode, hits, parseResult, snapshot, options, _ruleValidator, _clinicalDrillDown, _ranker));
    }

    private static (string Cat3, bool IsIncomplete, bool IsSubsequentO08) ResolveAbortionCategory(string text)
    {
        var isSubsequent = text.Contains("流产后", StringComparison.Ordinal) ||
                           text.Contains("药流后", StringComparison.Ordinal) ||
                           text.Contains("人流后", StringComparison.Ordinal) ||
                           text.Contains("引产后", StringComparison.Ordinal) ||
                           text.Contains("异位妊娠后", StringComparison.Ordinal) ||
                           text.Contains("宫外孕后", StringComparison.Ordinal) ||
                           text.Contains("葡萄胎后", StringComparison.Ordinal);

        if (isSubsequent)
            return ("O08", false, true);

        // 先判“不完全/不全”，因为“不完全”包含“完全”二字
        var isIncomplete = text.Contains("不完全", StringComparison.Ordinal) || text.Contains("不全", StringComparison.Ordinal);

        if (text.Contains("自然流产", StringComparison.Ordinal) || text.Contains("难免流产", StringComparison.Ordinal) || text.Contains("难免性流产", StringComparison.Ordinal))
            return ("O03", isIncomplete, false);

        if (text.Contains("医疗性流产", StringComparison.Ordinal) || text.Contains("人工流产", StringComparison.Ordinal) ||
            text.Contains("药物流产", StringComparison.Ordinal) || text.Contains("治疗性流产", StringComparison.Ordinal) ||
            text.Contains("合法流产", StringComparison.Ordinal) || text.Contains("药流", StringComparison.Ordinal))
            return ("O04", isIncomplete, false);

        if (text.Contains("其他流产", StringComparison.Ordinal) || text.Contains("流产，其他的", StringComparison.Ordinal) ||
            text.Contains("流产,其他的", StringComparison.Ordinal) || text.Contains("非法流产", StringComparison.Ordinal) ||
            text.Contains("自行流产", StringComparison.Ordinal) ||
            (text.Contains("流产", StringComparison.Ordinal) && text.Contains("其他的", StringComparison.Ordinal)))
            return ("O05", isIncomplete, false);

        if (text.Contains("流产", StringComparison.Ordinal))
            return ("O06", isIncomplete, false);

        return (string.Empty, false, false);
    }

    private static string ExtractComplicationText(string text)
    {
        var q = text;
        string[] prefixes =
        [
            "和葡萄胎妊娠后", "自然流产后", "人工流产后", "医疗性流产后", "药物流产后",
            "伴有并发症", "不完全性", "不全性", "完全性", "难免性流产", "医疗性流产",
            "人工流产", "药物流产", "自然流产", "难免流产", "异位妊娠后", "葡萄胎后",
            "宫外孕后", "流产后", "不完全", "其他的", "并发于", "流产", "早期", "晚期",
            "完全", "不全", "伴有", "并发", "合并", "、", "的", "性"
        ];
        foreach (var p in prefixes.OrderByDescending(x => x.Length))
            q = q.Replace(p, " ", StringComparison.Ordinal);

        q = Regex.Replace(q, @"[，,、\s]+", "").Trim();
        return q.Length <= 1 ? string.Empty : q;
    }

    private static List<(AbortionEntryRuntime Entry, double Score)> MatchComplicationEntries(
        string compQuery,
        string fullText,
        IcdKnowledgeSnapshot snapshot)
    {
        // 常见临床表述映射到流产索引表标准词（如 "感染性休克"、"发热"、"过度出血"、"腹痛"）
        var normalizedComp = compQuery;
        if (fullText.Contains("感染性休克", StringComparison.Ordinal)) normalizedComp = "感染性休克";
        else if (compQuery.Contains("休克", StringComparison.Ordinal) && !compQuery.Contains("感染", StringComparison.Ordinal))
        {
            // 流产表中有 并发于 -> 休克 / 感染性休克；一般休克在 O03.8 / O04.8 / O08.3
            normalizedComp = "休克";
        }
        else if (compQuery.Contains("出血", StringComparison.Ordinal)) normalizedComp = "出血";
        else if (compQuery.Contains("发热", StringComparison.Ordinal)) normalizedComp = "生殖道感染";
        else if (compQuery.Contains("栓塞", StringComparison.Ordinal)) normalizedComp = "栓塞";
        else if (compQuery.Contains("败血症", StringComparison.Ordinal) || compQuery.Contains("脓毒", StringComparison.Ordinal)) normalizedComp = "败血症";

        var queryChars = SpecializedStrategyHelper.ExtractHanChars(normalizedComp);
        var scored = new List<(AbortionEntryRuntime Entry, double Score)>();

        foreach (var entry in snapshot.AbortionEntries)
        {
            if (entry.Level == 0) continue; // 跳过根行 "流产"
            var hasAnySuffix = !string.IsNullOrWhiteSpace(entry.CompleteSuffix) ||
                               !string.IsNullOrWhiteSpace(entry.IncompleteSuffix) ||
                               !string.IsNullOrWhiteSpace(entry.SubsequentO08Suffix);
            if (!hasAnySuffix) continue;

            double s = 0;
            if (entry.CleanNameZh.Equals(normalizedComp, StringComparison.Ordinal) ||
                entry.CleanNameZh.Equals(compQuery, StringComparison.Ordinal) ||
                entry.Aliases.Any(a => a.Equals(normalizedComp, StringComparison.Ordinal)))
            {
                s = 96.0 + entry.Level * 2.0;
            }
            else if (entry.FullPathText.Contains(normalizedComp, StringComparison.Ordinal) ||
                     normalizedComp.Contains(entry.CleanNameZh, StringComparison.Ordinal))
            {
                s = 82.0 + entry.CleanNameZh.Length * 2.0 + entry.Level * 2.0;
            }
            else
            {
                var eChars = SpecializedStrategyHelper.ExtractHanChars(entry.FullPathText.Replace("流产$", "", StringComparison.Ordinal));
                var inter = queryChars.Count(c => eChars.Contains(c));
                if (inter >= 2 && queryChars.Count > 0)
                {
                    var cov = (double)inter / queryChars.Count;
                    if (cov >= 0.5) s = cov * 70.0 + entry.Level;
                }
            }

            if (s > 0)
                scored.Add((entry, s));
        }

        // 若未匹配到具体子条目但提及了并发症（如"流产后腹痛" / "完全性流产伴有并发症"），落到 "－并发于" 行（.8/.3/.9）或最后调整
        if (scored.Count == 0)
        {
            var fallback = snapshot.AbortionEntries.FirstOrDefault(e => e.CleanNameZh.Contains("并发于", StringComparison.Ordinal));
            if (fallback is not null)
                scored.Add((fallback, 78.0));
        }

        return scored.OrderByDescending(x => x.Score).ToList();
    }
}
