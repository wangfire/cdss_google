using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Application.Services;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Matching;

/// <summary>
/// Stage 2：国家临床版 2.0 受控下钻（锁定第一段亚目码范围）+ 同3位类目只读交叉印证。
/// </summary>
public sealed class ClinicalCodeDrillDownService : IClinicalCodeDrillDownService
{
    public (IReadOnlyList<SubcategoryCandidateGroup> EnrichedGroups,
            IReadOnlyList<ClinicalCrossCheckAlertDto> CrossCheckAlerts,
            IReadOnlyList<string> FinalUnmappedModifiers) DrillDown(
        IReadOnlyList<SubcategoryCandidateGroup> validatedGroups,
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        bool enableDrillDown,
        bool enableCrossCheckAlert)
    {
        var alerts = new List<ClinicalCrossCheckAlertDto>();
        var consumedUnmapped = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        if (!enableDrillDown || snapshot.ClinicalBySubcategory.Count == 0)
        {
            return (validatedGroups, alerts, parseResult.UnmappedModifiers);
        }

        var diagFeatures = BuildDiagnosisFeatures(parseResult, snapshot);
        var updated = new List<SubcategoryCandidateGroup>(validatedGroups.Count);

        foreach (var group in validatedGroups)
        {
            if (group.DecisionStatus is CandidateDecisionStatus.RejectedByRule or CandidateDecisionStatus.SemanticConflict)
            {
                updated.Add(group);
                continue;
            }

            if (!snapshot.ClinicalBySubcategory.TryGetValue(group.SubcategoryCode, out var clinList) || clinList.IsDefaultOrEmpty)
            {
                if ((group.IsIncomplete || !group.SubcategoryCode.Contains('.', StringComparison.Ordinal)) &&
                    snapshot.ClinicalByCategory3.TryGetValue(group.Category3Prefix, out var cat3List) &&
                    !cat3List.IsDefaultOrEmpty)
                {
                    clinList = cat3List;
                }
                else
                {
                    updated.Add(group);
                    continue;
                }
            }

            var scored = new List<(ClinicalCodeRuntime Code, double Score, string MatchType, List<string> ConsumedMods)>();

            foreach (var clin in clinList)
            {
                // 第一卷只确认主码时，不允许下钻补入未经证实的星号码。
                if ((clin.IsDaggerStar || !string.IsNullOrEmpty(clin.SecondaryCode)) &&
                    group.ValidatedPaths.Any(v => v.Path.PathChannel == VolumeOneInfectionReview.Channel)) continue;
                if (HasClinicalAttributeConflict(clin, parseResult))
                    continue;

                var (score, matchType, matchedMods) = ScoreClinicalMatch(clin, group, parseResult, diagFeatures);
                if (score > 0)
                    scored.Add((clin, score, matchType, matchedMods));
            }

            // 兜底：若该亚目下无具体修饰词匹配项，取标准亚目基础码（如 .000 / .900 / .x00）
            if (scored.Count == 0)
            {
                var baselineExact = group.SubcategoryCode.Contains('.', StringComparison.Ordinal)
                    ? group.SubcategoryCode + "00"
                    : group.SubcategoryCode + ".x00";
                foreach (var clin in clinList.Where(c => !HasClinicalAttributeConflict(c, parseResult)))
                {
                    if (clin.PrimaryCode.Equals(baselineExact, StringComparison.OrdinalIgnoreCase) ||
                        clin.PrimaryCode.EndsWith("000", StringComparison.Ordinal) ||
                        clin.PrimaryCode.EndsWith("x00", StringComparison.OrdinalIgnoreCase) ||
                        clin.DiseaseName.Contains("未特指", StringComparison.Ordinal))
                    {
                        scored.Add((clin, 1.0, "SubcategoryBaselineFallback", new List<string>()));
                    }
                }
            }

            // 只为明确的单类目范围提供建议。先查全部精确全名，不能让星号过滤或 Top5 截断掩盖歧义。
            string? suggested = null;
            if (group.IsIncomplete && group.SubcategoryCode == group.Category3Prefix + ".-" &&
                group.DecisionStatus is CandidateDecisionStatus.ExactPathMatch or CandidateDecisionStatus.MultiPathSameCode
                    or CandidateDecisionStatus.ConditionalCandidate or CandidateDecisionStatus.RulePending)
            {
                var exact = scored.Where(s => s.MatchType == "ExactClinicalMatch").Select(s => s.Code).ToArray();
                if (exact is [var only] && only.Category3Prefix == group.Category3Prefix &&
                    only.SubcategoryPrefix.Length == 5 && only.SubcategoryPrefix.StartsWith(group.Category3Prefix + ".", StringComparison.Ordinal) &&
                    char.IsAsciiDigit(only.SubcategoryPrefix[4]) && only.IsDaggerStar == group.IsDaggerStar &&
                    (!group.IsDaggerStar || IsExactStarMatch(only, group)))
                    suggested = only.SubcategoryPrefix;
            }

            // 若 Stage 1 为关联双重编码组（如 A02.2† N16.0*）且存在同星号命中，保留 ExactClinicalMatch 与星号一致词条，剔除不同星号非全名杂项
            if (group.IsDaggerStar && !string.IsNullOrWhiteSpace(group.SecondaryCode))
            {
                var hasStarMatched = scored.Any(s => IsExactStarMatch(s.Code, group));
                if (hasStarMatched)
                {
                    scored = scored
                        .Where(s => s.MatchType == "ExactClinicalMatch" || IsExactStarMatch(s.Code, group))
                        .ToList();
                }
            }

            var topClin = scored
                .OrderByDescending(s => s.Score)
                .ThenBy(s => s.Code.FullDiagnosisCode.Length)
                .ThenBy(s => s.Code.FullDiagnosisCode, StringComparer.Ordinal)
                .Take(5)
                .Select(s =>
                {
                    foreach (var m in s.ConsumedMods) consumedUnmapped.Add(m);
                    return new ClinicalV2CandidateDto(
                        s.Code.FullDiagnosisCode,
                        s.Code.DiseaseName,
                        s.MatchType,
                        s.ConsumedMods,
                        group.DecisionStatus);
                })
                .ToList();

            var clinConf = topClin.Count > 0 ? Math.Min(0.99m, (decimal)(scored.Max(s => s.Score) / 100.0)) : 0m;

            updated.Add(group with
            {
                ClinicalV2Candidates = topClin,
                ClinicalDrillDownConfidence = clinConf,
                SuggestedRangeSubcategory = suggested
            });
        }

        // 同 3 位类目只读交叉印证（绝不替代第一段结论，仅输出 Alert）
        if (enableCrossCheckAlert)
        {
            alerts.AddRange(RunCategory3CrossCheck(updated, parseResult, snapshot));
        }

        var finalUnmapped = parseResult.UnmappedModifiers
            .Where(u => !consumedUnmapped.Contains(u))
            .ToList();

        return (updated, alerts, finalUnmapped);
    }

