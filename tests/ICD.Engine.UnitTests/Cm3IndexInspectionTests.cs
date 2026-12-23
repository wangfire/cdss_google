using System.Security.Cryptography;
using System.Text.Json;
using ICD.Engine.ImportCli;
using ICD.Engine.ImportCli.Cm3;
using ICD.Engine.Infrastructure.Cm3;

namespace ICD.Engine.UnitTests;

public sealed class Cm3IndexInspectionTests : IDisposable
{
    private static readonly string[] Headers =
        ["序号", "索引原始名称", "索引原始英文名称", "索引名称", "索引编码", "索引级别", "父节点", "完整索引名称", "主导词状态"];
    private readonly string _directory = Directory.CreateTempSubdirectory("cm3-inspect-test-").FullName;
    private string FileAt(string name) => Path.Combine(_directory, name);
    private static string OfficialPath => Path.GetFullPath(Path.Combine(AppContext.BaseDirectory,
        "../../../../../knowledge/CM3手术索引表.xlsx"));

    [Fact]
    public void OfficialWorkbookMatchesStrictPathAndCountBaseline()
    {
        var path = OfficialPath;
        Assert.Equal(0, Inspect(["--cm3-inspect", "--index", path], out var json));
        var report = JsonDocument.Parse(json).RootElement;
        var counts = report.GetProperty("counts");
        Assert.True(report.GetProperty("structurallyValid").GetBoolean());
        Assert.Equal(19671, counts.GetProperty("nodes").GetInt32());
        Assert.Equal(2855, counts.GetProperty("roots").GetInt32());
        Assert.Equal(7, counts.GetProperty("maxDepth").GetInt32());
        Assert.Equal(16913, counts.GetProperty("codedNodes").GetInt32());
        Assert.Equal(3337, counts.GetProperty("codedParents").GetInt32());
        Assert.Equal(19671, counts.GetProperty("pathsChecked").GetInt32());
        Assert.Equal(50911, counts.GetProperty("closureLinks").GetInt32());
        Assert.Equal("2c3e4b68f5fa4674bba0b11f2bc6437b17d32a444e137165393e5d372b1a85d3",
            report.GetProperty("source").GetProperty("sha256").GetString());
        var issues = report.GetProperty("issues").EnumerateArray().ToArray();
        Assert.Contains(issues, i => IsIssue(i, "codeRange", 2550));
        Assert.Contains(issues, i => IsIssue(i, "codeConflict", 14967));
        Assert.Contains(issues, i => IsIssue(i, "codeCombination", 19421));
        Assert.Contains(issues, i => IsIssue(i, "ambiguousPathCodes", 15826));
        Assert.Contains(issues, i => IsIssue(i, "ambiguousPathCodes", 15827));
    }

