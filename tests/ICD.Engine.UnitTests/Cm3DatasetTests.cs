using ICD.Engine.ImportCli.Cm3;

namespace ICD.Engine.UnitTests;

public sealed class Cm3DatasetTests
{
    private static readonly Cm3Record Record = new("A1", "R1", "  术前\r\n取材", "S1", "P1");
    private static readonly Cm3Expected Expected = new("取材", ["01.02"], 6, 2, [[1, 2]]);
    private static readonly Cm3Operation Operation = new("取材", [new("01.02", [1, 2], 3)], 6, 2);
    private static readonly Cm3Label Label = new("R1", [Expected]);
    private static readonly Cm3Prediction Prediction = new("R1", [Operation]);

    [Fact]
    public void Validate_UsesRecordIdAndOriginalOffsets_AndAllowsRepeatedProcedures()
    {
        // 两场同术及重复文书可以留在同组内，人工标注和预测的顺序、编码均不影响配对。
        var second = Record with { RecordId = "R2", SessionId = "S2", Text = "取材" };
        Cm3Dataset.Validate([Record, second],
            [new("R2", [new("取材", ["01.02"], 0, 2)]), Label],
            [Prediction with { Operations = [Operation with { Candidates = [new("01.03")] }] },
                new("R2", [new("取材", [], 0, 2, Complete: false)])]);
        Cm3Dataset.Validate([Record, second with { Text = Record.Text }],
            [Label, Label with { RecordId = "R2" }], [Prediction, Prediction with { RecordId = "R2" }]);
    }

    [Fact]
    public void Validate_EmptyArraysAreExplicitAbstentions_NotMissingFields()
    {
        Cm3Dataset.Validate([Record], [new("R1", [])], [new("R1", [])]);
        Cm3Dataset.Validate([Record], [new("R1", [new("取材", [], Paths: [], Performed: false)])],
            [new("R1", [new("取材", [])])]);
        RejectLabel(new("R1", null!));
        RejectLabel(new("R1", [new("取材", null!)]));
        RejectPrediction(new("R1", null!));
        RejectPrediction(new("R1", [new("取材", null!)]));
    }

    [Fact]
    public void Validate_RejectsMissingDuplicateExtraOrMalformedRows_WithoutEchoingInput()
    {
        Assert.Throws<InvalidDataException>(() => Cm3Dataset.Validate([], [], []));
        foreach (var invalid in new Cm3Record[] { null!, Record with { AdmissionId = " " },
                     Record with { RecordId = "" }, Record with { Text = "\r\n" } })
            Assert.Throws<InvalidDataException>(() => Cm3Dataset.Validate([invalid], [Label], [Prediction]));
        Assert.Throws<InvalidDataException>(() => Cm3Dataset.Validate([Record, Record], [Label], [Prediction]));
        foreach (var rows in new Cm3Label[][] { [], [null!], [Label, Label], [Label with { RecordId = "R2" }],
                     [Label, Label with { RecordId = "R2" }] })
            Assert.Throws<InvalidDataException>(() => Cm3Dataset.Validate([Record], rows, [Prediction]));
        foreach (var rows in new Cm3Prediction[][] { [], [null!], [Prediction, Prediction],
                     [Prediction with { RecordId = "R2" }], [Prediction, Prediction with { RecordId = "R2" }] })
            Assert.Throws<InvalidDataException>(() => Cm3Dataset.Validate([Record], [Label], rows));
        var error = Assert.Throws<InvalidDataException>(() =>
            Cm3Dataset.Validate([Record], [Label with { Split = Record.Text }], [Prediction]));
        Assert.DoesNotContain(Record.Text, error.Message);
    }

    [Fact]
    public void Validate_RejectsDuplicateKeysEvenWhenCountsAgree()
    {
        // 仅检查数组长度会把重复的第一份当成第二份，导致漏项无法被发现。
        var second = Record with { RecordId = "R2" };
        var label2 = Label with { RecordId = "R2" };
        var prediction2 = Prediction with { RecordId = "R2" };
        Assert.Throws<InvalidDataException>(() =>
            Cm3Dataset.Validate([Record, second], [Label, Label], [Prediction, prediction2]));
        Assert.Throws<InvalidDataException>(() =>
            Cm3Dataset.Validate([Record, second], [Label, label2], [Prediction, Prediction]));
    }