    private static List<ClinicalCrossCheckAlertDto> RunCategory3CrossCheck(
        IReadOnlyList<SubcategoryCandidateGroup> groups,
        DiagnosisParseResult parse,
        IcdKnowledgeSnapshot snapshot)
    {
        var alerts = new List<ClinicalCrossCheckAlertDto>();
        var activePrimaryGroups = groups
            .Where(g => g.DecisionStatus is not (CandidateDecisionStatus.RejectedByRule
                or CandidateDecisionStatus.SemanticConflict
                or CandidateDecisionStatus.PartialPathMatch))
            .ToList();

        if (activePrimaryGroups.Count == 0)
            return alerts;

        // 单一主亚目已精确命中同名国临 V2.0 词条时，不再发出冗余交叉印证告警
        if (activePrimaryGroups.Count == 1 &&
            activePrimaryGroups[0].ClinicalV2Candidates.FirstOrDefault()?.MatchType == "ExactClinicalMatch")
        {
            return alerts;
        }

        var firstSubcats = activePrimaryGroups
            .Select(g => g.SubcategoryCode)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var cat3Set = activePrimaryGroups
            .Select(g => g.Category3Prefix)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        // 大肠杆菌致病类型（EPEC/ETEC/EHEC/EIEC/EAEC）可能在第一卷索引中因父子关系错挂而无法走通，
        // 导致主推落到泛化码（如 A49.8）或错误类目（如 A04.4）。
        // 此时应跨类目回查国临 V2.0 中对应的官方词条（如 A04.100 肠毒性大肠杆菌感染），
        // 以待核验候选 + 交叉印证告警的形式暴露，而不是静默丢弃。
        alerts.AddRange(RunEcoliSerotypeCrossCheck(groups, parse, snapshot));

        // 跨类目国临 V2.0 全名精确词条只读交叉印证（如 TC-STD-027 抗生素相关性肠炎 -> A04.700x002）
        alerts.AddRange(RunCrossCategoryExactTermCrossCheck(parse, snapshot, firstSubcats, alerts));

        // 已由父链核实的分型也是必要证据，不能只凭重叠的病名和属名推荐其他种。
        var coreTokens = parse.Entities
            .Where(e => e.Source == "index-pathogen-subtype" ||
                        (e.Source != "semantic-inference" &&
                         e.Dimension is "CoreDisease" or "Pathogen" or "PathogenSubtype" or "NeonatalContext" or "AnatomicalSite"))
            .Select(e => e.SurfaceText)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        if (coreTokens.Count < 2) return alerts;

        foreach (var cat3 in cat3Set)
        {
            if (!snapshot.ClinicalByCategory3.TryGetValue(cat3, out var catList) || catList.IsDefaultOrEmpty)
                continue;

            foreach (var clin in catList)
            {
                if (HasClinicalAttributeConflict(clin, parse))
                    continue;

                var isOtherSubcat = !firstSubcats.Contains(clin.SubcategoryPrefix);
                var isCombinationInSameCat = activePrimaryGroups.Count >= 2 && clin.CleanDiseaseName.Equals(parse.NormalizedText, StringComparison.OrdinalIgnoreCase);

                // 只看跨亚目更高覆盖词条，或多编码组合下同类目精确合并词条（如 A01.0 + J40 对应 A01.000x012 伤寒并发支气管炎）
                if (!isOtherSubcat && !isCombinationInSameCat)
                    continue;

                var hits = coreTokens.Count(t => clin.CleanDiseaseName.Contains(t, StringComparison.OrdinalIgnoreCase));
                if (hits == coreTokens.Count || clin.CleanDiseaseName.Equals(parse.NormalizedText, StringComparison.OrdinalIgnoreCase))
                {
                    alerts.Add(new ClinicalCrossCheckAlertDto(
                        isOtherSubcat ? "HigherCoverageInSameCategory3" : "CombinationTermInSameCategory3",
                        cat3,
                        clin.SubcategoryPrefix,
                        clin.FullDiagnosisCode,
                        clin.DiseaseName,
                        $"同3位类目[{cat3}]下临床版2.0存在高覆盖合并词条[{clin.FullDiagnosisCode} {clin.DiseaseName}]（涵盖{hits}/{coreTokens.Count}项核心要素），请结合分类规则或人工审核确认。"));
                    break;
                }
            }
        }

        return alerts;
    }

