using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace ICD.Engine.Application.Models;

/// <summary>
/// ICD 中文索引并列词段切分、同义词、括号可选字拼合与倒装复合限定区分器。
/// </summary>
public static partial class IndexTermSplitter
{
    private static readonly char[] CommaDelimiters = ['，', ',', '、'];
    private static readonly char[] StrictCommaDelimiters = ['，', ','];
    private static readonly System.Buffers.SearchValues<char> StrictCommaSearch =
        System.Buffers.SearchValues.Create(StrictCommaDelimiters);

    private static readonly HashSet<string> NonMorphologicalTailParens = new(StringComparer.Ordinal)
    {
        "性", "病", "的", "急性", "慢性", "亚急", "原发", "继发", "先天", "后天",
        "双侧", "单侧", "左侧", "右侧", "病毒", "细菌", "特指", "传染", "活动",
        "非活", "婴儿", "儿童", "成人", "女性", "男性", "轻度", "中度", "重度",
        "完全", "局部", "广泛", "弥漫", "多发", "单发", "外", "内", "窝", "孔",
        "器质", "营养", "临床", "医学", "普通", "良性", "恶性"
    };

    [GeneratedRegex(@"[（(]([^()（）]{1,30})[）)]")]
    private static partial Regex ParenBlockRegex();

    [GeneratedRegex(@"[A-Z]\d{2}(?:\.\d[0-9A-Za-z†*\-]*)?(?:[\s;]*[A-Z]\d{2}(?:\.\d[0-9A-Za-z†*\-]*)?)*\s*$")]
    private static partial Regex TrailingCodeRegex();

    [GeneratedRegex(@"(?:[(（]\s*(?:另见|见|首先见|对于[^，,）)]+见)[^)）]*[)）]|\s*[-－]\s*(?:另见|见|现译名)\s+.*)$")]
    private static partial Regex TrailingRedirectRegex();

    private static readonly HashSet<string> NonSynonymQualifierSegments = new(StringComparer.Ordinal)
    {
        "手术后", "操作后", "产后", "外科手术后", "新生儿", "女性", "男性", "儿童", "儿童问题",
        "食物", "药物", "肠道", "胃部", "泌尿生殖系统", "玻璃体", "视网膜", "脊髓",
        "肾", "腿", "甲", "瞳孔", "胎盘", "口腔上皮", "先天性", "遗传性", "病理性",
        "营养性", "间歇性", "特指的", "未特指", "按媒介物", "任何部位", "脑", "眼",
        "耳", "肝", "肺", "心", "鼻", "肠", "骨", "皮肤", "肌肉", "口腔"
    };

    private static readonly HashSet<char> IgnoredFunctionChars =
        ['的', '性', '后', '中', '于', '和', '与', '或', '之', '及'];

    private static readonly (string Left, string Right)[] ExplicitSynonymPairs =
    [
        ("志贺菌", "细菌性痢疾"),
        ("变态反应", "过敏"),
        ("变态反应", "变应性"),
        ("过敏", "变态反应"),
        ("反应", "障碍"),
        ("哺乳", "授乳"),
        ("不充分", "不足"),
        ("恶心", "呕吐"),
        ("缺乏", "不足"),
        ("伤口", "开放性"),
        ("扭伤", "捩伤"),
        ("扭伤", "劳损"),
        ("挤压", "碰撞"),
        ("变形", "扭转"),
        ("糖尿病", "多尿症"),
        ("挛缩", "狭窄"),
        ("取出", "更换"),
        ("效应", "有害")
    ];

    public static bool IsExplicitQualifierSegment(string? seg)
    {
        var s = (seg ?? string.Empty).Trim();
        if (s.Length == 0) return false;
        return NonSynonymQualifierSegments.Contains(s)
            || s.Contains("作为分类于他处", StringComparison.Ordinal)
            || s.Contains("并发于", StringComparison.Ordinal)
            || s.Contains("由于", StringComparison.Ordinal)
            || s.StartsWith("按", StringComparison.Ordinal);
    }

