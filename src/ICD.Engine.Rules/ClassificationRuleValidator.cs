using System.Text.Json;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Rules;

/// <summary>
/// 分类表规则引擎（V2.1 第八章：内置 5 条示范规则 + 数据库规则融合 + .9 复核状态机 + RulePending 兜底）。
/// </summary>
public sealed class ClassificationRuleValidator : IClassificationRuleValidator
{
    public static readonly IReadOnlyList<ClassificationRuleRuntime> BuiltInDemoRules = new List<ClassificationRuleRuntime>
    {
        new(
            "RULE-EXCL1-A414-001",
            "无败血症禁止选用A41.4",
            "Excludes1",
            "A41.4",
            """{"all":[{"hasCode":"A41.4"},{"not":{"hasEntity":{"dimension":"CoreDisease","valueIn":["败血症","脓毒症"]}}}]}""",
            """{"rejectCode":"A41.4","setRuleStatus":"Failed","emitMessage":"诊断未包含败血症/脓毒症核心病变，严禁因病原体为厌氧菌而输出A41.4"}""",
            10,
            "ICD-10第一卷-败血症适用前置条件规则"),

        new(
            "RULE-EXCL1-T887-001",
            "药物过量禁止归入T88.7",
            "Excludes1",
            "T88.7",
            """{"all":[{"hasCode":"T88.7"},{"hasEntity":{"dimension":"Etiology","valueIn":["过量","药物过量","中毒"]}}]}""",
            """{"rejectCode":"T88.7","setRuleStatus":"Failed","emitMessage":"T88.7仅适用于恰当使用正确药物的有害效应；诊断明确为过量(Overdose)，硬性排除T88.7并收束至T50.9/第19章药物中毒及第20章外因待核验"}""",
            15,
            "ICD-10第一卷-T88.7与第19章药物过量/中毒区分规则"),

        new(
            "RULE-SPEC-A049-001",
            "A04.9与A04.8具体性复核",
            "SpecificityReview",
            "A04.9",
            """{"all":[{"hasCode":"A04.9"},{"hasEntity":{"dimension":"Pathogen","valueIn":["厌氧菌"]}}]}""",
            """{"setRuleStatus":"ManualReviewRequired","suggestMoreSpecific":{"candidateCode":"A04.8","requireEvidence":"需核验厌氧菌是否归入A04.8特指细菌性肠道感染定义及是否缺少具体菌种"},"forbidAutoReplaceDot9ToDot8":true,"emitMessage":"命中.9编码A04.9：检测到病原体类别[厌氧菌]，但缺少具体菌种；A04.8作为待核验候选保留，禁止机械替换.9"}""",
            40,
            "ICD-10第一卷-A04类目示范复核规则"),

        new(
            "RULE-ADD-U898-001",
            "单耐药未指明具体药物禁止确认U89.8",
            "UseAdditionalCode",
            "U89.8",
            """{"all":[{"hasCode":"U89.8"},{"hasAssertion":{"dimension":"DrugResistance","status":"PresentPositive"}},{"missingSpecificDrug":true}]}""",
            """{"setRuleStatus":"RulePending","downgradeToConditional":true,"emitMessage":"诊断仅说明单耐药而未指明具体抗结核/抗菌药物名称，U89.8不能作为已确认附加码，保留为待核验/需补充具体药物"}""",
            50,
            "ICD-10第一卷-U89耐药菌株附加编码示范规则"),

        new(
            "RULE-COMB-PENDING-001",
            "跨主导词多编码组合规则缺失兜底",
            "Combination",
            "T81.4+B00.9",
            """{"all":[{"hasCode":"T81.4"},{"hasCode":"B00.9"}]}""",
            """{"setRuleStatus":"RulePending","emitMessage":"存在跨主导词多编码组合候选，第一卷官方组合/顺序规则尚未加载，标记RulePending待分类规则核验"}""",
            70,
            "Phase1-组合与顺序规则缺省护栏")
    };

    public IReadOnlyList<SubcategoryCandidateGroup> ValidateAndEnrich(
        IReadOnlyList<SubcategoryCandidateGroup> groups,
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        bool requireRuleValidation)
    {
        // 合并数据库规则与内置示范规则（按 RuleCode 去重，DB 优先）
        var rules = snapshot.ActiveRules.ToList();
        var existingCodes = rules.Select(r => r.RuleCode).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var demo in BuiltInDemoRules)
        {
            if (!existingCodes.Contains(demo.RuleCode)) rules.Add(demo);
        }
        rules = rules.OrderBy(r => r.Priority).ToList();