    /// <summary>
    /// 大肠杆菌致病类型的跨类目交叉印证。
    /// 当诊断明确给出致病类型（肠致病性/肠毒性/肠出血性/肠侵袭性/肠集合性）+ 大肠杆菌时，
    /// 无论第一卷索引能否走通，均在国临 V2.0 全库范围内回查对应官方词条，
    /// 以「外部分类资料支持、但第一卷路径未验证」的方式暴露给人工核验。
    /// </summary>
    private static List<ClinicalCrossCheckAlertDto> RunEcoliSerotypeCrossCheck(
        IReadOnlyList<SubcategoryCandidateGroup> groups,
        DiagnosisParseResult parse,
        IcdKnowledgeSnapshot snapshot)
    {
        var alerts = new List<ClinicalCrossCheckAlertDto>();

        var hasEcoli = parse.Entities.Any(e =>
            e.Dimension == "Pathogen" && e.NormalizedValue == "大肠杆菌" && e.Source != "semantic-inference");
        if (!hasEcoli)
            return alerts;

        var serotype = parse.Entities.FirstOrDefault(e =>
            e.Dimension == "PathogenSubtype" && e.Source != "semantic-inference" &&
            IsEcoliSerotypeName(e.NormalizedValue));
        if (serotype is null)
            return alerts;

        // 致病类型 → 国临 V2.0 官方词条关键片段（含同义命名，如 肠致病性 ↔ 肠道病原性 / 肠病原性）
        var serotypeTokens = serotype.NormalizedValue switch
        {
            "肠致病性" => new[] { "肠致病性", "肠道病原性", "肠病原性" },
            "肠毒性" => new[] { "肠毒性" },
            "肠出血性" => new[] { "肠出血性" },
            "肠侵袭性" => new[] { "肠侵袭性" },
            "肠集合性" => new[] { "肠集合性" },
            "肠粘附性" => new[] { "肠粘附性" },
            _ => Array.Empty<string>()
        };
        if (serotypeTokens.Length == 0)
            return alerts;

        var neonatal = parse.Entities.Any(e => e.Dimension == "NeonatalContext");

        foreach (var (cat3, catList) in snapshot.ClinicalByCategory3)
        {
            if (!cat3.StartsWith("A04", StringComparison.OrdinalIgnoreCase))
                continue;

            var matchedClinicals = catList
                .Where(clin =>
                    !HasClinicalAttributeConflict(clin, parse) &&
                    serotypeTokens.Any(tok => clin.CleanDiseaseName.Contains(tok, StringComparison.OrdinalIgnoreCase)) &&
                    clin.CleanDiseaseName.Contains("大肠杆菌", StringComparison.OrdinalIgnoreCase) &&
                    clin.CleanDiseaseName.Contains("新生儿", StringComparison.Ordinal) == neonatal)
                .OrderByDescending(clin => NormalizeForExactComparison(clin.CleanDiseaseName).Equals(NormalizeForExactComparison(parse.NormalizedText), StringComparison.OrdinalIgnoreCase) ? 1 : 0)
                .ThenByDescending(clin => parse.NormalizedText.Contains("肠炎", StringComparison.Ordinal) == clin.CleanDiseaseName.Contains("肠炎", StringComparison.Ordinal) ? 1 : 0)
                .ThenBy(clin => clin.FullDiagnosisCode.Length)
                .ToList();

            var bestClin = matchedClinicals.FirstOrDefault();
            if (bestClin is not null)
            {
                alerts.Add(new ClinicalCrossCheckAlertDto(
                    "EcoliSerotypeOfficialTerm",
                    cat3,
                    bestClin.SubcategoryPrefix,
                    bestClin.FullDiagnosisCode,
                    bestClin.DiseaseName,
                    $"诊断明确给出大肠杆菌致病类型[{serotype.NormalizedValue}]，国临V2.0官方词条[{bestClin.FullDiagnosisCode} {bestClin.DiseaseName}]与该致病类型标准名称一致；但第一卷索引中该分型节点挂在非大肠杆菌父节点下（如产气荚膜梭状芽胞杆菌/肠病毒），完整父子路径未经验证，请人工核验后确认。"));
            }
        }

        return alerts;
    }

