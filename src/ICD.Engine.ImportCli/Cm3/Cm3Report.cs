using System.Globalization;

namespace ICD.Engine.ImportCli.Cm3;

/// <summary>沿用现有流式工作簿写入器。明细中的编码、序号和区间作为文本输出，避免前导零丢失。</summary>
internal static class Cm3Report
{
    private static XlsxCell Text(string? value, XlsxCellStyle style = XlsxCellStyle.Default) => new(value, Style: style);
    private static XlsxCell Count(int n) => new(null, n);
    private static string PathText(int[]? path) => path == null ? "" : string.Join("→", path);
    private static string Span(int? start, int? length) => start == null ? "" : $"{start}+{length}";

    internal static void Save(string output, Cm3Result result, Cm3Label[] labels, Cm3Prediction[] predictions,
        IReadOnlyDictionary<string, string> profile, IReadOnlyDictionary<string, string> manifest,
        IReadOnlyDictionary<string, HashSet<string>> groups, bool local)
    {
        var metadata = labels.ToDictionary(l => l.RecordId);
        // 本地模式用标注序号回查，屏蔽术名、记录标识、外来备注和未经核实的版本文本。
        var rows = labels.Select((label, i) => (label.RecordId, Row: i + 1)).ToDictionary(p => p.RecordId, p => p.Row);
        string? Name(string? name) => local && !string.IsNullOrEmpty(name) ? "已隐藏" : name;
        string SafeCode(string code) => !local || code.All(c => char.IsAsciiDigit(c) || ".[]+- ".Contains(c))
            ? code : "非标准码已隐藏";
        var details = result.Details;
        var operations = details.Where(d => d.Scope == "operations" && d.Comparable).ToArray();
        var summary = new List<XlsxCell[]>();
        void Metric(string name, int count, int total, string note) =>
            summary.Add([Text(name, XlsxCellStyle.SummaryLabel), Count(count), Count(total),
                Text(total == 0 ? "暂不可评" : ((double)count / total).ToString("P2", CultureInfo.InvariantCulture)), Text(note)]);

        // 清单覆盖和逐操作准确率使用独立分母。零分母不等于表现为零。
        Metric("提取精确率", result.Matched, result.Predicted, "配对正确的操作 / 全部预测操作");
        Metric("提取召回率", result.Matched, result.Expected, "配对正确的操作 / 人工确认已实施操作");
        Metric("漏提", result.Missed, result.Expected, "含仅见于手术经过的操作");
        Metric("多提或重复", result.Extra, result.Predicted, "包括未实施误提");
        Metric("配对后明确编码正确率", result.Correct, result.Definite, "仅统计已配对的可比明确编码，漏提与多提另报");
        Metric("明确编码覆盖率", result.Definite, operations.Length, "可比目标中产生明确编码的比例");
        Metric("首位命中", result.Top1, operations.Length, "按不同原码排序，多条路径不占多个名次");
        Metric("前五位命中", result.Top5, operations.Length, "不包含第六位及以后");
        Metric("逐操作全候选覆盖", operations.Count(d => d.Rank != null), operations.Length, "包含未完成检索中已经找到的候选");
        Metric("仅码清单覆盖", details.Count(d => d.Outcome == "清单已覆盖"),
            result.Comparable - operations.Length, "按记录去重，只核对编码存在性");
        Metric("全部可比目标覆盖", result.AnyHit, result.Comparable, "合计操作级与清单级目标，仅用于核对总量");
        Metric("有序路径命中", result.PathHit, result.PathTotal, "同一候选须同时满足原码和完整节点顺序");
        Metric("整份记录编码一致", result.ExactRecords, result.EvaluableRecords, "全量操作可比且无漏提、多提及编码差异，路径另评");
        Metric("检索未完成", predictions.Sum(p => p.Operations.Count(o => !o.Complete)),
            predictions.Sum(p => p.Operations.Length), "检索不完整时禁止判为唯一匹配");

        IEnumerable<XlsxCell[]> Rows(IEnumerable<Cm3Detail> items)
        {
            foreach (var d in items)
            {
                var target = d.Target;
                var actual = d.Actual;
                var label = metadata[d.RecordId];
                var style = !d.NeedsReview ? XlsxCellStyle.ExactSubcat :
                    d.Outcome is "漏提" or "多提或重复" or "未实施误提" or "编码不符" || d.PathHit == false
                        ? XlsxCellStyle.Mismatch : XlsxCellStyle.TopNRecall;
                yield return [
                    Text(local ? $"组内标注行 {rows[d.RecordId]}" : d.RecordId), Text(d.Outcome, style), Text(Name(target?.Name)), Text(Name(actual?.Name)),
                    Text(string.Join(" | ", target?.Codes.Select(SafeCode) ?? [])),
                    Text(string.Join(" | ", actual?.Candidates.Select(c => SafeCode(c.Code)).Distinct() ?? [])),
                    d.Rank is int rank ? Count(rank) : Text(""),
                    Text(d.PathHit switch { true => "是", false => "否", _ => "未评" }),
                    Text(local && manifest["方法"] == "外部预测复算" ? Name(d.Reason) : d.Reason), Text(Span(target?.Start, target?.Length)), Text(Span(actual?.Start, actual?.Length)),
                    Text(string.Join(" | ", target?.Paths?.Select(PathText) ?? [])),
                    Text(string.Join(" | ", actual?.Candidates.Select(c => $"{SafeCode(c.Code)} {PathText(c.Path)}".TrimEnd()) ?? [])),
                    Text(string.Join(" | ", actual?.Candidates.Where(c => c.SourceRow != null).Select(c => c.SourceRow) ?? [])),
                    Text(label.Scope), Text(local && label.Version != "CM3" ? "未核实" : label.Version), Text(actual == null || d.Scope == "codes" ? "" : actual.Complete ? "是" : "否")
                ];
            }
        }

        XlsxSheetSpec DetailSheet(string name, IEnumerable<Cm3Detail> rows) =>
            new(name, ["记录标识", "判定", "人工操作", "预测操作", "认可原码", "预测原码", "命中名次", "路径命中",
                "说明", "人工位置", "预测位置", "认可路径", "预测码及路径", "索引表行号", "标注层级", "人工版本", "检索完成"],
                [20, 20, 32, 32, 21, 42, 12, 12, 46, 14, 14, 36, 68, 20, 18, 18, 12], Rows(rows));

        var stats = profile.ToDictionary();
        stats["逐项标注记录数"] = labels.Count(l => l.Scope == "operations").ToString();
        stats["仅码清单记录数"] = labels.Count(l => l.Scope == "codes").ToString();
        stats["编码版本未核实记录数"] = labels.Count(l => l.Version != "CM3").ToString();
        stats["无预测操作的记录数"] = predictions.Count(p => p.Operations.Length == 0).ToString();
        stats["待复核明细数"] = details.Count(d => d.NeedsReview).ToString();
        foreach (var g in details.GroupBy(d => d.Outcome).OrderBy(g => g.Key, StringComparer.Ordinal))
            stats["判定 · " + g.Key] = g.Count().ToString();

        // 分层可重叠。仅码清单不产生操作配对数，覆盖数仍可单独复查。
        IEnumerable<XlsxCell[]> Strata()
        {
            foreach (var (name, ids) in groups)
            {
                var subset = details.Where(d => ids.Contains(d.RecordId)).ToArray();
                yield return [Text(name), Count(ids.Count),
                    Count(subset.Count(d => d.Scope == "operations" && d.Target?.Performed == true && d.Outcome != "配对待核")),
                    Count(subset.Count(d => d.Matched)), Count(subset.Count(d => d.Comparable)),
                    Count(subset.Count(d => d.Rank != null || d.Outcome == "清单已覆盖")),
                    Count(subset.Count(d => d.PathHit == true)), Count(subset.Count(d => d.NeedsReview))];
            }
        }

        var sheets = new XlsxSheetSpec[]
        {
            new("总览", [$"{manifest["数据性质"]} · {manifest["方法"]}", "分子", "分母", "比例", "统计口径"],
                [36, 12, 12, 16, 66], summary),
            new("样本分析", ["统计项", "数值"], [40, 20],
                stats.Select(kv => new XlsxCell[] { Text(kv.Key), new(null, double.Parse(kv.Value, CultureInfo.InvariantCulture)) })),
            new("分层统计", ["场景（允许重叠）", "记录数", "应提操作", "配对操作", "可比目标", "全候选覆盖", "路径命中", "待核行数"],
                [36, 12, 14, 14, 14, 16, 14, 14], Strata()),
            DetailSheet("配对异常", details.Where(d => d.Outcome is "配对待核" or "漏提" or "多提或重复" or "未实施误提")),
            DetailSheet("逐项差异", details),
            DetailSheet("待复核", details.Where(d => d.NeedsReview)),
            new("运行清单", ["复跑依据", "取值"], [38, 83],
                manifest.Select(kv => new[] { Text(kv.Key, XlsxCellStyle.SummaryLabel), Text(kv.Value) }))
        };

        // 同目录先写临时文件，成功后再发布。并发生成同名报告时也不会覆盖旧文件。
        var temporary = output + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            SimpleXlsxWriter.WriteWorkbook(temporary, sheets);
            File.Move(temporary, output, overwrite: false);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
