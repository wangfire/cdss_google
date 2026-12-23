using System.Text;
using System.Text.RegularExpressions;

namespace ICD.Engine.Parsing.Cm3;

public sealed record Cm3TitleSpan(int Start, int Length);
public sealed record Cm3TitleItem(string Text, int Start, int Length, string Status, Cm3TitleSpan[] Occurrences);
public sealed record Cm3TitleExtraction(Cm3TitleItem[] Items, string Status, int FieldCount);

/// <summary>
/// Finds title evidence in a single document, preserving original UTF-16 offsets.
/// Title evidence is not a finding that any procedure was independently performed or coded.
/// </summary>
public static class Cm3TitleEvidenceExtractor
{
    private const string EvidenceOnly = "TitleEvidenceOnly";
    private const string NoTitle = "NoTitle";
    private const string Conflicting = "ConflictingTitles";
    private const string Review = "NeedsReview";
    private const string Indent = @"[ \t\u3000]*(?:[（(]?[0-9一二三四五六七八九十]+[）)]?[、.．][ \t\u3000]*)?";
    private const string TitleLabels = "手术及操作名称|实际手术名称|实施手术名称|手术名称|手术方式|手术名|术名|术式";
    private const string BodyLabels = "手术经过|手术步骤|手术过程|术中经过|术中所见|操作经过|操作步骤|操作过程|既往手术记录|既往手术史|手术史";
    private static readonly Regex TitleHeader = new(
        $@"\A{Indent}(?:【[ \t\u3000]*(?<label>{TitleLabels})[ \t\u3000]*】[ \t\u3000]*[:：]?|(?<label>{TitleLabels})[ \t\u3000]*[:：])",
        RegexOptions.CultureInvariant);
    private static readonly Regex BodyHeader = new(
        $@"\A{Indent}(?:【(?:{BodyLabels})】|(?:{BodyLabels})[ \t\u3000]*(?:[:：]|\z))",
        RegexOptions.CultureInvariant);
    private static readonly Regex DocumentBoundary = new(
        $@"\A{Indent}(?:【?[ \t\u3000]*(?:(?:第[0-9一二三四五六七八九十]+[次场]|再次)[ \t\u3000]*)?手术记录[ \t\u3000]*】?(?:[（(][0-9一二三四五六七八九十]+[）)])?[ \t\u3000]*(?:[:：]|\z)|第[0-9一二三四五六七八九十]+[次场]手术[ \t\u3000]*(?:[:：]|\z))",
        RegexOptions.CultureInvariant);
    private static readonly Regex SessionLabel = new(
        $@"\A{Indent}(?:【(?<label>手术日期|手术时间|手术场次)】[ \t\u3000]*[:：]?|(?<label>手术日期|手术时间|手术场次)[ \t\u3000]*[:：])",
        RegexOptions.CultureInvariant);
    // A title does not supply enough context to tell where a plan, negation or conversion stops.
    private static readonly Regex Uncertain = new(
        @"拟行|拟做|拟施|计划|尚未|未行|未做|未予|未实施|未施行|未完成|未能|取消|终止|中止|拒绝|暂缓|放弃|中转|改行|改为|改做|待行|待定|待核|待查|待补|建议|疑似|不详|不明|考虑|既往|手术史|否认|不涉及|或|[?？]|(?:\A|[（(\[［【\s])拟(?:[）)\]］】\s]|\z)",
        RegexOptions.CultureInvariant);
    // Action words identify title structure only. They do not map a term to any code.
    private const string ActionWords =
        "活组织检查|切除|切开|切断|切取|探查|活检|检查|清创|清除|清扫|修补|修复|整复|缝合|重建|成形|成型|吻合|造口|置换|置入|插入|植入|移植|去除|取出|拔除|摘除|取石|松解|分离|剥脱|剥离|减压|引流|穿刺|引出|灌注|转流|分流|扩张|固定|复位|复通|结扎|栓塞|闭塞|消融|电凝";
    private static readonly Regex Action = new(ActionWords, RegexOptions.CultureInvariant);
    // Denying a procedure ("不做肝切除") is distinct from a named modifier
    // ("无张力修补", "不完全切除"). The short prefixes require an adjacent action.
    private static readonly Regex ExplicitDenial = new(
        $@"(?:不予|不做|不再行|不实施|不施行|不进行|未进行|未曾行|未执行|(?:无法|不能|不可)(?:行|实施|施行|进行|完成))|(?:未(?:曾|能)?|不(?:再)?|无法|不能|不可)[ \t\u3000]*(?:{ActionWords})",
        RegexOptions.CultureInvariant);
    private sealed record Field(Cm3TitleSpan Span, bool Method, int Document, bool AfterBody);
    private sealed record ParsedField(Cm3TitleSpan[] Items, bool Partial, bool Blocked);
    private readonly record struct Fragment(Cm3TitleSpan Span, char Separator);

