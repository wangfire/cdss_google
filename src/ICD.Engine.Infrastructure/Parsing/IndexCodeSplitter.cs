using System.Text.RegularExpressions;
using ICD.Engine.Domain.Entities;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Infrastructure.Parsing;

/// <summary>
/// 编码结构化拆分器（支持分号分隔多组、剑号†/星号*双码、.-不完整码及临床版2.0拆解）。
/// </summary>
public static partial class IndexCodeSplitter
{
    [GeneratedRegex(@"^([A-Z]\d{2}(?:\.\d)?)")]
    private static partial Regex SubcategoryPrefixRegex();

    [GeneratedRegex(@"^([A-Z]\d{2})")]
    private static partial Regex Category3Regex();

    [GeneratedRegex(@"^M\d{4,5}/\d(?:\s*:\s*(.+))?$", RegexOptions.IgnoreCase)]
    private static partial Regex MorphologyCodeRegex();

    public static IReadOnlyList<IcdIndexNodeCode> SplitIndexCodes(long datasetVersionId, int sourceId, string? rawCode)
    {
        if (string.IsNullOrWhiteSpace(rawCode))
            return Array.Empty<IcdIndexNodeCode>();

        // 处理全表共 122 个条件范围前缀格式（如 "J00-J99@O99.5"、"B65.0-B81.3;B81.8@B81.4"）：
        // @ 左侧为被归类范围说明，@ 右侧为该节点真正归属的目标编码
        var normalizedRaw = rawCode.Trim();
        var atIdx = normalizedRaw.LastIndexOf('@');
        if (atIdx >= 0 && atIdx < normalizedRaw.Length - 1)
            normalizedRaw = normalizedRaw[(atIdx + 1)..].Trim();

        var groups = normalizedRaw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        var result = new List<IcdIndexNodeCode>(groups.Length);

        for (var i = 0; i < groups.Length; i++)
        {
            var group = groups[i].Trim();
            if (string.IsNullOrEmpty(group)) continue;

            // 剥离肿瘤形态学前置码（如 "M9120/0:D18.0" -> "D18.0"；纯形态学码如 "M8010/3" 不作为第13章 M80-M99 诊断编码）
            var morphMatch = MorphologyCodeRegex().Match(group);
            if (morphMatch.Success)
            {
                if (!morphMatch.Groups[1].Success || string.IsNullOrWhiteSpace(morphMatch.Groups[1].Value))
                    continue;
                group = morphMatch.Groups[1].Value.Trim();
            }

            var normalized = group.Replace('†', '+');
            var isIncomplete = normalized.Contains(".-", StringComparison.Ordinal) || normalized.EndsWith('-');

            string primary;
            string? secondary = null;
            IcdCodeForm form;

            if (normalized.Contains('+') && normalized.Contains('*'))
            {
                form = IcdCodeForm.DaggerStarPair;
                // 剑号两侧的空白不属于编码。只按剑号分隔，避免将独立的加号读成表现码。
                var plusIdx = normalized.IndexOf('+');
                primary = normalized[..plusIdx].Trim();
                secondary = normalized[(plusIdx + 1)..].Trim().TrimEnd('*').TrimEnd();
            }
            else if (isIncomplete)
            {
                form = IcdCodeForm.Incomplete;
                primary = normalized;
            }
            else
            {
                form = IcdCodeForm.Single;
                primary = normalized.TrimEnd('+', '†', '*');
            }

            var (cat3, subcat) = ExtractPrefixes(primary);

            result.Add(new IcdIndexNodeCode
            {
                DatasetVersionId = datasetVersionId,
                SourceId = sourceId,
                GroupNo = i + 1,
                RawGroupCode = group,
                CodeForm = form,
                PrimaryCode = primary,
                SecondaryCode = secondary,
                Category3Prefix = cat3,
                SubcategoryPrefix = subcat,
                IsIncomplete = isIncomplete
            });
        }

        return result;
    }

    public static (string Primary, string? Secondary, bool IsDaggerStar, string Category3, string Subcategory) ParseClinicalCode(string fullDiagnosisCode)
    {
        var raw = (fullDiagnosisCode ?? string.Empty).Trim();
        var isDaggerStar = raw.Contains('+') && raw.Contains('*');
        string primary;
        string? secondary = null;

        if (isDaggerStar)
        {
            var plusIdx = raw.IndexOf('+');
            primary = raw[..plusIdx].Trim();
            secondary = raw[(plusIdx + 1)..].Trim();
        }
        else
        {
            primary = raw;
        }

        var (cat3, subcat) = ExtractPrefixes(primary);
        return (primary, secondary, isDaggerStar, cat3, subcat);
    }

    public static (string Category3, string Subcategory) ExtractPrefixes(string code)
    {
        var clean = (code ?? string.Empty).Trim().TrimEnd('-', '.');
        var cat3Match = Category3Regex().Match(clean);
        var cat3 = cat3Match.Success ? cat3Match.Groups[1].Value : (clean.Length >= 3 ? clean[..3] : clean);

        var subMatch = SubcategoryPrefixRegex().Match(clean);
        var subcat = subMatch.Success ? subMatch.Groups[1].Value : cat3;
        return (cat3, subcat);
    }
}
