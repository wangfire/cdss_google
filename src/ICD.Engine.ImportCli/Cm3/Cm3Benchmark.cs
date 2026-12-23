using System.Diagnostics;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace ICD.Engine.ImportCli.Cm3;

/// <summary>本地评测只接触指定的文件，不解析诊断配置，不加载数据库快照。</summary>
public static class Cm3Benchmark
{
    private const string Usage = "--benchmark-cm3 --records records.json --labels labels.json " +
        "(--index 索引表.xlsx | --predictions predictions.json) --source synthetic|local " +
        "--output 新报告.xlsx [--split dev|test]";

    private static readonly JsonSerializerOptions Json = new()
    {
        PropertyNameCaseInsensitive = true,
        RespectRequiredConstructorParameters = true,
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        AllowDuplicateProperties = false
    };

    public static int Run(string[] args, TextWriter log)
    {
        try
        {
            var options = Parse(args);
            var output = Path.GetFullPath(options["--output"]);
            if (File.Exists(output)) throw new InvalidDataException("报告已存在，请指定新文件名。");
            var split = options.GetValueOrDefault("--split", "dev");
            var source = options["--source"] == "synthetic" ? "模拟数据" : "本地脱敏数据";
            var method = options.ContainsKey("--index") ? "仅术名对照" : "外部预测复算";
            var manifest = new Dictionary<string, string>
            {
                ["数据性质"] = source, ["方法"] = method, ["分组"] = split,
                ["评分规则"] = "CM3-P1.1", ["运行环境"] = $".NET {Environment.Version} / {Environment.OSVersion.Platform}",
                ["运行时间 UTC"] = DateTime.UtcNow.ToString("O")
            };

            var records = Load<Cm3Record>(options["--records"], manifest, "记录");
            var labels = Load<Cm3Label>(options["--labels"], manifest, "人工预期");
            // 先对整批输入检查交叉污染。保留集的正文不会交给开发集推断或写入报告。
            Cm3Dataset.ValidateInputs(records, labels);
            var selected = labels.Where(l => l.Split == split).ToArray();
            if (selected.Length == 0) throw new InvalidDataException("所选分组没有样本。");
            var ids = selected.Select(l => l.RecordId).ToHashSet();
            var batch = records.Where(r => ids.Contains(r.RecordId)).ToArray();
            var profile = Cm3Dataset.Profile(batch);
            // 仅传递分层标志，不将原始病历交给报表模块。
            var multi = batch.GroupBy(r => r.AdmissionId.Trim()).Where(g => g.Count() > 1)
                .Select(g => g.Key).ToHashSet();
            var groups = new Dictionary<string, HashSet<string>>
            {
                ["同住院多份记录"] = batch.Where(r => multi.Contains(r.AdmissionId.Trim())).Select(r => r.RecordId).ToHashSet(),
                ["超过 1000 个 UTF-16 单元"] = batch.Where(r => r.Text.Length > 1000).Select(r => r.RecordId).ToHashSet(),
                ["标注多项已实施操作"] = selected.Where(l => l.Scope == "operations" && l.Operations.Count(o => o.Performed) > 1)
                    .Select(l => l.RecordId).ToHashSet(),
                ["含未实施项"] = selected.Where(l => l.Operations.Any(o => !o.Performed)).Select(l => l.RecordId).ToHashSet(),
                ["仅码清单"] = selected.Where(l => l.Scope == "codes").Select(l => l.RecordId).ToHashSet()
            };
            var timer = Stopwatch.StartNew();
            Cm3Prediction[] predictions;
            if (options.TryGetValue("--index", out var index))
            {
                using var stream = File.OpenRead(index);
                manifest["索引 SHA256"] = Convert.ToHexString(SHA256.HashData(stream));
                var baseline = Cm3TitleBaseline.Load(index);
                manifest["索引节点数"] = baseline.NodeCount.ToString();
                predictions = batch.Select(baseline.Predict).ToArray();
            }
            else
            {
                var inputs = Load<Cm3Prediction>(options["--predictions"], manifest, "预测");
                // 允许整批预测或仅提交当前分组。先严格对齐整批，避免筛选悄悄丢弃未知记录。
                if (inputs.Length == records.Length && batch.Length != records.Length)
                {
                    Cm3Dataset.Validate(records, labels, inputs);
                    predictions = inputs.Where(p => ids.Contains(p.RecordId)).ToArray();
                }
                else predictions = inputs;
            }

            var result = Cm3Scorer.Score(batch, selected, predictions);
            manifest["读取索引或预测及评分耗时 (ms)"] = timer.ElapsedMilliseconds.ToString();
            groups["未预测出操作"] = predictions.Where(p => p.Operations.Length == 0).Select(p => p.RecordId).ToHashSet();
            Cm3Report.Save(output, result, selected, predictions, profile, manifest, groups, options["--source"] == "local");
            log.WriteLine($"CM3 {source} | {method} | {split} | 记录 {batch.Length} | " +
                $"操作匹配 {result.Matched}/{result.Expected} | 多提 {result.Extra} | " +
                $"全候选覆盖 {result.AnyHit}/{result.Comparable} | 路径 {result.PathHit}/{result.PathTotal}");
            return 0;
        }
        catch (InvalidDataException ex)
        {
            log.WriteLine($"CM3 评测中止。{ex.Message}");
        }
        catch (JsonException ex)
        {
            // JSON 错误消息可能含用户字段值，仅报告行号。
            log.WriteLine($"CM3 输入格式无效，请核对 JSON 字段、类型及必填项。行号 {ex.LineNumber + 1}。");
        }
        catch (Exception ex)
        {
            log.WriteLine($"CM3 评测中止，请核对文件格式、路径和访问权限。{ex.GetType().Name}");
        }
        return 2;
    }

    private static Dictionary<string, string> Parse(string[] args)
    {
        var options = new Dictionary<string, string>();
        if (args.Length % 2 != 1 || args[0] != "--benchmark-cm3") throw new InvalidDataException(Usage);
        for (var i = 1; i < args.Length; i += 2)
            if (args[i] is not ("--records" or "--labels" or "--predictions" or "--index" or "--output" or "--source" or "--split")
                || string.IsNullOrWhiteSpace(args[i + 1]) || args[i + 1].StartsWith("--", StringComparison.Ordinal)
                || !options.TryAdd(args[i], args[i + 1]))
                throw new InvalidDataException(Usage);

        if (!options.ContainsKey("--records") || !options.ContainsKey("--labels")
            || options.ContainsKey("--index") == options.ContainsKey("--predictions")
            || options.GetValueOrDefault("--source") is not ("synthetic" or "local")
            || options.GetValueOrDefault("--split", "dev") is not ("dev" or "test")
            || !options.TryGetValue("--output", out var output) || !output.EndsWith(".xlsx", StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException(Usage);
        return options;
    }

    private static T[] Load<T>(string file, Dictionary<string, string> manifest, string name)
    {
        using var stream = File.OpenRead(file);
        manifest[name + " SHA256"] = Convert.ToHexString(SHA256.HashData(stream));
        stream.Position = 0;
        return JsonSerializer.Deserialize<T[]>(stream, Json)
            ?? throw new InvalidDataException($"{name}输入必须为数组。");
    }
}