    public static string[] SplitCommaSegments(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return Array.Empty<string>();

        if (raw.AsSpan().IndexOfAny(StrictCommaSearch) < 0)
        {
            var trimmed = (!char.IsWhiteSpace(raw[0]) && !char.IsWhiteSpace(raw[^1])) ? raw : raw.Trim();
            return trimmed.Length == 0 ? Array.Empty<string>() : [trimmed];
        }

        return raw.Split(StrictCommaDelimiters, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    }

    /// <summary>
    /// 判断逗号后的次要段是否与首段属于“同义/词形并列”（允许独立 OR 入口），否则视为“倒装限定修饰”（必须满足首段主词）。
    /// </summary>
    public static bool IsSynonymCommaSegment(string headSegment, string secondarySegment)
    {
        var head = (headSegment ?? string.Empty).Trim();
        var sec = (secondarySegment ?? string.Empty).Trim();
        if (head.Length == 0 || sec.Length == 0)
            return false;

        if (head.Equals(sec, StringComparison.OrdinalIgnoreCase))
            return true;

        if (IsExplicitQualifierSegment(sec))
            return false;

        // (c) 明确的无共享字中文同义并列对白名单
        foreach (var (left, right) in ExplicitSynonymPairs)
        {
            if ((head.Equals(left, StringComparison.OrdinalIgnoreCase) && sec.Equals(right, StringComparison.OrdinalIgnoreCase)) ||
                (head.Equals(right, StringComparison.OrdinalIgnoreCase) && sec.Equals(left, StringComparison.OrdinalIgnoreCase)))
            {
                return true;
            }
        }

        // (a) 词形衍生（如 结核，结核性）或 >=2 连续字符前缀同源（如 纤维化/纤维变性、肥大/肥厚性、粘连/粘连性）
        if (sec.Equals(head + "性", StringComparison.OrdinalIgnoreCase) ||
            sec.Equals(head + "病", StringComparison.OrdinalIgnoreCase) ||
            head.Equals(sec + "性", StringComparison.OrdinalIgnoreCase) ||
            head.Equals(sec + "病", StringComparison.OrdinalIgnoreCase) ||
            (head.Length >= 2 && sec.Length >= 2 && head[..2].Equals(sec[..2], StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        // 手术名词后接非手术词（如「子宫切除术，剖宫产」「穿颅术，胎儿」）属于倒装场景/并发限定，禁止仅因共享单字误判同义词；
        // 若次要段本身含“术”（如「输精管成形术，即往绝育术后的」）则保持原有判定以免误伤。
        if (head.EndsWith('术') && !sec.Contains('术', StringComparison.Ordinal))
            return false;

        // (b) 共享至少 1 个非虚实词汉字（如 病/疾病、炎/炎症/发炎、瘢痕瘤/瘢痕疙瘩、闭塞/闭合、脱垂/脱出）
        foreach (var ch in head)
        {
            if (!char.IsLetter(ch) || IgnoredFunctionChars.Contains(ch))
                continue;
            if (sec.Contains(ch, StringComparison.Ordinal))
                return true;
        }

        return false;
    }

    public static bool IsSynonymCommaNode(string? raw)
    {
        if (string.IsNullOrEmpty(raw) || raw.AsSpan().IndexOfAny(StrictCommaSearch) < 0)
            return true;

        var segs = SplitCommaSegments(raw);
        if (segs.Length <= 1)
            return true;

        var head = segs[0];
        for (var i = 1; i < segs.Length; i++)
        {
            if (!IsSynonymCommaSegment(head, segs[i]))
                return false;
        }
        return true;
    }

    public static IEnumerable<string> ExpandSegmentsWithSharedPrefix(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) yield break;

        foreach (var commaSeg in raw.Split(CommaDelimiters, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (commaSeg.Contains('和', StringComparison.Ordinal) || commaSeg.Contains('及', StringComparison.Ordinal))
            {
                yield return commaSeg;
                foreach (var conjPart in commaSeg.Split(['和', '及'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    if (conjPart.Length >= 2) yield return conjPart;
                }
            }

            if (!commaSeg.Contains('或', StringComparison.Ordinal))
            {
                if (!commaSeg.Contains('和', StringComparison.Ordinal) && !commaSeg.Contains('及', StringComparison.Ordinal))
                    yield return commaSeg;
                continue;
            }

            var orParts = commaSeg.Split('或', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            if (orParts.Length == 0) continue;

            var anchor = orParts[0];
            yield return anchor;

            for (var i = 1; i < orParts.Length; i++)
            {
                var right = orParts[i];
                if (anchor.Length > right.Length && right.Length >= 2)
                {
                    var prefixLen = anchor.Length - right.Length;
                    if (anchor[prefixLen] == right[0])
                    {
                        yield return anchor[..prefixLen] + right;
                        continue;
                    }
                }
                yield return right;
            }
        }
    }

    /// <summary>
    /// 基于原始中文索引名称自动构建可安全扩展的等价词形变体（去重，不包含与 cleanNameZh 完全相同的项）：
    /// 1) 句中可选字拼合（脑(脊)膜 -> 脑脊膜）；
    /// 2) 紧邻词干后的 1~2 字尾构词括号拼合（二尖(瓣) -> 二尖瓣、呼吸(道) -> 呼吸道）；
    /// 3) 括号内「和/或/及/又称/亦称」别名；
    /// 4) 「- 曾用名」与「X或病 / X或综合征」别名。
    /// </summary>
    public static ImmutableArray<string> BuildBracketExpandedVariants(string? originalNameZh, string cleanNameZh, bool allowChainedSingleCharStem = true)
    {
        var variants = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        void TryAdd(string? s)
        {
            var t = (s ?? string.Empty).Trim();
            if (t.Length < 2 || t.Length > 24) return;
            if (t.Equals(cleanNameZh, StringComparison.OrdinalIgnoreCase)) return;
            variants.Add(t);
        }

        if (!string.IsNullOrWhiteSpace(cleanNameZh))
        {
            if (cleanNameZh.EndsWith("或病", StringComparison.Ordinal) && cleanNameZh.Length >= 4)
            {
                TryAdd(cleanNameZh[..^2]);
            }
            if (cleanNameZh.EndsWith("或综合征", StringComparison.Ordinal) && cleanNameZh.Length >= 6)
            {
                TryAdd(cleanNameZh[..^4]);
            }
        }

        if (!string.IsNullOrWhiteSpace(originalNameZh))
        {
            var raw = originalNameZh.TrimStart('－', '-', ' ', '\t').Trim();
            raw = TrailingCodeRegex().Replace(raw, string.Empty).Trim();
            raw = TrailingRedirectRegex().Replace(raw, string.Empty).Trim();
            raw = raw.Replace("NEC", string.Empty, StringComparison.OrdinalIgnoreCase)
                     .Replace("NOS", string.Empty, StringComparison.OrdinalIgnoreCase)
                     .Trim();

            // 处理 "- 曾用名 X"（如 哈钦森 - 曾用名 郝秦生）
            var formerIdx = raw.IndexOf("曾用名", StringComparison.Ordinal);
            if (formerIdx >= 0)
            {
                var before = raw[..formerIdx].TrimEnd(' ', '-', '－', '(', '（');
                var after = raw[(formerIdx + 3)..].Trim(' ', '-', '－', ')', '）', '：', ':');
                TryAdd(before);
                foreach (var p in after.Split(['、', ',', '，', '或'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    TryAdd(p);
                raw = before;
            }

            // 1) 句中可选字括号拼合（如 脑(脊)膜 -> 脑脊膜，即括号后紧跟汉字且括号内为 1~2 字汉字）
            var inlineCollapsed = ParenBlockRegex().Replace(raw, m =>
            {
                var inner = m.Groups[1].Value.Trim();
                var afterIdx = m.Index + m.Length;
                var hasNextHan = afterIdx < raw.Length && IsHanChar(raw[afterIdx]);
                if (hasNextHan && inner.Length is >= 1 and <= 2 && AllHan(inner))
                    return inner;
                return m.Value;
            });
            if (!inlineCollapsed.Equals(raw, StringComparison.Ordinal))
            {
                var inlineClean = ParenBlockRegex().Replace(inlineCollapsed, string.Empty).Trim();
                TryAdd(inlineClean);
            }

            // 2) 遍历原始括号块抽取别名与紧邻构词尾缀
            foreach (Match m in ParenBlockRegex().Matches(raw))
            {
                var inner = m.Groups[1].Value.Trim();
                if (inner.Length == 0) continue;

                // 又称 / 亦称 / 即
                if (inner.StartsWith("又称", StringComparison.Ordinal) ||
                    inner.StartsWith("亦称", StringComparison.Ordinal) ||
                    inner.StartsWith("即", StringComparison.Ordinal))
                {
                    var aliasBody = inner.TrimStart('又', '亦', '称', '即', ' ', '：', ':');
                    foreach (var p in aliasBody.Split(['、', ',', '，', '或'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        TryAdd(p);
                    continue;
                }

                // 括号内 和/或/及 并列（如 眼睑(和眼周区)）
                if (inner.StartsWith("和", StringComparison.Ordinal) ||
                    inner.StartsWith("及", StringComparison.Ordinal) ||
                    inner.StartsWith("或", StringComparison.Ordinal))
                {
                    var sub = inner[1..].Trim();
                    foreach (var p in sub.Split(['或', '和', '及', '、'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                        TryAdd(p);
                    continue;
                }

                // 紧邻词干后的 1~2 字尾构词括号拼合（如 二尖(瓣) -> 二尖瓣、呼吸(道) -> 呼吸道），
                // 若括号后紧跟汉字词尾（词中括号 X(Y)Z，如 视(神经)盘水肿 / 脑(脊)膜瘤 / 落基山(斑点)热），
                // 必须拼接完整后续汉字词尾，严禁截断吐出半截「视神经」「脑脊」「落基山斑点」。
                // 并列括号仅限“单字基词干”连续紧邻拼合（如 视(交叉)(皮质)(神经)(路) -> 视交叉/视皮质/视神经/视路）。
                if (m.Index > 0 && inner.Length is >= 1 and <= 2 && AllHan(inner) && !NonMorphologicalTailParens.Contains(inner))
                {
                    var afterIdx = m.Index + m.Length;
                    var suffixEnd = afterIdx;
                    while (suffixEnd < raw.Length && raw[suffixEnd] is >= '\u4e00' and <= '\u9fff')
                        suffixEnd++;
                    var trailingHan = suffixEnd > afterIdx ? raw[afterIdx..suffixEnd] : string.Empty;
                    // 若括号后仅为结构助词「的」（如 冠状(动脉)的 / 三尖(瓣)的 / 淋巴(管)的），
                    // 须保留完整名词主干（冠状动脉 / 三尖瓣 / 淋巴管），不可拼入助词导致词形失配。
                    if (trailingHan == "的")
                        trailingHan = string.Empty;

                    var prefix = raw[..m.Index].Trim();
                    var directLastSeg = prefix.Split([',', '，', '、'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? string.Empty;
                    if (directLastSeg.Length is >= 1 and <= 4 && !directLastSeg.Contains('(') && !directLastSeg.Contains('（') && AllHan(directLastSeg))
                    {
                        TryAdd(directLastSeg + inner + trailingHan);
                    }
                    else if (trailingHan.Length == 0 && allowChainedSingleCharStem && prefix.Length > 0 && (prefix[^1] == ')' || prefix[^1] == '）') && inner is not ("单独" or "左" or "右"))
                    {
                        var stemPrefix = prefix;
                        var chainedValid = true;
                        while (stemPrefix.Length > 0 && (stemPrefix[^1] == ')' || stemPrefix[^1] == '）'))
                        {
                            var closeIdx = stemPrefix.Length - 1;
                            var openIdx = stemPrefix.LastIndexOfAny(['(', '（'], closeIdx);
                            if (openIdx < 0) { chainedValid = false; break; }
                            var prevInner = stemPrefix[(openIdx + 1)..closeIdx].Trim();
                            if (prevInner.Length is < 1 or > 2 || !AllHan(prevInner) || NonMorphologicalTailParens.Contains(prevInner))
                            {
                                chainedValid = false;
                                break;
                            }
                            stemPrefix = stemPrefix[..openIdx].TrimEnd();
                        }

                        if (chainedValid)
                        {
                            var baseSeg = stemPrefix.Split([',', '，', '、'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).LastOrDefault() ?? string.Empty;
                            if (baseSeg.Length == 1 && !baseSeg.Contains('(') && !baseSeg.Contains('（') && AllHan(baseSeg))
                            {
                                TryAdd(baseSeg + inner);
                            }
                        }
                    }
                }
            }
        }

        return variants.Count == 0 ? ImmutableArray<string>.Empty : variants.ToImmutableArray();
    }

    private static bool IsHanChar(char c) => c >= '\u4e00' && c <= '\u9fff';
    private static bool AllHan(string s) => s.Length > 0 && s.All(IsHanChar);
}
