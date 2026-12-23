using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.RegularExpressions;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Infrastructure.Parsing;

public sealed record CleanedIndexNodeInfo(
    string RawIndexNameZh,
    string CleanNameZh,
    string? CleanNameEn,
    IReadOnlyList<string> NonEssentialModifiers,
    IReadOnlyList<string> BracketSynonyms,
    RedirectType RedirectType,
    string? RedirectTargetText,
    bool HasNec,
    bool HasNos,
    IndexNodeType NodeType)
{
    private static readonly JsonSerializerOptions JsonOpts = new() { Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping };
    public string? NonEssentialModifiersJson => NonEssentialModifiers.Count == 0 ? null : JsonSerializer.Serialize(NonEssentialModifiers, JsonOpts);
    public string? BracketSynonymsJson => BracketSynonyms.Count == 0 ? null : JsonSerializer.Serialize(BracketSynonyms, JsonOpts);
}

/// <summary>
/// 确定性索引文本清洗与结构化拆分器（严格对应 V2.1 第 4.2 节步骤 1~3）。
/// </summary>
public static partial class IndexTextCleaningParser
{
    private static readonly HashSet<string> RelationConnectorTokens = new(StringComparer.Ordinal)
    {
        "由于", "伴有", "确定的", "按照菌株", "伴", "由", "并发于", "并发", "且"
    };

    [GeneratedRegex(@"^[－\-\s]+", RegexOptions.Compiled)]
    private static partial Regex LeadingDashRegex();

    [GeneratedRegex(@"^(?<base>.+?)\s*[－\-]\s*现译名\s+(?<target>.+)$", RegexOptions.Compiled)]
    private static partial Regex CurrentTranslationRegex();

    [GeneratedRegex(@"^(?<base>.+?)\s*[－\-]\s*见\s+(?<target>.+)$", RegexOptions.Compiled)]
    private static partial Regex SeeRedirectRegex();

    [GeneratedRegex(@"^(?<base>.+?)\s*[－\-]\s*作为\s*(?<target>[^，,。\.]+?)\s*[，,\.]\s*按部位编码\s*$", RegexOptions.Compiled)]
    private static partial Regex CodeAsBySiteRegex();

    public static bool TryParseCodeAsBySiteRedirect(string text, out string baseText, out string targetTerm)
    {
        baseText = string.Empty;
        targetTerm = string.Empty;
        if (string.IsNullOrWhiteSpace(text)) return false;
        var m = CodeAsBySiteRegex().Match(text.Trim());
        if (!m.Success) return false;
        baseText = m.Groups["base"].Value.Trim();
        targetTerm = m.Groups["target"].Value.Trim();
        // 排除带逗号复合条件/除外条款的条目（如「骨骺(生长)，创伤性」「部位特指的，除外膝」），防止无条件强制转引造成误导
        if (baseText.Contains('，', StringComparison.Ordinal) || baseText.Contains(',', StringComparison.Ordinal))
            return false;
        return baseText.Length > 0 && targetTerm.Length > 0;
    }

    [GeneratedRegex(@"[\(（]\s*(?<kw>另见情况|另见)\s+(?<target>(?:[^\)）\(（]|[\(（][^\)）]*[\)）])+)\s*[\)）]", RegexOptions.Compiled)]
    private static partial Regex InlineSeeAlsoRegex();

    [GeneratedRegex(@"^(?<base>.+?)\s*[－\-]\s*(?<kw>另见情况|另见)\s+(?<target>.+)$", RegexOptions.Compiled)]
    private static partial Regex TrailingSeeAlsoRegex();

    [GeneratedRegex(@"^(?<base>.+?)\s*[－\-–—]\s*(?:另见情况|见情况)\s*$", RegexOptions.Compiled)]
    private static partial Regex TrailingBareSeeConditionRegex();

    public static bool TryStripTrailingBareSeeCondition(string? rawText, out string strippedBase)
    {
        strippedBase = string.Empty;
        if (string.IsNullOrWhiteSpace(rawText))
            return false;
        var m = TrailingBareSeeConditionRegex().Match(rawText.Trim());
        if (!m.Success)
            return false;
        strippedBase = m.Groups["base"].Value.Trim();
        return strippedBase.Length > 0;
    }

    [GeneratedRegex(@"\[(?<syn>[^\]]+)\]", RegexOptions.Compiled)]
    private static partial Regex BracketSynonymRegex();

    [GeneratedRegex(@"[\(（](?<mod>[^\)）]+)[\)）]", RegexOptions.Compiled)]
    private static partial Regex ParenModifierRegex();

    [GeneratedRegex(@"(?:(?<=\s)|(?<=^)|(?<=[\u4e00-\u9fa5\)）]))(?<marker>NEC|NOS)(?=\s|$|[\(（])", RegexOptions.Compiled)]
    private static partial Regex NecNosRegex();

    [GeneratedRegex(@"\s+[A-Z]\d{2}(?:\.[\d\-]+)?(?:[†\+\*].*)?$", RegexOptions.Compiled)]
    private static partial Regex TrailingEnCodeRegex();