    private static List<ClinicalCrossCheckAlertDto> RunCrossCategoryExactTermCrossCheck(
        DiagnosisParseResult parse,
        IcdKnowledgeSnapshot snapshot,
        HashSet<string> firstSubcats,
        List<ClinicalCrossCheckAlertDto> existingAlerts)
    {
        var alerts = new List<ClinicalCrossCheckAlertDto>();
        var targetNorm = NormalizeForExactComparison(parse.NormalizedText);
        if (string.IsNullOrWhiteSpace(targetNorm))
            return alerts;

        if (snapshot.ClinicalByNormalizedName.Count > 0)
        {
            if (snapshot.ClinicalByNormalizedName.TryGetValue(targetNorm, out var exactMatches))
            {
                foreach (var clin in exactMatches)
                {
                    if (firstSubcats.Contains(clin.SubcategoryPrefix))
                        continue;
                    if (HasClinicalAttributeConflict(clin, parse))
                        continue;
                    if (existingAlerts.Any(a => a.SuggestedClinicalCode.Equals(clin.FullDiagnosisCode, StringComparison.OrdinalIgnoreCase)))
                        continue;

                    alerts.Add(new ClinicalCrossCheckAlertDto(
                        "CrossCategoryExactClinicalTerm",
                        clin.Category3Prefix,
                        clin.SubcategoryPrefix,
                        clin.FullDiagnosisCode,
                        clin.DiseaseName,
                        $"国临V2.0收录与诊断完全同名的词条[{clin.FullDiagnosisCode} {clin.DiseaseName}]，但第一卷索引无对应直接路径，请结合临床实际人工核验，系统不自动替代第一段结论。"));
                }
            }

            return alerts;
        }

        foreach (var (cat3, catList) in snapshot.ClinicalByCategory3)
        {
            foreach (var clin in catList)
            {
                // 先做零分配/低开销长度与精确匹配校验，避免全库 3w+ 词条触发冲突检查拖慢延迟
                if (clin.CleanDiseaseName.Length != targetNorm.Length)
                    continue;
                if (!NormalizeForExactComparison(clin.CleanDiseaseName).Equals(targetNorm, StringComparison.OrdinalIgnoreCase))
                    continue;
                if (firstSubcats.Contains(clin.SubcategoryPrefix))
                    continue;
                if (HasClinicalAttributeConflict(clin, parse))
                    continue;
                if (existingAlerts.Any(a => a.SuggestedClinicalCode.Equals(clin.FullDiagnosisCode, StringComparison.OrdinalIgnoreCase)))
                    continue;

                alerts.Add(new ClinicalCrossCheckAlertDto(
                    "CrossCategoryExactClinicalTerm",
                    cat3,
                    clin.SubcategoryPrefix,
                    clin.FullDiagnosisCode,
                    clin.DiseaseName,
                    $"国临V2.0收录与诊断完全同名的词条[{clin.FullDiagnosisCode} {clin.DiseaseName}]，但第一卷索引无对应直接路径，请结合临床实际人工核验，系统不自动替代第一段结论。"));
            }
        }

        return alerts;
    }

    private static string NormalizeBrackets(string text)
        => string.IsNullOrEmpty(text) ? string.Empty : text.Replace('［', '[').Replace('］', ']');

    private static string NormalizeForExactComparison(string text)
        => string.IsNullOrEmpty(text) ? string.Empty : TestEvidenceExtractor.NormalizePunctuation(text);

    /// <summary>
    /// 判定是否为已知的大肠杆菌致病类型名称。
    /// </summary>
    private static bool IsEcoliSerotypeName(string? name)
        => name is "肠致病性" or "肠毒性" or "肠出血性" or "肠侵袭性" or "肠集合性" or "肠粘附性";