        var allCandidateCodes = groups
            .Where(g => g.DecisionStatus != CandidateDecisionStatus.SemanticConflict)
            .Select(g => g.SubcategoryCode)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var updated = new List<SubcategoryCandidateGroup>(groups.Count);

        foreach (var g in groups)
        {
            var matchedRules = new List<string>();
            var ruleMsgs = new List<string>();
            var ruleStatus = RuleValidationStatus.Passed;
            var decisionStatus = g.DecisionStatus;
            var specReview = g.SpecificityReview;

            // 若当前组已经是 SemanticConflict（如 42744->42745），不参与放行
            if (decisionStatus == CandidateDecisionStatus.SemanticConflict)
            {
                updated.Add(g);
                continue;
            }

            foreach (var rule in rules)
            {
                if (!IsRuleApplicable(rule.TargetCodeExpr, g.SubcategoryCode, allCandidateCodes))
                    continue;

                if (!JsonRuleDslEvaluator.EvaluateCondition(rule.ConditionJson, g.SubcategoryCode, allCandidateCodes, parseResult))
                    continue;

                matchedRules.Add(rule.RuleCode);
                using var actDoc = JsonDocument.Parse(rule.ActionJson);
                var act = actDoc.RootElement;

                if (act.TryGetProperty("emitMessage", out var msgEl))
                    ruleMsgs.Add(msgEl.GetString()!);

                if (act.TryGetProperty("rejectCode", out var rejEl) &&
                    string.Equals(rejEl.GetString(), g.SubcategoryCode, StringComparison.OrdinalIgnoreCase))
                {
                    ruleStatus = RuleValidationStatus.Failed;
                    decisionStatus = CandidateDecisionStatus.RejectedByRule;
                    break;
                }

                if (rule.RuleType == "SpecificityReview")
                {
                    var suggested = act.TryGetProperty("suggestMoreSpecific", out var sugEl) && sugEl.TryGetProperty("candidateCode", out var cEl)
                        ? cEl.GetString()
                        : null;
                    specReview = new SpecificityReviewDto(
                        true,
                        "ManualReviewRequired_ForbidAutoDot9ToDot8",
                        suggested,
                        ruleMsgs.LastOrDefault());
                }

                if (act.TryGetProperty("setRuleStatus", out var stEl) &&
                    Enum.TryParse<RuleValidationStatus>(stEl.GetString(), out var parsedSt))
                {
                    if (parsedSt == RuleValidationStatus.RulePending && ruleStatus != RuleValidationStatus.Failed)
                    {
                        ruleStatus = RuleValidationStatus.RulePending;
                        decisionStatus = CandidateDecisionStatus.RulePending;
                    }
                    else if (parsedSt == RuleValidationStatus.ManualReviewRequired && ruleStatus == RuleValidationStatus.Passed)
                    {
                        ruleStatus = RuleValidationStatus.ManualReviewRequired;
                    }
                }
            }

            // 通用 .9 具体性复核状态机（未配置特定规则的 .9 码如 T50.9 / A03.9）
            if (decisionStatus != CandidateDecisionStatus.RejectedByRule &&
                g.SubcategoryCode.EndsWith(".9", StringComparison.Ordinal) &&
                !specReview.Triggered)
            {
                specReview = RunGenericDot9Review(g, parseResult);
            }

            // 第 19 章药物过量/中毒 (T36-T50) 强制检查第 20 章外因编码要求 -> RulePending
            if (decisionStatus != CandidateDecisionStatus.RejectedByRule &&
                g.SubcategoryCode == "T50.9" &&
                parseResult.Entities.Any(e => e.NormalizedValue == "过量"))
            {
                ruleStatus = RuleValidationStatus.RulePending;
                decisionStatus = CandidateDecisionStatus.RulePending;
                ruleMsgs.Add("T50.9属于第19章药物中毒，按规则需附加第20章外因编码（X44.-/X64.-/Y14.-），当前诊断未指明具体药物名称、过量意图及发生场所，标记RulePending。");
            }

            // 全局组合编码 RulePending 兜底（若存在>=2个有效核心编码组且均非已审组合规则覆盖）
            if (requireRuleValidation &&
                decisionStatus != CandidateDecisionStatus.RejectedByRule &&
                allCandidateCodes.Count >= 2 &&
                ruleStatus == RuleValidationStatus.Passed)
            {
                var hasDistinctDiseaseRoots = groups.Count(x =>
                    x.DecisionStatus is not (CandidateDecisionStatus.SemanticConflict
                        or CandidateDecisionStatus.RejectedByRule
                        or CandidateDecisionStatus.PartialPathMatch) &&
                    x.SubcategoryCode != "H59.9") >= 2;
                var hasMultiComponentRel = parseResult.Relations.Any(r =>
                    r.RelationType is "COMPLICATED_BY" or "ACCOMPANIED_BY" or "LOCATED_AT_WOUND" or "HAS_RESISTANCE");
                // 若如 TC-STD-007 (A15.0 vs A15.2 歧义二选一) 或 TC-STD-005 (A04.9 vs A04.8 .9复核) 则维持 MultipleCodeCandidates/ManualReview；若是跨成分组合则统一标 RulePending
                if (hasDistinctDiseaseRoots && hasMultiComponentRel &&
                    (decisionStatus != CandidateDecisionStatus.ConditionalCandidate ||
                     parseResult.Relations.Any(r => r.RelationType is "COMPLICATED_BY" or "ACCOMPANIED_BY")))
                {
                    ruleStatus = RuleValidationStatus.RulePending;
                    decisionStatus = CandidateDecisionStatus.RulePending;
                    ruleMsgs.Add("存在多实体/多编码组合候选且无已审核第一卷组合/顺序规则覆盖，标记RulePending。");
                }
            }

            updated.Add(g with
            {
                DecisionStatus = decisionStatus,
                RuleValidation = new RuleValidationResultDto(ruleStatus, matchedRules, ruleMsgs),
                SpecificityReview = specReview
            });
        }

