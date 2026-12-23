using System.Reflection;
using System.Text.Json;
using ICD.Engine.ImportCli.Cm3;

namespace ICD.Engine.UnitTests;

public sealed class Cm3ExtractTests : IDisposable
{
    private readonly string _directory = Directory.CreateTempSubdirectory("cm3-unlabeled-test-").FullName;
    private const string Demo =
        "😀\r\n姓名：NAME_PRIVACY_SENTINEL\r\n手术名称：胆囊切除术\r\n手术经过：行胆囊切除术，另行胃窦活检。";

    [Fact]
    public void ExportsSeparateEvidenceSpansWithoutTextIdentifiersCodesOrLabels()
    {
        var records = WriteRecords(Demo, "无术名字段。");
        var path = At("report.json");
        Assert.Equal(0, Run(Args(records, path), out var stdout, out var stderr));
        Assert.Empty(stderr);
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var root = doc.RootElement;
        Assert.Equal("cm3-unlabeled-evidence-v1", root.GetProperty("schemaVersion").GetString());
        Assert.Equal("local", root.GetProperty("source").GetString());
        Assert.True(root.GetProperty("experimental").GetBoolean());
        Assert.True(root.GetProperty("evidenceOnly").GetBoolean());
        Assert.False(root.GetProperty("labelsUsed").GetBoolean());
        Assert.False(root.GetProperty("scoringPerformed").GetBoolean());
        Assert.False(root.GetProperty("matchingPerformed").GetBoolean());
        Assert.Equal("UTF-16", root.GetProperty("offsetUnit").GetString());
        Assert.Equal(0, root.GetProperty("offsetBase").GetInt32());

        var rows = root.GetProperty("records").EnumerateArray().ToArray();
        Assert.Equal(new[] { 1, 2 }, rows.Select(x => x.GetProperty("recordOrdinal").GetInt32()));
        var title = rows[0].GetProperty("title");
        Assert.Equal(1, title.GetProperty("fieldCount").GetInt32());
        var oneTitle = Assert.Single(title.GetProperty("items").EnumerateArray());
        Assert.Equal("胆囊切除术", Slice(Demo, oneTitle));
        Assert.Equal(Demo.IndexOf("胆囊切除术", StringComparison.Ordinal), oneTitle.GetProperty("start").GetInt32());
        Assert.Equal("胆囊切除术", Slice(Demo, Assert.Single(oneTitle.GetProperty("occurrences").EnumerateArray())));

        var body = rows[0].GetProperty("body").GetProperty("items").EnumerateArray().ToArray();
        Assert.Contains(body, item => Slice(Demo, item).Contains("胃窦活检", StringComparison.Ordinal));
        Assert.All(body, item =>
        {
            Assert.NotEmpty(Slice(Demo, item));
            Assert.False(string.IsNullOrEmpty(item.GetProperty("state").GetString()));
            Assert.False(string.IsNullOrEmpty(item.GetProperty("role").GetString()));
        });
        var summary = root.GetProperty("summary");
        Assert.Equal(2, summary.GetProperty("recordCount").GetInt32());
        Assert.Equal(1, summary.GetProperty("titleFieldCount").GetInt32());
        Assert.Equal(1, summary.GetProperty("titleItemCount").GetInt32());
        Assert.Equal(1, summary.GetProperty("titleOccurrenceCount").GetInt32());
        Assert.Equal(body.Length, summary.GetProperty("bodyItemCount").GetInt32());
        Assert.Equal(0, rows[1].GetProperty("title").GetProperty("fieldCount").GetInt32());

        var forbiddenKeys = new[] { "text", "name", "recordId", "admissionId", "patientId",
            "sessionId", "patientName", "code", "candidates", "operations", "clinicalCode",
            "diagnosis", "label", "recordPath" };
        foreach (var prop in Descendants(root))
            Assert.DoesNotContain(forbiddenKeys, x => x.Equals(prop.Name, StringComparison.OrdinalIgnoreCase));
        foreach (var marker in new[] { "NAME_PRIVACY_SENTINEL", "RECORD_PRIVACY_SENTINEL", "CASE_PRIVACY_SENTINEL",
                     "OTHER_PRIVACY_SENTINEL", "手术经过", "胆囊切除术", "胃窦活检" })
        {
            Assert.DoesNotContain(marker, stdout + stderr);
            Assert.All(Descendants(root).Where(p => p.Value.ValueKind == JsonValueKind.String),
                p => Assert.DoesNotContain(marker, p.Value.GetString()!));
        }
    }