    private static readonly string[][] KnownPathogenSynonymGroups =
    [
        ["金黄色葡萄球菌", "葡萄球菌"],
        ["产气肠杆菌", "产气气杆菌", "产气杆菌"],
        ["铜绿假单胞菌", "绿脓杆菌", "假单胞菌"],
        ["变形杆菌"],
        ["厌氧菌"],
        ["吡邻单胞菌"],
        ["嗜水气单胞菌"],
        ["副溶血弧菌", "副溶血性弧菌"],
        ["艰难梭状芽孢杆菌", "难辨梭状芽孢杆菌", "难辨梭状芽胞杆菌", "艰难梭菌", "梭状芽胞杆菌", "梭状芽孢杆菌"],
        ["小肠结肠炎耶尔森菌", "小肠结肠耶尔森菌", "假结核耶尔森菌", "鼠疫耶尔森菌", "耶尔森菌"],
        ["大肠杆菌"],
        ["志贺菌", "志贺", "痢疾杆菌", "弗氏", "福氏", "波氏", "鲍氏", "宋内"],
        ["沙门菌", "鼠伤寒", "猪霍乱", "亚利桑那"],
        ["弯曲菌"],
        ["克雷伯", "肺炎杆菌"],
        ["不动杆菌"],
        ["肺炎链球菌", "链球菌"],
        ["肠球菌"],
        ["肉毒杆菌"],
        ["炭疽杆菌"],
        ["布氏菌", "布氏杆菌", "布鲁氏菌", "布鲁杆菌"],
        ["放线菌"],
        ["霍乱弧菌"],
        ["结核", "分枝杆菌"],
        ["疱疹"],
        ["肠病毒", "轮状病毒", "诺如病毒", "腺病毒", "星状病毒"]
    ];

    private static bool HasClinicalAttributeConflict(ClinicalCodeRuntime clin, DiagnosisParseResult parse)
    {
        var name = NormalizeBrackets(clin.CleanDiseaseName);

        // 非新生儿/婴儿语境下，过滤含「新生儿」的临床词条
        var hasNeonatal = parse.Entities.Any(e => e.Dimension == "NeonatalContext") ||
                          parse.NormalizedText.Contains("新生儿", StringComparison.Ordinal) ||
                          parse.NormalizedText.Contains("婴儿", StringComparison.Ordinal);
        if (!hasNeonatal && name.Contains("新生儿", StringComparison.Ordinal))
            return true;

        // 大肠杆菌互斥致病类型过滤（如诊断为肠致病性，过滤肠粘附性/肠毒性等）
        string[] ecoliSerotypes = ["肠致病性", "肠毒性", "肠出血性", "肠侵袭性", "肠集合性", "肠粘附性"];
        var diagSerotype = parse.Entities
            .FirstOrDefault(e => e.Dimension == "PathogenSubtype" && IsEcoliSerotypeName(e.NormalizedValue))
            ?.NormalizedValue;
        if (diagSerotype is not null &&
            ecoliSerotypes.Any(s => name.Contains(s, StringComparison.Ordinal) && !string.Equals(s, diagSerotype, StringComparison.Ordinal)))
            return true;

        // 异种病原体冲突过滤（诊断已明确具体病原体时，过滤含其他无关菌属的临床词条）
        var specificPathogenTokens = parse.Entities
            .Where(e => e.Dimension is "Pathogen" or "PathogenSubtype" &&
                        e.NormalizedValue is not ("细菌" or "细菌性"))
            .SelectMany(e => new[] { e.SurfaceText, e.NormalizedValue })
            .Where(t => !string.IsNullOrWhiteSpace(t))
            .ToList();
        if (specificPathogenTokens.Count > 0)
        {
            var activeGroups = new HashSet<int>();
            for (var gi = 0; gi < KnownPathogenSynonymGroups.Length; gi++)
            {
                var grp = KnownPathogenSynonymGroups[gi];
                if (specificPathogenTokens.Any(tok => grp.Any(k => tok.Contains(k, StringComparison.OrdinalIgnoreCase) || k.Contains(tok, StringComparison.OrdinalIgnoreCase))))
                {
                    activeGroups.Add(gi);
                }
            }

            if (activeGroups.Count > 0)
            {
                for (var gi = 0; gi < KnownPathogenSynonymGroups.Length; gi++)
                {
                    if (activeGroups.Contains(gi))
                        continue;

                    foreach (var kw in KnownPathogenSynonymGroups[gi])
                    {
                        if (name.Contains(kw, StringComparison.OrdinalIgnoreCase) &&
                            !parse.NormalizedText.Contains(kw, StringComparison.OrdinalIgnoreCase))
                        {
                            return true;
                        }
                    }
                }
            }
        }

        // 治疗史冲突（如 复治 vs 初治）
        var isRetreat = parse.Entities.Any(e => e.SurfaceText == "复治");
        var isInitial = parse.Entities.Any(e => e.SurfaceText == "初治");
        if (isRetreat && name.Contains("初治", StringComparison.Ordinal)) return true;
        if (isInitial && name.Contains("复治", StringComparison.Ordinal)) return true;

        // 检查画像双向冲突判定（基于预解析 ClinicalCodeRuntime.TestEvidences，消除手写字符串补丁）
        if (HasTestEvidenceConflict(parse.TestEvidences, clin.TestEvidences, clin.CleanDiseaseName, clin.FullDiagnosisCode))
            return true;

        // 未提及的重治疗/耐药/复合检查修饰词过滤（避免 肺结核(显微镜检证实) 带出 初治/单耐药/涂阴培阳 等无关词条）
        string[] heavyModifiers = ["初治", "复治", "单耐药", "多耐药", "广泛耐药", "耐多药", "药物敏感", "涂阴培阳", "涂阳培阳", "涂阴培阴"];
        foreach (var hm in heavyModifiers)
        {
            if (name.Contains(hm, StringComparison.Ordinal) &&
                !parse.NormalizedText.Contains(hm, StringComparison.Ordinal))
                return true;
        }

        // 肺结核互斥形态学过滤（如已明确 干酪性/增殖型，排除 空洞型/浸润型 等其他形态）
        if (clin.Category3Prefix is "A15" or "A16" or "A19")
        {
            string[] tbMorphs = ["空洞型", "浸润型", "增殖型", "干酪性", "肺结核瘤", "结核瘤", "纤维变性"];
            var mentionedMorphs = tbMorphs.Where(m => parse.NormalizedText.Contains(m, StringComparison.Ordinal)).ToList();
            if (mentionedMorphs.Count > 0 &&
                tbMorphs.Any(m => name.Contains(m, StringComparison.Ordinal) &&
                                  !mentionedMorphs.Any(mm => mm.Contains(m, StringComparison.Ordinal) || m.Contains(mm, StringComparison.Ordinal))))
            {
                return true;
            }
        }

        // 具体药类毒素词条排除（如未提酸化剂/免疫球蛋白等）
        if (clin.SubcategoryPrefix == "T50.9" && clin.FullDiagnosisCode != "T50.900" && clin.FullDiagnosisCode != "T50.900x001")
        {
            var topic = name.Replace("中毒", string.Empty, StringComparison.Ordinal);
            if (!string.IsNullOrWhiteSpace(topic) && !parse.NormalizedText.Contains(topic, StringComparison.OrdinalIgnoreCase))
                return true;
        }

        // 其他具体化学物/非诊断核心物排除
        return false;
    }

