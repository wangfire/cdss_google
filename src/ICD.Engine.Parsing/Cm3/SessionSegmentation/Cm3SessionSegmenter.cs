using System.Text.RegularExpressions;
using ICD.Engine.Domain.Cm3.Models;

namespace ICD.Engine.Parsing.Cm3.SessionSegmentation;

/// <summary>
/// 手术记录场次切分器（V1.0 §4.1）：
/// - 保留完整原始字符串与左闭右开 UTF-16 偏移 [Start, Start + Length)；
/// - 结合重复文书标题、手术时间与栏目序列划分场次，不单凭空行或日期切分；
/// - 边界不清时标记 BoundaryUncertain=true，阻止跨场借用上下文。
/// </summary>
public static class Cm3SessionSegmenter
{
    private static readonly Regex DocumentHeaderRegex = new(
        @"(?m)^[ \t\u3000]*(?:第[一二三四五六七八九十\d]+[次场台][ \t\u3000]*)?(?:手术记录|手术经过记录|再次手术记录|急诊手术记录|手术操作记录)[ \t\u3000]*(?:[：:]|[（(].*?[）)])?[ \t\u3000]*$",
        RegexOptions.CultureInvariant);

    private static readonly Regex SessionTimeAnchorRegex = new(
        @"(?m)^[ \t\u3000]*(?:手术时间|手术日期|开台时间)[ \t\u3000]*[：:]\s*(?<dt>[^\r\n]+)",
        RegexOptions.CultureInvariant);

    private static readonly Regex OperationNameAnchorRegex = new(
        @"(?m)^[ \t\u3000]*(?:手术名称|拟行手术|已行手术|实施手术|手术方式)[ \t\u3000]*[：:]",
        RegexOptions.CultureInvariant);

    public static IReadOnlyList<Cm3SessionSegment> Segment(string recordText)
    {
        if (string.IsNullOrEmpty(recordText))
            return Array.Empty<Cm3SessionSegment>();

        var headerStarts = DocumentHeaderRegex.Matches(recordText)
            .Select(m => m.Index)
            .OrderBy(i => i)
            .ToList();

        // 1. 存在 >=2 个明确文书标题：按文书标题切分
        if (headerStarts.Count >= 2)
        {
            var starts = NormalizeBoundaries(headerStarts, recordText.Length);
            return BuildSegments(recordText, starts, boundaryUncertain: false, note: null);
        }

        // 2. 仅有 0/1 个文书标题时，检查是否出现多个间隔足够远的“手术时间”栏目（每台手术各有一组时间+术名+经过）
        var timeMatches = SessionTimeAnchorRegex.Matches(recordText);
        if (timeMatches.Count >= 2)
        {
            var nameMatches = OperationNameAnchorRegex.Matches(recordText);
            var starts = timeMatches.Select(m => m.Index).OrderBy(i => i).ToList();
            if (headerStarts.Count == 1 && headerStarts[0] < starts[0])
                starts[0] = headerStarts[0];

            // 若每个时间段之间都有独立的手术名称栏目，边界清晰；否则标记 BoundaryUncertain
            var clearBoundaries = nameMatches.Count >= timeMatches.Count;
            var normalizedStarts = NormalizeBoundaries(starts, recordText.Length);
            return BuildSegments(
                recordText,
                normalizedStarts,
                boundaryUncertain: !clearBoundaries,
                note: clearBoundaries ? null : "检测到多个手术时间但缺少对应完整文书标题或术名栏目，场次边界存疑，禁止跨场借用属性");
        }

        // 3. 仅有单场，但检查是否出现多个疑似未分开的“手术名称：”重复块
        var opNameMatches = OperationNameAnchorRegex.Matches(recordText);
        var multiNameWithoutBoundary = opNameMatches.Count >= 2 &&
                                       (opNameMatches[^1].Index - opNameMatches[0].Index) > 80;

        return
        [
            new Cm3SessionSegment(
                SessionId: "session-01",
                SessionIndex: 1,
                Start: 0,
                Length: recordText.Length,
                BoundaryUncertain: multiNameWithoutBoundary,
                SessionDateTime: ExtractFirstDateTime(recordText),
                BoundaryNote: multiNameWithoutBoundary ? "单段文本内相隔较远出现多处手术名称栏目且缺少分场标记，边界存疑" : null)
        ];
    }

    private static List<int> NormalizeBoundaries(List<int> rawStarts, int totalLength)
    {
        var starts = new List<int>();
        foreach (var pos in rawStarts)
        {
            if (pos < 0 || pos >= totalLength) continue;
            if (starts.Count == 0)
            {
                // 如果首个标题前仅有空白，归并从 0 开始；若有实质前导内容，则从 0 保留
                starts.Add(0);
                if (pos > 0 && !string.IsNullOrWhiteSpace(rawStarts[0] > 0 ? "x" : string.Empty))
                {
                    // 若标题不在开头，只有前面存在实际文本（>10 非空白字符）才另起一段
                }
            }
            else if (pos - starts[^1] >= 10)
            {
                starts.Add(pos);
            }
        }
        if (starts.Count == 0) starts.Add(0);
        return starts;
    }

    private static IReadOnlyList<Cm3SessionSegment> BuildSegments(
        string recordText,
        List<int> starts,
        bool boundaryUncertain,
        string? note)
    {
        var result = new List<Cm3SessionSegment>(starts.Count);
        for (var i = 0; i < starts.Count; i++)
        {
            var start = starts[i];
            var end = i + 1 < starts.Count ? starts[i + 1] : recordText.Length;
            var length = end - start;
            if (length <= 0) continue;

            var slice = recordText.Substring(start, length);
            result.Add(new Cm3SessionSegment(
                SessionId: $"session-{result.Count + 1:D2}",
                SessionIndex: result.Count + 1,
                Start: start,
                Length: length,
                BoundaryUncertain: boundaryUncertain,
                SessionDateTime: ExtractFirstDateTime(slice),
                BoundaryNote: note));
        }
        return result;
    }

    private static string? ExtractFirstDateTime(string text)
    {
        var m = SessionTimeAnchorRegex.Match(text);
        return m.Success ? m.Groups["dt"].Value.Trim() : null;
    }
}