        return updated;
    }

    private static bool IsRuleApplicable(string targetCodeExpr, string currentSubcat, IReadOnlySet<string> allCodes)
    {
        foreach (var expr in targetCodeExpr.Split('|', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (expr.Contains('+'))
            {
                var parts = expr.Split('+', StringSplitOptions.TrimEntries);
                if (parts.Contains(currentSubcat, StringComparer.OrdinalIgnoreCase) &&
                    parts.All(p => allCodes.Contains(p)))
                    return true;
            }
            else if (expr.Equals(currentSubcat, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static SpecificityReviewDto RunGenericDot9Review(SubcategoryCandidateGroup g, DiagnosisParseResult parse)
    {
        if (g.SubcategoryCode == "A00.9" &&
            parse.Entities.Any(e => e.CanonicalConceptId == "SEROGROUP_O1") &&
            parse.Entities.All(e => e.CanonicalConceptId is not ("BIOVAR_CLASSICAL" or "BIOVAR_ELTOR")))
        {
            return new SpecificityReviewDto(
                true,
                "RetainDot9_MissingCholeraBiovar",
                "A00.0 / A00.1",
                "已命中[15889:由于01群霍乱弧菌] A00.9，但诊断未指明具体生物型(Biovar=NotMentioned)，暂保留A00.9；请核查临床或检验记录以区分A00.0(古典/霍乱生物型)或A00.1(埃尔托生物型)。");
        }
        if (g.SubcategoryCode == "T50.9")
        {
            return new SpecificityReviewDto(
                true,
                "RetainDot9_MissingDrugName",
                null,
                "命中.9未特指编码T50.9：因诊断未指明具体药物名称，暂保留T50.9；外部专业表提示需结合《药物和化学制剂表》细化。");
        }
        if (g.SubcategoryCode == "A03.9")
        {
            return new SpecificityReviewDto(
                true,
                "RetainDot9_MissingShigellaSpecies",
                "A03.0-A03.3",
                "命中.9未特指编码A03.9：诊断未提供志贺菌具体血清群（A/B/C/D族），保留A03.9待进一步细化或进临床版下钻。");
        }
        return new SpecificityReviewDto(
            true,
            "RetainDot9_NoSpecificRuleTriggered",
            null,
            $"已对{g.SubcategoryCode}执行.9具体性复核，暂无足够官方依据转为.8或更具体子码。");
    }
}