    public static Cm3TitleExtraction Extract(string text)
    {
        if (string.IsNullOrEmpty(text)) return new([], NoTitle, 0);
        var fields = new List<Field>();
        var sessionLabels = new HashSet<string>(StringComparer.Ordinal);
        var multipleSessions = false;
        var document = 0;
        var afterBody = false;
        for (var start = 0; start < text.Length;)
        {
            var count = text.AsSpan(start).IndexOfAny('\r', '\n');
            var end = count < 0 ? text.Length : start + count;
            var line = text[start..end];
            if (DocumentBoundary.IsMatch(line)) document++;
            var session = SessionLabel.Match(line);
            if (session.Success && !sessionLabels.Add(session.Groups["label"].Value)) multipleSessions = true;
            if (BodyHeader.IsMatch(line)) afterBody = true;
            var title = TitleHeader.Match(line);
            if (title.Success)
                fields.Add(new(Trim(text, start + title.Length, end),
                    title.Groups["label"].Value is "手术方式" or "术式", document, afterBody));

            start = end + 1;
            if (end < text.Length && text[end] == '\r' && start < text.Length && text[start] == '\n') start++;
        }

        if (fields.Count == 0) return new([], NoTitle, 0);
        if (document > 1 || multipleSessions || fields.Any(f => f.AfterBody || f.Document != fields[0].Document) ||
            fields.GroupBy(f => f.Method).Any(group => group.Count() > 1))
            return new([], Review, fields.Count);

        var parsed = fields.Select(f => ReadField(text, f.Span)).ToArray();
        if (parsed.Any(p => p.Blocked || p.Items.Length == 0))
            return new([], Review, fields.Count);

        // Partial fields must agree in full, not merely agree after silently dropping different fragments.
        var partial = parsed.Any(p => p.Partial);
        if (partial && fields.Count > 1 && !SameText(text, fields[0].Span, fields[1].Span))
            return new([], Conflicting, fields.Count);

        var first = parsed[0].Items;
        if (parsed.Skip(1).Any(p => p.Items.Length != first.Length ||
            first.Where((span, i) => !SameText(text, span, p.Items[i])).Any()))
            return new([], Conflicting, fields.Count);

        var items = first.Select((span, i) => new Cm3TitleItem(
            text.Substring(span.Start, span.Length), span.Start, span.Length, EvidenceOnly,
            parsed.Select(p => p.Items[i]).ToArray())).ToArray();
        return new(items, partial ? Review : EvidenceOnly, fields.Count);
    }

    private static ParsedField ReadField(string text, Cm3TitleSpan span)
    {
        var fieldText = text.Substring(span.Start, span.Length);
        if (fieldText.Length == 0 || Uncertain.IsMatch(fieldText) || ExplicitDenial.IsMatch(fieldText))
            return new([], false, true);

        var fragments = new List<Fragment>();
        var closing = new Stack<char>();
        var from = span.Start;
        var end = span.Start + span.Length;
        for (var i = from; i < end; i++)
        {
            var ch = text[i];
            var close = ClosingFor(ch);
            if (close != '\0')
            {
                closing.Push(close);
                continue;
            }
            if (IsClosing(ch))
            {
                if (closing.Count == 0 || closing.Pop() != ch)
                    return new([], false, true);
                continue;
            }
            if (closing.Count != 0) continue;
            if (ch is ':' or '：' or '。' or '！' or '!' or '/' or '／')
                return new([], false, true);
            if (!IsHard(ch) && ch is not ('、' or ',' or '，')) continue;
            var fragment = Trim(text, from, i);
            if (fragment.Length == 0) return new([], false, true);
            fragments.Add(new(fragment, ch));
            from = i + 1;
        }
        var last = Trim(text, from, end);
        if (closing.Count != 0 || last.Length == 0)
            return new([], false, true);
        fragments.Add(new(last, '\0'));

        var group = new List<Fragment>();
        var items = new List<Cm3TitleSpan>();
        var partial = false;
        foreach (var fragment in fragments)
        {
            group.Add(fragment);
            if (!IsHard(fragment.Separator) && fragment.Separator != '\0') continue;
            if (!TryResolveGroup(text, group, items, out var needsObject) || needsObject) partial = true;
            group.Clear();
        }
        return new(items.ToArray(), partial, false);
    }