    [Fact]
    public void Validate_RejectsCrossSplitPatientAdmissionOrIdenticalDocument()
    {
        var other = new Cm3Record("A2", "R2", "另一份记录", PatientId: "P2");
        void Check(Cm3Record record) => Cm3Dataset.Validate([Record, record],
            [Label, new("R2", [], "test")], [new("R2", []), Prediction]);
        Check(other);
        Check(other with { PatientId = null });
        Assert.Throws<InvalidDataException>(() => Check(other with { PatientId = "P1" }));
        Assert.Throws<InvalidDataException>(() => Check(other with { AdmissionId = "A1" }));
        Assert.Throws<InvalidDataException>(() => Check(other with { Text = Record.Text }));
    }

    [Fact]
    public void Validate_CodesScopeRequiresOneDistinctCodePerItem_WithoutPath()
    {
        var codes = new Cm3Label("R1", [new("", ["01.02"]), new("", ["01.03"])], Scope: "codes");
        Cm3Dataset.Validate([Record], [codes], [Prediction]);
        foreach (var invalid in new Cm3Expected[] { new("", []), new("", ["01.02", "01.03"]),
                     new("", ["01.02"], Performed: false), Expected })
            RejectLabel(codes with { Operations = [invalid] });
        RejectLabel(codes with { Operations = [codes.Operations[0], codes.Operations[0]] });
        RejectLabel(Label with { Scope = "other" });
    }

    [Theory]
    [InlineData(null, 1)]
    [InlineData(0, null)]
    [InlineData(-1, 1)]
    [InlineData(0, 0)]
    [InlineData(7, 2)]
    [InlineData(1, int.MaxValue)]
    public void Validate_RejectsInvalidSpansInEitherFile(int? start, int? length)
    {
        RejectLabel(new("R1", [Expected with { Start = start, Length = length }]));
        RejectPrediction(new("R1", [Operation with { Start = start, Length = length }]));
    }

    [Fact]
    public void Validate_RejectsMissingNamesCodesAndInvalidNodes()
    {
        foreach (var invalid in new Cm3Expected[] { null!, new(" ", []), new("取材", [" "]),
                     new("取材", [], Paths: [[]]), new("取材", [], Paths: [[1, 0]]) })
            RejectLabel(new("R1", [invalid]));
        RejectPrediction(new("R1", [null!]));
        RejectPrediction(new("R1", [new("", [])]));
        foreach (var invalid in new Cm3Candidate[] { null!, new(" "), new("01.02", []),
                     new("01.02", [-1]), new("01.02", SourceRow: 0) })
            RejectPrediction(new("R1", [new("取材", [invalid])]));
    }

    [Fact]
    public void Profile_CountsRepeatedCopiesAndUsesUtf16MedianAndNearestRankP95()
    {
        // 一共 20 份，前两份相同，长度中位数为 10.5，P95 是第 19 份。
        var rows = Enumerable.Range(1, 20)
            .Select(i => new Cm3Record(i == 2 ? "1" : i.ToString(), $"R{i}",
                i == 2 ? "术" : new string('术', i), i == 1 ? "S1" : null)).ToArray();
        var stats = Cm3Dataset.Profile(rows);
        Assert.Equal("20", stats["样本数"]);
        Assert.Equal("19", stats["住院数"]);
        Assert.Equal("1", stats["有明确场次的记录数"]);
        Assert.Equal("1", stats["同住院多份的住院数"]);
        Assert.Equal("1", stats["完全重复文书数"]);
        Assert.Equal("10.5", stats["文本长度中位数"]);
        Assert.Equal("19", stats["文本长度P95"]);
        Assert.Equal("20", stats["文本长度最大值"]);
        Assert.Equal("8", Cm3Dataset.Profile([Record])["文本长度中位数"]);
        Assert.Throws<InvalidDataException>(() => Cm3Dataset.Profile([]));
    }

    private static void RejectLabel(Cm3Label label) =>
        Assert.Throws<InvalidDataException>(() => Cm3Dataset.Validate([Record], [label], [Prediction]));

    private static void RejectPrediction(Cm3Prediction prediction) =>
        Assert.Throws<InvalidDataException>(() => Cm3Dataset.Validate([Record], [Label], [prediction]));
}
