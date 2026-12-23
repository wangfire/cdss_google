using System.Text;
using System.Text.RegularExpressions;
using ICD.Engine.Domain.Cm3.Models;

namespace ICD.Engine.Parsing.Cm3.SectionRecognition;

/// <summary>手术记录栏目类型（V1.0 §4.2）。</summary>
public enum Cm3SectionKind
{
    Unknown,
    OperationTitle,
    PlannedOperation,
    OperationProcedure,
    IntraoperativeFindings,
    PreopDiagnosis,
    PostopDiagnosis,
    AnesthesiaOrAuxiliary
}

/// <summary>单场记录内的一个已识别栏目区间（全局 UTF-16 坐标）。</summary>
public sealed record Cm3DocumentSection(
    Cm3SectionKind Kind,
    string SectionName,
    int Start,
    int Length,
    int ContentStart,
    int ContentLength);

/// <summary>
/// 不可变原文视图与空白归一化坐标映射表（V1.0 §4.1）：
/// 严禁在覆盖原始文本后计算坐标；所有归一化匹配位置均映射回原始 UTF-16 [Start, Start+Length)。
/// </summary>
public sealed class Cm3TextCoordinateMap
{
    public string OriginalText { get; }
    public int BaseOffset { get; }
    public string CompactText { get; }
    private readonly int[] _compactToOriginal;

    public Cm3TextCoordinateMap(string originalSlice, int baseOffset = 0)
    {
        OriginalText = originalSlice ?? string.Empty;
        BaseOffset = baseOffset;

        var sb = new StringBuilder(OriginalText.Length);
        var map = new List<int>(OriginalText.Length);
        for (var i = 0; i < OriginalText.Length; i++)
        {
            var ch = OriginalText[i];
            if (char.IsWhiteSpace(ch) || ch == '\u3000') continue;
            sb.Append(NormalizeChar(ch));
            map.Add(i);
        }

        CompactText = sb.ToString();
        _compactToOriginal = map.ToArray();
    }

    /// <summary>在当前场次原文中定位所有匹配区间（返回相对于整份文书的全局 UTF-16 区间）。</summary>
    public IReadOnlyList<Cm3TextSpan> FindAllSpans(string quote)
    {
        if (string.IsNullOrWhiteSpace(quote) || OriginalText.Length == 0)
            return Array.Empty<Cm3TextSpan>();

        // 1. 优先精确字面匹配原始切片（保留换行与原始空白）
        var exact = new List<Cm3TextSpan>();
        var idx = 0;
        while ((idx = OriginalText.IndexOf(quote, idx, StringComparison.Ordinal)) >= 0)
        {
            exact.Add(new Cm3TextSpan(BaseOffset + idx, quote.Length));
            idx += Math.Max(1, quote.Length);
        }
        if (exact.Count > 0) return exact;

        // 2. 若仅存在空白/换行/全角标点微差，通过无空白紧凑视图定位并严格映射回原始 UTF-16 坐标
        var compactQuote = BuildCompact(quote);
        if (compactQuote.Length == 0 || CompactText.Length == 0)
            return Array.Empty<Cm3TextSpan>();

        var mapped = new List<Cm3TextSpan>();
        var cIdx = 0;
        while ((cIdx = CompactText.IndexOf(compactQuote, cIdx, StringComparison.Ordinal)) >= 0)
        {
            var origStart = _compactToOriginal[cIdx];
            var origLast = _compactToOriginal[cIdx + compactQuote.Length - 1];
            mapped.Add(new Cm3TextSpan(BaseOffset + origStart, origLast - origStart + 1));
            cIdx += Math.Max(1, compactQuote.Length);
        }
        return mapped;
    }

    private static string BuildCompact(string text)
    {
        var sb = new StringBuilder(text.Length);
        foreach (var ch in text)
        {
            if (char.IsWhiteSpace(ch) || ch == '\u3000') continue;
            sb.Append(NormalizeChar(ch));
        }
        return sb.ToString();
    }

    private static char NormalizeChar(char ch) => ch switch
    {
        '（' => '(',
        '）' => ')',
        '，' => ',',
        '：' => ':',
        '；' => ';',
        '－' or '—' or '―' or '–' => '-',
        _ => ch
    };
}

/// <summary>单场手术记录栏目识别器。</summary>
public static class Cm3SectionRecognizer
{
    private static readonly Regex HeadingRegex = new(
        @"(?m)^[ \t\u3000]*(?<label>拟行手术(?:名称)?|计划手术|手术名称|已行手术|实施手术|手术方式|手术经过|手术过程|手术步骤|操作经过|手术详细经过|术中所见|术中探查所见|术前诊断|术后诊断|麻醉方式|麻醉方法|切口愈合等级|术中出血|耗材记录)[ \t\u3000]*[：:]",
        RegexOptions.CultureInvariant);

    public static IReadOnlyList<Cm3DocumentSection> Recognize(string fullRecordText, Cm3SessionSegment session)
    {
        ArgumentNullException.ThrowIfNull(fullRecordText);
        ArgumentNullException.ThrowIfNull(session);

        var slice = fullRecordText.Substring(session.Start, session.Length);
        var matches = HeadingRegex.Matches(slice);
        if (matches.Count == 0)
        {
            return
            [
                new Cm3DocumentSection(
                    Cm3SectionKind.OperationProcedure, "手术经过",
                    session.Start, session.Length, session.Start, session.Length)
            ];
        }

        var sections = new List<Cm3DocumentSection>(matches.Count);
        for (var i = 0; i < matches.Count; i++)
        {
            var m = matches[i];
            var start = session.Start + m.Index;
            var end = i + 1 < matches.Count ? session.Start + matches[i + 1].Index : session.Start + session.Length;
            var contentStart = session.Start + m.Index + m.Length;
            var label = m.Groups["label"].Value.Trim();
            var kind = ClassifyLabel(label);
            sections.Add(new Cm3DocumentSection(
                Kind: kind,
                SectionName: label,
                Start: start,
                Length: Math.Max(0, end - start),
                ContentStart: contentStart,
                ContentLength: Math.Max(0, end - contentStart)));
        }
        return sections;
    }

    public static string ResolveSectionName(IReadOnlyList<Cm3DocumentSection> sections, int globalOffset, string fallback)
    {
        foreach (var sec in sections)
        {
            if (globalOffset >= sec.Start && globalOffset < sec.Start + sec.Length)
                return sec.SectionName;
        }
        return string.IsNullOrWhiteSpace(fallback) ? "手术经过" : fallback;
    }

    private static Cm3SectionKind ClassifyLabel(string label) => label switch
    {
        "拟行手术" or "拟行手术名称" or "计划手术" => Cm3SectionKind.PlannedOperation,
        "手术名称" or "已行手术" or "实施手术" or "手术方式" => Cm3SectionKind.OperationTitle,
        "手术经过" or "手术过程" or "手术步骤" or "操作经过" or "手术详细经过" => Cm3SectionKind.OperationProcedure,
        "术中所见" or "术中探查所见" => Cm3SectionKind.IntraoperativeFindings,
        "术前诊断" => Cm3SectionKind.PreopDiagnosis,
        "术后诊断" => Cm3SectionKind.PostopDiagnosis,
        _ => Cm3SectionKind.AnesthesiaOrAuxiliary
    };
}
