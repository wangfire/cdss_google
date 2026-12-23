using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Application.Services;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Parsing;

/// <summary>
/// Phase 1 确定性 P1~P6 结构化诊断解析器（数据库词典驱动 + 通用索引树回查，无单病种硬编码）。
/// </summary>
public sealed partial class RuleAndDictionaryDiagnosisParser : IDiagnosisParserPipeline
{
    private static readonly ImmutableArray<MedicalTermRuntime> DefaultSortedLexicon =
        DefaultMedicalDictionarySeed.GetSortedDefaultTerms();

    private static readonly string[] DynamicModifierTokens =
    [
        "陈旧性", "原发性", "继发性", "化脓性", "出血性", "阻塞性", "局限性", "局部性", "弥漫性", "坏疽性", "穿孔性", "亚急性",
        "急性", "慢性", "双侧", "左侧", "右侧", "单侧", "早期", "晚期", "良性", "恶性"
    ];

    private static readonly string[] ClinicalStageOrSeveritySubtypes =
    [
        "极重型", "暴发型", "普通型", "轻型", "重型", "中型"
    ];

    private static readonly HashSet<string> DynamicRootStopWords = new(StringComparer.Ordinal)
    {
        "引起", "所致", "伴发", "合并", "并发", "相关", "导致", "部位", "类型", "性质", "严重", "情况", "检查", "阴性", "阳性",
        "普通", "一般", "正常", "特殊", "轻型", "重型", "中型", "暴发型", "极重型", "早期", "晚期", "中期", "初期",
        "部分", "完全", "单发", "多发", "双侧", "左侧", "右侧", "单侧", "原发", "继发", "其他", "各种", "表面", "深部",
        "流行", "局部", "局限", "广泛", "弥漫", "播散", "轻度", "中度", "重度", "显著", "明显", "特指", "未特指", "不确定", "未明确"
    };

    private static readonly HashSet<string> PositiveMedicalNonPrefixes = new(StringComparer.Ordinal)
    {
        "非典型", "非霍奇金", "非特异性", "非胰岛素", "非结核", "非侵袭性", "非酒精性",
        "无症状", "无痛性", "无菌性", "无脉症", "无脑儿", "无虹膜", "无脾", "无功能", "无排卵"
    };

    private static readonly string[] NonNegationWeiPrefixes =
    [
        "未特指", "未分化", "未明确", "未知", "未定", "未成熟", "未发育", "未降", "未闭",
        "未愈", "未脱", "未完全", "未足月", "未婚", "未成年", "未证实", "未提及", "未注明",
        "未分类", "未治疗", "未控制", "未记录", "未确定", "未见", "未发现", "未查", "未做"
    ];

    private static readonly HashSet<string> FallbackFragmentStopWords = new(StringComparer.Ordinal)
    {
        "引起", "引起的", "所致", "所致的", "导致", "导致的", "伴有", "合并", "并发", "伴发", "相关", "相关性",
        "存在", "伴有", "以及", "及其", "或者", "属于", "表现为", "包括", "部位", "情况", "状态", "一般"
    };

    private static readonly string[] AnatomicalSiteKeywords =
    [
        "十二指肠", "乙状结肠", "升结肠", "降结肠", "横结肠", "胆总管", "肝总管", "输尿管",
        "上颌窦", "外耳道", "呼吸道", "视神经乳头", "视神经盘", "视乳头", "视神经", "中耳", "鼻窦", "涎腺", "乳腺", "盆腔", "阴道", "腰椎",
        "淋巴结", "淋巴腺", "支气管", "气管", "肺门", "纵隔", "胸内", "胸膜", "胸壁", "腹膜",
        "小肠", "大肠", "空肠", "回肠", "盲肠", "胰管", "尿道", "硬腭", "软腭",
        "会厌", "声带", "喉", "咽", "食管", "直肠", "结肠", "甲状腺", "前列腺", "卵巢",
        "子宫", "膀胱", "肺", "肝", "肾", "脑", "心", "眼", "耳", "鼻", "肠", "胃",
        "脾", "胰", "胆", "皮肤", "骨", "关节", "血管", "神经"
    ];

    private static readonly HashSet<string> SingleCharAnatomicalSites = new(StringComparer.Ordinal)
    {
        "鼻", "眼", "耳", "喉", "咽", "肺", "心", "肝", "胃", "肠", "肾", "脑", "脾", "胰", "胆",
        "骨", "唇", "舌", "牙", "颈", "胸", "腹", "背", "腰", "手", "足", "指", "趾", "阴", "肛",
        "肩", "髋", "踝", "肘", "腕", "膝"
    };

    private static readonly HashSet<string> SingleCharSubtypeTokens = new(StringComparer.Ordinal)
    {
        "甲", "乙", "丙", "丁", "戊", "己", "庚", "Ⅰ", "Ⅱ", "Ⅲ", "Ⅳ", "Ⅴ"
    };

    private static readonly HashSet<string> SecondarySingleCharDiseaseHeads = new(StringComparer.Ordinal)
    {
        "瘘", "窦", "疝", "痔", "癣", "疖", "痈", "疣", "疹", "痱", "龋", "痣", "聋", "盲"
    };

    // 只解析独立的孕产量值。含并发症、疾病或其他描述的整句仍走常规解析。
    [GeneratedRegex(@"\A(?<kind>孕|产)\s*(?<op><=|>=|[<>≤≥＜＞=])?\s*(?<value>[0-9]{1,3})(?:\s*[-~～至]\s*(?<end>[0-9]{1,3}))?\s*(?<unit>周|次)\z")]
    private static partial Regex ObstetricQuantityRegex();

    // 独立量表名和功能分级兼容两种罗马数字写法，不据等级推断病因和疾病。
    [GeneratedRegex(@"\A(?<scale>[A-Z][a-z]{2,}|[一-龥]{1,4}功能)\s*(?<grade>IV|I{1,3}|[Ⅰ-Ⅳ])\s*级\z")]
    private static partial Regex StandaloneGradeRegex();

    [GeneratedRegex(@"(?<conn>引起的|所致的|导致的|引起|所致|导致)")]
    private static partial Regex CausalClauseRegex();

    [GeneratedRegex(@"[\(（]\s*(?<sign>\+|\-|阳性|阴性)\s*[\)）]")]
    private static partial Regex TrailingSignRegex();

    [GeneratedRegex(@"(?:感染)?部位未说明")]
    private static partial Regex SiteNotMentionedRegex();

