using System.Globalization;

namespace ICD.Engine.ImportCli.Cm3;

/// <summary>只按记录编号连接三份输入。报错仅给出序号和字段，避免将原文或患者标识写到日志。</summary>
public static class Cm3Dataset
{
    public static void Validate(Cm3Record[] records, Cm3Label[] labels, Cm3Prediction[] predictions)
    {
        ArgumentNullException.ThrowIfNull(predictions);
        ValidateInputs(records, labels, predictions);
    }

    // 先校验完整的输入和分组，再对选中的子集独立校验预测。不要求为保留集产生预测。
    internal static void ValidateInputs(Cm3Record[] records, Cm3Label[] labels, Cm3Prediction[]? predictions = null)
    {
        CheckRecords(records);
        var expected = Index(labels, l => l.RecordId, records.Length, "标注");
        var actual = predictions == null ? null : Index(predictions, p => p.RecordId, records.Length, "预测");
        var patients = new Dictionary<string, string>(StringComparer.Ordinal);
        var admissions = new Dictionary<string, string>(StringComparer.Ordinal);
        var texts = new Dictionary<string, string>(StringComparer.Ordinal);

        for (var i = 0; i < records.Length; i++)
        {
            var record = records[i];
            var row = i + 1;
            if (!expected.TryGetValue(record.RecordId, out var label) ||
                (actual != null && !actual.ContainsKey(record.RecordId)))
                throw new InvalidDataException($"第 {row} 份记录未按 RecordId 找到对应标注或预测。");
            if (label.Split is not ("dev" or "test") || label.Scope is not ("operations" or "codes"))
                throw new InvalidDataException($"第 {row} 份记录的标注 Split 或 Scope 无效。");

            // 同组内允许同次住院的多份记录、重复文书和相同术式，不依据术名或编码合并。
            if (!string.IsNullOrWhiteSpace(record.PatientId))
                CheckSplit(patients, record.PatientId.Trim(), label.Split, row, "患者");
            CheckSplit(admissions, record.AdmissionId.Trim(), label.Split, row, "住院");
            CheckSplit(texts, record.Text, label.Split, row, "完全重复文书");
            CheckLabel(label, record.Text.Length, row);
            if (actual != null) CheckPrediction(actual[record.RecordId], record.Text.Length, row);
        }
    }

    public static IReadOnlyDictionary<string, string> Profile(Cm3Record[] records)
    {
        CheckRecords(records);
        var counts = records.GroupBy(r => r.AdmissionId.Trim(), StringComparer.Ordinal)
            .Select(g => g.Count()).ToArray();
        var lengths = records.Select(r => r.Text.Length).Order().ToArray();
        var n = lengths.Length;
        // 位置和长度均使用原文 UTF-16 单元。中位数取中间两项均值，P95 按向上取整的位次取值。
        var median = ((long)lengths[(n - 1) / 2] + lengths[n / 2]) / 2d;
        static string Format(double value) => value.ToString("0.#", CultureInfo.InvariantCulture);
        return new Dictionary<string, string>
        {
            ["样本数"] = Format(n),
            ["住院数"] = Format(counts.Length),
            ["有明确场次的记录数"] = Format(records.Count(r => !string.IsNullOrWhiteSpace(r.SessionId))),
            ["同住院多份的住院数"] = Format(counts.Count(c => c > 1)),
            ["完全重复文书数"] = Format(n - records.Select(r => r.Text).Distinct(StringComparer.Ordinal).Count()),
            ["文本长度中位数"] = Format(median),
            ["文本长度P95"] = Format(lengths[(int)Math.Ceiling(n * 0.95) - 1]),
            ["文本长度最大值"] = Format(lengths[^1])
        };
    }