    private static (double Score, string MatchType, List<string> ConsumedMods) ScoreClinicalMatch(
        ClinicalCodeRuntime clin,
        SubcategoryCandidateGroup group,
        DiagnosisParseResult parse,
        List<string> diagFeatures)
    {
        var name = NormalizeBrackets(clin.CleanDiseaseName);
        var consumedMods = new List<string>();
        var isExactStarMatch = IsExactStarMatch(clin, group);

        // 1. 全名精确匹配（如 猪霍乱沙门菌肠炎 / 白内障术后玻璃体综合征 / 结核性肺炎，细胞学(组织学)(-)）
        if (NormalizeForExactComparison(clin.CleanDiseaseName).Equals(NormalizeForExactComparison(parse.NormalizedText), StringComparison.OrdinalIgnoreCase))
        {
            consumedMods.AddRange(parse.UnmappedModifiers);
            return (isExactStarMatch ? 110.0 : 100.0, "ExactClinicalMatch", consumedMods);
        }

        double score = 0;

        // 2. 消费未映射临床修饰词（如 增殖型 / 慢性 / 隐匿型 / 干酪性）
        foreach (var mod in parse.UnmappedModifiers)
        {
            if (name.Contains(mod, StringComparison.OrdinalIgnoreCase))
            {
                score += 25.0;
                consumedMods.Add(mod);
            }
        }

        // 2b. 临床提取词元重合与字符贴合度辅助（同一亚目下优先匹配贴合原诊断词句的词条，如 肿瘤部位/药物/外因/流产扩展编码）
        if (!clin.ExtractedTokens.IsDefaultOrEmpty)
        {
            foreach (var tok in clin.ExtractedTokens)
            {
                if (tok.Length >= 2 && parse.NormalizedText.Contains(tok, StringComparison.OrdinalIgnoreCase))
                    score += 12.0;
            }
        }

        // 3. 消费核心要素与检查证据（特指菌种/病原体亚型 PathogenSubtype 赋予高于属名泛化码的权重）
        foreach (var feat in diagFeatures)
        {
            if (name.Contains(feat, StringComparison.OrdinalIgnoreCase))
                score += 10.0;
        }
        foreach (var sub in parse.Entities.Where(e => e.Dimension == "PathogenSubtype" && e.Source != "semantic-inference"))
        {
            if ((!string.IsNullOrWhiteSpace(sub.NormalizedValue) && name.Contains(sub.NormalizedValue, StringComparison.OrdinalIgnoreCase)) ||
                (!string.IsNullOrWhiteSpace(sub.SurfaceText) && name.Contains(sub.SurfaceText, StringComparison.OrdinalIgnoreCase)))
            {
                score += 15.0;
            }
        }

        // 对包含诊断未提及的额外特定合并病变（如 积液/裂开/瘘/败血症）做轻微降权，避免压过精准匹配词
        foreach (var extraLesion in new[] { "积液", "裂开", "瘘", "脓毒", "坏死" })
        {
            if (name.Contains(extraLesion, StringComparison.Ordinal) &&
                !parse.NormalizedText.Contains(extraLesion, StringComparison.Ordinal))
            {
                score -= 5.0;
            }
        }

        // 诊断未提及某项特定结核形态/肺部并发症（如 空洞型/浸润型/增殖型/干酪性/肺炎/气胸/支气管扩张等）时，对含该表现的词条降权，让基线码居前
        if (clin.Category3Prefix is "A15" or "A16" or "A19")
        {
            string[] tbSpecificFeatures = ["空洞型", "浸润型", "增殖型", "干酪性", "肺结核瘤", "结核瘤", "纤维变性", "肺炎", "气胸", "支气管扩张"];
            if (tbSpecificFeatures.Any(m => name.Contains(m, StringComparison.Ordinal) &&
                                            !parse.NormalizedText.Contains(m, StringComparison.Ordinal)))
            {
                score -= 20.0;
            }
        }

        // 4. 通用检验画像匹配（按 MethodType 精确匹配及大类兼容性统一打分）
        score += ScoreTestProfileOverlap(parse.TestEvidences, clin.TestEvidences, clin.CleanDiseaseName);

        // 5. 若为未特指药物中毒/普通药物中毒，精确给予基础匹配分
        if (group.SubcategoryCode == "T50.9" && clin.FullDiagnosisCode is "T50.900" or "T50.900x001")
            score += clin.FullDiagnosisCode == "T50.900" ? 25.0 : 22.0;

        // 惩罚：若临床版名称中出现了诊断未提及的多余分型词（例如诊断仅写“葡萄球菌食物中毒”，而“食物媒介的葡萄球菌性食物中毒”含额外修饰字或一般基础码）
        if (clin.FullDiagnosisCode.EndsWith("000", StringComparison.Ordinal) && score > 0)
            score += 1.0;

        if (isExactStarMatch && score > 0)
            score += 20.0;

        // 防止部分匹配特征累加超过 ExactClinicalMatch (100 / 110) 反杀全名精确词条
        var maxPartialScore = isExactStarMatch ? 98.0 : 95.0;
        if (score > maxPartialScore)
            score = maxPartialScore;

        var matchType = consumedMods.Count > 0
            ? "ConsumedUnmappedModifier"
            : (score >= 20.0 ? "FeatureMatched" : "SubcategoryMatched");

        return (score, matchType, consumedMods);
    }