    [GeneratedRegex(@"(?:感染)?部位为(?<site>[^；;，,]+)")]
    private static partial Regex ExplicitSiteClauseRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?<code>[A-Z])(?<unit>族|群)(?=[\u4e00-\u9fff])")]
    private static partial Regex SerogroupPrefixRegex();

    [GeneratedRegex(@"(?:类型|疱疹类型)未特指")]
    private static partial Regex UnspecifiedTypeClauseRegex();

    [GeneratedRegex(@"未描述(?<cond>败血症|脓毒败血症|脓毒血症|脓毒症)")]
    private static partial Regex NotDescribedCondRegex();

    [GeneratedRegex(@"(?<stem>[\u4e00-\u9fa5]{1,6}(?:分枝杆菌|放线菌|螺旋体|立克次体|支原体|衣原体|杆菌|球菌|弧菌|病毒|真菌|霉菌|弓形虫|阿米巴|原虫|寄生虫|菌))(?<adj>性)?")]
    private static partial Regex GenericPathogenModifierRegex();

    [GeneratedRegex(@"(?<stem>革兰(?:氏)?(?:阳性|阴性)(?:细菌|杆菌|球菌|菌))(?<adj>性)?")]
    private static partial Regex GramPathogenRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?<stem>[A-Za-z]{1,4}(?!族|群)(?:组)?[\u4e00-\u9fa5]{0,4}(?:病毒|分枝杆菌|放线菌|螺旋体|立克次体|支原体|衣原体|杆菌|球菌|弧菌|真菌|霉菌))(?<adj>性)?")]
    private static partial Regex AlphaPrefixPathogenRegex();

    [GeneratedRegex(@"(?<prefix>[O0o])(?<num>\d{1,3})群")]
    private static partial Regex SerogroupRegex();

    [GeneratedRegex(@"(?<neg>不伴有|未伴有|不伴|未伴|非|无)(?<term>[\u4e00-\u9fa5]{2,8})")]
    private static partial Regex NegationPrefixRegex();

    // 每个知识快照只构建一次。正则仅验证病原体词尾，完整长度由真实父子节点决定。
    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<IcdKnowledgeSnapshot,
        Lazy<FrozenDictionary<string, (string Name, int End)>>> PathogenPhrases = new();

    private static FrozenDictionary<string, (string Name, int End)> BuildPathogenPhrases(IcdKnowledgeSnapshot snapshot)
    {
        var phrases = new Dictionary<string, (string Name, int End)>(StringComparer.Ordinal);
        foreach (var leaf in snapshot.NodesBySourceId.Values)
        {
            if (leaf.NodeType != IndexNodeType.CodeTerminal || leaf.HasNec || leaf.HasNos ||
                !snapshot.NodesBySourceId.TryGetValue(leaf.ParentSourceId, out var parent) ||
                parent.NodeType != IndexNodeType.Modifier || parent.HasNec || parent.HasNos ||
                !snapshot.NodesBySourceId.TryGetValue(parent.ParentSourceId, out var disease)) continue;
            // 若属名上方是独立的因果连接词，沿真实父链还原“修饰词 + 主病”。
            var diseaseName = disease.CleanNameZh;
            if (disease.NodeType == IndexNodeType.RelationConnector)
            {
                if (diseaseName != "由于" ||
                    !snapshot.NodesBySourceId.TryGetValue(disease.ParentSourceId, out var modifier) ||
                    !snapshot.NodesBySourceId.TryGetValue(modifier.ParentSourceId, out var root) ||
                    root.Level != 0) continue;
                diseaseName = modifier.CleanNameZh + root.CleanNameZh;
            }
            var genus = parent.CleanNameZh;
            if (genus.StartsWith("由于", StringComparison.Ordinal)) genus = genus[2..];
            if (genus.Length < 2 || diseaseName.Length < 2) continue;
            var name = leaf.CleanNameZh + genus;
            var match = GenericPathogenModifierRegex().Match(name);
            if (!match.Success || match.Index + match.Length != name.Length ||
                match.Groups["adj"].Length != 0 || !name.All(char.IsLetter)) continue;

            foreach (var link in new[] { "性", "引起的", "所致的", "导致的" })
            {
                var key = name + link + diseaseName;
                // 同一表达可拆成多条链时，不提前占用任何词段。
                if (!phrases.TryAdd(key, (name, name.Length + link.Length))) phrases[key] = ("", 0);
            }
        }
        return phrases.ToFrozenDictionary(StringComparer.Ordinal);
    }

    public Task<DiagnosisParseResult> ParseAsync(
        string diagnosisText,
        PatientContextDto? context,
        IcdKnowledgeSnapshot snapshot,
        CancellationToken ct)
    {
        var original = diagnosisText ?? string.Empty;
        var normalized = NormalizeText(original);

        var entities = new List<ParsedEntity>();
        var testEvidences = new List<ParsedTestEvidence>();
        var relations = new List<ParsedRelation>();
        var missingDims = new Dictionary<string, ClinicalAssertionStatus>(StringComparer.Ordinal);
        var ambiguities = new List<string>();
        var warnings = new List<string>();

        // 排除指令不是阳性诊断。多分句不猜测否定范围，保留原文供人工复核。
        if (normalized.StartsWith("排除", StringComparison.Ordinal) || normalized.StartsWith("已排除", StringComparison.Ordinal))
        {
            var confirmed = normalized.StartsWith("已排除", StringComparison.Ordinal);
            var offset = confirmed ? 3 : 2;
            if (normalized.Length > offset)
                entities.Add(new ParsedEntity("e1", "ExclusionContext", normalized[offset..], normalized[offset..],
                    "CTX_EXCLUSION", confirmed && normalized.IndexOfAny([',', ';', '。', '、']) < 0
                        ? ClinicalAssertionStatus.PresentNegative : ClinicalAssertionStatus.Unknown,
                    1m, "exclusion-context", offset, normalized.Length - offset));
            warnings.Add("诊断以排除语句开头，需核实排除范围、检查结论及实际就诊目的，不能据此确认疾病。");
            return Task.FromResult(new DiagnosisParseResult(original, normalized, entities, testEvidences,
                relations, missingDims, [], ambiguities, warnings, "ContextOnly", 1m));
        }


        // A standalone "does not involve ... issue" is not an affirmative matching input.
        // Leave attached modifiers and mixed statements to the ordinary parser.
        const string noInvolvement = "不涉及";
        var exclusionStatement = normalized;
        var exclusionOffset = 0;
        if (normalized.StartsWith("与不涉及", StringComparison.Ordinal))
        {
            const string shortWrapper = "有关的问题";
            const string longWrapper = "有关,具有潜在健康问题";
            var wrapped = normalized.TrimEnd('。', '.').TrimEnd();
            var suffix = wrapped.EndsWith(longWrapper, StringComparison.Ordinal) ? longWrapper :
                wrapped.EndsWith(shortWrapper, StringComparison.Ordinal) ? shortWrapper : null;
            if (suffix is not null)
            {
                exclusionOffset = 1;
                exclusionStatement = wrapped[1..^suffix.Length];
            }
        }
        var explicitlyNotInvolved = exclusionStatement.StartsWith(noInvolvement, StringComparison.Ordinal);
        if (explicitlyNotInvolved || (exclusionOffset == 0 && exclusionStatement.StartsWith('无') &&
            original.AsSpan().IndexOfAny('\r', '\n') < 0))
        {
            var statement = exclusionStatement;
            if (explicitlyNotInvolved)
                statement = statement.TrimEnd('。', '.').TrimEnd();
            else if (statement[^1] is '。' or '.')
                statement = statement[..^1].TrimEnd();
            var prefixLength = explicitlyNotInvolved ? noInvolvement.Length : 1;
            var subject = statement[prefixLength..].TrimStart();
            if (subject.Length > 2 && subject.EndsWith("问题", StringComparison.Ordinal) &&
                subject.IndexOfAny(['的', '但', ',', ';', '、', '。', '.', ':', '：', '+', '\r', '\n', '?', '？', '!', '！']) < 0 &&
                !new[] { "而是", "另有", "同时", "并有", "且有", "也有", "合并", "伴有" }
                    .Any(clause => subject.Contains(clause, StringComparison.Ordinal)) &&
                (explicitlyNotInvolved || HasIndexedChangeIssueBoundary(subject, snapshot)))
            {
                var offset = exclusionOffset + statement.Length - subject.Length;
                entities.Add(new ParsedEntity("e1", "ExclusionContext", subject, subject,
                    explicitlyNotInvolved ? "CTX_NO_INVOLVEMENT" : "CTX_NO_ISSUE", ClinicalAssertionStatus.PresentNegative,
                    1m, explicitlyNotInvolved ? "explicit-no-involvement" : "explicit-no-issue", offset, subject.Length));
                warnings.Add(explicitlyNotInvolved
                    ? "原文明确说明不涉及该问题，不作为肯定诊断匹配。"
                    : "原文明确说明无该问题，不作为肯定诊断匹配。");
                return Task.FromResult(new DiagnosisParseResult(original, normalized, entities, testEvidences,
                    relations, missingDims, [], ambiguities, warnings, "ContextOnly", 1m));
            }
        }

        if (normalized.Length >= 3 && normalized[0] is '孕' or '产' &&
            ObstetricQuantityRegex().Match(normalized) is { Success: true } quantity)
        {
            var unit = quantity.Groups["unit"].Value;
            var label = (quantity.Groups["kind"].Value, unit) switch
            {
                ("孕", "周") => "孕周",
                ("孕", "次") => "孕次",
                ("产", "次") => "产次",
                _ => null
            };
            var op = quantity.Groups["op"].Value.Replace('＜', '<').Replace('＞', '>').Replace("≤", "<=").Replace("≥", ">=");
            var value = quantity.Groups["value"].Value;
            var end = quantity.Groups["end"].Value;
            if (label is not null && (end.Length == 0 || (op.Length == 0 && int.Parse(value) <= int.Parse(end))))
            {
                var amount = end.Length == 0 ? op + value : value + "-" + end;
                entities.Add(new ParsedEntity("e1", "ObstetricQuantity", normalized, amount + unit, label,
                    ClinicalAssertionStatus.PresentPositive, 1m, "obstetric-quantity", 0, normalized.Length));
                warnings.Add($"仅提供{label}（{amount}{unit}），请补充就诊目的或诊断依据，不能由数值推断疾病或并发症。");
                return Task.FromResult(new DiagnosisParseResult(original, normalized, entities, testEvidences,
                    relations, missingDims, [], ambiguities, warnings, "ContextOnly", 1m));
            }
        }

        // 记录已被正则词法器或词典消耗的区间，避免重叠重复切分
        var consumed = new bool[normalized.Length];
        var seq = 1;

        void MarkRange(int start, int length)
        {
            for (var i = start; i < start + length && i < consumed.Length; i++)
                consumed[i] = true;
        }

        bool IsRangeFree(int start, int length)
        {
            for (var i = start; i < start + length && i < consumed.Length; i++)
                if (consumed[i]) return false;
            return true;
        }

        // 在解剖部位、短词和通用否定窗口之前锁定整段。只处理完整分句，保留其他分句。
        var phrases = PathogenPhrases.GetValue(snapshot, static s => new(() => BuildPathogenPhrases(s))).Value;
        var startIndex = 0;
        foreach (var part in normalized.Split([',', ';', '。', '、']))
        {
            var clause = part.Trim();
            var offset = startIndex + part.Length - part.TrimStart().Length;
            startIndex += part.Length + 1;
            if (clause.Length < 4) continue;
            if (clause[0] is not ('非' or '无') || phrases.ContainsKey(clause) || PositiveMedicalNonPrefixes.Any(p => clause.StartsWith(p, StringComparison.Ordinal)) ||
                !phrases.TryGetValue(clause[1..], out var target) || target.End == 0) continue;
            // “非…性”只否定病因；“无…”否定本分句。禁止将被否定的种名再次拆为阳性修饰词。
            var whole = clause[0] == '无';
            var end = whole ? clause.Length : target.End + 1;
            entities.Add(new ParsedEntity($"e{seq++}", "NegatedFeature", clause[..end], whole ? clause[1..] : target.Name,
                $"NEG_{target.Name}", ClinicalAssertionStatus.PresentNegative, 0.96m, "index-pathogen-negation", offset, end));
            MarkRange(offset, end);
            warnings.Add("复合病原体表达含否定，需核对病因及诊断范围。");
            if (whole && normalized.Length == clause.Length)
                return Task.FromResult(new DiagnosisParseResult(original, normalized, entities, testEvidences,
                    relations, missingDims, [], ambiguities, warnings, "ContextOnly", 1m));
        }

        // P2.1 显式检查与元语词法抽取（委托统一 TestEvidenceExtractor 单一事实来源）
        var testExtract = TestEvidenceExtractor.Extract(normalized);
        testEvidences.AddRange(testExtract.Evidences);
        foreach (var kv in testExtract.MissingDimensions)
            missingDims[kv.Key] = kv.Value;
        ambiguities.AddRange(testExtract.Ambiguities);
        foreach (var (start, length) in testExtract.ConsumedRanges)
            MarkRange(start, length);

        // 显式元语：感染部位未说明 / 感染部位为手术切口 / 疱疹类型未特指 / 未描述败血症
        foreach (Match m in SiteNotMentionedRegex().Matches(normalized))
        {
            missingDims["AnatomicalSite"] = ClinicalAssertionStatus.NotMentioned;
            missingDims["WoundSite"] = ClinicalAssertionStatus.NotApplicable;
            MarkRange(m.Index, m.Length);
        }

        foreach (Match m in UnspecifiedTypeClauseRegex().Matches(normalized))
        {
            missingDims["Subtype"] = ClinicalAssertionStatus.Unknown;
            MarkRange(m.Index, m.Length);
        }

        foreach (Match m in NotDescribedCondRegex().Matches(normalized))
        {
            missingDims[m.Groups["cond"].Value] = ClinicalAssertionStatus.NotMentioned;
            MarkRange(m.Index, m.Length);
        }

        // 对明确声明的部位子句如 "感染部位为手术切口或手术伤口"，正常放行内部词切分，仅消耗前缀 "感染部位为"
        foreach (Match m in ExplicitSiteClauseRegex().Matches(normalized))
        {
            var prefixLen = m.Value.IndexOf("为", StringComparison.Ordinal) + 1;
            MarkRange(m.Index, prefixLen);
        }

        // P2.15 通用否定前缀识别（如「非痢疾性」「不伴出血」「无肺炎」等）
        var activeLexicon = snapshot.LexiconEntries.IsDefaultOrEmpty ? DefaultSortedLexicon : snapshot.LexiconEntries;
        foreach (Match m in NegationPrefixRegex().Matches(normalized))
        {
            if (!IsRangeFree(m.Index, m.Length)) continue;
            var negWord = m.Groups["neg"].Value;
            var termSpan = m.Groups["term"].Value;
            if (PositiveMedicalNonPrefixes.Any(p => m.Value.StartsWith(p, StringComparison.Ordinal)))
                continue;

            string? matchedTargetNorm = null;
            int consumeLen = 0;

            if (negWord is "不伴有" or "未伴有" or "不伴" or "未伴")
            {
                // 优先匹配词典核心词或索引 L0 根作为被否定实体，确保不吞并后续无关连接词
                var hit = activeLexicon.FirstOrDefault(e =>
                    e.Dimension is "CoreDisease" or "ClinicalSubtype" or "Pathogen" or "PathogenModifier" &&
                    termSpan.StartsWith(e.SurfaceText, StringComparison.Ordinal));
                if (hit is not null)
                {
                    matchedTargetNorm = hit.NormalizedValue;
                    consumeLen = negWord.Length + hit.SurfaceText.Length;
                }
                else
                {
                    for (var len = Math.Min(6, termSpan.Length); len >= 2; len--)
                    {
                        var sub = termSpan[..len];
                        if (snapshot.RootNodesByTerm.ContainsKey(sub))
                        {
                            matchedTargetNorm = sub;
                            consumeLen = negWord.Length + len;
                            break;
                        }
                    }
                }
            }
            else // "非" or "无"
            {
                // 例如 "非痢疾性结肠炎" -> 仅消费 "非痢疾性"（4字），保留 "结肠炎" 正常提取
                var maxLen = Math.Min(6, termSpan.Length);
                for (var len = maxLen; len >= 2; len--)
                {
                    var rawSub = termSpan[..len];
                    var coreCand = rawSub.Length > 2 && rawSub[^1] is '性' or '的' ? rawSub[..^1] : rawSub;
                    if (coreCand.Length < 2) continue;

                    // 若「非+词」自身就是正向索引根节点，则不按否定处理
                    if (snapshot.RootNodesByTerm.ContainsKey(negWord + rawSub))
                        break;

                    var lexHit = activeLexicon.FirstOrDefault(e =>
                        e.SurfaceText.Equals(coreCand, StringComparison.Ordinal) &&
                        e.Dimension is "CoreDisease" or "Pathogen" or "PathogenModifier");
                    if (lexHit is not null || coreCand == "传染" || (len >= 3 && rawSub[^1] == '性' && snapshot.RootNodesByTerm.ContainsKey(coreCand)))
                    {
                        matchedTargetNorm = lexHit?.NormalizedValue ?? coreCand;
                        consumeLen = negWord.Length + len;
                        break;
                    }
                }
            }

            if (matchedTargetNorm is not null && consumeLen > negWord.Length && IsRangeFree(m.Index, consumeLen))
            {
                entities.Add(new ParsedEntity(
                    $"e{seq++}",
                    "NegatedFeature",
                    normalized.Substring(m.Index, consumeLen),
                    matchedTargetNorm,
                    $"NEG_{matchedTargetNorm}",
                    ClinicalAssertionStatus.PresentNegative,
                    0.96m,
                    "negation-prefix",
                    m.Index,
                    consumeLen));
                MarkRange(m.Index, consumeLen);
            }
        }

        // P2.16 逗号后独立“未X”否定分句（如「脑动脉瘤，未破裂」「胃溃疡，未穿孔」），
        // 严格排除“未特指/未分化/未成熟”等医学固定状态词与索引原生“未X”根节点。
        var commaClauseOffset = 0;
        var commaParts = normalized.Split(',');
        for (var ci = 0; ci < commaParts.Length; ci++)
        {
            var rawPart = commaParts[ci];
            var leadingWs = rawPart.Length - rawPart.TrimStart().Length;
            var clause = rawPart.Trim();
            var clauseStart = commaClauseOffset + leadingWs;
            commaClauseOffset += rawPart.Length + 1;
            if (ci == 0 || clause.Length < 3 || clause.Length > 6 || clause[0] != '未')
                continue;
            if (!IsRangeFree(clauseStart, clause.Length))
                continue;
            if (NonNegationWeiPrefixes.Any(p => clause.StartsWith(p, StringComparison.Ordinal)))
                continue;
            if (snapshot.RootNodesByTerm.ContainsKey(clause))
                continue;
            var weiTarget = clause[1..];
            if (weiTarget.Length < 2 || !weiTarget.All(ch => ch is >= '\u4e00' and <= '\u9fff'))
                continue;
            var isKnownFeature = activeLexicon.Any(e =>
                    e.SurfaceText.Equals(weiTarget, StringComparison.Ordinal) &&
                    e.Dimension is "CoreDisease" or "ClinicalSubtype") ||
                snapshot.RootNodesByTerm.ContainsKey(weiTarget);
            if (!isKnownFeature)
                continue;
            entities.Add(new ParsedEntity(
                $"e{seq++}",
                "NegatedFeature",
                clause,
                weiTarget,
                $"NEG_{weiTarget}",
                ClinicalAssertionStatus.PresentNegative,
                0.96m,
                "negation-clause-wei",
                clauseStart,
                clause.Length));
            MarkRange(clauseStart, clause.Length);
        }

        // P2.18 通用血清群/族分型前缀识别（如 A族/B族/D族/G族/C群，优先占住范围，避免被后续病原体前缀正则误吞）
        foreach (Match sgMatch in SerogroupPrefixRegex().Matches(normalized))
        {
            if (!IsRangeFree(sgMatch.Index, sgMatch.Length))
                continue;

            var code = sgMatch.Groups["code"].Value.ToUpperInvariant();
            entities.Add(new ParsedEntity(
                $"e{seq++}",
                "PathogenSubtype",
                sgMatch.Value,
                code,
                $"SEROGROUP_{code}",
                ClinicalAssertionStatus.PresentPositive,
                0.95m,
                "serogroup-rule",
                sgMatch.Index,
                sgMatch.Length,
                "Bacteria"));
            MarkRange(sgMatch.Index, sgMatch.Length);
        }

        // P2.19 革兰染色菌群与字母前缀病原体优先识别（若词典存在等长或更长精确匹配则让位给词典，防止被「细菌」「病毒」等短词提前截断）
        foreach (Match gm in GramPathogenRegex().Matches(normalized))
        {
            if (!IsRangeFree(gm.Index, gm.Length))
                continue;
            var hasLongerLexHit = activeLexicon.Any(entry =>
                entry.SurfaceText.Length >= gm.Length &&
                gm.Index + entry.SurfaceText.Length <= normalized.Length &&
                normalized.AsSpan(gm.Index, entry.SurfaceText.Length).Equals(entry.SurfaceText.AsSpan(), StringComparison.OrdinalIgnoreCase));
            if (hasLongerLexHit)
                continue;

            var stem = gm.Groups["stem"].Value;
            var normGram = stem.Replace("革兰氏", "革兰", StringComparison.Ordinal);
            entities.Add(new ParsedEntity(
                $"e{seq++}",
                "Pathogen",
                gm.Value,
                normGram,
                $"PATH_GRAM_{normGram}",
                ClinicalAssertionStatus.PresentPositive,
                0.93m,
                "pathogen-morphology",
                gm.Index,
                gm.Length,
                "Bacteria"));
            MarkRange(gm.Index, gm.Length);
        }

        foreach (Match am in AlphaPrefixPathogenRegex().Matches(normalized))
        {
            if (!IsRangeFree(am.Index, am.Length))
                continue;
            var hasLongerLexHit = activeLexicon.Any(entry =>
                entry.SurfaceText.Length >= am.Length &&
                am.Index + entry.SurfaceText.Length <= normalized.Length &&
                normalized.AsSpan(am.Index, entry.SurfaceText.Length).Equals(entry.SurfaceText.AsSpan(), StringComparison.OrdinalIgnoreCase));
            if (hasLongerLexHit)
                continue;

            var matchStart = am.Index;
            var matchLen = am.Length;
            var stem = am.Groups["stem"].Value;
            if (string.IsNullOrEmpty(am.Groups["adj"].Value) &&
                stem.Length >= 4 &&
                stem[^1] == '菌' &&
                matchStart + matchLen + 2 <= normalized.Length &&
                normalized.AsSpan(matchStart + matchLen, 2).Equals("血症".AsSpan(), StringComparison.Ordinal))
            {
                var shrunk = stem[..^1];
                if (AlphaPrefixPathogenRegex().IsMatch(shrunk))
                {
                    stem = shrunk;
                    matchLen--;
                }
            }
            if (DynamicRootStopWords.Any(sw => stem.Contains(sw, StringComparison.Ordinal)))
                continue;

            var normVal = MedicalLexicon.NormalizePathogenStem(stem, snapshot);
            var taxon = InferPathogenTaxon(stem);
            entities.Add(new ParsedEntity(
                $"e{seq++}",
                "Pathogen",
                normalized.Substring(matchStart, matchLen),
                normVal,
                $"PATH_GEN_{normVal}",
                ClinicalAssertionStatus.PresentPositive,
                0.92m,
                "pathogen-morphology",
                matchStart,
                matchLen,
                taxon));
            MarkRange(matchStart, matchLen);
        }

        // P2.2 最长正向词典匹配（统一读取数据库快照词典；跳过单字词以免斩断「眼睑/眼周区/肺门」等复合部位，延后至 P2.4 后兜底）
        var pos = 0;
        while (pos < normalized.Length)
        {
            if (consumed[pos])
            {
                pos++;
                continue;
            }

            MedicalTermRuntime? best = null;
            foreach (var entry in activeLexicon)
            {
                if (entry.SurfaceText.Length <= 1) continue;
                if (pos + entry.SurfaceText.Length > normalized.Length || !IsRangeFree(pos, entry.SurfaceText.Length))
                    continue;

                var isLatin = string.Equals(entry.SurfaceType, "LatinName", StringComparison.OrdinalIgnoreCase);
                var cmp = isLatin ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
                if (!normalized.AsSpan(pos, entry.SurfaceText.Length).Equals(entry.SurfaceText.AsSpan(), cmp))
                    continue;

                if (isLatin)
                {
                    var prevIsLetter = pos > 0 && char.IsAsciiLetter(normalized[pos - 1]);
                    var endPos = pos + entry.SurfaceText.Length;
                    var nextIsLetter = endPos < normalized.Length && char.IsAsciiLetter(normalized[endPos]);
                    if (prevIsLetter || nextIsLetter) continue;
                }

                if (entry.SurfaceText == "伤寒" &&
                    ((pos > 0 && normalized[pos - 1] is '鼠' or '疹' or '副') ||
                     (pos + 2 < normalized.Length && normalized[pos + 2] is '型' or '样')))
                {
                    continue;
                }

                // 通用防抢切保护：短解剖部位词（如「声带」）若紧跟后缀可完整构成真实索引 L0 带码主导词（如 35446 声带炎 J38.2），
                // 且该部位无跨词条索引同义词依赖，则让 P2.3 完整命中该 L0 疾病词而非提前劈裂
                if (entry.Dimension == "AnatomicalSite" &&
                    entry.SurfaceText.Length <= 3 &&
                    !snapshot.IndexSynonymsByTerm.ContainsKey(entry.NormalizedValue) &&
                    ShouldDeferSiteToLongerRootNode(normalized, pos, entry.SurfaceText.Length, IsRangeFree, snapshot))
                {
                    continue;
                }

                best = entry;
                break;
            }

            if (best is not null)
            {
                var matchedSurface = normalized.Substring(pos, best.SurfaceText.Length);
                var id = $"e{seq++}";
                // 词典可能把病名登记成手术简称。只在原文没有操作线索且有同名疾病根时纠偏。
                // “提及疾病”不预设它是主诊断，避免把伴随表现强行升为主导词。
                if (best.Dimension == "Procedure" && best.NormalizedValue == matchedSurface + "手术" &&
                    !normalized.Contains('术') && !normalized.Contains("切除", StringComparison.Ordinal) &&
                    !normalized.Contains("置换", StringComparison.Ordinal) && !normalized.Contains("植入", StringComparison.Ordinal) &&
                    snapshot.RootNodesByTerm.TryGetValue(matchedSurface, out var diseaseRoots) &&
                    diseaseRoots.Any(r => r.CleanNameZh == matchedSurface && r.DataQualityStatus == "Normal" &&
                        !r.Codes.IsDefaultOrEmpty && r.Codes.All(c => !c.IsIncomplete)))
                {
                    entities.Add(new ParsedEntity(id, "DiseaseMention", matchedSurface, matchedSurface,
                        $"IDX_ROOT_{matchedSurface}", ClinicalAssertionStatus.PresentPositive, 0.90m,
                        "index-disease-mention", pos, matchedSurface.Length));
                    MarkRange(pos, matchedSurface.Length);
                    pos += matchedSurface.Length;
                    continue;
                }
                entities.Add(new ParsedEntity(
                    id,
                    best.Dimension,
                    matchedSurface,
                    best.NormalizedValue,
                    best.CanonicalConceptId,
                    ClinicalAssertionStatus.PresentPositive,
                    0.98m,
                    string.Equals(best.SurfaceType, "LatinName", StringComparison.OrdinalIgnoreCase)
                        ? "rule+latin-pathogen"
                        : "rule+lexicon",
                    pos,
                    best.SurfaceText.Length,
                    best.TaxonClass));

                ExpandCompoundSemantics(best, matchedSurface, pos, normalized, snapshot, ref seq, entities, relations);
                MarkRange(pos, best.SurfaceText.Length);
                pos += best.SurfaceText.Length;
            }
            else
            {
                pos++;
            }
        }

        // 词典已占用词干，先验证前缀、病原体及主病的边界，再补分型。保留伴随疾病的原文位置。
        void BindPathogenSubtype()
        {
            if (entities.Count is < 1 or > 3 ||
                entities[0] is not { Dimension: "Pathogen", Status: ClinicalAssertionStatus.PresentPositive } pathogen ||
                !IsRangeFree(0, pathogen.TextStart) ||
                !snapshot.RootNodesByTerm.TryGetValue(pathogen.NormalizedValue + "病", out var roots) ||
                roots is not [var root] || root.NodeType != IndexNodeType.LeadTerm) return;

            var end = pathogen.TextStart + pathogen.TextLength;
            var infection = entities.Count >= 2 && entities[1] is { Dimension: "CoreDisease", Status: ClinicalAssertionStatus.PresentPositive } core &&
                core.TextStart == end && root.NonEssentialModifiers.Contains(core.NormalizedValue);
            if (!infection && (end >= normalized.Length || normalized[end] != '病' || !IsRangeFree(end, 1))) return;
            var mainEnd = end + (infection ? entities[1].TextLength : 1);
            var mainCount = infection ? 2 : 1;
            var companion = entities.Count == mainCount + 1 &&
                entities[^1] is { Dimension: "CoreDisease", Status: ClinicalAssertionStatus.PresentPositive } other &&
                other.TextStart > mainEnd && other.TextStart + other.TextLength == normalized.Length &&
                normalized[mainEnd..other.TextStart] is "伴" or "伴有";
            if (!companion && (entities.Count != mainCount || mainEnd != normalized.Length)) return;

            var prefix = normalized[..pathogen.TextStart];
            var key = prefix + root.CleanNameZh;
            var verifiedId = snapshot.VerifiedExpressionNodes.GetValueOrDefault(key);
            var children = snapshot.GetChildren(root.SourceId).Where(n =>
                n.NodeType == IndexNodeType.CodeTerminal && !n.HasNec && !n.HasNos &&
                (n.CleanNameZh == prefix || n.SourceId == verifiedId)).Take(2).ToArray();
            // 无分型时只纠正“主病伴另一病名”的归属，不推断种名。
            if (prefix.Length == 0 && (!companion || infection)) return;
            if (prefix.Length > 0 && children.Length != 1) return;

            if (infection)
            {
                // 另一棵树必须真实存在“主病→属名→分型”，同码本身不能证明同义。
                if (!snapshot.RootNodesByTerm.TryGetValue(entities[1].NormalizedValue, out var anchors) ||
                    anchors.SelectMany(a => snapshot.GetChildren(a.SourceId))
                        .Where(g => g.CleanNameZh == pathogen.NormalizedValue)
                        .SelectMany(g => snapshot.GetChildren(g.SourceId))
                        .Count(n => n.CleanNameZh == children[0].CleanNameZh && n.RawCode == children[0].RawCode) != 1) return;
            }
            else
            {
                // 主病放在伴随病之前，防止病原体错误归属于右侧疾病。
                entities.Insert(1, new ParsedEntity($"e{seq++}", "CoreDisease", normalized[pathogen.TextStart..(end + 1)],
                    root.CleanNameZh, $"IDX_ROOT_{root.CleanNameZh}", ClinicalAssertionStatus.PresentPositive,
                    0.96m, "index-pathogen-disease", pathogen.TextStart, pathogen.TextLength + 1));
                MarkRange(end, 1);
            }
            if (companion) MarkRange(mainEnd, entities[^1].TextStart - mainEnd);
            if (prefix.Length == 0) return;
            var subtype = children[0];
            entities.Add(new ParsedEntity($"e{seq++}", "IndexModifier", prefix, subtype.CleanNameZh,
                $"IDX_PREFIX_{subtype.CleanNameZh}", ClinicalAssertionStatus.PresentPositive,
                0.96m, "index-pathogen-subtype", 0, prefix.Length));
            MarkRange(0, prefix.Length);
            if (verifiedId == subtype.SourceId && snapshot.TermReviewNotes.TryGetValue(key, out var note))
                warnings.Add(note);
        }
        BindPathogenSubtype();
        // P2.22 独立“其他的”尾修饰识别（避免误切“其他器官/其他部位”前缀）
        var otherIdx = 0;
        while ((otherIdx = normalized.IndexOf("其他的", otherIdx, StringComparison.Ordinal)) >= 0)
        {
            var endIdx = otherIdx + 3;
            if (IsRangeFree(otherIdx, 3) && (endIdx == normalized.Length || normalized[endIdx] is ',' or ';'))
            {
                entities.Add(new ParsedEntity(
                    $"e{seq++}",
                    "ClinicalSubtype",
                    "其他的",
                    "其他特指",
                    "MOD_OTHER_SPECIFIED",
                    ClinicalAssertionStatus.PresentPositive,
                    0.96m,
                    "rule+other-specified",
                    otherIdx,
                    3));
                MarkRange(otherIdx, 3);
            }
            otherIdx = endIdx;
        }

        // P2.25 通用病原体/病因修饰词构词识别：优先识别完整 L0 菌病根（如 放线菌病/利斯特菌病），再识别纯病原体词（XX杆菌性/球菌性/病毒性）
        // 若贪婪前缀吞入了前面已被消费的词（如「新生儿不动杆菌」中的「新生儿」），则缩进到未占用起点重匹配，避免漏抽病原体；
        // 若紧跟「血症」（如「人苍白杆菌菌血症」），回缩末尾多吞的「菌」字以保留「菌血症」。
        foreach (Match m in GenericPathogenModifierRegex().Matches(normalized))
        {
            var matchStart = m.Index;
            var matchLen = m.Length;
            var adjEmpty = string.IsNullOrEmpty(m.Groups["adj"].Value);
            var rawStem = m.Groups["stem"].Value;

            if (!IsRangeFree(matchStart, matchLen))
            {
                var origEnd = matchStart + matchLen;
                var freeStart = matchStart;
                while (freeStart < origEnd && consumed[freeStart])
                    freeStart++;
                if (origEnd - freeStart < 3 || !IsRangeFree(freeStart, origEnd - freeStart))
                    continue;

                var subMatch = GenericPathogenModifierRegex().Match(normalized.Substring(freeStart, origEnd - freeStart));
                if (!subMatch.Success || subMatch.Index != 0 || subMatch.Length != origEnd - freeStart)
                    continue;

                matchStart = freeStart;
                matchLen = subMatch.Length;
                adjEmpty = string.IsNullOrEmpty(subMatch.Groups["adj"].Value);
                rawStem = subMatch.Groups["stem"].Value;
            }

            if (matchLen < 3) continue;

            if (adjEmpty &&
                rawStem.Length >= 4 &&
                rawStem[^1] == '菌' &&
                matchStart + matchLen + 2 <= normalized.Length &&
                normalized.AsSpan(matchStart + matchLen, 2).Equals("血症".AsSpan(), StringComparison.Ordinal))
            {
                var shrunk = rawStem[..^1];
                var shrunkCheck = GenericPathogenModifierRegex().Match(shrunk);
                if (shrunkCheck.Success && shrunkCheck.Length == shrunk.Length)
                {
                    rawStem = shrunk;
                    matchLen--;
                }
            }

            // 防止吞并前缀解剖部位（如 眼阿米巴病 -> 不得将「眼」吸进「眼阿米巴」，应保留「眼」为部位、识别后段真实病根「阿米巴病」）
            var origMatchStart = matchStart;
            var trimmedSitePrefix = false;
            var trimmedSiteLen = 0;
            foreach (var sitePrefix in AnatomicalSiteKeywords.Concat(SingleCharAnatomicalSites))
            {
                if (rawStem.Length >= sitePrefix.Length + 2 &&
                    rawStem.StartsWith(sitePrefix, StringComparison.Ordinal))
                {
                    var tailStem = rawStem[sitePrefix.Length..];
                    var normTailStem = MedicalLexicon.NormalizePathogenStem(tailStem, snapshot);
                    var tailWithBing = tailStem + "病";
                    var normTailWithBing = normTailStem + "病";
                    if (snapshot.RootNodesByTerm.ContainsKey(tailWithBing) ||
                        snapshot.RootNodesByTerm.ContainsKey(normTailWithBing) ||
                        snapshot.RootNodesByTerm.ContainsKey(tailStem) ||
                        snapshot.RootNodesByTerm.ContainsKey(normTailStem) ||
                        activeLexicon.Any(e => e.SurfaceText.Equals(tailStem, StringComparison.Ordinal)) ||
                        tailStem is "阿米巴" or "原虫" or "病毒" or "真菌" or "细菌" or "寄生虫")
                    {
                        matchStart += sitePrefix.Length;
                        matchLen -= sitePrefix.Length;
                        rawStem = tailStem;
                        trimmedSitePrefix = true;
                        trimmedSiteLen = sitePrefix.Length;
                        break;
                    }
                }
            }

            if (matchLen < 2 || !IsRangeFree(matchStart, matchLen))
                continue;

            var val = normalized.Substring(matchStart, matchLen);
            if (val[0] is '无' or '非' or '抗' or '耐' or '杀' or '抑' or '带' or '灭' or '减' ||
                val is "致病菌" or "细菌性" ||
                (rawStem.EndsWith("病毒", StringComparison.Ordinal) && rawStem.Length >= 4 && rawStem[^3] == '型'))
                continue;
            if (!trimmedSitePrefix && matchLen < 3)
                continue;
            if (DynamicRootStopWords.Any(sw => val.Contains(sw, StringComparison.Ordinal)))
                continue;

            if (trimmedSitePrefix && trimmedSiteLen > 0 && IsRangeFree(origMatchStart, trimmedSiteLen))
            {
                var siteText = normalized.Substring(origMatchStart, trimmedSiteLen);
                entities.Add(new ParsedEntity(
                    $"e{seq++}",
                    "AnatomicalSite",
                    siteText,
                    siteText,
                    $"SITE_TRIM_{siteText}",
                    ClinicalAssertionStatus.PresentPositive,
                    0.92m,
                    "site-prefix-trim",
                    origMatchStart,
                    trimmedSiteLen));
                MarkRange(origMatchStart, trimmedSiteLen);
            }

            // R6.1 完整病名优先。病原体正则可能吞入分型，只有整词未命中时才回查最长疾病后缀。
            if (!trimmedSitePrefix && adjEmpty && matchStart + matchLen < normalized.Length &&
                normalized[matchStart + matchLen] == '病' && IsRangeFree(matchStart, matchLen + 1) &&
                !snapshot.RootNodesByTerm.ContainsKey(rawStem + "病") &&
                !snapshot.RootNodesByTerm.ContainsKey(MedicalLexicon.NormalizePathogenStem(rawStem, snapshot) + "病") &&
                !normalized.Contains("免疫接种", StringComparison.Ordinal) && !normalized.Contains("预防", StringComparison.Ordinal))
            {
                for (var cut = 1; cut <= rawStem.Length - 3; cut++)
                {
                    if (!snapshot.RootNodesByTerm.TryGetValue(rawStem[cut..] + "病", out var roots)) continue;

                    // 前缀恰好是该根的完整子节点时保护词界，避免其中的短词被重复抽成疾病。
                    var prefix = rawStem[..cut];
                    if (roots.Any(root => snapshot.GetChildren(root.SourceId).Any(child => child.CleanNameZh == prefix)))
                    {
                        entities.Add(new ParsedEntity($"e{seq++}", "ClinicalSubtype", prefix, prefix,
                            $"IDX_SUBTYPE_{prefix}", ClinicalAssertionStatus.PresentPositive, 0.94m,
                            "index-child-prefix", matchStart, cut));
                        MarkRange(matchStart, cut);
                    }
                    rawStem = rawStem[cut..];
                    matchStart += cut;
                    matchLen -= cut;
                    break;
                }
            }

            var stem = rawStem;
            var normVal = MedicalLexicon.NormalizePathogenStem(stem, snapshot);
            var taxon = InferPathogenTaxon(stem);

            // 若原文紧跟 "病" 字且 "XX病" 自身就是真实 L0 根节点（如 放线菌病/利斯特菌病/阿米巴病），优先抽取完整 CoreDisease
            var afterStemEnd = matchStart + stem.Length;
            if (adjEmpty && afterStemEnd < normalized.Length && normalized[afterStemEnd] == '病' &&
                IsRangeFree(matchStart, stem.Length + 1))
            {
                var diseaseWord = stem + "病";
                var normDiseaseWord = MedicalLexicon.NormalizePathogenStem(stem, snapshot) + "病";
                var hitDiseaseRoot = snapshot.RootNodesByTerm.ContainsKey(diseaseWord) ? diseaseWord
                    : (snapshot.RootNodesByTerm.ContainsKey(normDiseaseWord) ? normDiseaseWord : null);
                if (hitDiseaseRoot is not null)
                {
                    var disEnt = new ParsedEntity(
                        $"e{seq++}",
                        "CoreDisease",
                        diseaseWord,
                        hitDiseaseRoot,
                        $"IDX_ROOT_{hitDiseaseRoot}",
                        ClinicalAssertionStatus.PresentPositive,
                        0.94m,
                        "index-snapshot",
                        matchStart,
                        diseaseWord.Length);
                    entities.Add(disEnt);
                    if (entities.All(e => !(e.Dimension == "Pathogen" && e.NormalizedValue == normVal)))
                    {
                        var pEnt = new ParsedEntity(
                            $"e{seq++}",
                            "Pathogen",
                            stem,
                            normVal,
                            $"PATH_GEN_{normVal}",
                            ClinicalAssertionStatus.PresentPositive,
                            0.90m,
                            "compound",
                            matchStart,
                            stem.Length,
                            taxon);
                        entities.Add(pEnt);
                        relations.Add(new ParsedRelation("CAUSED_BY", disEnt.EntityId, pEnt.EntityId, diseaseWord));
                    }
                    MarkRange(matchStart, diseaseWord.Length);
                    continue;
                }
            }

            entities.Add(new ParsedEntity(
                $"e{seq++}",
                "Pathogen",
                val,
                normVal,
                $"PATH_GEN_{normVal}",
                ClinicalAssertionStatus.PresentPositive,
                0.90m,
                "pathogen-morphology",
                matchStart,
                matchLen,
                taxon));
            MarkRange(matchStart, matchLen);
        }

        // P2.26 通用血清群识别（如 01群 / O1群 / O139群）
        foreach (Match m in SerogroupRegex().Matches(normalized))
        {
            if (!IsRangeFree(m.Index, m.Length)) continue;
            var num = m.Groups["num"].Value;
            var normVal = $"O{num}群";
            entities.Add(new ParsedEntity(
                $"e{seq++}",
                "PathogenSubtype",
                m.Value,
                normVal,
                $"SEROGROUP_O{num}",
                ClinicalAssertionStatus.PresentPositive,
                0.94m,
                "serogroup-regex",
                m.Index,
                m.Length));
            MarkRange(m.Index, m.Length);
        }

        // P2.3 通用诊断兜底扫描：
        // Step 1: 优先剥离临床分型尾缀与常见修饰词前缀（防止 "普通型..." 中的 "普通" 抢跑成 CoreDisease）
        var modPos = 0;
        while (modPos < normalized.Length)
        {
            if (consumed[modPos] || char.IsWhiteSpace(normalized[modPos]))
            {
                modPos++;
                continue;
            }

            string? matchedStage = null;
            foreach (var st in ClinicalStageOrSeveritySubtypes)
            {
                if (modPos + st.Length <= normalized.Length &&
                    IsRangeFree(modPos, st.Length) &&
                    normalized.AsSpan(modPos, st.Length).Equals(st.AsSpan(), StringComparison.Ordinal))
                {
                    matchedStage = st;
                    break;
                }
            }
            if (matchedStage is not null)
            {
                entities.Add(new ParsedEntity(
                    $"e{seq++}",
                    "ClinicalSubtype",
                    matchedStage,
                    matchedStage,
                    $"SUBTYPE_{matchedStage}",
                    ClinicalAssertionStatus.PresentPositive,
                    0.92m,
                    "generic-subtype",
                    modPos,
                    matchedStage.Length));
                MarkRange(modPos, matchedStage.Length);
                modPos += matchedStage.Length;
                continue;
            }

            string? matchedModifier = null;
            foreach (var mod in DynamicModifierTokens)
            {
                if (modPos + mod.Length <= normalized.Length &&
                    IsRangeFree(modPos, mod.Length) &&
                    normalized.AsSpan(modPos, mod.Length).Equals(mod.AsSpan(), StringComparison.Ordinal))
                {
                    matchedModifier = mod;
                    break;
                }
            }

            if (matchedModifier is not null)
            {
                var modDim = matchedModifier switch
                {
                    "急性" or "亚急性" or "慢性" or "复发性" or "持续性" or "早期" or "晚期" or "陈旧性" => "TemporalCourse",
                    "原发性" or "继发性" => "CourseSubtype",
                    "双侧" or "左侧" or "右侧" or "单侧" => "Laterality",
                    _ => "ClinicalSubtype"
                };
                var modCid = matchedModifier == "陈旧性" ? "MOD_OLD_SEQUELAE" : $"MOD_{matchedModifier}";
                entities.Add(new ParsedEntity(
                    $"e{seq++}",
                    modDim,
                    matchedModifier,
                    matchedModifier,
                    modCid,
                    ClinicalAssertionStatus.PresentPositive,
                    0.90m,
                    "generic-modifier",
                    modPos,
                    matchedModifier.Length));
                MarkRange(modPos, matchedModifier.Length);
                modPos += matchedModifier.Length;
                continue;
            }

            modPos++;
        }

        // Step 2: 对未消费区间按短语边界分段，每段内「从右向左」最长探测实时索引 L0 根节点（中文核心疾病右置原则）
        static bool IsRootScanBoundary(char c) =>
            char.IsWhiteSpace(c) || c is ',' or ';' or '(' or ')' or '[' or ']' or '+' or '-' or '、';

        // 右向扫描之前先保护复合词。此时主导词可能还未抽取，直接用原文前缀核对索引子树。
        if (normalized.EndsWith("疾病", StringComparison.Ordinal) || normalized.EndsWith("感染", StringComparison.Ordinal))
        {
            var infection = normalized.EndsWith("感染", StringComparison.Ordinal);
            var end = normalized.Length - 2;
            for (var prefix = Math.Min(12, end - 2); prefix >= 2; prefix--)
            {
                if (!snapshot.RootNodesByTerm.TryGetValue(normalized[..prefix], out var roots)) continue;
                for (var start = Math.Max(prefix, end - 12); start <= end - 2; start++)
                {
                    // “感染”可能已由词典识别，只检查准备占用的部位范围。
                    if (!IsRangeFree(start, (infection ? end : normalized.Length) - start)) continue;
                    var stem = normalized[start..end];
                    var term = stem + (infection ? "炎" : "病");
                    if (!roots.Any(r => snapshot.SubtreeModifierTermsByRootId.TryGetValue(r.SourceId, out var terms) &&
                        terms.Contains(term))) continue;

                    // 炎症名称只能提示部位边界。要求部位本身有索引证据，保留“感染”独立解析。
                    if (infection && !AnatomicalSiteKeywords.Any(k => stem.StartsWith(k, StringComparison.Ordinal) &&
                        AnatomicalSiteKeywords.Contains(stem[k.Length..]))) continue;
                    var surface = infection ? stem : normalized[start..];
                    var value = infection ? stem : term;
                    entities.Add(new ParsedEntity($"e{seq++}", infection ? "AnatomicalSite" : "IndexModifier",
                        surface, value, $"IDX_TERM_{value}", ClinicalAssertionStatus.PresentPositive,
                        0.90m, "index-compound", start, surface.Length));
                    MarkRange(start, surface.Length);
                    break;
                }
            }
        }
        // 通用长词干“另见情况”保护：如 L0 无码「X - 另见情况」在病[2972]下有同名有码直接 L1 子节点，
        // 避免被短根（如「蛋白」）劈断，并拆解紧随其后的「-<ASCII>病」分型后缀接回病[2972]。
        ProtectBareSeeL1Modifiers(normalized, consumed, entities, snapshot, MarkRange, IsRangeFree, ref seq);
        // 通用染色体核型表达抽取（如 45,X / 46,X / 47XXX / 47\uE00FXXX -> 45，X / 47，XXX），对齐「核型」引导根子节点。
        ExtractKaryotypeModifiers(normalized, entities, MarkRange, IsRangeFree, ref seq);

        var hasCoreDiseaseBeforeStep2 = entities.Any(e => e.Dimension == "CoreDisease");
        var hasTbCoreDisease = entities.Any(e => e.Dimension == "CoreDisease" &&
                                                 e.NormalizedValue.Contains("结核", StringComparison.Ordinal));
        var activeSubtreeTermsBeforeStep2 = hasCoreDiseaseBeforeStep2
            ? CollectActiveSubtreeTerms(entities, snapshot)
            : null;

        var segStart = 0;
        while (segStart < normalized.Length)
        {
            while (segStart < normalized.Length && (consumed[segStart] || IsRootScanBoundary(normalized[segStart])))
                segStart++;
            if (segStart >= normalized.Length) break;

            var segEnd = segStart;
            while (segEnd < normalized.Length && !consumed[segEnd] && !IsRootScanBoundary(normalized[segEnd]))
                segEnd++;

            // 在 [segStart, segEnd) 内从右向左探测最长 L0 根节点
            var rightBound = segEnd;
            while (rightBound - segStart >= 2)
            {
                var matchedRoot = false;
                var maxProbe = Math.Min(12, rightBound - segStart);
                for (var len = maxProbe; len >= 2; len--)
                {
                    var probeStart = rightBound - len;
                    if (!IsRangeFree(probeStart, len)) continue;

                    var span = normalized.Substring(probeStart, len);
                    if (DynamicRootStopWords.Contains(span) || span.Contains('的') || span.StartsWith('性'))
                        continue;
                    if (span == "伤寒" &&
                        ((probeStart > 0 && normalized[probeStart - 1] is '鼠' or '疹' or '副') ||
                         (probeStart + 2 < normalized.Length && normalized[probeStart + 2] is '型' or '样')))
                        continue;

                    // 保护：已有核心疾病时，禁止剥离尾字「型」（如 浸润型/结节型/空洞型/感染中毒型）把词干切为独立 CoreDisease；保留「样」（如 苔藓样/湿疹样）
                    if (hasCoreDiseaseBeforeStep2 &&
                        probeStart + len < normalized.Length &&
                        normalized[probeStart + len] == '型')
                        continue;

                    // 保护：结核语境下，「浸润/空洞/结节 + 性」属于肺结核括号非必要修饰词，留给子树修饰词阶段消费，避免误切为独立 L0 疾病
                    if (hasTbCoreDisease &&
                        probeStart + len < normalized.Length &&
                        normalized[probeStart + len] == '性' &&
                        span is "浸润" or "空洞" or "结节")
                        continue;

                    // 通用最长覆盖优先保护：已有核心疾病时，若当前分段内存在严格更长且覆盖本候选短 L0 根词的真实子树节点词条
                    // （如 18793 结核子树下的 3 字「呼吸道」覆盖 2 字 L0 根词「呼吸」），禁止短 L0 根词截断，留给 P2.4 subtree-index 完整消费
                    if (activeSubtreeTermsBeforeStep2 is { Count: > 0 } &&
                        HasStrictlyLongerActiveSubtreeCover(normalized, segStart, segEnd, probeStart, len, activeSubtreeTermsBeforeStep2))
                        continue;

                    if (snapshot.RootNodesByTerm.TryGetValue(span, out var matchedRoots) &&
                        !matchedRoots.IsDefaultOrEmpty &&
                        !(AnatomicalSiteHierarchy.IsKnownHierarchicalSite(span) &&
                          matchedRoots.All(r => IsSeeConditionPlaceholderRoot(r, normalized, snapshot))))
                    {
                        // 保护 1：右向长系统词防截断（如「呼吸系统 / 消化系统」不得被 2 字 L0 根「呼吸 / 消化」拦腰截断）
                        var coveredByLongerSystemSite = false;
                        var maxSysExt = Math.Min(8, segEnd - probeStart);
                        for (var extLen = len + 1; extLen <= maxSysExt; extLen++)
                        {
                            if (!IsRangeFree(probeStart, extLen))
                                continue;
                            var longerSys = normalized.Substring(probeStart, extLen);
                            if (AnatomicalSiteHierarchy.IsKnownSystemSite(longerSys))
                            {
                                coveredByLongerSystemSite = true;
                                break;
                            }
                        }
                        if (coveredByLongerSystemSite)
                            continue;

                        // 保护 2：左词界防劈断长解剖部位（如「十二指肠狭窄 / 直肠狭窄 / 空肠狭窄」禁止被 4991 肠狭窄(K56.6) 从右向左劈断）
                        if (IsCompositeLeafSplittingLongerLeftSite(
                                normalized, segStart, probeStart, span, matchedRoots, IsRangeFree, activeLexicon, snapshot))
                        {
                            continue;
                        }

                        entities.Add(new ParsedEntity(
                            $"e{seq++}",
                            "CoreDisease",
                            span,
                            span,
                            $"IDX_ROOT_{span}",
                            ClinicalAssertionStatus.PresentPositive,
                            0.88m,
                            "index-snapshot",
                            probeStart,
                            len));
                        MarkRange(probeStart, len);
                        rightBound = probeStart;
                        matchedRoot = true;
                        break;
                    }
                }

                if (!matchedRoot)
                {
                    rightBound--;
                }
            }

            segStart = segEnd;
        }

        // P2.32 孤立复合 L0 叶根的语境触发双轨拆解（如「结核性气管狭窄 / 先天性支气管狭窄」中的「气管狭窄 / 支气管狭窄」）
        TryDecomposeCompositeLeafRoots(normalized, consumed, entities, activeLexicon, snapshot, ref seq);

        // P2.35 通用“疾患[16842] / 病[2972]”子树后缀识别（兜底任意未在 L0 出现但以“病/疾患”结尾的器官/系统病变）
        if (entities.All(e => e.Dimension != "CoreDisease"))
        {
            var disorderRoots = new[] { 16842, 2972 }
                .Where(id => snapshot.SubtreeModifierTermsByRootId.ContainsKey(id))
                .ToList();
            if (disorderRoots.Count > 0)
            {
                var dPos = 0;
                while (dPos < normalized.Length)
                {
                    if (consumed[dPos]) { dPos++; continue; }
                    var matchedDisorder = false;
                    var maxProbe = Math.Min(12, normalized.Length - dPos);
                    for (var len = maxProbe; len >= 3; len--)
                    {
                        if (!IsRangeFree(dPos, len)) continue;
                        var span = normalized.Substring(dPos, len);
                        if (span.Any(c => char.IsWhiteSpace(c) || c is ',' or ';' or '(' or ')' or '[' or ']' or '+' or '-' or '、'))
                            continue;
                        string? stem = null;
                        if (span.EndsWith("疾患", StringComparison.Ordinal) && span.Length >= 4)
                            stem = span[..^2];
                        else if (span.EndsWith("病", StringComparison.Ordinal) && span.Length >= 3)
                            stem = span[..^1];
                        if (stem is null || DynamicRootStopWords.Contains(stem)) continue;

                        if (disorderRoots.Any(rid => snapshot.SubtreeModifierTermsByRootId[rid].Contains(stem)))
                        {
                            entities.Add(new ParsedEntity(
                                $"e{seq++}",
                                "CoreDisease",
                                span,
                                span,
                                $"IDX_DISORDER_{stem}",
                                ClinicalAssertionStatus.PresentPositive,
                                0.90m,
                                "disorder-subtree",
                                dPos,
                                len));
                            MarkRange(dPos, len);
                            dPos += len;
                            matchedDisorder = true;
                            break;
                        }
                    }
                    if (!matchedDisorder) dPos++;
                }
            }
        }

        // R6.2 无疾病实体时独立检查原文。只接受首段末尾的完整有编码根，避免把中间的部位词当成病名。
        if (entities.All(e => e.Dimension != "CoreDisease" && e.Status == ClinicalAssertionStatus.PresentPositive) &&
            !normalized.Contains("预防", StringComparison.Ordinal) && !normalized.Contains("免疫接种", StringComparison.Ordinal))
        {
            var end = normalized.IndexOfAny([',', '，', ';', '；']);
            if (end < 0) end = normalized.Length;
            for (var len = Math.Min(end, 12); len >= 2; len--)
            {
                var start = end - len;
                var term = normalized.Substring(start, len);
                if (DynamicRootStopWords.Contains(term) || term.EndsWith('性') ||
                    !snapshot.RootNodesByTerm.TryGetValue(term, out var roots) ||
                    !roots.Any(root => root.CleanNameZh == term && !root.Codes.IsDefaultOrEmpty))
                    continue;

                // 不切开跨界实体。所有带前缀的根词均要求直接子节点能完整解释前缀。
                if (entities.Any(e => e.TextStart < start && e.TextStart + e.TextLength > start)) break;
                if (start > 0 &&
                    !roots.Any(root => root.CleanNameZh == term && snapshot.GetChildren(root.SourceId).Any(child => child.CleanNameZh == normalized[..start])))
                    break;
                entities.Add(new ParsedEntity($"e{seq++}", "CoreDisease", term, term, $"IDX_ROOT_{term}",
                    ClinicalAssertionStatus.PresentPositive, 0.86m, "index-root-rescan", start, len));
                MarkRange(start, len);
                break;
            }

            // 简短全称缺词时，按词尾派生一个检索根。不得覆盖已有实体或已知完整表达。
            if (entities.Count == 0 && normalized.Length is >= 3 and <= 8 &&
                normalized.All(c => c is >= '一' and <= '龥') &&
                !snapshot.RootNodesByTerm.ContainsKey(normalized) &&
                !snapshot.ExactExpressionNodes.ContainsKey(normalized) &&
                !snapshot.NormalizedExpressionNodes.ContainsKey(normalized))
            {
                var stem = normalized switch
                {
                    _ when normalized.EndsWith('症') => normalized[..^1] + "癖",
                    _ when normalized.EndsWith("肿病", StringComparison.Ordinal) => normalized[..^2],
                    _ => null
                };
                if (stem != null && snapshot.RootNodesByTerm.TryGetValue(stem, out var hits) && hits.Length == 1 &&
                    hits[0].CleanNameZh == stem && hits[0].DataQualityStatus == "Normal" &&
                    !hits[0].Codes.IsDefaultOrEmpty && hits[0].Codes.All(c => !c.IsIncomplete) &&
                    hits[0].NodeType != IndexNodeType.RedirectOnly &&
                    (normalized.EndsWith('症') || (stem.Length == 1 && hits[0].NonEssentialModifiers.Contains("病"))))
                {
                    entities.Add(new ParsedEntity($"e{seq++}", "CoreDisease", normalized, stem, $"IDX_ROOT_{stem}",
                        ClinicalAssertionStatus.PresentPositive, 0.75m, "index-ending", 0, normalized.Length));
                    MarkRange(0, normalized.Length);
                }
            }

            // R6.3 无根时才反查下级节点。只恢复结构化成分，编码仍由正常搜索和校验生成。
            if (entities.All(e => e.Dimension != "CoreDisease") &&
                FindExactIndexChain(normalized, snapshot) is { } chain)
            {
                var offset = 0;
                foreach (var node in chain)
                {
                    var word = node.CleanNameZh;
                    var isRoot = node.Level == 0;
                    if (isRoot || !entities.Any(e => e.SurfaceText == word && e.TextStart == offset))
                    {
                        entities.Add(new ParsedEntity($"e{seq++}", isRoot ? "CoreDisease" : "IndexModifier",
                            word, word, isRoot ? $"IDX_ROOT_{word}" : $"IDX_MOD_{word}",
                            ClinicalAssertionStatus.PresentPositive, 0.85m, "index-ancestor", offset, word.Length));
                    }
                    MarkRange(offset, word.Length);
                    offset += word.Length;
                }
            }
        }

        // P2.4 从已确认主导词的子树中提取剩余修饰词。
        var subtreeTerms = CollectActiveSubtreeTerms(entities, snapshot);
        if (subtreeTerms.Count > 0)
        {
            var subPos = 0;
            while (subPos < normalized.Length)
            {
                var ch = normalized[subPos];
                if (consumed[subPos] || char.IsWhiteSpace(ch) || ch is ',' or ';' or '(' or ')' or '[' or ']' or '+' or '-' or '、')
                {
                    subPos++;
                    continue;
                }

                var matchedSub = false;
                var maxSubProbe = Math.Min(12, normalized.Length - subPos);
                for (var len = maxSubProbe; len >= 1; len--)
                {
                    if (!IsRangeFree(subPos, len)) continue;
                    var span = normalized.Substring(subPos, len);
                    if (len == 1 && !SingleCharAnatomicalSites.Contains(span) && !SingleCharSubtypeTokens.Contains(span))
                        continue;
                    if (len == 1 && SingleCharAnatomicalSites.Contains(span) &&
                        IntersectsKnownHierarchicalSiteAt(normalized, subPos, consumed, IsRangeFree, subtreeTerms, snapshot))
                        continue;
                    if (span.Any(c => char.IsWhiteSpace(c) || c is ',' or ';' or '(' or ')' or '[' or ']' or '+' or '-' or '、'))
                        continue;
                    if (DynamicRootStopWords.Contains(span) || span.Contains('的') || span.StartsWith('性'))
                        continue;
                    if (HasLongerUnmatchedSystemSiteAt(normalized, subPos, len, IsRangeFree, subtreeTerms))
                        continue;

                    if (subtreeTerms.Contains(span))
                    {
                        var isTropicLymph = span == "淋巴" && subPos > 0 && normalized[subPos - 1] is '亲' or '嗜' or '抗';
                        var isSite = (len == 1 && SingleCharAnatomicalSites.Contains(span)) ||
                                     (!isTropicLymph && span is "淋巴" or "淋巴管") ||
                                     AnatomicalSiteKeywords.Any(k => span.Contains(k, StringComparison.Ordinal));
                        var isSubtype = len == 1 && SingleCharSubtypeTokens.Contains(span);
                        var dim = isSubtype ? "ClinicalSubtype" : (isSite ? "AnatomicalSite" : "IndexModifier");
                        var cid = isSubtype ? $"SUB_IDX_{span}" : (isSite ? $"SITE_IDX_{span}" : $"IDX_MOD_{span}");
                        entities.Add(new ParsedEntity(
                            $"e{seq++}",
                            dim,
                            span,
                            span,
                            cid,
                            ClinicalAssertionStatus.PresentPositive,
                            0.86m,
                            "subtree-index",
                            subPos,
                            len));
                        MarkRange(subPos, len);
                        subPos += len;
                        matchedSub = true;
                        break;
                    }
                }

                if (!matchedSub)
                {
                    subPos++;
                }
            }
        }

        // P2.402 通用层次解剖部位补充扫描（置于 P2.4 精确子树回查之后，仅处理未被真实子树消费的精确层级部位如 颈椎/胸椎/腰椎/股骨/下颌/肌腱）
        if (entities.Any(e => e.Dimension is "CoreDisease" or "Pathogen"))
        {
            var hPos = 0;
            while (hPos < normalized.Length)
            {
                var ch = normalized[hPos];
                if (consumed[hPos] || char.IsWhiteSpace(ch) || ch is ',' or ';' or '(' or ')' or '[' or ']' or '+' or '-' or '、')
                {
                    hPos++;
                    continue;
                }

                var matchedHier = false;
                var maxHierProbe = Math.Min(8, normalized.Length - hPos);
                for (var len = maxHierProbe; len >= 2; len--)
                {
                    if (!CanMatchHierarchicalSiteAt(normalized, hPos, len, consumed, IsRangeFree, subtreeTerms, snapshot, out var span))
                        continue;

                    entities.Add(new ParsedEntity(
                        $"e{seq++}",
                        "AnatomicalSite",
                        span,
                        span,
                        $"SITE_HIER_{span}",
                        ClinicalAssertionStatus.PresentPositive,
                        0.87m,
                        "site-hierarchy",
                        hPos,
                        len));
                    MarkRange(hPos, len);
                    hPos += len;
                    matchedHier = true;
                    break;
                }

                if (!matchedHier)
                    hPos++;
            }
        }

        // P2.405 单字 L0 疾病大树兜底（仅当诊断完全未提取到任何 CoreDisease 时对短语尾字激活，绝不斩断「淋巴结」等复合部位）
        if (entities.All(e => e.Dimension != "CoreDisease") && snapshot.SingleCharDiseaseRoots.Count > 0)
        {
            var sStart = 0;
            while (sStart < normalized.Length)
            {
                while (sStart < normalized.Length && (consumed[sStart] || IsRootScanBoundary(normalized[sStart])))
                    sStart++;
                if (sStart >= normalized.Length) break;

                var sEnd = sStart;
                while (sEnd < normalized.Length && !consumed[sEnd] && !IsRootScanBoundary(normalized[sEnd]))
                    sEnd++;

                if (sEnd - sStart >= 2)
                {
                    var tailPos = sEnd - 1;
                    var tailChar = normalized.Substring(tailPos, 1);
                    if (snapshot.SingleCharDiseaseRoots.Contains(tailChar))
                    {
                        entities.Add(new ParsedEntity(
                            $"e{seq++}",
                            "CoreDisease",
                            tailChar,
                            tailChar,
                            $"IDX_ROOT_{tailChar}",
                            ClinicalAssertionStatus.PresentPositive,
                            0.86m,
                            "index-single-char-root",
                            tailPos,
                            1));
                        MarkRange(tailPos, 1);
                    }
                }
                sStart = sEnd;
            }
        }
        else if (snapshot.SingleCharDiseaseRoots.Count > 0)
        {
            // P2.405b 复合疾病词尾单字主导词补充（如「结核性支气管淋巴瘘」中结核/支气管/淋巴已被消费，保留高置信尾字中心词「瘘」以打通单主导词索引链路）
            var pStart = 0;
            while (pStart < normalized.Length)
            {
                while (pStart < normalized.Length && IsRootScanBoundary(normalized[pStart]))
                    pStart++;
                if (pStart >= normalized.Length) break;

                var pEnd = pStart;
                while (pEnd < normalized.Length && !IsRootScanBoundary(normalized[pEnd]))
                    pEnd++;

                if (pEnd - pStart >= 2)
                {
                    var tailPos = pEnd - 1;
                    if (!consumed[tailPos])
                    {
                        var hasAdjectivalPrefixDisease = entities.Any(e =>
                            e.Dimension is "CoreDisease" or "Pathogen" &&
                            e.TextStart >= pStart &&
                            e.TextLength > 0 &&
                            e.TextStart + e.TextLength < tailPos &&
                            !e.SurfaceText.EndsWith("性", StringComparison.Ordinal) &&
                            normalized[e.TextStart + e.TextLength] == '性');

                        var tailChar = normalized.Substring(tailPos, 1);
                        if (hasAdjectivalPrefixDisease &&
                            snapshot.SingleCharDiseaseRoots.Contains(tailChar) &&
                            SecondarySingleCharDiseaseHeads.Contains(tailChar) &&
                            entities.All(e => !(e.Dimension == "CoreDisease" && string.Equals(e.NormalizedValue, tailChar, StringComparison.Ordinal))))
                        {
                            entities.Add(new ParsedEntity(
                                $"e{seq++}",
                                "CoreDisease",
                                tailChar,
                                tailChar,
                                $"IDX_ROOT_{tailChar}",
                                ClinicalAssertionStatus.PresentPositive,
                                0.86m,
                                "index-single-char-root",
                                tailPos,
                                1));
                            MarkRange(tailPos, 1);
                        }
                    }
                }
                pStart = pEnd;
            }
        }

        // P2.41 单字词典兜底扫描（在 P2.4 子树复合部位识别之后执行，防止「眼」斩断「眼睑/眼周区」）
        // 同时回补被 CoreDisease 吞掉的紧邻单字限定词：仅当已匹配 CoreDisease 经 SeeAlso 指向 Level>=1 子树
        // 且该单字精确匹配目标节点的直接子节点名时提取（如「硬腭裂伴有软腭裂」->「硬/软」）。
        foreach (var dis in entities.Where(e =>
                     e.Dimension == "CoreDisease" &&
                     e.Status == ClinicalAssertionStatus.PresentPositive &&
                     e.TextStart > 0 &&
                     !consumed[e.TextStart - 1]).ToList())
        {
            var prevCh = normalized[dis.TextStart - 1];
            if (prevCh is < '一' or > '龥') continue;
            var prevStr = prevCh.ToString();
            if (!snapshot.RootNodesByTerm.TryGetValue(dis.NormalizedValue, out var dRoots) || dRoots.IsDefaultOrEmpty)
                continue;
            var matchedSubtreeSingle = dRoots.Any(r =>
                snapshot.GetRedirects(r.SourceId).Any(edge =>
                    edge.RedirectType == RedirectType.SeeAlso &&
                    edge.TargetKind == "InternalNode" &&
                    edge.TargetSourceId.HasValue &&
                    snapshot.NodesBySourceId.TryGetValue(edge.TargetSourceId.Value, out var target) &&
                    target.Level >= 1 &&
                    snapshot.GetChildren(target.SourceId).Any(ch =>
                        string.Equals(ch.CleanNameZh, prevStr, StringComparison.Ordinal))));
            if (matchedSubtreeSingle)
            {
                entities.Add(new ParsedEntity(
                    $"e{seq++}",
                    "IndexModifier",
                    prevStr,
                    prevStr,
                    $"IDX_SUB_SINGLE_{prevStr}",
                    ClinicalAssertionStatus.PresentPositive,
                    0.86m,
                    "seealso-subtree-single",
                    dis.TextStart - 1,
                    1));
                MarkRange(dis.TextStart - 1, 1);
            }
        }
        for (var sp = 0; sp < normalized.Length; sp++)
        {
            if (consumed[sp]) continue;
            var hitSingle = activeLexicon.FirstOrDefault(e =>
                e.SurfaceText.Length == 1 &&
                normalized[sp] == e.SurfaceText[0]);
            if (hitSingle is not null)
            {
                entities.Add(new ParsedEntity(
                    $"e{seq++}",
                    hitSingle.Dimension,
                    hitSingle.SurfaceText,
                    hitSingle.NormalizedValue,
                    hitSingle.CanonicalConceptId,
                    ClinicalAssertionStatus.PresentPositive,
                    0.92m,
                    "rule+lexicon-single",
                    sp,
                    1,
                    hitSingle.TaxonClass));
                MarkRange(sp, 1);
            }
        }

        // P2.42 方位前缀复合部位两级拆解（如 上呼吸道 -> 上 + 呼吸道，外耳道 -> 外 + 耳道）
        foreach (var siteEnt in entities.Where(e =>
                     e.Status == ClinicalAssertionStatus.PresentPositive &&
                     e.Dimension is "AnatomicalSite" or "IndexModifier" &&
                     e.SurfaceText.Length is >= 3 and <= 6).ToList())
        {
            var first = siteEnt.SurfaceText[0];
            if (first is not ('上' or '下' or '左' or '右' or '前' or '后' or '内' or '外'))
                continue;
            var organTail = siteEnt.SurfaceText[1..];
            if (!subtreeTerms.Contains(organTail) &&
                !AnatomicalSiteKeywords.Any(k => organTail.Contains(k, StringComparison.Ordinal)) &&
                !(organTail.Length >= 3 && organTail[^1] is '道' or '管' or '腔' or '叶' or '室' or '房' or '瓣'))
                continue;

            var dirStr = first.ToString();
            if (entities.All(e => !string.Equals(e.SurfaceText, dirStr, StringComparison.Ordinal)))
            {
                entities.Add(new ParsedEntity(
                    $"e{seq++}",
                    "IndexModifier",
                    dirStr,
                    dirStr,
                    $"DIR_{dirStr}",
                    ClinicalAssertionStatus.PresentPositive,
                    0.82m,
                    "site-split",
                    siteEnt.TextStart,
                    1));
            }
            if (entities.All(e => !string.Equals(e.NormalizedValue, organTail, StringComparison.Ordinal)))
            {
                entities.Add(new ParsedEntity(
                    $"e{seq++}",
                    "AnatomicalSite",
                    organTail,
                    organTail,
                    $"SITE_SPLIT_{organTail}",
                    ClinicalAssertionStatus.PresentPositive,
                    0.84m,
                    "site-split",
                    siteEnt.TextStart + 1,
                    organTail.Length));
            }
        }

        // P2.44 构词后缀“性”通用吸附（例如「结核性大咯血」中“结核”吸收紧随“性”得 SurfaceText="结核性", NormalizedValue="结核"；
        // 排除“性病”“性别”等“性X”独立实词）
        for (var i = 0; i < entities.Count; i++)
        {
            var e = entities[i];
            if (e.TextStart < 0 || e.TextLength <= 0) continue;
            if (e.Dimension is not ("CoreDisease" or "Pathogen" or "Etiology" or "ClinicalSubtype")) continue;
            if (e.SurfaceText.EndsWith("性", StringComparison.Ordinal)) continue;

            var endIdx = e.TextStart + e.TextLength;
            if (endIdx < normalized.Length && normalized[endIdx] == '性' && !consumed[endIdx])
            {
                var after = normalized[endIdx..];
                if (!after.StartsWith("性病", StringComparison.Ordinal) &&
                    !after.StartsWith("性别", StringComparison.Ordinal) &&
                    !after.StartsWith("性格", StringComparison.Ordinal) &&
                    !after.StartsWith("性功能", StringComparison.Ordinal) &&
                    !after.StartsWith("性早熟", StringComparison.Ordinal) &&
                    !after.StartsWith("性激素", StringComparison.Ordinal) &&
                    !after.StartsWith("性发育", StringComparison.Ordinal) &&
                    !after.StartsWith("性传染", StringComparison.Ordinal) &&
                    !after.StartsWith("性传播", StringComparison.Ordinal) &&
                    !after.StartsWith("性交", StringComparison.Ordinal) &&
                    !after.StartsWith("性腺", StringComparison.Ordinal))
                {
                    consumed[endIdx] = true;
                    entities[i] = e with
                    {
                        SurfaceText = e.SurfaceText + "性",
                        TextLength = e.TextLength + 1
                    };
                }
            }
        }

        // 子节点重复主导词尾部时，先保留完整的未消费前缀，避免兜底分词丢掉单字母。
        // 只在当前主导词的直属子节点与整条诊断完全相同时生效，不扩充通用词典。
        if (entities.Count == 1 && entities[0] is { Dimension: "CoreDisease", TextStart: > 0 } core &&
            core.TextStart + core.TextLength == normalized.Length && IsRangeFree(0, core.TextStart) &&
            snapshot.RootNodesByTerm.TryGetValue(core.NormalizedValue, out var anchors) &&
            anchors.Any(root => snapshot.GetChildren(root.SourceId).Any(child => child.CleanNameZh == normalized)))
        {
            var prefix = normalized[..core.TextStart];
            entities.Add(new ParsedEntity($"e{seq++}", "IndexModifier", prefix, prefix, $"IDX_PREFIX_{prefix}",
                ClinicalAssertionStatus.PresentPositive, 0.90m, "index-child-prefix", 0, prefix.Length));
            MarkRange(0, prefix.Length);
        }

        // P2.45 未消费有效片段兜底保留（用于 L1+ 子树柔化下钻，不产生 L0 主导词）
        if (entities.Any(e => e.Dimension is "CoreDisease" or "Pathogen"))
        {
            static bool IsFallbackBoundary(char c) =>
                char.IsWhiteSpace(c) || c is ',' or ';' or '(' or ')' or '[' or ']' or '+' or '、';

            var fPos = 0;
            while (fPos < normalized.Length)
            {
                if (consumed[fPos] || IsFallbackBoundary(normalized[fPos]) || char.IsAsciiDigit(normalized[fPos]) || char.IsAsciiLetter(normalized[fPos]))
                {
                    fPos++;
                    continue;
                }

                var fEnd = fPos;
                while (fEnd < normalized.Length && !consumed[fEnd] && !IsFallbackBoundary(normalized[fEnd]) && !char.IsAsciiDigit(normalized[fEnd]))
                    fEnd++;

                var rawFrag = normalized.Substring(fPos, fEnd - fPos)
                    .Trim('-', '的', '与', '和', '或', '及', '伴', '并', '在', '对', '于', '为', '由', '经', '被');
                if (rawFrag.Length is >= 2 and <= 10 &&
                    !FallbackFragmentStopWords.Contains(rawFrag) &&
                    !DynamicRootStopWords.Contains(rawFrag) &&
                    entities.All(e => !string.Equals(e.SurfaceText, rawFrag, StringComparison.OrdinalIgnoreCase) &&
                                      !string.Equals(e.NormalizedValue, rawFrag, StringComparison.OrdinalIgnoreCase)))
                {
                    var isSiteKeyword = AnatomicalSiteKeywords.Contains(rawFrag, StringComparer.Ordinal);
                    entities.Add(new ParsedEntity(
                        $"e{seq++}",
                        isSiteKeyword ? "AnatomicalSite" : "FallbackModifier",
                        rawFrag,
                        rawFrag,
                        isSiteKeyword ? $"SITE_FRAG_{rawFrag}" : $"FRAG_{rawFrag}",
                        ClinicalAssertionStatus.PresentPositive,
                        isSiteKeyword ? 0.84m : 0.72m,
                        "unconsumed-fragment",
                        fPos,
                        fEnd - fPos));
                }
                else if (rawFrag.Length == 1 && SingleCharAnatomicalSites.Contains(rawFrag) &&
                         entities.All(e => !string.Equals(e.NormalizedValue, rawFrag, StringComparison.Ordinal)))
                {
                    entities.Add(new ParsedEntity(
                        $"e{seq++}",
                        "AnatomicalSite",
                        rawFrag,
                        rawFrag,
                        $"SITE_FRAG_{rawFrag}",
                        ClinicalAssertionStatus.PresentPositive,
                        0.78m,
                        "unconsumed-fragment",
                        fPos,
                        1));
                }
                else if (rawFrag.Length == 1 && IsSeveritySingleCharPrefix(rawFrag, normalized, fEnd))
                {
                    entities.Add(new ParsedEntity(
                        $"e{seq++}",
                        "Severity",
                        rawFrag,
                        rawFrag,
                        rawFrag == "大" ? "SEV_MASSIVE" : "SEV_SEVERE",
                        ClinicalAssertionStatus.PresentPositive,
                        0.85m,
                        "severity-prefix",
                        fPos,
                        1));
                }

                fPos = fEnd;
            }
        }

        // P2.5 因果句式主客体分支拆解（如 "食物中毒引起的鼻息肉"：前件降维为病因线索，后件保留为疾病主体）
        var claimedCausalEntityIds = new HashSet<string>(StringComparer.Ordinal);
        string? claimedCausalPhrase = null;
        var causalMatch = CausalClauseRegex().Match(normalized);
        if (causalMatch.Success)
        {
            var connStart = causalMatch.Index;
            var connEnd = causalMatch.Index + causalMatch.Length;
            var hasSubjectAfterConn = entities.Any(e => e.Dimension == "CoreDisease" && e.TextStart >= connEnd);
            if (hasSubjectAfterConn)
            {
                claimedCausalPhrase = causalMatch.Value;
                for (var i = 0; i < entities.Count; i++)
                {
                    var e = entities[i];
                    if (e.Dimension == "CoreDisease" && e.TextLength > 0 && e.TextStart >= 0 && e.TextStart + e.TextLength <= connStart)
                    {
                        entities[i] = e with
                        {
                            Dimension = "Etiology",
                            Source = $"{e.Source}+causal-etiology"
                        };
                        claimedCausalEntityIds.Add(e.EntityId);
                    }
                }
            }
        }

        // P2.6 霍乱生物型医学语义线索推断（如“古典生物型霍乱”：推断霍乱弧菌 + O1群，并诚实声明无字面等价节点）
        if (entities.Any(e => e.Dimension == "CoreDisease" && e.NormalizedValue == "霍乱") &&
            entities.Any(e => e.Dimension == "PathogenSubtype" && e.CanonicalConceptId is "BIOVAR_CLASSICAL" or "BIOVAR_ELTOR"))
        {
            if (entities.All(e => e.Dimension != "Pathogen"))
            {
                entities.Add(new ParsedEntity(
                    $"e{seq++}",
                    "Pathogen",
                    "霍乱弧菌",
                    "霍乱弧菌",
                    "PATH_VIBRIO_CHOLERAE",
                    ClinicalAssertionStatus.PresentPositive,
                    0.92m,
                    "semantic-inference",
                    0,
                    0,
                    "Bacteria"));
            }

            if (entities.All(e => e.CanonicalConceptId != "SEROGROUP_O1"))
            {
                entities.Add(new ParsedEntity(
                    $"e{seq++}",
                    "PathogenSubtype",
                    "O1群",
                    "O1群",
                    "SEROGROUP_O1",
                    ClinicalAssertionStatus.PresentPositive,
                    0.92m,
                    "semantic-inference",
                    0,
                    0));
            }

            if (normalized.Contains("古典生物型", StringComparison.Ordinal))
            {
                warnings.Add("语义解释：第1卷索引表无字面完全等于“古典生物型”的修饰词节点，已按医学语义关联至[古典型(15887)]与[由于01群霍乱弧菌(15889)→霍乱生物型(15891)]两条独立真实路径供交叉验证。");
            }
        }

        // P2.9 清理方括号别名注释 [...] 内与主体重复的 CoreDisease（如「假膜性肠炎[难辨梭状芽孢杆菌肠炎]」的第二个「肠炎」），保留括号内病原体等有效限定
        RemoveDuplicateCoreDiseaseInSquareBrackets(normalized, entities);

        // P3/P4 处理患者上下文（如 AgeGroup=Newborn）
        if (!string.IsNullOrWhiteSpace(context?.AgeGroup) &&
            (context.AgeGroup.Contains("Newborn", StringComparison.OrdinalIgnoreCase) || context.AgeGroup.Contains("新生儿")))
        {
            if (entities.All(e => e.Dimension != "NeonatalContext"))
            {
                entities.Add(new ParsedEntity($"e{seq++}", "NeonatalContext", context.AgeGroup, "新生儿", "CTX_NEONATAL", ClinicalAssertionStatus.PresentPositive, 1.0m, "context", 0, 0));
            }
        }

        // 只有原解析没有实体且全文仅含分级时进入背景信息通道，保留已识别的临床诊断。
        if (entities.Count == 0 && normalized.EndsWith('级') &&
            StandaloneGradeRegex().Match(normalized) is { Success: true } grade)
        {
            var scale = grade.Groups["scale"].Value;
            var level = grade.Groups["grade"].Value.Normalize(System.Text.NormalizationForm.FormKC);
            entities.Add(new ParsedEntity("e1", "ClinicalGrade", normalized, level + "级", scale,
                ClinicalAssertionStatus.PresentPositive, 1m, "standalone-grade", 0, normalized.Length));
            warnings.Add($"仅提供{scale}分级（{level}级），请核对量表及基础诊断，不能由等级单独推断疾病。");
            return Task.FromResult(new DiagnosisParseResult(original, normalized, entities, testEvidences,
                relations, missingDims, [], ambiguities, warnings, "ContextOnly", 1m));
        }

        // 仅修补实际被截断的形态识别结果，已有属种分型及独立限定保持原样。
        if (phrases.TryGetValue(normalized, out var phrase) && phrase.End > 0)
        {
            var prefix = entities.Where(e => e.TextStart < phrase.Name.Length).ToList();
            var partial = prefix.FirstOrDefault(e => e.Dimension == "Pathogen" && e.Source == "pathogen-morphology");
            if (partial is { TextStart: > 0 } &&
                phrase.Name[partial.TextStart..] == partial.NormalizedValue &&
                prefix.All(e => e.Status == ClinicalAssertionStatus.PresentPositive &&
                    (e == partial || (e.Dimension is "AnatomicalSite" or "FallbackModifier" &&
                     e.TextStart + e.TextLength <= partial.TextStart &&
                     !relations.Any(r => r.SourceEntityId == e.EntityId || r.TargetEntityId == e.EntityId)))) &&
                entities.Any(e => e.Dimension == "CoreDisease" && e.TextStart == phrase.End))
            {
                var length = phrase.Name.Length + (normalized[phrase.Name.Length] == '性' ? 1 : 0);
                entities.RemoveAll(e => e != partial && prefix.Contains(e));
                entities[entities.IndexOf(partial)] = partial with
                {
                    SurfaceText = normalized[..length], NormalizedValue = phrase.Name,
                    CanonicalConceptId = $"PATH_GEN_{phrase.Name}", Source = "index-pathogen",
                    TextStart = 0, TextLength = length, TaxonClass = InferPathogenTaxon(phrase.Name)
                };
            }
        }
        // P5 语义关系抽取
        ExtractRelations(normalized, entities, testEvidences, relations, claimedCausalEntityIds, claimedCausalPhrase);

        // P6 缺失维度显式补全、8 大类结构化诊断模型构建与疾病大类推断
        CompleteMissingDimensions(normalized, entities, testEvidences, relations, missingDims, context);
        var categoryHint = InferDiseaseCategoryHint(normalized, entities);

        // 提取未映射到索引基础主干的临床修饰词（供第二段临床版2.0消费或返回提示，同时保留 Severity 等无法入树的程度修饰词）
        var unmapped = entities
            .Where(e => e.Dimension is "ClinicalSubtype" or "TemporalCourse" or "CourseSubtype" or "TreatmentHistory" or "DrugResistance" or "Morphology" or "Severity" ||
                        (e.Dimension == "SiteQualifier" && e.CanonicalConceptId is "MOD_OTHER_SITE" or "MOD_SPECIFIED_SITE_NEC"))
            .Select(e => e.SurfaceText)
            .Distinct(StringComparer.Ordinal)
            .ToList();

        var structuredProfile = BuildStructuredProfile(
            normalized,
            categoryHint,
            entities,
            relations,
            missingDims,
            ambiguities,
            warnings);

        return Task.FromResult(new DiagnosisParseResult(
            original,
            normalized,
            entities,
            testEvidences,
            relations,
            missingDims,
            unmapped,
            ambiguities,
            warnings,
            categoryHint,
            entities.Count > 0 ? 0.96m : 0.40m,
            structuredProfile));
    }

    // 复用快照的二字倒排表。候选必须能沿父指针回到可检索的根，并按正序或倒序完整还原输入。
    private static List<IndexNodeRuntime>? FindExactIndexChain(string text, IcdKnowledgeSnapshot snapshot)
    {
        if (text.Length is < 3 or > 32) return null;
        List<IndexNodeRuntime>? match = null;
        var seen = new HashSet<int>();
        for (var i = 0; i < text.Length - 1; i++)
        {
            if (!snapshot.BigramToCodedNodeIds.TryGetValue(text.Substring(i, 2), out var ids)) continue;
            foreach (var id in ids)
            {
                if (!seen.Add(id) || !snapshot.NodesBySourceId.TryGetValue(id, out var node) ||
                    node.Level < 1 || node.CleanNameZh.Length == 0 ||
                    !(text.StartsWith(node.CleanNameZh, StringComparison.Ordinal) ||
                      text.EndsWith(node.CleanNameZh, StringComparison.Ordinal))) continue;

                // 清洗名不含括号限定。若下级还存在不同编码，不能仅凭清洗名提前锁定这个分支。
                if (!node.NonEssentialModifiers.IsDefaultOrEmpty &&
                    snapshot.GetChildren(id).Any(child => child.Codes.Any(code =>
                        !node.Codes.Any(current => current.SubcategoryPrefix == code.SubcategoryPrefix))))
                    continue;

                var path = new List<IndexNodeRuntime> { node };
                while (node.Level > 0 && snapshot.NodesBySourceId.TryGetValue(node.ParentSourceId, out var parent) &&
                       parent.Level == node.Level - 1 && parent.CleanNameZh.Length > 0)
                {
                    path.Add(parent);
                    node = parent;
                }
                if (node.Level != 0 || !snapshot.RootNodesByTerm.TryGetValue(node.CleanNameZh, out var roots) ||
                    !roots.Any(r => r.SourceId == node.SourceId) ||
                    path.Any(n => n.DataQualityStatus == "Blocked" || n.NodeType == IndexNodeType.RelationConnector))
                    continue;
                if (string.Concat(path.Select(n => n.CleanNameZh)) != text)
                {
                    path.Reverse();
                    if (string.Concat(path.Select(n => n.CleanNameZh)) != text) continue;
                }
                // 同名多路径存在歧义，保留原有匹配逻辑。
                if (match is not null) return null;
                match = path;
            }
        }
        return match;
    }

    // Bare “无” is ambiguous outside this complete, indexed change-event construction.
    // The source path establishes the event's word boundary, not an asserted adjustment problem or a code.
    private static bool HasIndexedChangeIssueBoundary(string subject, IcdKnowledgeSnapshot snapshot)
    {
        var eventName = subject[..^2]; // trailing 问题 has already been checked
        if ((!eventName.StartsWith('换') && !eventName.EndsWith("转换", StringComparison.Ordinal)) ||
            eventName.IndexOfAny(['或', '和', '与', '及']) >= 0 ||
            !snapshot.RootNodesByTerm.TryGetValue("问题", out var roots))
            return false;

        bool IsIndexedTerm(string text) =>
            snapshot.RootNodesByTerm.ContainsKey(text) ||
            snapshot.ExactExpressionNodes.ContainsKey(text) ||
            snapshot.VerifiedExpressionNodes.ContainsKey(text) ||
            snapshot.BroaderExpressionNodes.ContainsKey(text) ||
            snapshot.NormalizedExpressionNodes.ContainsKey(IndexExpression.Normalize(text));

        if (IsIndexedTerm("无" + eventName) || IsIndexedTerm("无" + subject))
            return false;

        static bool IsOrdinary(IndexNodeRuntime node) =>
            node.DataQualityStatus == "Normal" && node.RedirectType == RedirectType.None && !node.HasNec && !node.HasNos;

        var hasChangeBoundary = roots.Any(root =>
            root is { Level: 0, ParentSourceId: 0, CleanNameZh: "问题", NodeType: IndexNodeType.LeadTerm } && IsOrdinary(root) &&
            snapshot.GetChildren(root.SourceId).Any(branch =>
                branch is { Level: 1, CleanNameZh: "适应", NodeType: IndexNodeType.Modifier } &&
                branch.ParentSourceId == root.SourceId && IsOrdinary(branch) &&
                snapshot.GetChildren(branch.SourceId).Any(leaf =>
                    leaf is { Level: 2, NodeType: IndexNodeType.CodeTerminal } && leaf.ParentSourceId == branch.SourceId &&
                    leaf.CleanNameZh == eventName && IsOrdinary(leaf))));

        // Precomputed postings locate native coded leaves that need not be in an expression map.
        // Only their exact whole name can veto the new absence interpretation.
        bool IsNativeExactLeaf(string text) =>
            snapshot.BigramToCodedNodeIds.TryGetValue(text[..2], out var ids) &&
            ids.Any(id => snapshot.NodesBySourceId.TryGetValue(id, out var node) &&
                node is { Level: > 0, IsLeaf: true, NodeType: IndexNodeType.CodeTerminal } &&
                node.DataQualityStatus != "Blocked" && node.CleanNameZh == text);

        return hasChangeBoundary && !IsNativeExactLeaf("无" + eventName) && !IsNativeExactLeaf("无" + subject);
    }

    private static string NormalizeText(string text)
    {
        return text.Trim()
            .Replace('（', '(')
            .Replace('）', ')')
            .Replace('［', '[')
            .Replace('］', ']')
            .Replace('，', ',')
            .Replace('；', ';')
            .Replace('＋', '+')
            .Replace('－', '-');
    }

    private static void RemoveDuplicateCoreDiseaseInSquareBrackets(string normalized, List<ParsedEntity> entities)
    {
        var bracketRanges = new List<(int Start, int End)>();
        var idx = 0;
        while ((idx = normalized.IndexOf('[', idx)) >= 0)
        {
            var closeIdx = normalized.IndexOf(']', idx + 1);
            if (closeIdx < 0) break;
            bracketRanges.Add((idx, closeIdx));
            idx = closeIdx + 1;
        }
        if (bracketRanges.Count == 0) return;

        bool InSquareBrackets(int pos) => bracketRanges.Any(r => pos >= r.Start && pos <= r.End);

        var outsideCoreDiseases = entities
            .Where(e => e.Dimension == "CoreDisease" && !InSquareBrackets(e.TextStart))
            .ToList();
        if (outsideCoreDiseases.Count == 0) return;

        entities.RemoveAll(e =>
            e.Dimension == "CoreDisease" &&
            InSquareBrackets(e.TextStart) &&
            outsideCoreDiseases.Any(o =>
                string.Equals(o.NormalizedValue, e.NormalizedValue, StringComparison.Ordinal) ||
                string.Equals(o.CanonicalConceptId, e.CanonicalConceptId, StringComparison.Ordinal)));
    }

    private static readonly Lazy<FrozenDictionary<string, ImmutableArray<CompoundExpansionRuntime>>> DefaultCompoundMap =
        new(DefaultMedicalDictionarySeed.GetDefaultCompoundExpansions);

    private static void ExpandCompoundSemantics(
        MedicalTermRuntime entry,
        string matchedSurface,
        int basePos,
        string normalizedText,
        IcdKnowledgeSnapshot snapshot,
        ref int seq,
        List<ParsedEntity> entities,
        List<ParsedRelation> relations)
    {
        var sourceId = entities[^1].EntityId;
        var map = snapshot.CompoundExpansionsByConcept.Count > 0
            ? snapshot.CompoundExpansionsByConcept
            : DefaultCompoundMap.Value;

        IEnumerable<CompoundExpansionRuntime> CollectRules()
        {
            if (map.TryGetValue($"SURF:{entry.SurfaceText}", out var surfRules))
            {
                foreach (var r in surfRules) yield return r;
            }
            if (map.TryGetValue(entry.CanonicalConceptId, out var conceptRules))
            {
                foreach (var r in conceptRules) yield return r;
            }
        }

        foreach (var rule in CollectRules())
        {
            if (!CheckCompoundConstraint(rule.ContextConstraint, entry, normalizedText, entities))
                continue;

            var duplicateExists = rule.TargetConceptId == "PATH_SHIGELLA" && rule.SourceTag == "semantic-inference"
                ? false
                : entities.Any(e =>
                    e.Dimension == rule.TargetDimension &&
                    (string.Equals(e.NormalizedValue, rule.NormalizedValue, StringComparison.Ordinal) ||
                     (!string.IsNullOrEmpty(rule.TargetConceptId) && e.CanonicalConceptId == rule.TargetConceptId)));

            if (duplicateExists)
                continue;

            var isSemanticInf = string.Equals(rule.SourceTag, "semantic-inference", StringComparison.Ordinal);
            var offset = basePos;
            var len = isSemanticInf ? 0 : matchedSurface.Length;
            if (!isSemanticInf && matchedSurface.Contains(rule.SurfaceText, StringComparison.Ordinal))
            {
                var subIdx = matchedSurface.IndexOf(rule.SurfaceText, StringComparison.Ordinal);
                offset = basePos + subIdx;
                len = rule.SurfaceText.Length;
            }

            var derived = new ParsedEntity(
                $"e{seq++}",
                rule.TargetDimension,
                rule.SurfaceText,
                rule.NormalizedValue,
                rule.TargetConceptId,
                ClinicalAssertionStatus.PresentPositive,
                rule.ConfidenceWeight,
                rule.SourceTag,
                offset,
                len,
                rule.TaxonClass);
            entities.Add(derived);

            if (!string.IsNullOrWhiteSpace(rule.RelationType))
            {
                var desc = isSemanticInf ? "医学语义推断" : matchedSurface;
                relations.Add(new ParsedRelation(rule.RelationType, sourceId, derived.EntityId, desc));
            }
        }
    }

    private static bool CheckCompoundConstraint(
        string? constraint,
        MedicalTermRuntime entry,
        string normalizedText,
        List<ParsedEntity> entities)
    {
        if (string.IsNullOrWhiteSpace(constraint)) return true;

        return constraint switch
        {
            "NoExistingPathogen" => entities.All(e => e.Dimension != "Pathogen"),
            "RequireShigellaPrefix" => entry.SurfaceText.Contains("志贺菌", StringComparison.Ordinal) ||
                                       entry.SurfaceText.Contains("志贺杆菌", StringComparison.Ordinal),
            _ when constraint.StartsWith("NotInText:", StringComparison.Ordinal) =>
                !normalizedText.Contains(constraint["NotInText:".Length..], StringComparison.Ordinal),
            _ => true
        };
    }

    private static void ExtractRelations(
        string normalized,
        List<ParsedEntity> entities,
        List<ParsedTestEvidence> testEvidences,
        List<ParsedRelation> relations,
        HashSet<string> claimedCausalEntityIds,
        string? claimedCausalPhrase)
    {
        var diseases = entities.Where(e => e.Dimension == "CoreDisease").ToList();
        var mainDisease = diseases.FirstOrDefault();

        // 并发关系 COMPLICATED_BY（如 伤寒并发支气管炎）与伴随关系 ACCOMPANIED_BY（按连接词方位切分左右中心词）
        if (diseases.Count >= 2)
        {
            var compConnIdx = new[] { "并发", "伴发", "合并" }
                .Select(k => normalized.IndexOf(k, StringComparison.Ordinal))
                .Where(idx => idx >= 0)
                .DefaultIfEmpty(-1)
                .Min();
            if (compConnIdx >= 0)
            {
                var leftDiseases = diseases.Where(d => d.TextStart < compConnIdx).ToList();
                var rightDiseases = diseases.Where(d => d.TextStart > compConnIdx).ToList();
                if (leftDiseases.Count > 0 && rightDiseases.Count > 0)
                {
                    var leftPrimary = leftDiseases.OrderByDescending(d => d.TextStart).First();
                    foreach (var rd in rightDiseases)
                        relations.Add(new ParsedRelation("COMPLICATED_BY", leftPrimary.EntityId, rd.EntityId, "并发"));
                }
            }
            else if (!normalized.Contains("伴有或不伴有", StringComparison.Ordinal))
            {
                var accConnIdx = normalized.IndexOf("伴有", StringComparison.Ordinal);
                if (accConnIdx < 0 && mainDisease != null &&
                    entities.Any(e => e.Source is "index-pathogen-disease" or "index-pathogen-subtype"))
                    accConnIdx = normalized.IndexOf('伴', mainDisease.TextStart + mainDisease.TextLength);
                if (accConnIdx >= 0)
                {
                    var leftDiseases = diseases.Where(d => d.TextStart < accConnIdx).ToList();
                    var rightDiseases = diseases.Where(d => d.TextStart > accConnIdx).ToList();
                    if (leftDiseases.Count > 0 && rightDiseases.Count > 0)
                    {
                        var leftPrimary = leftDiseases.OrderByDescending(d => d.TextStart).First();
                        foreach (var rd in rightDiseases)
                            relations.Add(new ParsedRelation("ACCOMPANIED_BY", leftPrimary.EntityId, rd.EntityId, normalized[accConnIdx..].StartsWith("伴有", StringComparison.Ordinal) ? "伴有" : "伴"));
                    }
                }
            }
        }

        if (mainDisease is null) return;

        foreach (var et in entities.Where(e => claimedCausalEntityIds.Contains(e.EntityId)))
            relations.Add(new ParsedRelation("CLAIMED_CAUSED_BY", mainDisease.EntityId, et.EntityId, $"{claimedCausalPhrase ?? "引起"}(原文声称，医学因果关系待核实)"));

        foreach (var p in entities.Where(e => e.Dimension == "Pathogen"))
            relations.Add(new ParsedRelation("CAUSED_BY", mainDisease.EntityId, p.EntityId, "病原体致病"));

        foreach (var et in entities.Where(e => e.Dimension == "Etiology" && e.NormalizedValue == "过量"))
            relations.Add(new ParsedRelation("CAUSED_BY", mainDisease.EntityId, et.EntityId, "过量引起"));

        foreach (var site in entities.Where(e => e.Dimension == "AnatomicalSite"))
        {
            if (!relations.Any(r => r.RelationType == "HAS_SITE" && r.SourceEntityId == mainDisease.EntityId && r.TargetEntityId == site.EntityId))
                relations.Add(new ParsedRelation("HAS_SITE", mainDisease.EntityId, site.EntityId, "部位"));
        }

        foreach (var temp in entities.Where(e => e.Dimension == "TemporalRelation"))
            relations.Add(new ParsedRelation("FOLLOWING_PROCEDURE", mainDisease.EntityId, temp.EntityId, temp.SurfaceText));

        foreach (var proc in entities.Where(e => e.Dimension == "Procedure"))
        {
            if (proc.CanonicalConceptId == "SITE_SURGICAL_WOUND" || proc.SurfaceText is "手术切口" or "手术伤口")
                relations.Add(new ParsedRelation("LOCATED_AT_WOUND", mainDisease.EntityId, proc.EntityId, proc.SurfaceText));
        }

        if (diseases.Any(d => d.SurfaceText is "切口感染" or "伤口感染"))
            relations.Add(new ParsedRelation("LOCATED_AT_WOUND", mainDisease.EntityId, mainDisease.EntityId, mainDisease.SurfaceText));

        foreach (var tx in entities.Where(e => e.Dimension == "TreatmentHistory"))
            relations.Add(new ParsedRelation("HAS_TREATMENT_HISTORY", mainDisease.EntityId, tx.EntityId, tx.SurfaceText));

        foreach (var sub in entities.Where(e => e.Dimension == "PathogenSubtype"))
        {
            if (relations.Any(r => r.RelationType == "HAS_SUBTYPE" && r.TargetEntityId == sub.EntityId))
                continue;

            // 若存在 Pathogen 实体，优先将病原体亚型归属到对应 Pathogen（如 肠致病性 -> 大肠杆菌），而非直接挂在 CoreDisease（肠炎）上
            var targetPathogen = entities
                .Where(e => e.Dimension == "Pathogen")
                .OrderBy(e => e.TextStart >= sub.TextStart ? 0 : 1)
                .ThenBy(e => Math.Abs(e.TextStart - sub.TextStart))
                .FirstOrDefault();

            var ownerId = targetPathogen?.EntityId ?? mainDisease.EntityId;
            relations.Add(new ParsedRelation("HAS_SUBTYPE", ownerId, sub.EntityId, sub.Source == "semantic-inference" ? "语义推断亚型/血清群" : "生物型/亚型"));
        }

        foreach (var res in entities.Where(e => e.Dimension == "DrugResistance"))
            relations.Add(new ParsedRelation("HAS_RESISTANCE", mainDisease.EntityId, res.EntityId, res.SurfaceText));

        for (var i = 0; i < testEvidences.Count; i++)
        {
            var ev = testEvidences[i];
            var evSurface = !string.IsNullOrWhiteSpace(ev.SurfaceText) ? ev.SurfaceText : ev.TestType;
            relations.Add(new ParsedRelation("HAS_TEST_EVIDENCE", mainDisease.EntityId, $"test:{i}", $"{evSurface} · {ev.TestType}"));
        }
    }

    private static void CompleteMissingDimensions(
        string normalized,
        List<ParsedEntity> entities,
        List<ParsedTestEvidence> testEvidences,
        List<ParsedRelation> relations,
        Dictionary<string, ClinicalAssertionStatus> missingDims,
        PatientContextDto? context)
    {
        // 结核上下文：有培养无涂片时，显式补全 SputumSmear = NotMentioned（TC-STD-010）；
        // 若未提及任何细菌学/组织学检查结果，则如实保留 NotMentioned（禁止擅自推断进入 A15.0/A15.1/A15.2）
        if (entities.Any(e => e.NormalizedValue.Contains("结核", StringComparison.Ordinal)))
        {
            if (testEvidences.Any(t => t.TestType == "SputumCulture") && testEvidences.All(t => t.TestType != "SputumSmear"))
            {
                testEvidences.Add(new ParsedTestEvidence("SputumSmear", ClinicalAssertionStatus.NotMentioned, null, EvidenceCategory: TestEvidenceCategories.Bacteriology));
                missingDims["SputumSmear"] = ClinicalAssertionStatus.NotMentioned;
            }
            if (testEvidences.All(t => TestEvidenceTaxonomy.GetCategory(t.TestType) != TestEvidenceCategories.Bacteriology))
                missingDims.TryAdd("Bacteriology", ClinicalAssertionStatus.NotMentioned);
            if (testEvidences.All(t => TestEvidenceTaxonomy.GetCategory(t.TestType) != TestEvidenceCategories.HistologyCytology))
                missingDims.TryAdd("Histology", ClinicalAssertionStatus.NotMentioned);
        }

        // TC-STD-007：未明确标本来源的显微镜检
        if (testEvidences.Any(t => t.TestType == "MicroscopyUnspecified"))
        {
            missingDims.TryAdd("SpecimenType", ClinicalAssertionStatus.Unknown);
        }

        // 药物过量未指定具体药名时显式标记 SpecificDrug = NotMentioned（TC-STD-014）
        if (entities.Any(e => e.NormalizedValue == "过量"))
        {
            missingDims.TryAdd("SpecificDrug", ClinicalAssertionStatus.NotMentioned);
            missingDims.TryAdd("PoisoningIntent", ClinicalAssertionStatus.NotMentioned);
            missingDims.TryAdd("PlaceOfOccurrence", ClinicalAssertionStatus.NotMentioned);
        }

        // 耐药未指定具体抗结核/抗菌药物时显式标记 SpecificDrug = NotMentioned（TC-STD-008）
        if (entities.Any(e => e.Dimension == "DrugResistance"))
        {
            missingDims.TryAdd("SpecificDrug", ClinicalAssertionStatus.NotMentioned);
        }

        // 支气管炎未明确急慢性与年龄（J40 索引标注 15岁及以上）
        if (entities.Any(e => e.Dimension == "CoreDisease" && e.NormalizedValue == "支气管炎"))
        {
            if (entities.All(e => e.Dimension != "TemporalCourse"))
                missingDims.TryAdd("Acuity", ClinicalAssertionStatus.NotMentioned);
            if (string.IsNullOrWhiteSpace(context?.AgeGroup))
                missingDims.TryAdd("AgeGroup", ClinicalAssertionStatus.NotMentioned);
        }

        // 细菌性痢疾未指明具体志贺菌血清群
        if (entities.Any(e => e.CanonicalConceptId == "DIS_BACILLARY_DYSENTERY") &&
            !normalized.Contains("志贺", StringComparison.Ordinal) &&
            !normalized.Contains("弗氏", StringComparison.Ordinal) &&
            !normalized.Contains("福氏", StringComparison.Ordinal) &&
            !normalized.Contains("波氏", StringComparison.Ordinal) &&
            !normalized.Contains("鲍氏", StringComparison.Ordinal) &&
            !normalized.Contains("宋内", StringComparison.Ordinal))
        {
            missingDims.TryAdd("ShigellaGroup", ClinicalAssertionStatus.NotMentioned);
        }

        // 泛称细菌/厌氧菌未明确具体菌种与培养证据
        if (entities.Any(e => e.Dimension == "Pathogen" && e.CanonicalConceptId is "PATH_ANAEROBE" or "PATH_BACTERIA"))
        {
            missingDims.TryAdd("SpecificPathogenSpecies", ClinicalAssertionStatus.NotMentioned);
            if (testEvidences.All(t => t.TestType != "SputumCulture" && t.TestType != "Bacteriology"))
                missingDims.TryAdd("CultureEvidence", ClinicalAssertionStatus.NotMentioned);
        }

        // 因果待核实 / 息肉类形态补充缺失维度提示
        if (relations.Any(r => r.RelationType == "CLAIMED_CAUSED_BY") ||
            entities.Any(e => e.Dimension == "CoreDisease" && e.NormalizedValue == "息肉"))
        {
            missingDims.TryAdd("Laterality", ClinicalAssertionStatus.NotMentioned);
            missingDims.TryAdd("PathologyType", ClinicalAssertionStatus.NotMentioned);
            missingDims.TryAdd("TumorEvidence", ClinicalAssertionStatus.NotMentioned);
        }

        // 副伤寒未指明甲/乙/丙分型时显式保留缺失维度（不得擅自推断具体分型）
        if (entities.Any(e => e.CanonicalConceptId == "DIS_PARATYPHOID") &&
            entities.All(e => e.SurfaceText is not ("甲" or "乙" or "丙" or "甲型" or "乙型" or "丙型")))
        {
            missingDims.TryAdd("ParatyphoidType", ClinicalAssertionStatus.NotMentioned);
        }

        // 霍乱 O1群 未指明生物型时显式标记 Biovar = NotMentioned
        if (entities.Any(e => e.Dimension == "CoreDisease" && e.NormalizedValue == "霍乱") &&
            entities.Any(e => e.CanonicalConceptId == "SEROGROUP_O1") &&
            entities.All(e => e.CanonicalConceptId is not ("BIOVAR_CLASSICAL" or "BIOVAR_ELTOR")))
        {
            missingDims.TryAdd("Biovar", ClinicalAssertionStatus.NotMentioned);
        }

        // 疱疹感染未区分单纯疱疹/带状疱疹时，显式保留“疱疹类型未特指”
        if (entities.Any(e => e.Dimension == "CoreDisease" && e.NormalizedValue.Contains("疱疹", StringComparison.Ordinal)) &&
            !normalized.Contains("单纯", StringComparison.Ordinal) &&
            !normalized.Contains("带状", StringComparison.Ordinal) &&
            !normalized.Contains("生殖器", StringComparison.Ordinal))
        {
            missingDims.TryAdd("HerpesType", ClinicalAssertionStatus.Unknown);
        }

        // 领域化条件填充 Sepsis / WoundSite（不再全疾病盲目硬挂）
        var hasOtherSpecified = entities.Any(e => e.CanonicalConceptId == "MOD_OTHER_SPECIFIED");
        if (hasOtherSpecified)
        {
            missingDims.TryAdd("SpecificManifestation", ClinicalAssertionStatus.NotMentioned);
        }

        var isUnresolvedBacteriaInfection = entities.Any(e =>
            (e.Dimension == "Pathogen" && e.CanonicalConceptId is "PATH_ANAEROBE" or "PATH_BACTERIA") ||
            (e.Dimension == "CoreDisease" && e.NormalizedValue == "感染"));
        var hasLocalizedType = entities.Any(e => e.NormalizedValue is "局限性" or "局部性");
        if (isUnresolvedBacteriaInfection && !hasLocalizedType && !hasOtherSpecified && entities.All(e => e.CanonicalConceptId != "DIS_SEPSIS"))
        {
            missingDims.TryAdd("Sepsis", ClinicalAssertionStatus.NotMentioned);
        }

        if (relations.Any(r => r.RelationType == "FOLLOWING_PROCEDURE") &&
            relations.All(r => r.RelationType != "LOCATED_AT_WOUND") &&
            entities.Any(e => e.Dimension == "CoreDisease" && e.NormalizedValue.Contains("感染", StringComparison.Ordinal)))
        {
            missingDims.TryAdd("WoundSite", ClinicalAssertionStatus.NotMentioned);
        }
    }

    private static string InferDiseaseCategoryHint(string normalized, List<ParsedEntity> entities)
    {
        if (entities.Any(e => e.Dimension == "CoreDisease" && e.CanonicalConceptId == "DIS_FOOD_POISONING"))
            return "FoodPoisoning";
        if (entities.Any(e => e.NormalizedValue == "过量"))
            return "DrugOverdoseOrPoisoning";
        if (entities.Any(e => e.NormalizedValue.Contains("结核", StringComparison.Ordinal)))
            return "Tuberculosis";
        if (entities.Any(e => e.Dimension == "TemporalRelation"))
            return "Postprocedural";
        if (normalized.Contains("癌", StringComparison.Ordinal) ||
            normalized.Contains("肿瘤", StringComparison.Ordinal) ||
            normalized.Contains("肉瘤", StringComparison.Ordinal) ||
            normalized.Contains("淋巴瘤", StringComparison.Ordinal) ||
            normalized.Contains("白血病", StringComparison.Ordinal))
            return "Neoplasm";
        if (normalized.Contains("先天性", StringComparison.Ordinal))
            return "Congenital";
        if (entities.Any(e => e.Dimension == "Pathogen") ||
            entities.Any(e => e.CanonicalConceptId is "DIS_TYPHOID" or "DIS_PARATYPHOID" or "DIS_CHOLERA" or "DIS_BACILLARY_DYSENTERY" or "DIS_DYSENTERY" or "DIS_HERPES_INFECTION" or "DIS_AMEBIASIS") ||
            entities.Any(e => e.NormalizedValue is "霍乱" or "伤寒" or "副伤寒" or "痢疾" or "感染"))
            return "Infectious";
        return "General";
    }

    private static StructuredDiagnosisProfile BuildStructuredProfile(
        string normalized,
        string categoryHint,
        List<ParsedEntity> entities,
        List<ParsedRelation> relations,
        Dictionary<string, ClinicalAssertionStatus> missingDims,
        List<string> ambiguities,
        List<string> warnings)
    {
        var isInfectious = categoryHint is "Infectious" or "Tuberculosis" or "FoodPoisoning"
                           || entities.Any(e => e.Dimension == "Pathogen");
        var isNeoplasm = categoryHint == "Neoplasm";
        var isCongenital = categoryHint == "Congenital" || normalized.Contains("先天性", StringComparison.Ordinal);
        var isPostproc = categoryHint == "Postprocedural" || relations.Any(r => r.RelationType is "FOLLOWING_PROCEDURE" or "LOCATED_AT_WOUND");
        var isExternal = categoryHint == "DrugOverdoseOrPoisoning" || entities.Any(e => e.Dimension == "Etiology");

        var diseaseAttrs = new DiseaseAttributesProfile(
            categoryHint,
            isInfectious,
            isNeoplasm,
            isCongenital,
            isPostproc,
            isExternal);

        // 构建诊断成分清单（区分主疾病、并发症、伴随表现、病因、操作背景）
        var components = new List<DiagnosisComponent>();
        var compSeq = 1;
        var complicationTargets = relations
            .Where(r => r.RelationType == "COMPLICATED_BY")
            .Select(r => r.TargetEntityId)
            .ToHashSet(StringComparer.Ordinal);
        var manifestationTargets = relations
            .Where(r => r.RelationType == "ACCOMPANIED_BY")
            .Select(r => r.TargetEntityId)
            .ToHashSet(StringComparer.Ordinal);
        var siteBySource = relations
            .Where(r => r.RelationType == "HAS_SITE")
            .GroupBy(r => r.SourceEntityId, StringComparer.Ordinal)
            .ToDictionary(
                g => g.Key,
                g => entities.FirstOrDefault(e => e.EntityId == g.First().TargetEntityId)?.NormalizedValue,
                StringComparer.Ordinal);

        foreach (var e in entities)
        {
            if (e.Dimension == "CoreDisease")
            {
                DiagnosisComponentRole role;
                string? relToPrimary = null;
                if (complicationTargets.Contains(e.EntityId))
                {
                    role = DiagnosisComponentRole.Complication;
                    relToPrimary = "COMPLICATED_BY";
                }
                else if (manifestationTargets.Contains(e.EntityId))
                {
                    role = DiagnosisComponentRole.Manifestation;
                    relToPrimary = "ACCOMPANIED_BY";
                }
                else
                {
                    role = DiagnosisComponentRole.PrimaryDisease;
                }

                siteBySource.TryGetValue(e.EntityId, out var site);
                components.Add(new DiagnosisComponent($"c{compSeq++}", role, e.EntityId, e.SurfaceText, e.NormalizedValue, site, relToPrimary));
            }
            else if (e.Dimension == "Etiology")
            {
                components.Add(new DiagnosisComponent($"c{compSeq++}", DiagnosisComponentRole.EtiologyCondition, e.EntityId, e.SurfaceText, e.NormalizedValue, null, "CAUSED_BY"));
            }
            else if (e.Dimension == "Procedure")
            {
                components.Add(new DiagnosisComponent($"c{compSeq++}", DiagnosisComponentRole.ProcedureContext, e.EntityId, e.SurfaceText, e.NormalizedValue, null, "FOLLOWING_PROCEDURE"));
            }
        }

        var explicitSites = entities
            .Where(e => e.Dimension == "AnatomicalSite" && e.Source != "semantic-inference")
            .Select(e => e.NormalizedValue)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var implicitSites = entities
            .Where(e => e.Dimension == "AnatomicalSite" && e.Source == "semantic-inference")
            .Select(e => e.NormalizedValue)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var laterality = entities.FirstOrDefault(e => e.Dimension == "Laterality")?.NormalizedValue;
        var anatomy = new AnatomicalProfile(explicitSites, implicitSites, laterality);

        NeoplasmProfile? neoplasm = isNeoplasm ? new NeoplasmProfile(true) : null;

        var temporal = new TemporalCourseProfile(
            Acuity: entities.FirstOrDefault(e => e.Dimension == "TemporalCourse")?.NormalizedValue,
            CourseSubtype: entities.FirstOrDefault(e => e.Dimension == "CourseSubtype")?.NormalizedValue,
            ClinicalSubtype: entities.FirstOrDefault(e => e.Dimension == "ClinicalSubtype")?.NormalizedValue,
            Morphology: entities.FirstOrDefault(e => e.Dimension == "Morphology")?.NormalizedValue,
            TreatmentHistory: entities.FirstOrDefault(e => e.Dimension == "TreatmentHistory")?.NormalizedValue);

        var pathogens = entities
            .Where(e => e.Dimension == "Pathogen")
            .Select(e => e.SurfaceText)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var subtypes = entities
            .Where(e => e.Dimension == "PathogenSubtype")
            .Select(e => e.NormalizedValue)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var taxonCat = entities.FirstOrDefault(e => !string.IsNullOrEmpty(e.TaxonClass))?.TaxonClass;
        var substances = entities
            .Where(e => e.Dimension == "Etiology" && e.NormalizedValue != "过量")
            .Select(e => e.NormalizedValue)
            .Distinct(StringComparer.Ordinal)
            .ToList();
        var procCtx = entities.FirstOrDefault(e => e.Dimension == "Procedure")?.NormalizedValue
                      ?? entities.FirstOrDefault(e => e.Dimension == "TemporalRelation")?.NormalizedValue;
        var exposure = entities.FirstOrDefault(e => e.Dimension == "Etiology" && e.NormalizedValue == "过量")?.NormalizedValue;

        var etiologyProfile = new EtiologyExternalProfile(
            pathogens,
            subtypes,
            taxonCat,
            substances,
            procCtx,
            exposure);

        var confirmList = new List<string>(ambiguities);
        confirmList.AddRange(warnings);
        foreach (var kv in missingDims.Where(m => m.Value is ClinicalAssertionStatus.Unknown or ClinicalAssertionStatus.NotMentioned))
        {
            confirmList.Add($"缺失维度[{kv.Key}={kv.Value}]");
        }

        var uncertainty = new UncertaintyProfile(
            new Dictionary<string, ClinicalAssertionStatus>(missingDims, StringComparer.Ordinal),
            ambiguities.ToList(),
            confirmList.Distinct(StringComparer.Ordinal).ToList());

        return new StructuredDiagnosisProfile(
            diseaseAttrs,
            components,
            anatomy,
            neoplasm,
            temporal,
            relations.ToList(),
            etiologyProfile,
            uncertainty);
    }

    private static string InferPathogenTaxon(string stem)
    {
        if (stem.Contains("病毒", StringComparison.Ordinal)) return "Virus";
        if (stem.Contains("真菌", StringComparison.Ordinal) ||
            stem.Contains("霉菌", StringComparison.Ordinal) ||
            stem.Contains("念珠菌", StringComparison.Ordinal) ||
            stem.Contains("曲霉", StringComparison.Ordinal) ||
            stem.Contains("隐球菌", StringComparison.Ordinal) ||
            stem.Contains("毛霉", StringComparison.Ordinal) ||
            stem.Contains("孢子丝菌", StringComparison.Ordinal) ||
            stem.Contains("组织胞浆菌", StringComparison.Ordinal) ||
            stem.Contains("球孢子菌", StringComparison.Ordinal))
            return "Fungus";
        if (stem.Contains("弓形虫", StringComparison.Ordinal) || stem.Contains("阿米巴", StringComparison.Ordinal) ||
            stem.Contains("原虫", StringComparison.Ordinal) || stem.Contains("寄生虫", StringComparison.Ordinal))
            return "Parasite";
        return "Bacteria";
    }

    private static HashSet<string> CollectActiveSubtreeTerms(List<ParsedEntity> entities, IcdKnowledgeSnapshot snapshot)
    {
        var result = new HashSet<string>(StringComparer.Ordinal);
        if (snapshot.SubtreeModifierTermsByRootId.Count == 0) return result;
        var visitedTargetIds = new HashSet<int>();

        foreach (var dis in entities.Where(e => e.Dimension == "CoreDisease"))
        {
            var termsToProbe = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rawTerm in new[] { dis.SurfaceText, dis.NormalizedValue })
            {
                if (string.IsNullOrWhiteSpace(rawTerm)) continue;
                termsToProbe.Add(rawTerm);
                foreach (var syn in MedicalLexicon.ExpandSynonyms(rawTerm, snapshot))
                    termsToProbe.Add(syn);
            }

            foreach (var term in termsToProbe)
            {
                if (string.IsNullOrWhiteSpace(term)) continue;
                if (!snapshot.RootNodesByTerm.TryGetValue(term, out var roots) || roots.IsDefaultOrEmpty) continue;
                foreach (var root in roots)
                {
                    if (snapshot.SubtreeModifierTermsByRootId.TryGetValue(root.SourceId, out var terms))
                    {
                        foreach (var t in terms) result.Add(t);
                    }

                    // 穿透 See / CurrentTranslation / SeeAlso 转引目标节点收集下级修饰词/部位/分型词
                    foreach (var edge in snapshot.GetRedirects(root.SourceId))
                    {
                        if (edge.RedirectType is not (RedirectType.See or RedirectType.CurrentTranslation or RedirectType.SeeAlso) ||
                            edge.TargetKind != "InternalNode" ||
                            !edge.TargetSourceId.HasValue ||
                            !visitedTargetIds.Add(edge.TargetSourceId.Value))
                        {
                            continue;
                        }

                        var targetId = edge.TargetSourceId.Value;
                        if (edge.RedirectType == RedirectType.SeeAlso &&
                            snapshot.NodesBySourceId.TryGetValue(targetId, out var targetNode) &&
                            targetNode.Level == 0)
                        {
                            // 仅对运行时 U+2013 热兼容注入的 SeeAlso 边（Id < -1000000）且当前根自有 ≥20 个直接子节点（如「撕裂，撕裂伤」53 子）时
                            // 在分词阶段跳过目标 L0 大树展开（防止 200+ 词污染切词）；已入库的畸形/发育不全/感染等边保持原行为。
                            if (edge.Id < -1000000 && !root.IsLeaf && snapshot.GetChildren(root.SourceId).Length >= 20)
                                continue;
                            // 若 SeeAlso 指向另一棵大树（>700 词如“病/综合征/疾患”），跳过以防全树过匹配
                            if (snapshot.SubtreeModifierTermsByRootId.TryGetValue(targetId, out var targetTerms) &&
                                targetTerms.Count <= 700)
                            {
                                foreach (var t in targetTerms) result.Add(t);
                            }
                            continue;
                        }

                        CollectDescendantTerms(targetId, snapshot, result, new HashSet<int> { targetId }, maxDepth: 2);
                    }
                }
            }
        }
        return result;
    }

    private static void CollectDescendantTerms(
        int parentSourceId,
        IcdKnowledgeSnapshot snapshot,
        HashSet<string> result,
        HashSet<int> visited,
        int maxDepth)
    {
        if (maxDepth <= 0) return;
        foreach (var ch in snapshot.GetChildren(parentSourceId))
        {
            if (!visited.Add(ch.SourceId)) continue;

            if (!string.IsNullOrWhiteSpace(ch.CleanNameZh) && !DynamicRootStopWords.Contains(ch.CleanNameZh))
            {
                result.Add(ch.CleanNameZh);
                foreach (var seg in IndexTermSplitter.ExpandSegmentsWithSharedPrefix(ch.CleanNameZh))
                {
                    if (!DynamicRootStopWords.Contains(seg) && seg.Length >= 2)
                        result.Add(seg);
                }
            }

            if (!ch.NonEssentialModifiers.IsDefaultOrEmpty)
            {
                foreach (var mod in ch.NonEssentialModifiers)
                {
                    if (!string.IsNullOrWhiteSpace(mod) && !DynamicRootStopWords.Contains(mod))
                        result.Add(mod);
                }
            }
            CollectDescendantTerms(ch.SourceId, snapshot, result, visited, maxDepth - 1);
        }
    }

    private static bool IsSeveritySingleCharPrefix(string rawFrag, string normalized, int fEnd)
    {
        if (fEnd >= normalized.Length)
            return false;

        var after = normalized[fEnd..];
        if (rawFrag == "大")
        {
            return after.StartsWith("咯血", StringComparison.Ordinal) ||
                   after.StartsWith("出血", StringComparison.Ordinal) ||
                   after.StartsWith("呕血", StringComparison.Ordinal) ||
                   after.StartsWith("便血", StringComparison.Ordinal) ||
                   after.StartsWith("尿血", StringComparison.Ordinal) ||
                   after.StartsWith("血胸", StringComparison.Ordinal) ||
                   after.StartsWith("面积", StringComparison.Ordinal) ||
                   after.StartsWith("梗死", StringComparison.Ordinal) ||
                   after.StartsWith("发作", StringComparison.Ordinal);
        }

        if (rawFrag is "重" or "剧")
        {
            return after.StartsWith("痛", StringComparison.Ordinal) ||
                   after.StartsWith("咳", StringComparison.Ordinal) ||
                   after.StartsWith("喘", StringComparison.Ordinal) ||
                   after.StartsWith("症", StringComparison.Ordinal) ||
                   after.StartsWith("出血", StringComparison.Ordinal);
        }

        return false;
    }

    private static bool ShouldDeferSiteToLongerRootNode(
        string normalized,
        int pos,
        int siteLen,
        Func<int, int, bool> isRangeFree,
        IcdKnowledgeSnapshot snapshot)
    {
        var maxLen = Math.Min(8, normalized.Length - pos);
        for (var len = maxLen; len > siteLen; len--)
        {
            if (!isRangeFree(pos, len)) continue;
            var candidate = normalized.Substring(pos, len);
            if (candidate.Any(c => char.IsWhiteSpace(c) || c is ',' or ';' or '(' or ')' or '[' or ']' or '+' or '-' or '、'))
                continue;
            if (snapshot.RootNodesByTerm.TryGetValue(candidate, out var rootNodes) &&
                rootNodes.Any(rn => !rn.Codes.IsDefaultOrEmpty))
            {
                return true;
            }
        }
        return false;
    }

    private static bool HasStrictlyLongerActiveSubtreeCover(
        string normalized,
        int segStart,
        int segEnd,
        int probeStart,
        int probeLen,
        HashSet<string> activeSubtreeTerms)
    {
        var probeEnd = probeStart + probeLen;
        var minS = Math.Max(segStart, probeEnd - 12);
        for (var s = minS; s <= probeStart; s++)
        {
            var maxE = Math.Min(segEnd, s + 12);
            for (var e = probeEnd; e <= maxE; e++)
            {
                var spanLen = e - s;
                if (spanLen <= probeLen) continue;
                var leftRem = probeStart - s;
                var rightRem = e - probeEnd;
                // 仅当短 L0 根词会把更长子树词劈出孤立单字残片（如 呼吸道 -> 呼吸 + 孤字"道"）时保护；
                // 若两侧剩余均为完整词(>=2字，如 儿童+受虐、皮下+组织)或尾字为形容词后缀「性」(如 溃疡性/病毒性/接触性)，不阻断独立主导词入口
                if (leftRem != 1 && rightRem != 1)
                    continue;
                var longer = normalized.Substring(s, spanLen);
                if (DynamicRootStopWords.Contains(longer) || longer.Contains('的') || longer.StartsWith('性') || longer.EndsWith('性'))
                    continue;
                if (activeSubtreeTerms.Contains(longer))
                    return true;
            }
        }
        return false;
    }

    private static bool IsSeeConditionPlaceholderRoot(
        IndexNodeRuntime root,
        string normalizedText,
        IcdKnowledgeSnapshot snapshot)
    {
        if (!root.Codes.IsDefaultOrEmpty || !string.IsNullOrWhiteSpace(root.RawCode))
            return false;
        if (!snapshot.GetRedirects(root.SourceId).IsDefaultOrEmpty)
            return false;

        if (!root.OriginalNameZh.Contains("见情况", StringComparison.Ordinal) &&
            !root.CleanNameZh.Contains("见情况", StringComparison.Ordinal) &&
            root.RedirectType != RedirectType.SeeCondition)
        {
            return false;
        }

        if (root.CleanNameZh is "后遗症" or "晚期效应")
            return false;

        if (root.IsLeaf)
            return true;

        // 非叶「见情况」无码根（如 19883「颈(椎) - 另见情况」仅下挂 耳状附件/肋/融合综合征）：
        // 若没有任何子节点在诊断文本中命中，说明其仅作解剖/修饰指引占位，禁止误抽为 CoreDisease
        foreach (var ch in snapshot.GetChildren(root.SourceId))
        {
            if (!string.IsNullOrWhiteSpace(ch.CleanNameZh) &&
                normalizedText.Contains(ch.CleanNameZh, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (!ch.ExpandedVariants.IsDefaultOrEmpty &&
                ch.ExpandedVariants.Any(v => !string.IsNullOrWhiteSpace(v) &&
                                             normalizedText.Contains(v, StringComparison.OrdinalIgnoreCase)))
            {
                return false;
            }
        }

        return true;
    }

    private static bool CanMatchHierarchicalSiteAt(
        string normalized,
        int pos,
        int len,
        bool[] consumed,
        Func<int, int, bool> isRangeFree,
        HashSet<string> subtreeTerms,
        IcdKnowledgeSnapshot snapshot,
        out string span)
    {
        span = string.Empty;
        if (pos < 0 || len < 2 || pos + len > normalized.Length || !isRangeFree(pos, len))
            return false;

        var cand = normalized.Substring(pos, len);
        if (cand.Any(c => char.IsWhiteSpace(c) || c is ',' or ';' or '(' or ')' or '[' or ']' or '+' or '-' or '、'))
            return false;
        if (!AnatomicalSiteHierarchy.IsKnownHierarchicalSite(cand))
            return false;

        // 前驱词界守卫：禁止切碎前置解剖/器官语素（如 颞下颌 / 冈上肌肌腱）
        if (pos > 0 && !consumed[pos - 1])
        {
            var prevCh = normalized[pos - 1];
            var allowPrevBoundary = char.IsWhiteSpace(prevCh) ||
                                    prevCh is ',' or ';' or '(' or ')' or '[' or ']' or '+' or '-' or '、'
                                        or '性' or '的' or '期' or '和' or '与' or '及' or '或' or '伴' or '并'
                                        or '在' or '于' or '为' or '由' or '致' or '引' or '发' or '多'
                                        or '各' or '全' or '非' or '无';
            if (!allowPrevBoundary)
                return false;
        }

        // 后缀词界守卫：禁止切碎 胫骨侧 / 腰椎小关节 等后续紧邻解剖构词
        if (pos + len < normalized.Length && !consumed[pos + len])
        {
            var nextCh = normalized[pos + len];
            if (nextCh == '侧')
                return false;
            if (nextCh == '小' && pos + len + 2 < normalized.Length &&
                normalized.AsSpan(pos + len, 3).Equals("小关节".AsSpan(), StringComparison.Ordinal))
                return false;
            if (cand[^1] == '骨' &&
                nextCh is '髓' or '膜' or '折' or '裂' or '刺' or '瘤' or '炎' or '病' or '质')
                return false;
        }

        if (HasOverlappingLongerIndexTerm(normalized, pos, len, subtreeTerms, snapshot))
            return false;

        span = cand;
        return true;
    }

    private static bool IntersectsKnownHierarchicalSiteAt(
        string normalized,
        int subPos,
        bool[] consumed,
        Func<int, int, bool> isRangeFree,
        HashSet<string> subtreeTerms,
        IcdKnowledgeSnapshot snapshot)
    {
        var minStart = Math.Max(0, subPos - 7);
        for (var s = minStart; s <= subPos; s++)
        {
            var maxLen = Math.Min(8, normalized.Length - s);
            for (var len = maxLen; len >= 2; len--)
            {
                if (s + len <= subPos)
                    continue;
                if (CanMatchHierarchicalSiteAt(normalized, s, len, consumed, isRangeFree, subtreeTerms, snapshot, out _))
                    return true;
            }
        }
        return false;
    }

    private static bool HasLongerUnmatchedSystemSiteAt(
        string normalized,
        int subPos,
        int len,
        Func<int, int, bool> isRangeFree,
        HashSet<string> subtreeTerms)
    {
        var span = normalized.Substring(subPos, len);
        if (string.Equals(span, "系统", StringComparison.Ordinal))
        {
            var spanEnd = subPos + len;
            for (var ext = 2; ext <= 6 && subPos - ext >= 0; ext++)
            {
                var s = subPos - ext;
                var extLen = spanEnd - s;
                if (!isRangeFree(s, extLen))
                    continue;
                var longer = normalized.Substring(s, extLen);
                if (AnatomicalSiteHierarchy.IsKnownSystemSite(longer) && !subtreeTerms.Contains(longer))
                    return true;
            }
            return false;
        }

        var maxSystemLen = Math.Min(8, normalized.Length - subPos);
        for (var extLen = maxSystemLen; extLen > len; extLen--)
        {
            if (!isRangeFree(subPos, extLen))
                continue;
            var longer = normalized.Substring(subPos, extLen);
            if (AnatomicalSiteHierarchy.IsKnownSystemSite(longer) && !subtreeTerms.Contains(longer))
                return true;
        }
        return false;
    }

    private static bool HasOverlappingLongerIndexTerm(
        string normalized,
        int pos,
        int len,
        HashSet<string> subtreeTerms,
        IcdKnowledgeSnapshot snapshot)
    {
        var end = pos + len;
        var minStart = Math.Max(0, end - 10);
        for (var s = minStart; s < end; s++)
        {
            var maxEnd = Math.Min(normalized.Length, s + 10);
            for (var e = Math.Max(end, s + 2); e <= maxEnd; e++)
            {
                if (s >= pos && e <= end) continue;
                var spanLen = e - s;
                if (spanLen < 2) continue;
                var candidate = normalized.Substring(s, spanLen);
                if (candidate.Any(c => char.IsWhiteSpace(c) || c is ',' or ';' or '(' or ')' or '[' or ']' or '+' or '-' or '、'))
                    continue;
                if (subtreeTerms.Contains(candidate))
                    return true;
                if (snapshot.RootNodesByTerm.TryGetValue(candidate, out var roots) &&
                    !roots.IsDefaultOrEmpty &&
                    roots.Any(r => !IsSeeConditionPlaceholderRoot(r, normalized, snapshot)))
                {
                    return true;
                }
            }
        }
        return false;
    }

    private static bool IsCompositeLeafSplittingLongerLeftSite(
        string normalized,
        int segStart,
        int probeStart,
        string span,
        ImmutableArray<IndexNodeRuntime> matchedRoots,
        Func<int, int, bool> isRangeFree,
        IReadOnlyList<MedicalTermRuntime> activeLexicon,
        IcdKnowledgeSnapshot snapshot)
    {
        if (probeStart <= segStart || span.Length < 3)
            return false;
        if (!matchedRoots.All(r => r.IsLeaf))
            return false;

        var maxPrefixLen = Math.Min(2, span.Length - 2);
        for (var prefixLen = 1; prefixLen <= maxPrefixLen; prefixLen++)
        {
            var prefixSite = span[..prefixLen];
            var suffixHead = span[prefixLen..];

            var isSite = (prefixSite.Length == 1 && SingleCharAnatomicalSites.Contains(prefixSite)) ||
                         AnatomicalSiteKeywords.Contains(prefixSite, StringComparer.Ordinal) ||
                         AnatomicalSiteHierarchy.IsKnownHierarchicalSite(prefixSite);
            if (!isSite)
                continue;

            if (!snapshot.RootNodesByTerm.TryGetValue(suffixHead, out var headRoots) ||
                headRoots.IsDefaultOrEmpty ||
                !headRoots.Any(r => !r.IsLeaf))
            {
                continue;
            }

            var headSubtreeTerms = new HashSet<string>(StringComparer.Ordinal);
            foreach (var hr in headRoots)
            {
                if (snapshot.SubtreeModifierTermsByRootId.TryGetValue(hr.SourceId, out var terms))
                {
                    foreach (var t in terms)
                        headSubtreeTerms.Add(t);
                }
            }

            for (var ext = 1; ext <= 4 && probeStart - ext >= segStart; ext++)
            {
                var leftChar = normalized[probeStart - ext];
                if (leftChar is < '\u4e00' or > '\u9fff')
                    break;
                if (!isRangeFree(probeStart - ext, ext))
                    break;

                var leftExtended = normalized.Substring(probeStart - ext, ext) + prefixSite;
                if (headSubtreeTerms.Contains(leftExtended) ||
                    AnatomicalSiteHierarchy.IsKnownHierarchicalSite(leftExtended) ||
                    AnatomicalSiteKeywords.Contains(leftExtended, StringComparer.Ordinal) ||
                    activeLexicon.Any(lx =>
                        lx.Dimension == "AnatomicalSite" &&
                        (string.Equals(lx.SurfaceText, leftExtended, StringComparison.Ordinal) ||
                         string.Equals(lx.NormalizedValue, leftExtended, StringComparison.Ordinal))))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static void TryDecomposeCompositeLeafRoots(
        string normalized,
        bool[] consumed,
        List<ParsedEntity> entities,
        IReadOnlyList<MedicalTermRuntime> activeLexicon,
        IcdKnowledgeSnapshot snapshot,
        ref int seq)
    {
        if (snapshot.SubtreeModifierTermsByRootId.Count == 0 || entities.Count == 0)
            return;

        static bool IsBoundaryChar(char c) =>
            char.IsWhiteSpace(c) || c is ',' or ';' or '(' or ')' or '[' or ']' or '+' or '-' or '、';

        var snapshotIndices = new List<int>();
        for (var i = 0; i < entities.Count; i++)
        {
            var e = entities[i];
            if (e.Dimension == "CoreDisease" &&
                string.Equals(e.Source, "index-snapshot", StringComparison.Ordinal) &&
                e.NormalizedValue.Length >= 3)
            {
                snapshotIndices.Add(i);
            }
        }

        foreach (var idx in snapshotIndices)
        {
            var comp = entities[idx];
            var span = comp.NormalizedValue;
            if (!snapshot.RootNodesByTerm.TryGetValue(span, out var compRoots) ||
                compRoots.IsDefaultOrEmpty ||
                !compRoots.All(r => r.IsLeaf && r.RedirectType == RedirectType.None))
            {
                continue;
            }

            var segLeft = comp.TextStart;
            while (segLeft > 0 && !IsBoundaryChar(normalized[segLeft - 1]))
                segLeft--;

            // 若同段左侧包含并列/并发症连词（如「肺结核伴气管狭窄」），连词前的另一病种不得作为 comp 的前置修饰语境
            if (comp.TextStart > segLeft)
            {
                var leftSpan = normalized.AsSpan(segLeft, comp.TextStart - segLeft);
                string[] coordConnectors = ["伴有", "合并", "并发", "伴发", "以及", "伴"];
                foreach (var conn in coordConnectors)
                {
                    var relIdx = leftSpan.LastIndexOf(conn.AsSpan(), StringComparison.Ordinal);
                    if (relIdx >= 0)
                    {
                        var afterConn = segLeft + relIdx + conn.Length;
                        if (afterConn > segLeft)
                            segLeft = afterConn;
                    }
                }
            }

            // 前置修饰语境检查：须在同一短语分句 comp 之前存在前置医学实体，或右侧尚余 >= 2 字未消费连续汉字
            var hasPrecedingEntity = entities.Any(other =>
                other.EntityId != comp.EntityId &&
                other.TextStart >= segLeft &&
                other.TextStart < comp.TextStart &&
                other.Dimension is "CoreDisease" or "Pathogen" or "PathogenModifier" or "PathogenSubtype"
                    or "TemporalRelation" or "ClinicalSubtype" or "Etiology" or "NeonatalContext");

            var maxFreeRun = 0;
            var curRun = 0;
            for (var p = segLeft; p < comp.TextStart; p++)
            {
                if (!consumed[p] && normalized[p] is >= '\u4e00' and <= '\u9fff')
                {
                    curRun++;
                    if (curRun > maxFreeRun) maxFreeRun = curRun;
                }
                else
                {
                    curRun = 0;
                }
            }

            if (!hasPrecedingEntity && maxFreeRun < 2)
                continue;

            // 前置主导词子树完整词保护：若同分句内前置病因/核心疾病的子树中已完整包含该复合词，不拆解
            var otherProbeEntities = entities
                .Where(other => other.EntityId != comp.EntityId &&
                                other.TextStart >= segLeft &&
                                other.TextStart < comp.TextStart &&
                                other.Dimension is "CoreDisease" or "Pathogen")
                .Select(other => other.Dimension == "CoreDisease" ? other : other with { Dimension = "CoreDisease" })
                .ToList();
            var otherSubtreeTerms = otherProbeEntities.Count > 0
                ? CollectActiveSubtreeTerms(otherProbeEntities, snapshot)
                : new HashSet<string>(StringComparer.Ordinal);
            if (otherSubtreeTerms.Contains(span))
                continue;

            string? matchedSite = null;
            string? matchedHead = null;

            for (var prefixLen = span.Length - 2; prefixLen >= 1; prefixLen--)
            {
                var prefixSite = span[..prefixLen];
                var suffixHead = span[prefixLen..];

                if (!snapshot.RootNodesByTerm.TryGetValue(suffixHead, out var headRoots) ||
                    headRoots.IsDefaultOrEmpty ||
                    !headRoots.Any(r => !r.IsLeaf))
                {
                    continue;
                }

                var isSite = (prefixSite.Length == 1 && SingleCharAnatomicalSites.Contains(prefixSite)) ||
                             AnatomicalSiteKeywords.Contains(prefixSite, StringComparer.Ordinal) ||
                             AnatomicalSiteHierarchy.IsKnownHierarchicalSite(prefixSite) ||
                             activeLexicon.Any(lx =>
                                 lx.Dimension == "AnatomicalSite" &&
                                 (string.Equals(lx.SurfaceText, prefixSite, StringComparison.Ordinal) ||
                                  string.Equals(lx.NormalizedValue, prefixSite, StringComparison.Ordinal)));
                if (!isSite)
                    continue;

                var headSubtreeTerms = new HashSet<string>(StringComparer.Ordinal);
                foreach (var hr in headRoots)
                {
                    if (snapshot.SubtreeModifierTermsByRootId.TryGetValue(hr.SourceId, out var terms))
                    {
                        foreach (var t in terms) headSubtreeTerms.Add(t);
                    }
                }
                if (!headSubtreeTerms.Contains(prefixSite))
                    continue;

                // 左词界防劈断保护：防止「十二指肠 + 狭窄」中「肠狭窄」劈断左侧更长解剖词
                var splitLongerLeftSite = false;
                for (var ext = 1; ext <= 4 && comp.TextStart - ext >= 0; ext++)
                {
                    var leftChar = normalized[comp.TextStart - ext];
                    if (IsBoundaryChar(leftChar) || leftChar is < '\u4e00' or > '\u9fff')
                        break;
                    var leftExtended = normalized.Substring(comp.TextStart - ext, ext) + prefixSite;
                    if (headSubtreeTerms.Contains(leftExtended) ||
                        AnatomicalSiteHierarchy.IsKnownHierarchicalSite(leftExtended) ||
                        AnatomicalSiteKeywords.Contains(leftExtended, StringComparer.Ordinal))
                    {
                        splitLongerLeftSite = true;
                        break;
                    }
                }
                if (splitLongerLeftSite)
                    continue;

                // 前缀关联双验证：前置病因树包含部位词，或前置修饰语命中尾中心词子树修饰词
                var prefixLinked = otherSubtreeTerms.Contains(prefixSite);
                if (!prefixLinked)
                {
                    foreach (var prev in entities)
                    {
                        if (prev.EntityId == comp.EntityId || prev.TextStart < segLeft || prev.TextStart >= comp.TextStart)
                            continue;
                        if ((prev.SurfaceText.Length >= 2 && headSubtreeTerms.Contains(prev.SurfaceText)) ||
                            (prev.NormalizedValue.Length >= 2 && headSubtreeTerms.Contains(prev.NormalizedValue)))
                        {
                            prefixLinked = true;
                            break;
                        }
                    }
                }
                if (!prefixLinked)
                {
                    for (var s = segLeft; s <= comp.TextStart - 2 && !prefixLinked; s++)
                    {
                        var maxL = Math.Min(10, comp.TextStart - s);
                        for (var l = maxL; l >= 2; l--)
                        {
                            if (headSubtreeTerms.Contains(normalized.Substring(s, l)))
                            {
                                prefixLinked = true;
                                break;
                            }
                        }
                    }
                }
                if (!prefixLinked)
                    continue;

                matchedSite = prefixSite;
                matchedHead = suffixHead;
                break;
            }

            if (matchedSite is null || matchedHead is null)
                continue;

            entities[idx] = comp with { Source = "index-snapshot-composite-leaf" };

            if (!entities.Any(e => e.Dimension == "AnatomicalSite" &&
                                   string.Equals(e.NormalizedValue, matchedSite, StringComparison.Ordinal)))
            {
                entities.Add(new ParsedEntity(
                    $"e{seq++}",
                    "AnatomicalSite",
                    matchedSite,
                    matchedSite,
                    $"SITE_DECOMP_{matchedSite}",
                    ClinicalAssertionStatus.PresentPositive,
                    0.87m,
                    "composite-root-decomp",
                    comp.TextStart,
                    matchedSite.Length));
            }

            if (!entities.Any(e => e.Dimension == "CoreDisease" &&
                                   string.Equals(e.NormalizedValue, matchedHead, StringComparison.Ordinal)))
            {
                entities.Add(new ParsedEntity(
                    $"e{seq++}",
                    "CoreDisease",
                    matchedHead,
                    matchedHead,
                    $"IDX_ROOT_{matchedHead}",
                    ClinicalAssertionStatus.PresentPositive,
                    0.87m,
                    "composite-root-decomp",
                    comp.TextStart + matchedSite.Length,
                    matchedHead.Length));
            }
        }
    }
    private static readonly ConditionalWeakTable<IcdKnowledgeSnapshot, string[]> BareSeeDiseaseL1Cache = new();

    [GeneratedRegex(@"^(?<base>.+?)\s*[－\-–—]\s*(?:另见情况|见情况)\s*$", RegexOptions.Compiled)]
    private static partial Regex BareSeeConditionSuffixRegex();

    [GeneratedRegex(@"^-?(?<type>[A-Za-z]{1,3})病", RegexOptions.Compiled)]
    private static partial Regex HyphenAsciiDiseaseSuffixRegex();

    [GeneratedRegex(@"(?<![A-Za-z0-9])(?<num>4[5-9])[\uE00F,，\s]?(?<sex>[XY]{1,4})(?![A-Za-z0-9])", RegexOptions.Compiled | RegexOptions.IgnoreCase)]
    private static partial Regex KaryotypeTokenRegex();

    private static void ExtractKaryotypeModifiers(
        string normalized,
        List<ParsedEntity> entities,
        Action<int, int> markRange,
        Func<int, int, bool> isRangeFree,
        ref int seq)
    {
        foreach (Match m in KaryotypeTokenRegex().Matches(normalized))
        {
            if (!m.Success || !isRangeFree(m.Index, m.Length))
                continue;
            var canon = $"{m.Groups["num"].Value}，{m.Groups["sex"].Value.ToUpperInvariant()}";
            entities.Add(new ParsedEntity(
                $"e{seq++}",
                "IndexModifier",
                m.Value,
                canon,
                $"IDX_KARYOTYPE_{canon}",
                ClinicalAssertionStatus.PresentPositive,
                0.93m,
                "karyotype-pattern",
                m.Index,
                m.Length));
            markRange(m.Index, m.Length);
        }
    }

    private static string[] GetBareSeeDiseaseL1Terms(IcdKnowledgeSnapshot snapshot)
    {
        return BareSeeDiseaseL1Cache.GetValue(snapshot, static snap =>
        {
            if (!snap.ChildrenByParentId.TryGetValue(2972, out var diseaseChildren) || diseaseChildren.IsDefaultOrEmpty)
                return Array.Empty<string>();

            var l1CodedNames = new HashSet<string>(StringComparer.Ordinal);
            foreach (var child in diseaseChildren)
            {
                if (child.Level == 1 &&
                    !string.IsNullOrWhiteSpace(child.CleanNameZh) &&
                    child.CleanNameZh.Length >= 4 &&
                    !child.Codes.IsDefaultOrEmpty)
                {
                    l1CodedNames.Add(child.CleanNameZh);
                }
            }
            if (l1CodedNames.Count == 0)
                return Array.Empty<string>();

            var matched = new HashSet<string>(StringComparer.Ordinal);
            foreach (var node in snap.NodesBySourceId.Values)
            {
                if (node.Level != 0 || !node.Codes.IsDefaultOrEmpty)
                    continue;
                var m = BareSeeConditionSuffixRegex().Match(node.OriginalNameZh.Trim());
                if (!m.Success)
                    continue;
                var baseTerm = m.Groups["base"].Value.Trim();
                if (baseTerm.Length >= 4 && l1CodedNames.Contains(baseTerm))
                    matched.Add(baseTerm);
            }
            return matched.OrderByDescending(x => x.Length).ToArray();
        });
    }

    private static void ProtectBareSeeL1Modifiers(
        string normalized,
        bool[] consumed,
        List<ParsedEntity> entities,
        IcdKnowledgeSnapshot snapshot,
        Action<int, int> markRange,
        Func<int, int, bool> isRangeFree,
        ref int seq)
    {
        var terms = GetBareSeeDiseaseL1Terms(snapshot);
        if (terms.Length == 0)
            return;

        foreach (var term in terms)
        {
            var searchFrom = 0;
            while (searchFrom < normalized.Length)
            {
                var idx = normalized.IndexOf(term, searchFrom, StringComparison.Ordinal);
                if (idx < 0)
                    break;
                searchFrom = idx + term.Length;

                if (!isRangeFree(idx, term.Length))
                    continue;

                // 若当前词干被更长的精确 L0 根词覆盖（如「血红蛋白病」「血红蛋白尿」「高铁血红蛋白血症」），绝不截断
                var coveredByLongerRoot = false;
                var maxLeft = Math.Min(6, idx);
                var maxRight = Math.Min(6, normalized.Length - (idx + term.Length));
                for (var l = maxLeft; l >= 0 && !coveredByLongerRoot; l--)
                {
                    var s = idx - l;
                    for (var r = maxRight; r >= 0; r--)
                    {
                        if (l == 0 && r == 0) continue;
                        var len = term.Length + l + r;
                        if (snapshot.RootNodesByTerm.TryGetValue(normalized.Substring(s, len), out var roots) &&
                            !roots.IsDefaultOrEmpty)
                        {
                            coveredByLongerRoot = true;
                            break;
                        }
                    }
                }
                if (coveredByLongerRoot)
                    continue;

                entities.Add(new ParsedEntity(
                    $"e{seq++}",
                    "IndexModifier",
                    term,
                    term,
                    $"IDX_TERM_{term}",
                    ClinicalAssertionStatus.PresentPositive,
                    0.92m,
                    "bare-see-l1-modifier",
                    idx,
                    term.Length));
                markRange(idx, term.Length);

                // 若紧跟「(-)<ASCII>病」（如 血红蛋白-SC病 / 血红蛋白SC病 / -C病 / -M病 / -H病 / -SS病），拆解分型并接回病[2972]
                var tailStart = idx + term.Length;
                if (tailStart < normalized.Length)
                {
                    var m = HyphenAsciiDiseaseSuffixRegex().Match(normalized[tailStart..]);
                    if (m.Success && isRangeFree(tailStart, m.Length))
                    {
                        var typeOffset = m.Value.StartsWith('-') ? 1 : 0;
                        var typeStr = m.Groups["type"].Value;
                        // 保护「杂合血红蛋白S病」(D57.3)：无连字符时避免将杂合状态误拆为纯 S/SS 型镰状细胞病 (D57.1)
                        if (typeOffset == 0 && normalized.Contains("杂合", StringComparison.Ordinal) &&
                            (typeStr.Equals("S", StringComparison.OrdinalIgnoreCase) || typeStr.Equals("SS", StringComparison.OrdinalIgnoreCase)))
                        {
                            continue;
                        }
                        var typeVal = typeStr + "型";
                        entities.Add(new ParsedEntity(
                            $"e{seq++}",
                            "ClinicalSubtype",
                            typeStr,
                            typeVal,
                            $"IDX_TERM_{typeVal}",
                            ClinicalAssertionStatus.PresentPositive,
                            0.92m,
                            "bare-see-l1-subtype",
                            tailStart + typeOffset,
                            typeStr.Length));
                        entities.Add(new ParsedEntity(
                            $"e{seq++}",
                            "CoreDisease",
                            "病",
                            "病",
                            $"IDX_DISORDER_{term}",
                            ClinicalAssertionStatus.PresentPositive,
                            0.92m,
                            "bare-see-l1-disease",
                            tailStart + typeOffset + typeStr.Length,
                            1));
                        markRange(tailStart, m.Length);
                    }
                }
            }
        }
    }
}