    [Fact]
    public void EquivalentTitleAndProcedureMethodKeepDistinctOriginalOccurrences()
    {
        const string text = "😀\r\n手术名称：胃窦活检\r\n手术方式：胃窦活检\r\n手术经过：另行胃窦活检。";
        var records = WriteRecords(text);
        var path = At("report.json");
        Assert.Equal(0, Run(Args(records, path, "synthetic"), out _, out _));
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var title = Assert.Single(doc.RootElement.GetProperty("records").EnumerateArray()).GetProperty("title");
        Assert.Equal(2, title.GetProperty("fieldCount").GetInt32());
        var item = Assert.Single(title.GetProperty("items").EnumerateArray());
        var spans = item.GetProperty("occurrences").EnumerateArray().ToArray();
        Assert.Equal(2, spans.Length);
        Assert.All(spans, span => Assert.Equal("胃窦活检", Slice(text, span)));
        Assert.Equal(new[]
        {
            text.IndexOf("胃窦活检", StringComparison.Ordinal),
            text.IndexOf("胃窦活检", text.IndexOf("胃窦活检", StringComparison.Ordinal) + 1, StringComparison.Ordinal)
        }, spans.Select(s => s.GetProperty("start").GetInt32()));
    }

    [Fact]
    public void ConsecutiveRepeatedPrimaryFieldsDoNotMergePotentialSessions()
    {
        const string text = "手术名称：胃窦活检\r\n手术名称：胃窦活检\r\n手术经过：另行胃窦活检。";
        var records = WriteRecords(text);
        var path = At("report.json");
        Assert.Equal(0, Run(Args(records, path, "synthetic"), out _, out _));
        using var doc = JsonDocument.Parse(File.ReadAllText(path));
        var title = Assert.Single(doc.RootElement.GetProperty("records").EnumerateArray()).GetProperty("title");
        Assert.Equal(2, title.GetProperty("fieldCount").GetInt32());
        Assert.Equal("NeedsReview", title.GetProperty("status").GetString());
        Assert.Empty(title.GetProperty("items").EnumerateArray());
    }

    [Fact]
    public void StableProjectionDoesNotSerializeFilenamesOrExecutionTime()
    {
        var records = WriteRecords(Demo);
        var a = At("report-a.json");
        var b = At("report-b.json");
        Assert.Equal(0, Run(Args(records, a), out _, out _));
        Assert.Equal(0, Run(Args(records, b), out _, out _));
        Assert.Equal(File.ReadAllBytes(a), File.ReadAllBytes(b));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("missing-value")]
    [InlineData("unknown-command")]
    [InlineData("extra-labels")]
    [InlineData("same-name-option")]
    [InlineData("mixed-commands")]
    [InlineData("invalid-source")]
    [InlineData("unknown-option")]
    [InlineData("unc-output")]
    [InlineData("unc-output-alt")]
    public void RejectsMalformedArgumentCombinationsBeforeAnyOutput(string variant)
    {
        var records = WriteRecords(Demo);
        var normal = At("report.json");
        string[] args = variant switch
        {
            "missing" => ["--cm3-extract"],
            "missing-value" => ["--cm3-extract", "--source", "local", "--records", records, "--output"],
            "unknown-command" => ["--cm3-extract-unknown", "--source", "local", "--records", records, "--output", normal],
            "extra-labels" => [.. Args(records, normal), "--labels", At("labels.json")],
            "same-name-option" => ["--cm3-extract", "--source", "local", "--records", records, "--records", normal],
            "mixed-commands" => ["--benchmark-cm3", .. Args(records, normal)],
            "invalid-source" => Args(records, normal, "hospital"),
            "unknown-option" => ["--cm3-extract", "--source", "local", "--records", records, "--other", normal],
            "unc-output" => Args(records, @"\\example.invalid\share\must-not-write.json"),
            "unc-output-alt" => Args(records, "//example.invalid/share/must-not-write.json"),
            _ => throw new InvalidOperationException()
        };
        Assert.Equal(2, Run(args, out var stdout, out var stderr));
        Assert.Empty(stdout);
        Assert.NotEmpty(stderr);
        Assert.False(File.Exists(normal));
        Assert.DoesNotContain(records, stderr);
    }