    private static IReadOnlyList<ParsedTestEvidence> ResolveClinTests(
        System.Collections.Immutable.ImmutableArray<ParsedTestEvidence> clinTests,
        string cleanName)
        => clinTests.IsDefault ? TestEvidenceExtractor.Extract(cleanName).Evidences : clinTests;

    private static bool HasTestEvidenceConflict(
        IReadOnlyList<ParsedTestEvidence> diagTests,
        System.Collections.Immutable.ImmutableArray<ParsedTestEvidence> clinTests,
        string cleanName,
        string fullCode)
    {
        var clinExplicit = ResolveClinTests(clinTests, cleanName)
            .Where(t => t.Status != ClinicalAssertionStatus.NotMentioned)
            .ToList();
        if (clinExplicit.Count == 0)
            return false;

        var diagExplicit = diagTests
            .Where(t => t.Status != ClinicalAssertionStatus.NotMentioned)
            .ToList();

        // 1. 同检验方法极性直接冲突
        foreach (var ce in clinExplicit)
        {
            if (diagExplicit.Any(de => de.TestType == ce.TestType && de.Status != ce.Status))
                return true;
        }

        // 2. 诊断未提及痰涂片阳性或模糊显微镜检时，禁止带出显式痰涂片阳性词条
        var hasSmearOrMicroPos = diagExplicit.Any(de =>
            de.Status == ClinicalAssertionStatus.PresentPositive &&
            de.TestType is "SputumSmear" or "MicroscopyUnspecified");
        if (!hasSmearOrMicroPos && clinExplicit.Any(ce =>
                ce.TestType == "SputumSmear" && ce.Status == ClinicalAssertionStatus.PresentPositive))
            return true;

        // 3. 明确具体检验方法双向互斥（如 细胞学(组织学)(-) vs 痰镜检(-)/痰培养(-)/病理(-)，病理(+) vs 细菌学(+)）
        if (diagExplicit.Count > 0 && diagExplicit.All(de => de.TestType != "MicroscopyUnspecified"))
        {
            var hasExactOverlap = clinExplicit.Any(ce =>
                diagExplicit.Any(de => de.TestType == ce.TestType && de.Status == ce.Status));
            if (!hasExactOverlap)
            {
                var compatibleBaseline = fullCode.EndsWith("000", StringComparison.Ordinal) &&
                    clinExplicit.Any(ce => diagExplicit.Any(de =>
                        de.Status == ce.Status &&
                        TestEvidenceTaxonomy.GetCategory(de.TestType) == TestEvidenceTaxonomy.GetCategory(ce.TestType)));
                var compatibleGenericBact = clinExplicit.Any(ce =>
                    ce.TestType == "Bacteriology" &&
                    diagExplicit.Any(de =>
                        de.Status == ce.Status &&
                        TestEvidenceTaxonomy.GetCategory(de.TestType) == TestEvidenceCategories.Bacteriology));

                if (!compatibleBaseline && !compatibleGenericBact)
                    return true;
            }
        }

        return false;
    }