    public static CleanedIndexNodeInfo Parse(
        string? rawIndexNameZh,
        string? originalNameEn,
        string? rawCode,
        int level,
        bool isLeaf)
    {
        var rawZh = (rawIndexNameZh ?? string.Empty).Trim();
        var trimmed = LeadingDashRegex().Replace(rawZh, string.Empty).Trim();

        var redirectType = RedirectType.None;
        string? redirectTarget = null;
        var working = trimmed;

        // 步骤 2.1：现译名
        var mCurr = CurrentTranslationRegex().Match(working);
        if (mCurr.Success)
        {
            redirectType = RedirectType.CurrentTranslation;
            redirectTarget = mCurr.Groups["target"].Value.Trim();
            working = mCurr.Groups["base"].Value.Trim();
        }
        else
        {
            // 步骤 2.2：强制 见
            var mSee = SeeRedirectRegex().Match(working);
            if (mSee.Success)
            {
                redirectType = RedirectType.See;
                redirectTarget = mSee.Groups["target"].Value.Trim();
                working = mSee.Groups["base"].Value.Trim();
            }
            else if (string.IsNullOrWhiteSpace(rawCode) &&
                     TryParseCodeAsBySiteRedirect(working, out var codeAsBase, out var codeAsTarget))
            {
                redirectType = RedirectType.See;
                redirectTarget = codeAsTarget;
                working = codeAsBase;
            }
            else
            {
                // 步骤 2.3：尾部 另见 / 另见情况（含无目标词的「- 另见情况 / - 见情况」引导根）
                var mTrailAlso = TrailingSeeAlsoRegex().Match(working);
                if (mTrailAlso.Success)
                {
                    var kw = mTrailAlso.Groups["kw"].Value;
                    redirectType = kw == "另见情况" ? RedirectType.SeeCondition : RedirectType.SeeAlso;
                    redirectTarget = mTrailAlso.Groups["target"].Value.Trim();
                    working = mTrailAlso.Groups["base"].Value.Trim();
                }
                else if (TryStripTrailingBareSeeCondition(working, out var bareBase))
                {
                    redirectType = RedirectType.SeeCondition;
                    redirectTarget = null;
                    working = bareBase;
                }
                else
                {
                    // 步骤 2.4：括号内 另见 / 另见情况
                    var mInlineAlso = InlineSeeAlsoRegex().Match(working);
                    if (mInlineAlso.Success)
                    {
                        var kw = mInlineAlso.Groups["kw"].Value;
                        redirectType = kw == "另见情况" ? RedirectType.SeeCondition : RedirectType.SeeAlso;
                        redirectTarget = mInlineAlso.Groups["target"].Value.Trim();
                        working = (working[..mInlineAlso.Index] + working[(mInlineAlso.Index + mInlineAlso.Length)..]).Trim();
                    }
                }
            }
        }

        // 步骤 3.1：提取方括号同义词 [...]
        var bracketSynonyms = new List<string>();
        working = BracketSynonymRegex().Replace(working, m =>
        {
            var val = m.Groups["syn"].Value.Trim();
            if (!string.IsNullOrEmpty(val))
                bracketSynonyms.Add(val);
            return string.Empty;
        }).Trim();

        // 步骤 3.2：提取圆括号非必要修饰词 (...) / （...）
        var nonEssentialMods = new List<string>();
        working = ParenModifierRegex().Replace(working, m =>
        {
            var val = m.Groups["mod"].Value.Trim();
            if (!string.IsNullOrEmpty(val))
                nonEssentialMods.Add(val);
            return string.Empty;
        }).Trim();

        // 步骤 3.3：提取 NEC / NOS 标记
        var hasNec = false;
        var hasNos = false;
        working = NecNosRegex().Replace(working, m =>
        {
            if (m.Groups["marker"].Value == "NEC") hasNec = true;
            if (m.Groups["marker"].Value == "NOS") hasNos = true;
            return string.Empty;
        }).Trim();

        // 清理多余空白和尾随标点
        var cleanZh = Regex.Replace(working, @"\s+", " ").Trim().TrimEnd('-', '－', ' ');
        if (string.IsNullOrWhiteSpace(cleanZh))
            cleanZh = trimmed;

        // 英文清洗：去前导 － 及尾随编码
        string? cleanEn = null;
        if (!string.IsNullOrWhiteSpace(originalNameEn))
        {
            var enTrim = LeadingDashRegex().Replace(originalNameEn.Trim(), string.Empty).Trim();
            enTrim = TrailingEnCodeRegex().Replace(enTrim, string.Empty).Trim();
            cleanEn = enTrim;
        }

        // 判定 NodeType
        var hasCode = !string.IsNullOrWhiteSpace(rawCode);
        var nodeType = ResolveNodeType(cleanZh, hasCode, redirectType, level, isLeaf);

        return new CleanedIndexNodeInfo(
            rawZh,
            cleanZh,
            cleanEn,
            nonEssentialMods,
            bracketSynonyms,
            redirectType,
            redirectTarget,
            hasNec,
            hasNos,
            nodeType);
    }

    private static IndexNodeType ResolveNodeType(
        string cleanZh,
        bool hasCode,
        RedirectType redirectType,
        int level,
        bool isLeaf)
    {
        if (!hasCode && (redirectType is RedirectType.See or RedirectType.CurrentTranslation || (isLeaf && redirectType != RedirectType.None)))
            return IndexNodeType.RedirectOnly;

        if (!hasCode && RelationConnectorTokens.Contains(cleanZh))
            return IndexNodeType.RelationConnector;

        if (level == 0)
            return IndexNodeType.LeadTerm;

        if (isLeaf && hasCode)
            return IndexNodeType.CodeTerminal;

        return IndexNodeType.Modifier;
    }
}
