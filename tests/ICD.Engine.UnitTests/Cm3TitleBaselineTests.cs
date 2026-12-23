using ICD.Engine.ImportCli;
using ICD.Engine.ImportCli.Cm3;

namespace ICD.Engine.UnitTests;

public sealed class Cm3TitleBaselineTests
{
    private static readonly string[] Headers =
        ["序号", "索引原始名称", "索引原始英文名称", "索引名称", "索引编码", "索引级别", "父节点", "完整索引名称", "主导词状态"];

    // 用独立小表验证对照规则，避免把本地整表或患者记录作为单元测试的前置条件。
    private static readonly Lazy<Cm3TitleBaseline> Baseline = new(() => Load(Headers));

    [Fact]
    public void Load_RejectsReorderedHeaders()
    {
        var headers = Headers.ToArray();
        (headers[3], headers[4]) = (headers[4], headers[3]);
        Assert.Throws<InvalidDataException>(() => Load(headers));
    }

    [Fact]
    public void Load_RejectsSameHeadersOnWrongSheet()
    {
        Assert.Throws<InvalidDataException>(() => Load(Headers, "其他索引"));
    }

    [Fact]
    public void Predict_OnlyUsesTitleAndPreservesOriginalOffsetsAndCodeText()
    {
        const string text = "记录📄\r\n  手术名称： 睑切除术 ＋ 泪腺切开术\r\n手术经过：行胆囊缝合术。";
        var result = Predict(text);
        Assert.Equal("R1", result.RecordId);
        Assert.Equal(13, Baseline.Value.NodeCount);
        Assert.Collection(result.Operations,
            op => Check(op, "睑切除术", "08.20", 2),
            op => Check(op, "泪腺切开术", "09.0", 3));

        void Check(Cm3Operation op, string name, string code, int row)
        {
            Assert.Equal(name, op.Name);
            Assert.Equal(text.IndexOf(name, StringComparison.Ordinal), op.Start);
            Assert.Equal(name.Length, op.Length);
            var candidate = Assert.Single(op.Candidates);
            Assert.Equal(code, candidate.Code);
            Assert.Equal(row, candidate.SourceRow);
            Assert.Null(candidate.Path);
        }
    }

    [Theory]
    [InlineData("术式:胆囊缝合术")]
    [InlineData("手术方式：胆囊缝合术")]
    [InlineData("【手术名称】胆囊缝合术")]
    public void Predict_RecognizesExplicitTitleFields(string text)
    {
        var operation = Assert.Single(Predict(text).Operations);
        Assert.Equal("51.91", Assert.Single(operation.Candidates).Code);
    }

    [Theory]
    [InlineData("手术经过：行胆囊缝合术")]
    [InlineData("拟行手术名称：胆囊缝合术")]
    [InlineData("手术名称：拟行睑切除术+泪腺切开术")]
    [InlineData("手术名称：未行胆囊缝合术")]
    [InlineData("手术名称：胆囊缝合术（取消）")]
    [InlineData("手术名称：睑切除术\n术式：泪腺切开术")]
    [InlineData("手术名称：睑切除术；手术经过：探查＋泪腺切开术")]
    [InlineData("手术名称：\n胆囊缝合术")]
    public void Predict_AbstainsForMissingUnperformedOrMultipleTitles(string text)
    {
        var result = Predict(text);
        Assert.Empty(result.Operations);
        Assert.False(string.IsNullOrWhiteSpace(result.Reason));
    }

    [Theory]
    [InlineData("同名术")]
    [InlineData("仅子项术")]
    [InlineData("转引术―见 睑切除术")]
    [InlineData("省略术―省略编码")]
    [InlineData("范围术")]
    [InlineData("组合术")]
    [InlineData("中文冲突术")]
    [InlineData("英文冲突术")]
    [InlineData("原文仅有术")]
    [InlineData("未知术")]
    [InlineData("未知术（睑切除术＋泪腺切开术）")]
    public void Predict_KeepsUnresolvedTitleWithoutInferringCode(string name)
    {
        var op = Assert.Single(Predict("手术名：" + name).Operations);
        Assert.Equal(name, op.Name);
        Assert.Empty(op.Candidates);
        Assert.False(string.IsNullOrWhiteSpace(op.Reason));
    }

    private static Cm3Prediction Predict(string text) =>
        Baseline.Value.Predict(new Cm3Record("A1", "R1", text));

    private static Cm3TitleBaseline Load(string[] headers, string sheetName = "索引中英对照")
    {
        var path = Path.Combine(Path.GetTempPath(), $"{Guid.NewGuid():N}.xlsx");
        try
        {
            // 原始中英文列与编码列应相互核对，歧义行故意保留错误或不完整的 E 列。
            XlsxCell[][] rows =
            [
                Row(1, "睑切除术", "08.20"),
                Row(2, "泪腺切开术", "09.0"),
                Row(3, "胆囊缝合术", "51.91"),
                Row(4, "同名术", "11.11"),
                Row(5, "―同名术", "22.22", parent: 3),
                Row(6, "―仅子项术", "33.33", parent: 3),
                Row(7, "转引术―见 睑切除术", "08.20"),
                Row(8, "省略术―省略编码", "11.11"),
                Row(9, "范围术", "89.49", zh: "89.45- 89.49"),
                Row(10, "组合术", "11.11", zh: "11.11[22.22]"),
                Row(11, "中文冲突术", "11.11", zh: "22.22"),
                Row(12, "英文冲突术", "11.11", en: "33.33"),
                Row(13, "原文仅有术", "11.11")
            ];
            // B、C 有原文但 D 缺失，仍须计入节点，不能从原文回填术名出码。
            rows[^1][3] = new XlsxCell("");
            SimpleXlsxWriter.WriteWorkbook(path,
                [new XlsxSheetSpec(sheetName, headers, Enumerable.Repeat(18d, headers.Length).ToArray(), rows)]);
            return Cm3TitleBaseline.Load(path);
        }
        finally
        {
            File.Delete(path);
        }
    }

    private static XlsxCell[] Row(int id, string name, string code, int parent = 0, string? zh = null, string? en = null) =>
    [
        new(null, id), new($"{name} {zh ?? code}"), new($"Procedure {en ?? code}"), new(name), new(code),
        new(null, parent == 0 ? 0 : 1), new(null, parent), new(parent == 0 ? name : "胆囊缝合术$" + name[1..]), new(null, 0)
    ];
}
