using System.Collections.Immutable;
using System.Text.RegularExpressions;
using ICD.Engine.Application.Models;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Application.Services;

public static class TestEvidenceCategories
{
    public const string Bacteriology = "Bacteriology";
    public const string HistologyCytology = "HistologyCytology";
    public const string MicroscopyAmbiguous = "MicroscopyAmbiguous";
    public const string UnspecifiedConfirmation = "UnspecifiedConfirmation";
    public const string Unknown = "Unknown";
}

public sealed record TestMethodDefinition(
    string SurfaceText,
    string MethodType,
    string Category,
    bool IsSpecificMethod = true);

public static class TestEvidenceTaxonomy
{
    // 按 SurfaceText 长度降序排列；严禁收录泛化词（如「检查」「化验」「辅助检查」）
    public static ImmutableArray<TestMethodDefinition> MethodDefinitions { get; } =
    [
        new("组织病理学检查", "Histology", TestEvidenceCategories.HistologyCytology),
        new("组织病理学", "Histology", TestEvidenceCategories.HistologyCytology),
        new("痰显微镜检", "SputumSmear", TestEvidenceCategories.Bacteriology),
        new("细菌学检查", "Bacteriology", TestEvidenceCategories.Bacteriology),
        new("组织学检查", "Histology", TestEvidenceCategories.HistologyCytology),
        new("病理学检查", "Histology", TestEvidenceCategories.HistologyCytology),
        new("细胞学检查", "Cytology", TestEvidenceCategories.HistologyCytology),
        new("病理检查", "Histology", TestEvidenceCategories.HistologyCytology),
        new("痰镜检", "SputumSmear", TestEvidenceCategories.Bacteriology),
        new("痰涂片", "SputumSmear", TestEvidenceCategories.Bacteriology),
        new("痰培养", "SputumCulture", TestEvidenceCategories.Bacteriology),
        new("细菌学", "Bacteriology", TestEvidenceCategories.Bacteriology),
        new("组织学", "Histology", TestEvidenceCategories.HistologyCytology),
        new("病理学", "Histology", TestEvidenceCategories.HistologyCytology),
        new("细胞学", "Cytology", TestEvidenceCategories.HistologyCytology),
        new("培养", "SputumCulture", TestEvidenceCategories.Bacteriology),
        new("病理", "Histology", TestEvidenceCategories.HistologyCytology)
    ];

    private static readonly Dictionary<string, TestMethodDefinition> BySurface =
        MethodDefinitions.ToDictionary(d => d.SurfaceText, StringComparer.Ordinal);

    public static string GetCategory(string? testType) => testType switch
    {
        "SputumSmear" or "SputumCulture" or "Bacteriology" => TestEvidenceCategories.Bacteriology,
        "Histology" or "Cytology" => TestEvidenceCategories.HistologyCytology,
        "MicroscopyUnspecified" => TestEvidenceCategories.MicroscopyAmbiguous,
        "ConfirmationUnspecified" => TestEvidenceCategories.UnspecifiedConfirmation,
        _ => TestEvidenceCategories.Unknown
    };

    public static bool IsSpecificMethod(string? testType) =>
        testType is "SputumSmear" or "SputumCulture" or "Bacteriology" or "Histology" or "Cytology";

    public static bool TryMatchExact(string surface, out TestMethodDefinition def) =>
        BySurface.TryGetValue(surface, out def!);

    public static bool TryMatchLongestSuffix(string text, out TestMethodDefinition def)
    {
        foreach (var candidate in MethodDefinitions)
        {
            if (text.EndsWith(candidate.SurfaceText, StringComparison.Ordinal))
            {
                def = candidate;
                return true;
            }
        }
        def = default!;
        return false;
    }
}

public sealed record TestEvidenceExtractionResult(
    List<ParsedTestEvidence> Evidences,
    Dictionary<string, ClinicalAssertionStatus> MissingDimensions,
    List<string> Ambiguities,
    List<(int Start, int Length)> ConsumedRanges);

