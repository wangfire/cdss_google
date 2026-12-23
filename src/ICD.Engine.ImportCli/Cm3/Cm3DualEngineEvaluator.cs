using System.Text.Encodings.Web;
using System.Text.Json;

namespace ICD.Engine.ImportCli.Cm3;

/// <summary>
/// V1.0 §11.3 双引擎分层离线评测报告（分离事实抽取层、索引推理层与系统健康度指标）。
/// 复用既有 Cm3Scorer 口径，不修改 Phase 1 模拟报告输出。
/// </summary>
public sealed record Cm3DualEngineEvaluationReport(
    string Split,
    int RecordCount,
    int ExpectedOperations,
    int PredictedOperations,
    int MatchedOperations,
    int MissedOperations,
    int ExtraOperations,
    double? ExtractionPrecision,
    double? ExtractionRecall,
    double? ExtractionF1,
    int ComparableTargets,
    int DefinitePredictions,
    int CorrectDefinite,
    double? DefiniteAccuracy,
    double? DefiniteCoverage,
    double? Top1HitRate,
    double? Top5HitRate,
    double? AnyCandidateCoverage,
    int PathLabeledTotal,
    int PathHitCount,
    double? PathHitRate,
    int EvaluableRecords,
    int ExactMatchRecords,
    double? RecordExactRate,
    int ManualReviewItems,
    int SearchIncompleteOperations,
    double? SearchIncompleteRate,
    int AiDegradedRecords,
    double? AiDegradedRate,
    double? AverageEvidenceGroundingRate,
    int TotalRejectedUnverifiedQuotes);

public static class Cm3DualEngineEvaluator
{
    public static Cm3DualEngineEvaluationReport Evaluate(
        Cm3Record[] allRecords,
        Cm3Label[] allLabels,
        Cm3Prediction[] predictions,
        string split = "dev",
        JsonElement? runReportRoot = null)
    {
        if (split is not ("dev" or "test"))
            throw new InvalidDataException("split 只能为 dev 或 test。");

        // 先对全量 records + labels 做跨组防泄漏校验
        Cm3Dataset.ValidateInputs(allRecords, allLabels, predictions: null);

        var splitRecordIds = allLabels
            .Where(l => string.Equals(l.Split, split, StringComparison.Ordinal))
            .Select(l => l.RecordId)
            .ToHashSet(StringComparer.Ordinal);

        var selectedRecords = allRecords.Where(r => splitRecordIds.Contains(r.RecordId)).ToArray();
        var selectedLabels = allLabels.Where(l => splitRecordIds.Contains(l.RecordId)).ToArray();

        if (selectedRecords.Length == 0)
            throw new InvalidDataException($"分组 {split} 中没有记录。");

        var scored = Cm3Scorer.Score(selectedRecords, selectedLabels, predictions);

        double? Ratio(int num, int den) => den <= 0 ? null : Math.Round((double)num / den, 4);

        var precision = Ratio(scored.Matched, scored.Predicted);
        var recall = Ratio(scored.Matched, scored.Expected);
        double? f1 = (precision.HasValue && recall.HasValue && (precision.Value + recall.Value) > 0)
            ? Math.Round(2.0 * precision.Value * recall.Value / (precision.Value + recall.Value), 4)
            : null;

        var totalPredOps = predictions.Sum(p => p.Operations.Length);
        var incompleteOps = predictions.Sum(p => p.Operations.Count(o => !o.Complete));
        var degradedFromPred = predictions.Count(p =>
            !string.IsNullOrWhiteSpace(p.Reason) && p.Reason.Contains("AiDegraded", StringComparison.OrdinalIgnoreCase));

        double? avgGrounding = null;
        var rejectedQuotes = 0;
        var degradedCount = degradedFromPred;

        if (runReportRoot.HasValue &&
            runReportRoot.Value.ValueKind == JsonValueKind.Object &&
            runReportRoot.Value.TryGetProperty("records", out var recArr) &&
            recArr.ValueKind == JsonValueKind.Array)
        {
            var rates = new List<double>();
            var reportDegraded = 0;
            foreach (var item in recArr.EnumerateArray())
            {
                if (item.TryGetProperty("aiDegraded", out var dEl) && dEl.ValueKind == JsonValueKind.True)
                    reportDegraded++;
                if (item.TryGetProperty("evidenceGroundingRate", out var gEl) && gEl.TryGetDouble(out var gv))
                    rates.Add(gv);
                if (item.TryGetProperty("rejectedUnverifiedQuoteCount", out var rEl) && rEl.TryGetInt32(out var rv))
                    rejectedQuotes += rv;
            }
            if (rates.Count > 0) avgGrounding = Math.Round(rates.Average(), 4);
            degradedCount = Math.Max(degradedCount, reportDegraded);
        }

        return new Cm3DualEngineEvaluationReport(
            Split: split,
            RecordCount: selectedRecords.Length,
            ExpectedOperations: scored.Expected,
            PredictedOperations: scored.Predicted,
            MatchedOperations: scored.Matched,
            MissedOperations: scored.Missed,
            ExtraOperations: scored.Extra,
            ExtractionPrecision: precision,
            ExtractionRecall: recall,
            ExtractionF1: f1,
            ComparableTargets: scored.Comparable,
            DefinitePredictions: scored.Definite,
            CorrectDefinite: scored.Correct,
            DefiniteAccuracy: Ratio(scored.Correct, scored.Definite),
            DefiniteCoverage: Ratio(scored.Definite, scored.Comparable),
            Top1HitRate: Ratio(scored.Top1, scored.Comparable),
            Top5HitRate: Ratio(scored.Top5, scored.Comparable),
            AnyCandidateCoverage: Ratio(scored.AnyHit, scored.Comparable),
            PathLabeledTotal: scored.PathTotal,
            PathHitCount: scored.PathHit,
            PathHitRate: Ratio(scored.PathHit, scored.PathTotal),
            EvaluableRecords: scored.EvaluableRecords,
            ExactMatchRecords: scored.ExactRecords,
            RecordExactRate: Ratio(scored.ExactRecords, scored.EvaluableRecords),
            ManualReviewItems: scored.Details.Count(d => d.NeedsReview),
            SearchIncompleteOperations: incompleteOps,
            SearchIncompleteRate: Ratio(incompleteOps, totalPredOps),
            AiDegradedRecords: degradedCount,
            AiDegradedRate: Ratio(degradedCount, selectedRecords.Length),
            AverageEvidenceGroundingRate: avgGrounding,
            TotalRejectedUnverifiedQuotes: rejectedQuotes);
    }
}