    private static bool TryResolveGroup(string text, List<Fragment> group, List<Cm3TitleSpan> accepted,
        out bool needsObject)
    {
        needsObject = false;
        var surfaces = group.Select(fragment => OutsideBrackets(text, fragment.Span)).ToArray();
        var generic = surfaces.Select(IsGenericTitle).ToArray();
        var complete = surfaces.Select((s, i) => generic[i] || HasAction(s)).ToArray();
        var directVerb = surfaces.Select((s, i) => !generic[i] &&
            Action.Match(s) is { Success: true, Index: 0 }).ToArray();
        var resolved = new List<Cm3TitleSpan>();
        var first = 0;
        for (var i = 0; i < group.Count; i++)
        {
            if (!complete[i]) continue;
            // Only a true enumeration may share a predicate. A free comma before
            // a noun fragment may instead be punctuation in incomplete prose.
            if (i > first && (generic[i] || directVerb[i] ||
                group.GetRange(first, i - first).Any(f => f.Separator != '、')))
                return false;

            var last = i;
            if (directVerb[i])
            {
                while (last + 1 < group.Count && !complete[last + 1] && group[last].Separator == '、') last++;
                if (last > i && last + 1 < group.Count && !directVerb[last + 1] && group[last].Separator == '、')
                    return false; // The intervening objects could belong to either predicate.
            }

            var from = group[first].Span.Start;
            var through = group[last].Span.Start + group[last].Span.Length;
            resolved.Add(new(from, through - from));
            first = last + 1;
            i = last;
        }
        if (first != group.Count || resolved.Count == 0) return false;
        accepted.AddRange(resolved);
        needsObject = generic.Contains(true);
        return true;
    }

    private static bool IsGenericTitle(string surface)
    {
        // A named procedure without an object is still a title, not a bare verb.
        // Do not infer an object from an adjacent fragment or downstream section.
        if (!surface.EndsWith('术')) return false;
        var action = Action.Match(surface);
        return action.Success && action.Index == 0 && action.Length == surface.Length - 1;
    }

    private static bool HasAction(string surface)
    {
        if (surface.Length < 3) return false;
        if (Action.IsMatch(surface))
            return Action.Replace(surface, string.Empty).Any(ch =>
                char.IsLetterOrDigit(ch) && ch is not ('术' or '法' or '的' or '行' or '下' or '经'));

        // A named operation can have a non-lexical name, but a bare 手术/技术 is not one.
        return surface.EndsWith('术') &&
            !surface.EndsWith("手术", StringComparison.Ordinal) && !surface.EndsWith("技术", StringComparison.Ordinal) &&
            surface.Count(char.IsLetter) >= 3;
    }

    private static string OutsideBrackets(string text, Cm3TitleSpan span)
    {
        var output = new StringBuilder(span.Length);
        var depth = 0;
        foreach (var ch in text.AsSpan(span.Start, span.Length))
        {
            if (ClosingFor(ch) != '\0') depth++;
            else if (IsClosing(ch)) depth--;
            else if (depth == 0) output.Append(ch);
        }
        return output.ToString().Trim();
    }

    private static char ClosingFor(char c) => c switch
    {
        '(' => ')', '（' => '）', '[' => ']', '［' => '］', '【' => '】', '〔' => '〕', '{' => '}', _ => '\0'
    };

    private static bool IsClosing(char c) => c is ')' or '）' or ']' or '］' or '】' or '〕' or '}';
    private static bool IsHard(char c) => c is '+' or '＋' or ';' or '；';
    private static bool SameText(string text, Cm3TitleSpan a, Cm3TitleSpan b) =>
        text.AsSpan(a.Start, a.Length).SequenceEqual(text.AsSpan(b.Start, b.Length));

    private static Cm3TitleSpan Trim(string text, int start, int end)
    {
        while (start < end && char.IsWhiteSpace(text[start])) start++;
        while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
        return new(start, end - start);
    }
}