/// <summary>
/// 统一检验证据与证实状态抽取器（解析层与临床版预解析共用单一事实来源）。
/// </summary>
public static partial class TestEvidenceExtractor
{
    [GeneratedRegex(@"(?<primary>[\u4e00-\u9fff]{2,12})\s*\(\s*(?<alias>[\u4e00-\u9fff]{2,10})\s*\)\s*\(\s*(?<sign>\+|\-|阳性|阴性)\s*\)")]
    private static partial Regex CompoundBracketTestRegex();

    [GeneratedRegex(@"(?<method>[\u4e00-\u9fff]{2,12})\s*\(\s*(?<sign>\+|\-|阳性|阴性)\s*\)")]
    private static partial Regex SingleBracketTestRegex();

    [GeneratedRegex(@"(?:不伴有提及|不伴有|未提及|无)细菌学(?:或|和|与)组织学的?证实")]
    private static partial Regex NotMentionedConfirmRegex();

    [GeneratedRegex(@"(?:经)?细菌学(?:和|与|或)组织学(?:检查|证实)(?:均)?为?阴性")]
    private static partial Regex NegBactHistoConfirmRegex();

    [GeneratedRegex(@"未做细菌学(?:和|与|或)组织学检查")]
    private static partial Regex NotPerformedBactHistoRegex();

    [GeneratedRegex(@"未做(?<method>痰培养|痰镜检|痰涂片|细菌学检查|组织学检查|病理检查|细胞学检查|检查)")]
    private static partial Regex NotPerformedTestRegex();

    [GeneratedRegex(@"仅(?:经)?(?:痰)?培养所?证实")]
    private static partial Regex CultureOnlyConfirmRegex();

    [GeneratedRegex(@"(?:经)?显微镜下痰检查所?证实(?:[,，]伴有或不伴有痰培养)?|仅?痰涂片(?:及培养均)?证实|痰镜检证实")]
    private static partial Regex SmearConfirmRegex();

    [GeneratedRegex(@"(?:经)?痰培养所?证实|痰培养证实")]
    private static partial Regex CultureConfirmRegex();

    [GeneratedRegex(@"(?:经)?细菌学(?:和|与|或)组织学所?证实的?")]
    private static partial Regex BactAndHistoConfirmRegex();

    [GeneratedRegex(@"(?:经)?(?:组织学|病理(?:学)?)所?证实")]
    private static partial Regex HistologyConfirmRegex();

    [GeneratedRegex(@"(?:经)?细胞学所?证实")]
    private static partial Regex CytologyConfirmRegex();

    [GeneratedRegex(@"(?:经)?细菌学所?证实")]
    private static partial Regex BactConfirmRegex();

    [GeneratedRegex(@"(?<![不未无非])痰涂片(?:检查)?(?:结果)?(?:为)?(?<sign>阳性|阴性)")]
    private static partial Regex PlainSmearPolarityRegex();

    [GeneratedRegex(@"(?<![不未无非])痰培养(?:检查)?(?:结果)?(?:为)?(?<sign>阳性|阴性)")]
    private static partial Regex PlainCulturePolarityRegex();

    [GeneratedRegex(@"(?<![未不无非])(?:经证实\s*\(\s*\+\s*\)|经证实的?|已证实的?)(?!\s*\(\s*(?:\-|阴性)\s*\))")]
    private static partial Regex UnspecifiedConfirmRegex();