/// <summary>
/// V2 双引擎分层评测 CLI 入口：
/// --cm3-eval-v2 --records &lt;records.json&gt; --labels &lt;labels.json&gt; --predictions &lt;pred.json&gt; [--run-report &lt;v2-out.json&gt;] [--split dev|test] [--output &lt;new.json&gt;]
/// </summary>
public static class Cm3EvalV2Command
{
    private const string Usage =
        "用法：--cm3-eval-v2 --records <records.json> --labels <labels.json> --predictions <pred.json> [--run-report <v2-out.json>] [--split dev|test] [--output <new.json>]";

    private static readonly JsonSerializerOptions ReadOpts = new() { PropertyNameCaseInsensitive = true };
    private static readonly JsonSerializerOptions WriteOpts = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping
    };

    public static int Run(string[] args, TextWriter output, TextWriter error)
    {
        try
        {
            if (args.Length < 7 || !string.Equals(args[0], "--cm3-eval-v2", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("参数不足或命令无效。");

            string? recordsPath = null, labelsPath = null, predPath = null, runReportPath = null, outPath = null;
            var split = "dev";

            for (var i = 1; i < args.Length; i += 2)
            {
                if (i + 1 >= args.Length) throw new InvalidDataException("参数缺少值。");
                switch (args[i])
                {
                    case "--records": recordsPath = args[i + 1]; break;
                    case "--labels": labelsPath = args[i + 1]; break;
                    case "--predictions": predPath = args[i + 1]; break;
                    case "--run-report": runReportPath = args[i + 1]; break;
                    case "--split": split = args[i + 1]; break;
                    case "--output": outPath = args[i + 1]; break;
                    default: throw new InvalidDataException($"未知参数：{args[i]}");
                }
            }

            if (string.IsNullOrWhiteSpace(recordsPath) || string.IsNullOrWhiteSpace(labelsPath) || string.IsNullOrWhiteSpace(predPath) ||
                !File.Exists(recordsPath) || !File.Exists(labelsPath) || !File.Exists(predPath))
                throw new InvalidDataException("records/labels/predictions 文件不存在。");

            if (outPath is not null && (File.Exists(outPath) || Directory.Exists(outPath)))
                throw new InvalidDataException("输出文件已存在（禁止覆盖）。");

            var records = JsonSerializer.Deserialize<Cm3Record[]>(File.ReadAllText(recordsPath), ReadOpts)
                          ?? throw new InvalidDataException("records.json 无法解析。");
            var labels = JsonSerializer.Deserialize<Cm3Label[]>(File.ReadAllText(labelsPath), ReadOpts)
                         ?? throw new InvalidDataException("labels.json 无法解析。");
            var preds = JsonSerializer.Deserialize<Cm3Prediction[]>(File.ReadAllText(predPath), ReadOpts)
                        ?? throw new InvalidDataException("predictions.json 无法解析。");

            JsonElement? runRoot = null;
            if (!string.IsNullOrWhiteSpace(runReportPath))
            {
                if (!File.Exists(runReportPath)) throw new InvalidDataException("run-report 文件不存在。");
                using var doc = JsonDocument.Parse(File.ReadAllText(runReportPath));
                runRoot = doc.RootElement.Clone();
            }

            var report = Cm3DualEngineEvaluator.Evaluate(records, labels, preds, split, runRoot);
            var json = JsonSerializer.Serialize(report, WriteOpts);

            if (outPath is not null)
            {
                var dir = Path.GetDirectoryName(Path.GetFullPath(outPath));
                if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
                using var fs = new FileStream(outPath, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                fs.Write(System.Text.Encoding.UTF8.GetBytes(json));
            }

            output.WriteLine(json);
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ArgumentException or UnauthorizedAccessException)
        {
            error.WriteLine(Usage);
            error.WriteLine($"评测参数或输入校验失败：{ex.Message}");
            return 2;
        }
        catch (Exception ex)
        {
            error.WriteLine($"CM3 V2 分层评测失败：{ex.GetType().Name}");
            return 1;
        }
    }
}
