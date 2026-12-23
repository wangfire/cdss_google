using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;

namespace ICD.Engine.Matching;

/// <summary>
/// Phase 2 多策略路由器：
/// 按 流产(O03-O08) → 药物与化学制剂(T36-T65/Y40-Y59) → 肿瘤(C00-D48) → 损伤外部原因(V01-Y98) → 普通索引(COMMON_ICD)
/// 进行精准路由，并返回有序候选策略列表（末尾均安全附带 COMMON_ICD 回退）。
/// </summary>
public sealed class StrategyRouter : IStrategyRouter, IStrategyFallbackLookup
{
    private static readonly string[] AbortionExclusions =
        ["稽留流产", "先兆流产", "流产先兆", "习惯性流产", "复发性流产", "流产史", "死胎", "胚胎停育"];

    private static readonly string[] NonDrugPoisoningExclusions =
    [
        "酸中毒", "碱中毒", "酮症酸中毒", "乳酸性酸中毒", "高氯性",
        "脓毒", "毒血症", "菌血症", "毒症", "甲状腺毒症", "妊娠中毒",
        "中毒性巨结肠", "中毒型", "中毒性休克", "中毒性脑病", "中毒性心肌炎",
        "中毒性肝炎", "中毒性肾病", "中毒性表皮", "食物中毒"
    ];

    private static readonly string[] NonNeoplasmExclusions =
    [
        "结核瘤", "肉芽肿", "血肿", "水肿", "脓肿", "动脉瘤", "静脉瘤", "假瘤", "假性肿瘤",
        "副肿瘤", "骨疣", "骨软骨疣", "囊肿", "脂肪沉积", "黄色瘤", "淀粉样瘤"
    ];

    private static readonly string[] SpecialHistologyCommonFirstKeywords =
    [
        "白血病", "淋巴瘤", "骨髓瘤", "黑素瘤", "血管瘤", "淋巴管瘤",
        "脂肪瘤", "黑素细胞痣", "间皮瘤", "卡波西肉瘤", "真性红细胞增多", "骨髓增生异常"
    ];

    private static readonly string[] NeoplasmTriggerKeywords =
    [
        "恶性肿瘤", "良性肿瘤", "原位癌", "转移癌", "转移瘤", "转移性", "继发恶性", "继发性恶性",
        "交界性肿瘤", "动态未定", "动态未知", "性质未定", "肿瘤", "癌症",
        "腺癌", "鳞癌", "鳞状细胞癌", "小细胞癌", "肉瘤", "母细胞瘤", "胶质瘤",
        "脑膜瘤", "神经鞘瘤", "嗜铬细胞瘤", "神经内分泌瘤", "恶变"
    ];

    private static readonly string[] ClinicalInjuryExclusions =
    [
        "骨折", "挫伤", "裂伤", "脱位", "扭伤", "拉伤", "开放性伤口", "撕脱",
        "脑震荡", "冻伤", "烧伤", "烫伤", "创伤", "压伤", "擦伤", "切割伤", "刺伤", "咬伤"
    ];

    private static readonly string[] ExternalCauseTriggerKeywords =
    [
        "暴露于", "接触热的", "接触有毒", "有毒动物", "作为病人异常反应",
        "作为以后并发症的原因", "未提及意外事故", "放射学操作和放射治疗", "器官的取除",
        "进行加害", "被虐待", "依法处置", "食物缺乏", "血中酒精水平",
        "阿尔卑斯山病", "安第斯山地病", "绊倒", "撞倒", "高处坠落", "意外跌倒",
        "故意自害", "溺水"
    ];

    private readonly IReadOnlyDictionary<string, IMatchingStrategy> _strategies;

    public StrategyRouter(IEnumerable<IMatchingStrategy> strategies)
    {
        _strategies = strategies.ToDictionary(s => s.StrategyCode, StringComparer.OrdinalIgnoreCase);
    }

    public bool TryGetStrategy(string strategyCode, out IMatchingStrategy? strategy)
        => _strategies.TryGetValue(strategyCode, out strategy);

    public IMatchingStrategy Route(DiagnosisParseResult parseResult, MatchOptionsDto options)
    {
        return _strategies.TryGetValue("COMMON_ICD", out var common)
            ? common
            : throw new InvalidOperationException("COMMON_ICD strategy is not registered.");
    }

