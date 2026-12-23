using System.Text.Encodings.Web;
using System.Text.Json;

namespace ICD.Engine.ImportCli.Cm3;

/// <summary>
/// 受控本机人工金标校验工具（M1a）：
/// --cm3-validate-labels --records &lt;records.json&gt; --labels &lt;labels.json&gt;
/// 只输出脱敏统计 JSON，严禁读取/回显病历原文或伪造任何人工标签。
/// </summary>
public static class Cm3ValidateLabelsCommand
{
    private const string Usage =
        "用法：--cm3-validate-labels --records <records.json> --labels <labels.json>";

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
            if (args.Length != 5 || !string.Equals(args[0], "--cm3-validate-labels", StringComparison.OrdinalIgnoreCase))
                throw new InvalidDataException("参数数量或命令无效。");

            string? recordsPath = null, labelsPath = null;
            for (var i = 1; i < args.Length; i += 2)
            {
                switch (args[i])
                {
                    case "--records": recordsPath = args[i + 1]; break;
                    case "--labels": labelsPath = args[i + 1]; break;
                    default: throw new InvalidDataException($"未知参数：{args[i]}");
                }
            }

            if (string.IsNullOrWhiteSpace(recordsPath) || string.IsNullOrWhiteSpace(labelsPath) ||
                !File.Exists(recordsPath) || !File.Exists(labelsPath))
                throw new InvalidDataException("records.json 或 labels.json 不存在。");

            var records = JsonSerializer.Deserialize<Cm3Record[]>(File.ReadAllText(recordsPath), ReadOpts)
                          ?? throw new InvalidDataException("records.json 无法解析。");
            var labels = JsonSerializer.Deserialize<Cm3Label[]>(File.ReadAllText(labelsPath), ReadOpts)
                         ?? throw new InvalidDataException("labels.json 无法解析。");

            // 复用既有严格校验（配对完整性、dev/test 防跨组泄漏、UTF-16 跨度与路径格式）
            Cm3Dataset.ValidateInputs(records, labels, predictions: null);
            var profile = Cm3Dataset.Profile(records);

            var allOps = labels.SelectMany(l => l.Operations).ToArray();
            var summary = new
            {
                valid = true,
                profile,
                splitCounts = labels.GroupBy(l => l.Split, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count()),
                scopeCounts = labels.GroupBy(l => l.Scope, StringComparer.Ordinal).ToDictionary(g => g.Key, g => g.Count()),
                versionCounts = labels.GroupBy(l => string.IsNullOrWhiteSpace(l.Version) ? "(unspecified)" : l.Version!, StringComparer.Ordinal)
                    .ToDictionary(g => g.Key, g => g.Count()),
                comparableCm3LabelRecords = labels.Count(l => string.Equals(l.Version, "CM3", StringComparison.Ordinal)),
                totalLabeledOperations = allOps.Length,
                performedOperations = allOps.Count(o => o.Performed),
                nonPerformedOperations = allOps.Count(o => !o.Performed),
                operationsWithSpan = allOps.Count(o => o.Start.HasValue && o.Length.HasValue),
                operationsWithVerifiedPaths = allOps.Count(o => o.Paths is { Length: > 0 })
            };

            output.WriteLine(JsonSerializer.Serialize(summary, WriteOpts));
            return 0;
        }
        catch (Exception ex) when (ex is IOException or InvalidDataException or JsonException or ArgumentException or UnauthorizedAccessException)
        {
            error.WriteLine(Usage);
            error.WriteLine($"金标校验未通过：{ex.Message}");
            return 2;
        }
        catch (Exception ex)
        {
            error.WriteLine($"金标校验发生异常：{ex.GetType().Name}");
            return 1;
        }
    }
}