    [Fact]
    public void RefusesInputAliasAndExistingOutputWithoutChangingEitherFile()
    {
        var input = WriteRecords(Demo);
        var bytes = File.ReadAllBytes(input);
        var alias = Path.Combine(_directory, ".", Path.GetFileName(input));
        Assert.Equal(2, Run(Args(input, alias), out var stdout, out var stderr));
        Assert.Empty(stdout);
        Assert.NotEmpty(stderr);
        Assert.Equal(bytes, File.ReadAllBytes(input));

        var output = At("already-there.json");
        File.WriteAllText(output, "{\"existing\":true}");
        Assert.Equal(2, Run(Args(input, output), out stdout, out stderr));
        Assert.Empty(stdout);
        Assert.NotEmpty(stderr);
        Assert.Equal("{\"existing\":true}", File.ReadAllText(output));
    }

    [Fact]
    public void RejectsDirectoryAndMissingParentAsOutput()
    {
        var input = WriteRecords(Demo);
        var directory = At("directory.json");
        Directory.CreateDirectory(directory);
        try
        {
            Assert.Equal(2, Run(Args(input, directory), out _, out _));
            var missing = Path.Combine(_directory, "not-created", "report.json");
            Assert.Equal(2, Run(Args(input, missing), out _, out _));
            Assert.False(Directory.Exists(Path.GetDirectoryName(missing)));
        }
        finally
        {
            Directory.Delete(directory);
        }
    }

    [Theory]
    [InlineData("{\"patient\":\"DO_NOT_PRINT_VALUE\"}")]
    [InlineData("[{\"patient\":\"DO_NOT_PRINT_VALUE\"}]")]
    [InlineData("[{\"text\":\"DO_NOT_PRINT_VALUE\",\"Text\":\"DUPLICATE_VALUE\"}]")]
    [InlineData("[{\"text\":\"DO_NOT_PRINT_VALUE\"},")]
    public void InvalidRecordJsonReturnsSafeGenericErrorAndNoPartialReport(string payload)
    {
        var input = At("invalid.json");
        File.WriteAllText(input, payload);
        var output = At("output.json");
        Assert.Equal(2, Run(Args(input, output), out var stdout, out var stderr));
        Assert.Empty(stdout);
        Assert.NotEmpty(stderr);
        Assert.False(File.Exists(output));
        Assert.DoesNotContain("DO_NOT_PRINT_VALUE", stderr);
        Assert.DoesNotContain("DUPLICATE_VALUE", stderr);
        Assert.DoesNotContain(input, stderr);
    }

    private static string Slice(string source, JsonElement span) =>
        source.Substring(span.GetProperty("start").GetInt32(), span.GetProperty("length").GetInt32());

    private static IEnumerable<JsonProperty> Descendants(JsonElement value)
    {
        if (value.ValueKind == JsonValueKind.Object)
        {
            foreach (var child in value.EnumerateObject())
            {
                yield return child;
                foreach (var property in Descendants(child.Value)) yield return property;
            }
        }
        else if (value.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in value.EnumerateArray())
                foreach (var property in Descendants(child)) yield return property;
        }
    }

    private string At(string fileName) => Path.Combine(_directory, fileName);

    private string WriteRecords(params string[] texts)
    {
        var path = At("records.json");
        File.WriteAllText(path, JsonSerializer.Serialize(texts.Select((value, index) => new
        {
            recordId = $"RECORD_PRIVACY_SENTINEL-{index}", admissionId = "CASE_PRIVACY_SENTINEL",
            patientName = "OTHER_PRIVACY_SENTINEL", text = value
        })));
        return path;
    }

    private static string[] Args(string records, string output, string source = "local") =>
        ["--cm3-extract", "--source", source, "--records", records, "--output", output];

    private static int Run(string[] args, out string stdout, out string stderr)
    {
        // Reflection allows the behavioral test to run before the new command exists.
        var handler = typeof(Cm3Benchmark).Assembly.GetType("ICD.Engine.ImportCli.Cm3.Cm3Extract");
        Assert.NotNull(handler);
        var run = handler.GetMethod("Run", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(run);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var answer = Assert.IsType<int>(run.Invoke(null, [args, output, error]));
        stdout = output.ToString();
        stderr = error.ToString();
        return answer;
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_directory)) File.Delete(file);
        Directory.Delete(_directory);
    }
}