    public static string NormalizePunctuation(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return string.Empty;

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

    private static readonly System.Buffers.SearchValues<char> TestHintChars =
        System.Buffers.SearchValues.Create("+＋-－阳阴证未");

    public static TestEvidenceExtractionResult Extract(string? rawOrNormalizedText)
    {
        if (string.IsNullOrWhiteSpace(rawOrNormalizedText) ||
            rawOrNormalizedText.AsSpan().IndexOfAny(TestHintChars) < 0)
        {
            return new TestEvidenceExtractionResult(
                new List<ParsedTestEvidence>(0),
                new Dictionary<string, ClinicalAssertionStatus>(0, StringComparer.Ordinal),
                new List<string>(0),
                new List<(int Start, int Length)>(0));
        }

        var normalized = NormalizePunctuation(rawOrNormalizedText);
        var evidences = new List<ParsedTestEvidence>();
        var missingDims = new Dictionary<string, ClinicalAssertionStatus>(StringComparer.Ordinal);
        var ambiguities = new List<string>();
        var ranges = new List<(int Start, int Length)>();

        if (normalized.Length == 0)
            return new TestEvidenceExtractionResult(evidences, missingDims, ambiguities, ranges);

        var consumed = new bool[normalized.Length];

        void Consume(int start, int length)
        {
            ranges.Add((start, length));
            for (var i = start; i < start + length && i < consumed.Length; i++)
                consumed[i] = true;
        }

        bool IsFree(int start, int length)
        {
            for (var i = start; i < start + length && i < consumed.Length; i++)
                if (consumed[i]) return false;
            return true;
        }

        static ClinicalAssertionStatus ParsePolarity(string sign) =>
            sign is "+" or "阳性" ? ClinicalAssertionStatus.PresentPositive : ClinicalAssertionStatus.PresentNegative;

        // 1. 复合括号方法符号式：如 细胞学(组织学)(-) / 病理(组织学)(+)
        // 仅当主方法与括号补充方法均属于已注册具体检验方法时整体识别为单条记录（绝不拆解伪造细菌学+组织学双阴性）
        foreach (Match m in CompoundBracketTestRegex().Matches(normalized))
        {
            var primaryRaw = m.Groups["primary"].Value;
            var aliasRaw = m.Groups["alias"].Value;
            if (!TestEvidenceTaxonomy.TryMatchLongestSuffix(primaryRaw, out var pDef) ||
                !TestEvidenceTaxonomy.TryMatchExact(aliasRaw, out var aDef))
            {
                continue;
            }

            var actualStart = m.Index + (primaryRaw.Length - pDef.SurfaceText.Length);
            var actualLen = (m.Index + m.Length) - actualStart;
            if (!IsFree(actualStart, actualLen)) continue;

            var status = ParsePolarity(m.Groups["sign"].Value);
            var surface = normalized.Substring(actualStart, actualLen);
            var aliasType = aDef.MethodType != pDef.MethodType ? aDef.MethodType : null;
            evidences.Add(new ParsedTestEvidence(pDef.MethodType, status, surface, actualStart, actualLen, pDef.Category, aliasType));
            Consume(actualStart, actualLen);
        }

        // 2. 单方法符号式：所有已注册具体检验方法 + (+)/(-)/(阳性)/(阴性)
        foreach (Match m in SingleBracketTestRegex().Matches(normalized))
        {
            var methodRaw = m.Groups["method"].Value;
            if (!TestEvidenceTaxonomy.TryMatchLongestSuffix(methodRaw, out var def))
                continue;

            var actualStart = m.Index + (methodRaw.Length - def.SurfaceText.Length);
            var actualLen = (m.Index + m.Length) - actualStart;
            if (!IsFree(actualStart, actualLen)) continue;

            var status = ParsePolarity(m.Groups["sign"].Value);
            var surface = normalized.Substring(actualStart, actualLen);
            evidences.Add(new ParsedTestEvidence(def.MethodType, status, surface, actualStart, actualLen, def.Category));
            Consume(actualStart, actualLen);
        }

        // 3. 自然语言否定 / 未提及 / 未做检查（必须在具体/未特指证实之前消费区间）
        foreach (Match m in NotMentionedConfirmRegex().Matches(normalized))
        {
            if (!IsFree(m.Index, m.Length)) continue;
            missingDims["Bacteriology"] = ClinicalAssertionStatus.NotMentioned;
            missingDims["Histology"] = ClinicalAssertionStatus.NotMentioned;
            Consume(m.Index, m.Length);
        }

        foreach (Match m in NegBactHistoConfirmRegex().Matches(normalized))
        {
            if (!IsFree(m.Index, m.Length)) continue;
            evidences.Add(new ParsedTestEvidence("Bacteriology", ClinicalAssertionStatus.PresentNegative, m.Value, m.Index, m.Length, TestEvidenceCategories.Bacteriology));
            evidences.Add(new ParsedTestEvidence("Histology", ClinicalAssertionStatus.PresentNegative, m.Value, m.Index, m.Length, TestEvidenceCategories.HistologyCytology));
            Consume(m.Index, m.Length);
        }

        foreach (Match m in NotPerformedBactHistoRegex().Matches(normalized))
        {
            if (!IsFree(m.Index, m.Length)) continue;
            evidences.Add(new ParsedTestEvidence("Bacteriology", ClinicalAssertionStatus.NotPerformed, m.Value, m.Index, m.Length, TestEvidenceCategories.Bacteriology));
            evidences.Add(new ParsedTestEvidence("Histology", ClinicalAssertionStatus.NotPerformed, m.Value, m.Index, m.Length, TestEvidenceCategories.HistologyCytology));
            Consume(m.Index, m.Length);
        }

        foreach (Match m in NotPerformedTestRegex().Matches(normalized))
        {
            if (!IsFree(m.Index, m.Length)) continue;
            var rawMethod = m.Groups["method"].Value;
            var testType = TestEvidenceTaxonomy.TryMatchExact(rawMethod, out var def) ? def.MethodType : "UnknownTest";
            evidences.Add(new ParsedTestEvidence(testType, ClinicalAssertionStatus.NotPerformed, m.Value, m.Index, m.Length, TestEvidenceTaxonomy.GetCategory(testType)));
            Consume(m.Index, m.Length);
        }

        // 3b. 无括号直陈式：痰涂片阳性/阴性、痰培养阳性/阴性
        foreach (Match m in PlainSmearPolarityRegex().Matches(normalized))
        {
            if (!IsFree(m.Index, m.Length)) continue;
            var status = ParsePolarity(m.Groups["sign"].Value);
            evidences.Add(new ParsedTestEvidence("SputumSmear", status, m.Value, m.Index, m.Length, TestEvidenceCategories.Bacteriology));
            Consume(m.Index, m.Length);
        }

        foreach (Match m in PlainCulturePolarityRegex().Matches(normalized))
        {
            if (!IsFree(m.Index, m.Length)) continue;
            var status = ParsePolarity(m.Groups["sign"].Value);
            evidences.Add(new ParsedTestEvidence("SputumCulture", status, m.Value, m.Index, m.Length, TestEvidenceCategories.Bacteriology));
            Consume(m.Index, m.Length);
        }

        // 4. 缩写组合：涂阴 / 涂阳 / 培阳 / 培阴
        ScanFixedToken(normalized, "涂阴", "SputumSmear", ClinicalAssertionStatus.PresentNegative, IsFree, Consume, evidences);
        ScanFixedToken(normalized, "涂阳", "SputumSmear", ClinicalAssertionStatus.PresentPositive, IsFree, Consume, evidences);
        ScanFixedToken(normalized, "培阳", "SputumCulture", ClinicalAssertionStatus.PresentPositive, IsFree, Consume, evidences);
        ScanFixedToken(normalized, "培阴", "SputumCulture", ClinicalAssertionStatus.PresentNegative, IsFree, Consume, evidences);

        // 5. 自然语言具体证实方法
        foreach (Match m in CultureOnlyConfirmRegex().Matches(normalized))
        {
            if (!IsFree(m.Index, m.Length)) continue;
            evidences.Add(new ParsedTestEvidence("SputumCulture", ClinicalAssertionStatus.PresentPositive, m.Value, m.Index, m.Length, TestEvidenceCategories.Bacteriology));
            evidences.Add(new ParsedTestEvidence("SputumSmear", ClinicalAssertionStatus.PresentNegative, m.Value, m.Index, m.Length, TestEvidenceCategories.Bacteriology));
            Consume(m.Index, m.Length);
        }

        foreach (Match m in SmearConfirmRegex().Matches(normalized))
        {
            if (!IsFree(m.Index, m.Length)) continue;
            evidences.Add(new ParsedTestEvidence("SputumSmear", ClinicalAssertionStatus.PresentPositive, m.Value, m.Index, m.Length, TestEvidenceCategories.Bacteriology));
            if (m.Value.Contains("培养", StringComparison.Ordinal) && !m.Value.Contains("或不伴有", StringComparison.Ordinal))
                evidences.Add(new ParsedTestEvidence("SputumCulture", ClinicalAssertionStatus.PresentPositive, m.Value, m.Index, m.Length, TestEvidenceCategories.Bacteriology));
            Consume(m.Index, m.Length);
        }

        foreach (Match m in CultureConfirmRegex().Matches(normalized))
        {
            if (!IsFree(m.Index, m.Length)) continue;
            evidences.Add(new ParsedTestEvidence("SputumCulture", ClinicalAssertionStatus.PresentPositive, m.Value, m.Index, m.Length, TestEvidenceCategories.Bacteriology));
            Consume(m.Index, m.Length);
        }

        foreach (Match m in BactAndHistoConfirmRegex().Matches(normalized))
        {
            if (!IsFree(m.Index, m.Length)) continue;
            evidences.Add(new ParsedTestEvidence("Bacteriology", ClinicalAssertionStatus.PresentPositive, m.Value, m.Index, m.Length, TestEvidenceCategories.Bacteriology));
            evidences.Add(new ParsedTestEvidence("Histology", ClinicalAssertionStatus.PresentPositive, m.Value, m.Index, m.Length, TestEvidenceCategories.HistologyCytology));
            Consume(m.Index, m.Length);
        }

        foreach (Match m in HistologyConfirmRegex().Matches(normalized))
        {
            if (!IsFree(m.Index, m.Length)) continue;
            evidences.Add(new ParsedTestEvidence("Histology", ClinicalAssertionStatus.PresentPositive, m.Value, m.Index, m.Length, TestEvidenceCategories.HistologyCytology));
            Consume(m.Index, m.Length);
        }

        foreach (Match m in CytologyConfirmRegex().Matches(normalized))
        {
            if (!IsFree(m.Index, m.Length)) continue;
            evidences.Add(new ParsedTestEvidence("Cytology", ClinicalAssertionStatus.PresentPositive, m.Value, m.Index, m.Length, TestEvidenceCategories.HistologyCytology));
            Consume(m.Index, m.Length);
        }

        foreach (Match m in BactConfirmRegex().Matches(normalized))
        {
            if (!IsFree(m.Index, m.Length)) continue;
            evidences.Add(new ParsedTestEvidence("Bacteriology", ClinicalAssertionStatus.PresentPositive, m.Value, m.Index, m.Length, TestEvidenceCategories.Bacteriology));
            Consume(m.Index, m.Length);
        }

        // 未特指显微镜检：严禁等同为痰镜检
        var microIdx = normalized.IndexOf("显微镜检证实", StringComparison.Ordinal);
        if (microIdx >= 0 && IsFree(microIdx, 6))
        {
            evidences.Add(new ParsedTestEvidence("MicroscopyUnspecified", ClinicalAssertionStatus.PresentPositive, "显微镜检证实", microIdx, 6, TestEvidenceCategories.MicroscopyAmbiguous));
            ambiguities.Add("“显微镜检证实”未明确标本来源（痰镜检 vs 组织学检查），保留并列候选。");
            Consume(microIdx, 6);
        }

        // 6. 自然语言方法未特指证实
        foreach (Match m in UnspecifiedConfirmRegex().Matches(normalized))
        {
            if (!IsFree(m.Index, m.Length)) continue;
            evidences.Add(new ParsedTestEvidence("ConfirmationUnspecified", ClinicalAssertionStatus.PresentPositive, m.Value, m.Index, m.Length, TestEvidenceCategories.UnspecifiedConfirmation));
            missingDims.TryAdd("ConfirmationMethod", ClinicalAssertionStatus.NotMentioned);
            Consume(m.Index, m.Length);
        }

        return new TestEvidenceExtractionResult(evidences, missingDims, ambiguities, ranges);
    }

    private static void ScanFixedToken(
        string text,
        string token,
        string testType,
        ClinicalAssertionStatus status,
        Func<int, int, bool> isFree,
        Action<int, int> consume,
        List<ParsedTestEvidence> list)
    {
        var idx = text.IndexOf(token, StringComparison.Ordinal);
        while (idx >= 0)
        {
            if (isFree(idx, token.Length))
            {
                list.Add(new ParsedTestEvidence(testType, status, token, idx, token.Length, TestEvidenceTaxonomy.GetCategory(testType)));
                consume(idx, token.Length);
            }
            idx = text.IndexOf(token, idx + token.Length, StringComparison.Ordinal);
        }
    }
}