    public IReadOnlyList<IMatchingStrategy> ResolveOrderedStrategies(
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        MatchOptionsDto options)
    {
        var common = Route(parseResult, options);
        var text = parseResult.NormalizedText ?? string.Empty;
        if (string.IsNullOrWhiteSpace(text))
            return new[] { common };

        var chain = new List<IMatchingStrategy>(3);

        // 1. 流产索引表策略 (O03-O08)
        // 完整分型病名中的同形前缀不是独立产科事件。带其他上下文的输入仍走原策略。
        if (IsAbortionCandidate(text) && !parseResult.Entities.Any(e => e.Source == "index-pathogen-subtype") &&
            _strategies.TryGetValue("ABORTION", out var abortion))
        {
            chain.Add(abortion);
            chain.Add(common);
            return chain;
        }

        // 2. 药物与化学制剂表策略 (T36-T65 / Y40-Y59 / X40-X69 / Y10-Y19)
        if (IsDrugPoisoningCandidate(text, parseResult, snapshot) && _strategies.TryGetValue("DRUG_POISONING", out var drug))
        {
            chain.Add(drug);
            chain.Add(common);
            return chain;
        }

        // 3. 肿瘤索引表 + 形态学策略 (C00-D48)
        if (IsNeoplasmCandidate(text, snapshot, out var preferCommonFirst) &&
            _strategies.TryGetValue("NEOPLASM", out var neoplasm))
        {
            // 已完整表达治疗后随诊目的时，肿瘤是既往治疗对象，先验证普通索引就诊链。
            if (preferCommonFirst || snapshot.OverlappingTerms.TryGetValue(parseResult.OriginalText.Trim(), out var form) &&
                form.Surfaces?.Contains("后随诊") == true)
            {
                chain.Add(common);
                chain.Add(neoplasm);
            }
            else
            {
                chain.Add(neoplasm);
                chain.Add(common);
            }
            return chain;
        }

        // 4. 损伤的外部原因索引策略 (V01-Y98)
        if (IsExternalCauseCandidate(text) && _strategies.TryGetValue("EXTERNAL_CAUSE", out var extCause))
        {
            chain.Add(extCause);
            chain.Add(common);
            return chain;
        }

        chain.Add(common);
        return chain;
    }

    private static bool IsAbortionCandidate(string text)
    {
        if (AbortionExclusions.Any(ex => text.Contains(ex, StringComparison.Ordinal)))
            return false;

        return text.Contains("流产", StringComparison.Ordinal) ||
               text.Contains("异位妊娠后", StringComparison.Ordinal) ||
               text.Contains("宫外孕后", StringComparison.Ordinal) ||
               text.Contains("葡萄胎后", StringComparison.Ordinal);
    }

    private static bool IsDrugPoisoningCandidate(string text, DiagnosisParseResult parseResult, IcdKnowledgeSnapshot snapshot)
    {
        if (NonDrugPoisoningExclusions.Any(ex => text.Contains(ex, StringComparison.Ordinal)))
            return false;

        // 后遗症属于第19章末尾独立类目(T90-T98)，不得路由至急性药物/化学制剂中毒表
        if (text.Contains("后遗症", StringComparison.Ordinal))
            return false;

        // 通用泛化保护：若普通诊断索引中存在自带「非中毒/非药物外因章节(T36-T65/X40-X69/Y10-Y59)」实码的 0 级主导词
        // （如 肉毒中毒 A05.1、酒精中毒 F10.2、铍中毒 J63.2、香草中毒 L23.6、自身中毒 R68.8），优先走普通索引树，不得被药物表抢夺路由
        if (!text.Contains("有害效应", StringComparison.Ordinal) &&
            !text.Contains("不良反应", StringComparison.Ordinal) &&
            HasNonPoisoningCommonL0Match(text, parseResult, snapshot))
        {
            return false;
        }

        if (text.Contains("有害效应", StringComparison.Ordinal) ||
            text.Contains("毒性效应", StringComparison.Ordinal) ||
            text.Contains("药物中毒", StringComparison.Ordinal) ||
            text.Contains("化学物中毒", StringComparison.Ordinal))
        {
            return true;
        }

        if (text.Contains("中毒", StringComparison.Ordinal))
            return true;

        return false;
    }

