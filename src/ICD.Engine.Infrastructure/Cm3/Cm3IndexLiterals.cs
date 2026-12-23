using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Text.RegularExpressions;

namespace ICD.Engine.Infrastructure.Cm3;

internal static class Cm3IndexLiterals
{
    private const string Code = @"[0-9]{2}\.[0-9]{1,2}";
    private static readonly Regex Token = new(@"(?<![0-9.])[0-9]{2}\.[0-9]+(?![0-9.])", RegexOptions.CultureInvariant);
    private static readonly Regex Single = new($@"\A{Code}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Range = new($@"\A{Code}\s*[-‐–—―－~～至]\s*{Code}\z", RegexOptions.CultureInvariant);
    private static readonly Regex Combination = new(
        $@"\A{Code}(?:(?:\s*\[\s*{Code}\s*\])|(?:\s*[+＋]\s*{Code}))+\z", RegexOptions.CultureInvariant);
    private static readonly Regex SeeAlsoEn = new(@"(?<![A-Za-z])see\s*also", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SeeEn = new(@"(?<![A-Za-z])see(?=\W|(?-i:[A-Z])|\z)(?!\s*also)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SeeZh = new(@"(?:\A|[-‐–—―－(（:：;,，；\s])见", RegexOptions.CultureInvariant);
    private static readonly Regex OmitEn = new(@"\bomit\s+(?:the\s+)?cod(?:e|ing)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex CodeAlsoEn = new(@"\b(?:code\s+also|also\s+code)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    private static readonly Regex SubcategoryEn = new(@"\b(?:subcategor(?:y|ies)|subclassification)\b",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static readonly FrozenSet<string> ModifierOnly = new[]
    {
        "左", "右", "双", "单", "左侧", "右侧", "双侧", "两侧", "单侧", "患侧", "对侧", "同侧",
        "内侧", "外侧", "前", "后", "上", "下", "内", "外", "近端", "远端", "经", "经由", "通过",
        "原位", "其他", "其它", "特指", "未特指", "未指明", "不详", "另有", "伴", "不伴",
        "部分", "全部", "完整", "单个", "多处", "多个", "单一", "多发", "术中", "手术入路",
        "开放", "腹腔镜", "内镜", "内窥镜", "显微镜", "经皮", "机器人", "镜下", "开放性",
        "laparoscopic", "open", "left", "right", "bilateral", "unspecified", "partial", "total"
    }.ToFrozenSet(StringComparer.OrdinalIgnoreCase);

    internal static Cm3CodeEvidence AnalyzeCode(string column, string chinese, string english) =>
        new(ParseLiteral(column, isColumn: true), ParseLiteral(chinese), ParseLiteral(english));

    private static Cm3CodeLiteral ParseLiteral(string text, bool isColumn = false)
    {
        var matches = Token.Matches(text);
        if (matches.Count == 0)
            return isColumn && !string.IsNullOrWhiteSpace(text)
                ? new(Cm3CodeForm.Other, text, [])
                : new(Cm3CodeForm.Empty, string.Empty, []);

        var first = matches[0];
        var last = matches[^1];
        var end = last.Index + last.Length;
        for (var i = end; i < text.Length && (char.IsWhiteSpace(text[i]) || text[i] == ']'); i++)
            if (text[i] == ']') end = i + 1;
        var expression = isColumn ? text : text[first.Index..end];
        var shape = expression.Trim();
        var form = Single.IsMatch(shape) ? Cm3CodeForm.Single :
            Range.IsMatch(shape) ? Cm3CodeForm.Range :
            Combination.IsMatch(shape) ? Cm3CodeForm.Combination : Cm3CodeForm.Other;
        return new(form, expression, matches.Select(match => match.Value).ToImmutableArray());
    }

    internal static ImmutableArray<Cm3IndexDirective> FindDirectives(string chinese, string english, string indexName)
    {
        var entries = ImmutableArray.CreateBuilder<Cm3IndexDirective>();
        var seeAlsoEn = SeeAlsoEn.IsMatch(english);
        var seeEn = SeeEn.IsMatch(english);
        RecordZh("B", chinese);
        RecordZh("D", indexName);
        if (seeAlsoEn) entries.Add(new(Cm3DirectiveKind.SeeAlso, "C", english));
        if (seeEn) entries.Add(new(Cm3DirectiveKind.See, "C", english));
        if (OmitEn.IsMatch(english)) entries.Add(new(Cm3DirectiveKind.OmitCode, "C", english));
        if (CodeAlsoEn.IsMatch(english)) entries.Add(new(Cm3DirectiveKind.CodeAlso, "C", english));
        if (SubcategoryEn.IsMatch(english)) entries.Add(new(Cm3DirectiveKind.Subcategory, "C", english));
        return entries.ToImmutable();

        void RecordZh(string column, string raw)
        {
            var hasSeeAlso = raw.Contains("另见", StringComparison.Ordinal);
            if (hasSeeAlso || (seeAlsoEn && raw.Contains('见') && !SeeZh.IsMatch(raw)))
                entries.Add(new(Cm3DirectiveKind.SeeAlso, column, raw));
            if (SeeZh.IsMatch(raw) || raw.Contains("参见", StringComparison.Ordinal) ||
                (seeEn && raw.Contains('见') && !hasSeeAlso))
                entries.Add(new(Cm3DirectiveKind.See, column, raw));
            if (raw.Contains("省略编码", StringComparison.Ordinal) || raw.Contains("不予编码", StringComparison.Ordinal))
                entries.Add(new(Cm3DirectiveKind.OmitCode, column, raw));
            if (raw.Contains("另编码", StringComparison.Ordinal) || raw.Contains("另加编码", StringComparison.Ordinal))
                entries.Add(new(Cm3DirectiveKind.CodeAlso, column, raw));
            if (raw.Contains("亚目", StringComparison.Ordinal))
                entries.Add(new(Cm3DirectiveKind.Subcategory, column, raw));
        }
    }

    internal static bool CanIndexTerm(Cm3IndexNode node)
    {
        var name = node.PathSegment.Trim();
        return name.Length >= 2 && node.Directives.IsEmpty && !Token.IsMatch(name) &&
            !ModifierOnly.Contains(name) &&
            !(name.EndsWith('的') && ModifierOnly.Contains(name[..^1]));
    }

    internal static void AddQualityFindings(Cm3IndexNode node, bool codeIsText, List<Cm3IndexIssue> issues)
    {
        var code = node.Code;
        var evidence = new[] { code.Column, code.Chinese, code.English };
        if (!codeIsText)
            Add(Cm3IssueKind.NumericCodeCell, "E", "编码格不是文本；保留读取值，不能据此补前导零或小数位。");
        if (evidence.Any(item => item.Form == Cm3CodeForm.Range))
            Add(Cm3IssueKind.CodeRange, "B/C/E", "存在范围表达式，不取任一端作为确定编码。");
        if (evidence.Any(item => item.Form == Cm3CodeForm.Combination))
            Add(Cm3IssueKind.CodeCombination, "B/C/E", "保留组合表达式和顺序，不拆为独立或互斥候选。");
        if (evidence.Any(item => item.Form == Cm3CodeForm.Other))
            Add(Cm3IssueKind.InvalidCodeSyntax, "B/C/E", "非完整单码或尚未核准的表述；保留各列原文。");

        var originals = new[] { code.Chinese, code.English };
        if (originals.All(item => item.Form == Cm3CodeForm.Single) &&
            !code.Chinese.Tokens.SequenceEqual(code.English.Tokens, StringComparer.Ordinal) ||
            code.Column.Form == Cm3CodeForm.Single && originals.Any(item => item.Form == Cm3CodeForm.Single &&
                !item.Tokens.SequenceEqual(code.Column.Tokens, StringComparer.Ordinal)))
            Add(Cm3IssueKind.CodeConflict, "B/C/E", "单码原文或编码列不一致，不能静默选择某一列。");

        if (code.Column.Form == Cm3CodeForm.Empty && originals.Any(item => item.Form != Cm3CodeForm.Empty))
            Add(Cm3IssueKind.CodeMissingFromColumn, "E", "E 列为空但原文含数字表达；可能是组合、范围或指引目标，不补码。");
        if (code.Column.Form != Cm3CodeForm.Empty && originals.Any(item => item.Form == Cm3CodeForm.Empty))
            Add(Cm3IssueKind.CodeSourceUnconfirmed, "B/C", "编码列非空，但中英文未同时提供可核验原码。");
        if (code.Column.Form == Cm3CodeForm.Single &&
            originals.Any(item => item.Form is Cm3CodeForm.Range or Cm3CodeForm.Combination))
            Add(Cm3IssueKind.CodeColumnIncomplete, "E", "E 为单码但原文有范围或组合；不裁掉其余组成。");
        foreach (var directive in node.Directives.GroupBy(item => item.Kind).Select(group => group.First()))
            Add(Cm3IssueKind.IndexDirective, directive.Column, $"未解析指引 {directive.Kind}：{directive.RawText}");

        void Add(Cm3IssueKind kind, string column, string detail) =>
            issues.Add(new(kind, Cm3IssueSeverity.Review, node.ExcelRow, node.NodeId,
                column, detail, node.CodeText, code.Chinese.Expression, code.English.Expression));
    }
}