    [Fact]
    public void SyntheticValidGraphOnlyProducesImmutableBranchReferences()
    {
        var path = Workbook([
            Row(10, 0, 0, "样例术式", "样例术式", "08.20", state: "未设为主导词"),
            Row(41, 1, 10, "― 独特 分支―术 ", "样例术式$独特 分支―术", "18.0"),
            Row(42, 1, 10, "–左侧", "样例术式$左侧", "18.1"),
            Row(200, 0, 0, "第二样例术式", "第二样例术式", "08.2"),
            Row(201, 1, 200, "―独特 分支―术", "第二样例术式$独特 分支―术", "19.01")
        ]);
        var snapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(path).Snapshot);
        Assert.Equal(new[] { 10, 41 }, snapshot.AncestorPathsByNode[41]);
        Assert.Equal(new[] { 200, 201 }, snapshot.AncestorPathsByNode[201]);
        Assert.Equal("08.20", snapshot.NodesById[10].CodeText);
        Assert.Equal("未设为主导词", snapshot.NodesById[10].LeadTermStatus);
        Assert.Equal(3, snapshot.NodesById[41].ExcelRow);
        Assert.Equal("― 独特 分支―术 ", snapshot.NodesById[41].IndexName);
        Assert.Equal("样例术式$独特 分支―术", snapshot.NodesById[41].OriginalPath);
        Assert.Equal(new[] { 10, 200 }, snapshot.LookupTerm("独特 分支―术").Select(hit => hit.RootId));
        Assert.Empty(snapshot.LookupTerm("独特分支术"));
        Assert.Empty(snapshot.LookupTerm("左侧"));
        Assert.Throws<NotSupportedException>(() => ((System.Collections.IDictionary)snapshot.NodesById).Remove(10));
    }

    [Fact]
    public void RealSourceAnomaliesRetainOriginalsAndAllAncestry()
    {
        var snapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(OfficialPath).Snapshot);
        Assert.Equal(532, snapshot.RootIds.Count(id => snapshot.NodesById[id].LeadTermStatus == "1"));
        Assert.Equal(2323, snapshot.RootIds.Count(id => snapshot.NodesById[id].LeadTermStatus == "0"));

        var range = snapshot.NodesById[2549];
        Assert.Equal(2550, range.ExcelRow);
        Assert.Equal(new[] { 2544, 2546, 2549 }, snapshot.AncestorPathsByNode[2549]);
        Assert.Equal("89.49", range.CodeText);
        Assert.Equal(Cm3CodeForm.Range, range.Code.Chinese.Form);
        Assert.Equal("89.45- 89.49", range.Code.Chinese.Expression);
        Assert.Contains(snapshot.ReviewIssuesByNode[2549], issue => issue.Kind == Cm3IssueKind.CodeColumnIncomplete);

        var split = snapshot.NodesById[14966];
        Assert.Equal(14967, split.ExcelRow);
        Assert.Equal(new[] { 14930, 14966 }, snapshot.AncestorPathsByNode[14966]);
        Assert.Equal(("36.17", "37.17", "37.17"), (split.Code.Chinese.Expression, split.Code.English.Expression, split.CodeText));

        var combination = snapshot.NodesById[19420];
        Assert.Equal(19421, combination.ExcelRow);
        Assert.Equal(new[] { 19419, 19420 }, snapshot.AncestorPathsByNode[19420]);
        Assert.Equal("", combination.CodeText);
        Assert.Equal(Cm3CodeForm.Combination, combination.Code.Chinese.Form);
        Assert.Equal("43.7[45.51][45.91]", combination.Code.Chinese.Expression);
        Assert.Equal(new[] { "43.7", "45.51", "45.91" }, combination.Code.Chinese.Tokens);

        Assert.Equal(snapshot.NodesById[15825].OriginalPath, snapshot.NodesById[15826].OriginalPath);
        Assert.NotEqual(snapshot.NodesById[15825].CodeText, snapshot.NodesById[15826].CodeText);
        Assert.Contains(snapshot.DirectivesByNode[8760], d => d.Kind == Cm3DirectiveKind.See &&
            d.RawText.Contains("见 活组织检查", StringComparison.Ordinal));
        Assert.DoesNotContain(snapshot.LookupTerm(snapshot.NodesById[8760].PathSegment), hit => hit.NodeId == 8760);
        Assert.Contains(snapshot.DirectivesByNode[10930], d => d.Kind == Cm3DirectiveKind.OmitCode);
        Assert.Contains(10931, snapshot.ChildrenByParentId[10930]);
        Assert.Equal("02.96", snapshot.NodesById[10931].CodeText);
    }

    [Theory]
    [InlineData(0, "invalidNodeId")]
    [InlineData(5, "invalidLevel")]
    [InlineData(6, "invalidParentId")]
    public void ExcelFractionNeverRoundsToAStructuralInteger(int column, string expected)
    {
        var row = Row(10, 0, 0, "样例术式", "样例术式", "08.20");
        row[column] = new XlsxCell(null, Number: 1.5);
        var path = Workbook([row]);
        Assert.Equal(1, Inspect(["--cm3-inspect", "--index", path], out var json));
        var report = JsonDocument.Parse(json).RootElement;
        Assert.Contains(report.GetProperty("issues").EnumerateArray(), issue =>
            issue.GetProperty("kind").GetString() == expected);
    }

    [Fact]
    public void NumericCodeCellIsRetainedForReviewWithoutGuessingZeros()
    {
        var row = Row(10, 0, 0, "样例术式", "样例术式", "08.20");
        row[4] = new XlsxCell(null, Number: 8.2);
        var snapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(Workbook([row])).Snapshot);
        Assert.Equal("8.2", snapshot.NodesById[10].CodeText);
        Assert.Contains(snapshot.ReviewIssuesByNode[10], i => i.Kind == Cm3IssueKind.NumericCodeCell);
    }

    [Theory]
    [InlineData("duplicate", "duplicateNodeId")]
    [InlineData("missing-parent", "missingParent")]
    [InlineData("cycle", "parentCycle")]
    [InlineData("level", "levelMismatch")]
    [InlineData("marker", "levelMarkerMismatch")]
    [InlineData("path", "pathMismatch")]
    [InlineData("headers", "invalidHeaders")]
    [InlineData("sheet", "missingSheet")]
    public void StructuralFailureIsNotAUsableSnapshot(string damage, string expected)
    {
        var root = Row(10, 0, 0, "样例术式", "样例术式", "08.20");
        var child = Row(41, 1, 10, "―独特分支", "样例术式$独特分支", "18.0");
        switch (damage)
        {
            case "duplicate": child[0] = new("10"); break;
            case "missing-parent": child[6] = new("777"); break;
            case "cycle": root[6] = new("41"); break;
            case "level": child[5] = new("0"); break;
            case "marker": child[3] = new("独特分支"); break;
            case "path": child[7] = new("伪造父词$独特分支"); break;
        }

        var path = Workbook([root, child], badHeaders: damage == "headers", badSheet: damage == "sheet");
        Assert.Null(Cm3IndexWorkbookLoader.Load(path).Snapshot);
        Assert.Equal(1, Inspect(["--cm3-inspect", "--index", path], out var json));
        var report = JsonDocument.Parse(json).RootElement;
        Assert.False(report.GetProperty("structurallyValid").GetBoolean());
        Assert.Contains(report.GetProperty("issues").EnumerateArray(), issue =>
            issue.GetProperty("kind").GetString() == expected);
    }

    [Fact]
    public void InspectStrictlyRejectsArgumentsAndDoesNotWriteAReportFile()
    {
        var path = Workbook([Row(10, 0, 0, "样例术式", "样例术式", "08.20")]);
        var output = FileAt("unapproved-target.json");
        var before = Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path)));
        Assert.Equal(2, Inspect(["--cm3-inspect"], out _));
        Assert.Equal(2, Inspect(["--cm3-inspect", "--index", path, "--output", output], out _));
        Assert.Equal(2, Inspect(["--cm3-inspect", "--index", path, "--import-phase2"], out _));
        Assert.Equal(0, Inspect(["--cm3-inspect", "--index", path], out var json));
        Assert.Equal(0, Inspect(["--cm3-inspect", "--index", path], out var sameJson));
        Assert.Equal(json, sameJson);
        Assert.Equal(before, Convert.ToHexString(SHA256.HashData(File.ReadAllBytes(path))));
        Assert.False(File.Exists(output));
    }

    private static bool IsIssue(JsonElement item, string kind, int row) =>
        item.GetProperty("kind").GetString() == kind && item.GetProperty("excelRow").GetInt32() == row;

    private static int Inspect(string[] args, out string text)
    {
        using var writer = new StringWriter();
        var exitCode = Cm3IndexInspect.Run(args, writer, TextWriter.Null);
        text = writer.ToString();
        return exitCode;
    }

    private string Workbook(IReadOnlyList<XlsxCell[]> rows, bool badHeaders = false, bool badSheet = false)
    {
        var path = FileAt("index.xlsx");
        var headers = (string[])Headers.Clone();
        if (badHeaders) headers[0] = "错列";
        SimpleXlsxWriter.WriteWorkbook(path, [new(badSheet ? "错误表" : "索引中英对照", headers,
            Enumerable.Repeat(22d, 9).ToArray(), rows)]);
        return path;
    }

    private static XlsxCell[] Row(int id, int level, int parent, string name, string path, string code, string state = "0") =>
        [new(id.ToString()), new(name + " " + code), new("Example " + code), new(name), new(code),
            new(level.ToString()), new(parent.ToString()), new(path), new(state)];

    public void Dispose()
    {
        if (File.Exists(FileAt("index.xlsx"))) File.Delete(FileAt("index.xlsx"));
        Directory.Delete(_directory);
    }
}