    private static bool HasNonPoisoningCommonL0Match(string text, DiagnosisParseResult parseResult, IcdKnowledgeSnapshot snapshot)
    {
        var keys = new List<string> { text };
        foreach (var e in parseResult.Entities)
        {
            if (e.Dimension == "CoreDisease" &&
                (e.NormalizedValue.Contains("中毒", StringComparison.Ordinal) ||
                 e.SurfaceText.Contains("中毒", StringComparison.Ordinal)))
            {
                keys.Add(e.NormalizedValue);
                keys.Add(e.SurfaceText);
            }
        }

        foreach (var key in keys.Where(k => !string.IsNullOrWhiteSpace(k)).Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!snapshot.RootNodesByTerm.TryGetValue(key, out var roots))
                continue;

            foreach (var root in roots)
            {
                if (root.Level != 0 || root.Codes.IsDefaultOrEmpty)
                    continue;

                foreach (var c in root.Codes)
                {
                    if (!IsDrugOrPoisoningChapterPrefix(c.Category3Prefix))
                        return true;
                }
            }
        }

        return false;
    }

    private static bool IsDrugOrPoisoningChapterPrefix(string cat3)
    {
        if (string.IsNullOrWhiteSpace(cat3) || cat3.Length < 3)
            return false;
        var letter = char.ToUpperInvariant(cat3[0]);
        if (!int.TryParse(cat3[1..3], out var num))
            return false;

        return (letter == 'T' && num is >= 36 and <= 65) ||
               (letter == 'X' && (num is >= 40 and <= 49 or >= 60 and <= 69)) ||
               (letter == 'Y' && (num is >= 10 and <= 19 or >= 40 and <= 59));
    }

    private static bool IsNeoplasmCandidate(string text, IcdKnowledgeSnapshot snapshot, out bool preferCommonFirst)
    {
        preferCommonFirst = false;

        // 对非真肿瘤词汇严格放行给普通索引树
        if (NonNeoplasmExclusions.Any(ex => text.Contains(ex, StringComparison.Ordinal)) &&
            !text.Contains("恶性", StringComparison.Ordinal) &&
            !text.Contains("良性肿瘤", StringComparison.Ordinal) &&
            !text.Contains("原位癌", StringComparison.Ordinal) &&
            !text.Contains("转移", StringComparison.Ordinal) &&
            !text.Contains("癌", StringComparison.Ordinal) &&
            !text.Contains("肉瘤", StringComparison.Ordinal))
        {
            return false;
        }

        // 在普通树拥有专属类目的特殊组织学肿瘤（白血病/淋巴瘤/血管瘤/脂肪瘤/黑素细胞痣等）：COMMON_ICD 优先
        if (SpecialHistologyCommonFirstKeywords.Any(k => text.Contains(k, StringComparison.Ordinal)))
        {
            preferCommonFirst = true;
            return true;
        }

        if (NeoplasmTriggerKeywords.Any(k => text.Contains(k, StringComparison.OrdinalIgnoreCase)))
            return true;

        // 兜底检查：是否明确包含常见真肿瘤后缀“瘤”或精确形态学词条（排除带“肿瘤”外的良性增生/囊肿词）
        if (snapshot.MorphologyTerms.Length > 0)
        {
            foreach (var m in snapshot.MorphologyTerms)
            {
                if (m.CleanTermNameZh.Length >= 3 &&
                    m.BehaviorDigit is "0" or "1" or "2" or "3" or "6" &&
                    !m.CleanTermNameZh.EndsWith("息肉", StringComparison.Ordinal) &&
                    !m.CleanTermNameZh.EndsWith("溃疡", StringComparison.Ordinal) &&
                    !m.CleanTermNameZh.EndsWith("囊肿", StringComparison.Ordinal) &&
                    text.Contains(m.CleanTermNameZh, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsExternalCauseCandidate(string text)
    {
        // 若诊断是明确的第19章具体解剖伤名（骨折/挫伤/烧伤等），走普通树而非第20章外因
        if (ClinicalInjuryExclusions.Any(ex => text.Contains(ex, StringComparison.Ordinal)) &&
            !text.Contains("作为病人异常反应", StringComparison.Ordinal) &&
            !text.Contains("并发症的原因", StringComparison.Ordinal))
        {
            return false;
        }

        return ExternalCauseTriggerKeywords.Any(k => text.Contains(k, StringComparison.Ordinal));
    }
}