    private static void CheckRecords(Cm3Record[] records)
    {
        if (records is null || records.Length == 0)
            throw new InvalidDataException("手术记录不能为空。");
        var ids = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < records.Length; i++)
        {
            var r = records[i];
            if (r is null || string.IsNullOrWhiteSpace(r.AdmissionId) || string.IsNullOrWhiteSpace(r.RecordId) ||
                string.IsNullOrWhiteSpace(r.Text) || !ids.Add(r.RecordId))
                throw new InvalidDataException($"第 {i + 1} 份记录缺少 AdmissionId、RecordId、Text 或 RecordId 重复。");
        }
    }

    private static Dictionary<string, T> Index<T>(T[] rows, Func<T, string> id, int size, string source)
        where T : class
    {
        if (rows is null || rows.Length != size)
            throw new InvalidDataException($"{source}条数与记录数不一致。");
        var map = new Dictionary<string, T>(StringComparer.Ordinal);
        for (var i = 0; i < rows.Length; i++)
        {
            var item = rows[i];
            if (item is null || string.IsNullOrWhiteSpace(id(item)) || !map.TryAdd(id(item), item))
                throw new InvalidDataException($"{source}第 {i + 1} 项的 RecordId 为空或重复。");
        }
        return map;
    }

    private static void CheckSplit(Dictionary<string, string> groups, string key, string split, int row, string field)
    {
        if (!groups.TryAdd(key, split) && groups[key] != split)
            throw new InvalidDataException($"第 {row} 份记录存在{field}跨开发集和保留集的情况。");
    }

    private static void CheckLabel(Cm3Label label, int textLength, int row)
    {
        if (label.Operations is null)
            throw new InvalidDataException($"第 {row} 份记录的标注缺少 Operations 数组。");
        // 仅码清单按记录去重。操作级允许不同场次和多次操作使用同一原码。
        var seen = label.Scope == "codes" ? new HashSet<string>(StringComparer.Ordinal) : null;
        foreach (var op in label.Operations)
        {
            if (op is null || op.Codes is null || op.Codes.Any(string.IsNullOrWhiteSpace) ||
                (seen is null && string.IsNullOrWhiteSpace(op.Name)) || op.Paths?.Any(InvalidPath) == true)
                throw new InvalidDataException($"第 {row} 份记录的标注操作名称、编码数组或路径无效。");
            // 只有单码可以对应多条认可路径。多码的路径须与编码按下标一一对应。
            if (op.Paths is { Length: > 0 } && op.Codes.Length != 1 && op.Paths.Length != op.Codes.Length)
                throw new InvalidDataException($"第 {row} 份记录的备选码与认可路径无法一一对应。");
            if (seen is not null && (op.Codes.Length != 1 || !seen.Add(op.Codes[0]) ||
                                     !op.Performed || op.Paths is { Length: > 0 }))
                throw new InvalidDataException($"第 {row} 份记录的 codes 标注每项应为一个不重复的已实施编码，且不含路径。");
            CheckSpan(op.Start, op.Length, textLength, row, "标注");
        }
    }

    private static void CheckPrediction(Cm3Prediction prediction, int textLength, int row)
    {
        if (prediction.Operations is null)
            throw new InvalidDataException($"第 {row} 份记录的预测缺少 Operations 数组。");
        foreach (var op in prediction.Operations)
        {
            if (op is null || string.IsNullOrWhiteSpace(op.Name) || op.Candidates is null)
                throw new InvalidDataException($"第 {row} 份记录的预测缺少操作名称或候选数组。");
            CheckSpan(op.Start, op.Length, textLength, row, "预测");
            foreach (var c in op.Candidates)
                if (c is null || string.IsNullOrWhiteSpace(c.Code) || c.SourceRow is <= 0 ||
                    (c.Path is not null && InvalidPath(c.Path)))
                    throw new InvalidDataException($"第 {row} 份记录的预测编码、路径或来源行无效。");
        }
    }

    private static bool InvalidPath(int[]? path) => path is null || path.Length == 0 || path.Any(id => id <= 0);

    private static void CheckSpan(int? start, int? length, int textLength, int row, string source)
    {
        // 允许不标注位置。用减法检查右边界，避免超大整数相加溢出。
        if (start is null && length is null) return;
        if (start is null or < 0 || length is null or <= 0 || start > textLength - length)
            throw new InvalidDataException($"第 {row} 份记录的{source}原文位置不完整或超出范围。");
    }
}