    private static double ScoreTestProfileOverlap(
        IReadOnlyList<ParsedTestEvidence> diagTests,
        System.Collections.Immutable.ImmutableArray<ParsedTestEvidence> clinTests,
        string cleanName)
    {
        var diagExplicit = diagTests.Where(t => t.Status != ClinicalAssertionStatus.NotMentioned).ToList();
        var clinExplicit = ResolveClinTests(clinTests, cleanName).Where(t => t.Status != ClinicalAssertionStatus.NotMentioned).ToList();
        if (diagExplicit.Count == 0 || clinExplicit.Count == 0)
            return 0;

        double bonus = 0;
        foreach (var ce in clinExplicit)
        {
            if (diagExplicit.Any(de => de.TestType == ce.TestType && de.Status == ce.Status))
            {
                bonus += 25.0;
            }
            else if (diagExplicit.Any(de =>
                         de.Status == ce.Status &&
                         TestEvidenceTaxonomy.GetCategory(de.TestType) == TestEvidenceTaxonomy.GetCategory(ce.TestType) &&
                         TestEvidenceTaxonomy.GetCategory(ce.TestType) != TestEvidenceCategories.Unknown))
            {
                bonus += 15.0;
            }
        }

        return bonus;
    }

    private static bool IsExactStarMatch(ClinicalCodeRuntime clin, SubcategoryCandidateGroup group)
        => group.IsDaggerStar &&
           !string.IsNullOrWhiteSpace(group.SecondaryCode) &&
           clin.IsDaggerStar &&
           !string.IsNullOrWhiteSpace(clin.SecondaryCode) &&
           string.Equals(
               clin.SecondaryCode.Trim().TrimEnd('*'),
               group.SecondaryCode.Trim().TrimEnd('*'),
               StringComparison.OrdinalIgnoreCase);

    private static List<string> BuildDiagnosisFeatures(DiagnosisParseResult parse, IcdKnowledgeSnapshot snapshot)
    {
        var list = new List<string>();
        foreach (var e in parse.Entities.Where(e => e.Status != ClinicalAssertionStatus.PresentNegative))
        {
            list.Add(e.SurfaceText);
            if (!string.Equals(e.NormalizedValue, e.SurfaceText, StringComparison.Ordinal))
                list.Add(e.NormalizedValue);

            if (e.Dimension is "Pathogen" or "PathogenSubtype")
            {
                foreach (var syn in IndexMatchSynonymHelper.ExpandForIndexSearch(e.NormalizedValue, snapshot))
                    list.Add(syn);
                foreach (var syn in IndexMatchSynonymHelper.ExpandForIndexSearch(e.SurfaceText, snapshot))
                    list.Add(syn);
            }

            if (e.SurfaceText is "手术切口" or "手术切口感染") { list.Add("切口"); }
            if (e.SurfaceText is "手术伤口" or "手术伤口感染") { list.Add("伤口"); list.Add("伤口感染"); }
            if (e.SurfaceText is "操作后") { list.Add("手术后"); }
            if (e.SurfaceText is "手术后" or "术后") { list.Add("操作后"); }
        }
        return list.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
}
