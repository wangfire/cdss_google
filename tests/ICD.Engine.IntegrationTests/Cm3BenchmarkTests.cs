using System.Text.Json;
using ExcelDataReader;
using ICD.Engine.ImportCli.Cm3;

namespace ICD.Engine.IntegrationTests;

/// <summary>独立执行离线评测入口，验证原始记录与人工预期分离、报告可读、默认不评保留集。</summary>
public sealed class Cm3BenchmarkTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("cm3-test-").FullName;
    private string FileAt(string name) => Path.Combine(_folder, name);
    private string[] Args => ["--benchmark-cm3", "--records", FileAt("records.json"), "--labels", FileAt("labels.json"),
        "--predictions", FileAt("pred.json"), "--output", FileAt("report.xlsx"), "--source", "synthetic"];

    public Cm3BenchmarkTests()
    {
        Write("records.json", new Cm3Record[] {
            new("A1", "R1", "原文绝不能出现在日志中\n另行操作。"), new("A2", "R2", "单独保留的第二份记录。") });
        Write("labels.json", new Cm3Label[] {
            new("R2", [new("保留集术名", ["51.91"])], "test", Version:"CM3"),
            new("R1", [new("操作", ["08.20"], Paths:[[5999]])], Version:"CM3") });
        Write("pred.json", new Cm3Prediction[] {
            new("R1", [new("操作", [new("08.20",[5999])])]), new("R2", []) });
    }

    private void Write<T>(string name, T rows) => File.WriteAllText(FileAt(name), JsonSerializer.Serialize(rows));

    [Fact]
    public void ReportUsesOnlySelectedSplitAndNeverWritesRecordText()
    {
        using var log = new StringWriter();
        Assert.Equal(0, Cm3Benchmark.Run(Args, log));
        Assert.Contains("模拟", log.ToString());
        // 校验导出包声明了默认样式，避免通用工作簿读取器回退到自己的默认样式。
        using var zip = System.IO.Compression.ZipFile.OpenRead(FileAt("report.xlsx"));
        using var styles = zip.GetEntry("xl/styles.xml")!.Open();
        var xml = System.Xml.Linq.XDocument.Load(styles);
        Assert.Contains(xml.Descendants(), e => e.Name.LocalName == "cellStyle" &&
            e.Attribute("builtinId")?.Value == "0" && e.Attribute("xfId")?.Value == "0");
        var content = ReadReport();
        Assert.Contains("08.20", content);
        Assert.Contains("5999", content);
        Assert.DoesNotContain("保留集术名", content);
        Assert.DoesNotContain("原文绝不能出现", content + log);
    }

    [Fact]
    public void TestSplitRequiresExplicitSelection()
    {
        Assert.Equal(0, Cm3Benchmark.Run([.. Args, "--split", "test"], TextWriter.Null));
        var content = ReadReport();
        Assert.Contains("保留集术名", content);
        Assert.DoesNotContain("08.20", content);
    }

    [Fact]
    public void UnknownFieldsAndUnpairedLabelsAreNotSilentlyScored()
    {
        using var log = new StringWriter();
        Write("labels.json", new[] { new { recordId = "R1", operations = Array.Empty<object>(), unknown = "不应写出" } });
        Assert.NotEqual(0, Cm3Benchmark.Run(Args, log));
        Write("labels.json", new[] { new Cm3Label("R1", []) });
        Assert.NotEqual(0, Cm3Benchmark.Run(Args, log));
        Assert.DoesNotContain("不应写出", log.ToString());
        Assert.False(File.Exists(FileAt("report.xlsx")));
    }

    [Fact]
    public void InvalidArgumentsAndExistingFilesDoNotTriggerWrites()
    {
        Assert.NotEqual(0, Cm3Benchmark.Run(["--benchmark-cm3"], TextWriter.Null));
        Assert.NotEqual(0, Cm3Benchmark.Run([.. Args, "--index", "x.xlsx"], TextWriter.Null));
        Assert.NotEqual(0, Cm3Benchmark.Run([.. Args, "--split", "all"], TextWriter.Null));
        Assert.NotEqual(0, Cm3Benchmark.Run([.. Args, "--typo", "v"], TextWriter.Null));
        Assert.NotEqual(0, Cm3Benchmark.Run([.. Args, "--source", "local"], TextWriter.Null));
        Assert.False(File.Exists(FileAt("report.xlsx")));
        File.WriteAllText(FileAt("report.xlsx"), "旧报告");
        Assert.NotEqual(0, Cm3Benchmark.Run(Args, TextWriter.Null));
        Assert.Equal("旧报告", File.ReadAllText(FileAt("report.xlsx")));
    }

    [Fact]
    public void SyntheticFixtureMatchesHandCountsAndRealSheetDirectRoots()
    {
        var root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../"));
        T[] Load<T>(string name) => JsonSerializer.Deserialize<T[]>(
            File.ReadAllText(Path.Combine(root, "tests", "fixtures", "cm3-phase1", name + ".json")),
            new JsonSerializerOptions { PropertyNameCaseInsensitive = true })!;
        var records = Load<Cm3Record>("records");
        var labels = Load<Cm3Label>("labels");

        // 固定预测中有意保留误提、漏提、错链及不完整搜索，不能用引擎输出替代人工预期。
        var r = Cm3Scorer.Score(records, labels, Load<Cm3Prediction>("predictions"));
        Assert.Equal((15, 15, 13, 2, 2), (r.Expected, r.Predicted, r.Matched, r.Missed, r.Extra));
        Assert.Equal((17, 11, 10, 11, 11, 14), (r.Comparable, r.Definite, r.Correct, r.Top1, r.Top5, r.AnyHit));
        Assert.Equal((15, 11, 6, 13), (r.PathTotal, r.PathHit, r.ExactRecords, r.EvaluableRecords));

        var baseline = Cm3TitleBaseline.Load(Path.Combine(root, "knowledge", "CM3手术索引表.xlsx"));
        Assert.Equal(19671, baseline.NodeCount);
        var predictions = records.Select(baseline.Predict).ToArray();
        var t = Cm3Scorer.Score(records, labels, predictions);
        Assert.Equal((15, 13, 9, 6, 4), (t.Expected, t.Predicted, t.Matched, t.Missed, t.Extra));
        Assert.Equal((17, 5, 5, 7, 0, 3), (t.Comparable, t.Definite, t.Correct, t.AnyHit, t.PathHit, t.ExactRecords));
        Assert.Contains(predictions.SelectMany(p => p.Operations).SelectMany(o => o.Candidates),
            c => c.Code == "08.20" && c.SourceRow == 6000 && c.Path == null);
    }

    [Fact]
    public void DevRunDoesNotRequireHoldoutPredictions()
    {
        // 开发期间不要求预先对保留验收集推断。
        Write("pred.json", new Cm3Prediction[] { new("R1", []) });
        Assert.Equal(0, Cm3Benchmark.Run(Args, TextWriter.Null));
        Assert.DoesNotContain("保留集术名", ReadReport());
    }

    [Fact]
    public void UnknownRecordInPredictionsCannotBeSilentlyFiltered()
    {
        Write("pred.json", new Cm3Prediction[] { new("R1", []), new("R3", []) });
        Assert.NotEqual(0, Cm3Benchmark.Run(Args, TextWriter.Null));
        Assert.False(File.Exists(FileAt("report.xlsx")));
    }

    [Fact]
    public void LocalReportOmitsFreeTextFromPredictions()
    {
        Write("pred.json", new Cm3Prediction[] {
            new("R1", [new("操作 模拟隐私标记", [], Reason: "模拟隐私标记")]), new("R2", []) });
        var local = Args.Select(v => v == "synthetic" ? "local" : v).ToArray();
        using var log = new StringWriter();
        Assert.Equal(0, Cm3Benchmark.Run(local, log));
        Assert.DoesNotContain("模拟隐私标记", ReadReport() + log);
    }

    private string ReadReport()
    {
        System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);
        using var stream = File.OpenRead(FileAt("report.xlsx"));
        using var reader = ExcelReaderFactory.CreateReader(stream);
        var contents = new List<string>();
        do
        {
            contents.Add(reader.Name);
            while (reader.Read())
                for (int i = 0; i < reader.FieldCount; i++)
                    contents.Add(reader.GetValue(i)?.ToString() ?? "");
        } while (reader.NextResult());
        foreach (var name in new[] { "总览", "样本分析", "分层统计", "配对异常", "逐项差异", "待复核", "运行清单" })
            Assert.Contains(name, contents);
        return string.Join('\n', contents);
    }

    public void Dispose()
    {
        // 只清理由本用例创建的临时文件，避免对计算出的路径执行递归删除。
        foreach (var name in new[] { "report.xlsx", "pred.json", "labels.json", "records.json" })
            File.Delete(FileAt(name));
        Directory.Delete(_folder);
    }
}
