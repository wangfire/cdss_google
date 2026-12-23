using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using ExcelDataReader;

namespace ICD.Engine.ImportCli.Cm3;

/// <summary>仅术名对照。只认可唯一的直接根词，不走子树、转引，也不读手术经过。</summary>
public sealed class Cm3TitleBaseline
{
    private static readonly string[] Headers =
        ["序号", "索引原始名称", "索引原始英文名称", "索引名称", "索引编码", "索引级别", "父节点", "完整索引名称", "主导词状态"];

    private const string Field = "(?:手术名称|手术名|术名|术式|手术方式|手术及操作名称|实际手术名称|实施手术名称)";
    private static readonly Regex Title = new(
        $@"(?:\A|(?<=[\r\n]))[ \t　]*(?:【{Field}】[ \t　]*[:：]?|{Field}[ \t　]*[:：])(?<names>[^\r\n]*)");
    private static readonly Regex UncertainTitle = new(
        "拟|计划|建议|待行|未行|未做|未予|未施行|未实施|未完成|未能|取消|暂缓|拒绝|放弃|中止|终止|中断|中转|改行|改为|既往|手术史|[:：]");

    private readonly record struct Entry(int Row, string? Code);
    private readonly Dictionary<string, List<Entry>> _entries = new(StringComparer.Ordinal);
    public int NodeCount { get; }

    public static Cm3TitleBaseline Load(string path)
    {
        // ExcelDataReader 创建默认配置时仍需 1252 代码页，即使输入是 XLSX。
        Encoding.RegisterProvider(CodePagesEncodingProvider.Instance);
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        using var reader = ExcelReaderFactory.CreateOpenXmlReader(stream);
        while (reader.Name != "索引中英对照")
            if (!reader.NextResult()) throw new InvalidDataException("CM3 手术索引表缺少“索引中英对照”工作表。");
        return new Cm3TitleBaseline(reader);
    }

    private Cm3TitleBaseline(IExcelDataReader reader)
    {
        string Cell(int index) => Convert.ToString(reader.GetValue(index), CultureInfo.InvariantCulture)?.Trim() ?? "";
        if (!reader.Read() || reader.FieldCount != Headers.Length ||
            !Headers.SequenceEqual(Enumerable.Range(0, Headers.Length).Select(Cell)))
            throw new InvalidDataException("CM3 手术索引表的九列表头或顺序不符。");

        var row = 1;
        while (reader.Read())
        {
            row++;
            var name = Cell(3).TrimStart('―', '–').TrimStart();
            // D 缺失时将该行计入节点总数，不能从 B 反拆术名再强行出码。
            if (name.Length == 0) continue;

            // 子项和无法出码的行也占用同名位置，不能先过滤掉再判定术名唯一。
            if (!_entries.TryGetValue(name, out var entries))
                _entries[name] = entries = [];
            var root = Cell(5) == "0" && Cell(6) == "0" && Cell(7) == name && Cell(8) == "0";
            var code = Cell(4);
            entries.Add(new Entry(row, root && IsDirect(name, Cell(1), Cell(2), code) ? code : null));
        }
        NodeCount = row - 1;
        if (NodeCount == 0) throw new InvalidDataException("CM3 手术索引表没有数据行。");
    }

    private static bool IsDirect(string name, string chinese, string english, string code)
    {
        // E 列可能只剩区间末码。原中英文必须各有一个完整尾码且与 E 逐字符一致。
        if (!Regex.IsMatch(code, @"\A[0-9]{2}\.[0-9]{1,2}\z") ||
            Regex.IsMatch(chinese, "见|省略编码|另编码|亚目") ||
            Regex.IsMatch(english, @"\b(see|omit code|subcategory|code also)\b", RegexOptions.IgnoreCase))
            return false;

        return SingleCode(chinese) && SingleCode(english) && chinese[..^code.Length].TrimEnd() == name;

        bool SingleCode(string raw) => raw.EndsWith(code, StringComparison.Ordinal) &&
            Regex.Matches(raw, @"[0-9]+\.[0-9]+") is [var found] && found.Value == code;
    }

    public Cm3Prediction Predict(Cm3Record record)
    {
        var title = Title.Match(record.Text);
        if (!title.Success) return new(record.RecordId, [], "未找到明确术名字段");
        if (title.NextMatch().Success) return new(record.RecordId, [], "有多个术名字段，需先区分手术场次");

        var names = title.Groups["names"];
        if (UncertainTitle.IsMatch(names.Value)) return new(record.RecordId, [], "术名字段包含其他字段或实施状态不明确");

        // 只拆顶层并列术名。下标直接沿用原文 UTF-16 位置，不在清洗后的文本里回查。
        var operations = new List<Cm3Operation>();
        int start = names.Index, end = start + names.Length, depth = 0;
        for (var i = start; i <= end; i++)
        {
            var c = i == end ? ';' : record.Text[i];
            if (c is '(' or '（' or '[' or '【') depth++;
            if (c is ')' or '）' or ']' or '】') depth--;
            if (depth < 0) break;
            if (depth != 0 || c is not ('+' or '＋' or '、' or ';' or '；')) continue;

            while (start < i && char.IsWhiteSpace(record.Text[start])) start++;
            var name = record.Text[start..i].TrimEnd();
            if (name.Length > 0) operations.Add(Lookup(name, start));
            start = i + 1;
        }
        return depth != 0 || operations.Count == 0
            ? new(record.RecordId, [], "术名为空或括号不完整")
            : new(record.RecordId, operations.ToArray());
    }

    private Cm3Operation Lookup(string name, int start)
    {
        if (!_entries.TryGetValue(name, out var entries))
            return new(name, [], start, name.Length, "术名未精确命中索引");
        if (entries.Count != 1)
            return new(name, [], start, name.Length, "同名索引有多条，需核对路径");
        var entry = entries[0];
        return entry.Code is null
            ? new(name, [], start, name.Length, "非直接根词或编码需复核")
            : new(name, [new Cm3Candidate(entry.Code, SourceRow: entry.Row)], start, name.Length);
    }
}
