using FluentAssertions;
using ICD.Engine.ImportCli.Cm3;

namespace ICD.Engine.UnitTests;

/// <summary>人工构造预测，独立验证评分口径，不从匹配引擎生成预期。</summary>
public sealed class Cm3ScoringTests
{
    private static Cm3Result ScoreOne(string text, Cm3Expected[] expected, Cm3Operation[] predicted,
        string scope = "operations", string? version = "CM3")
        => Cm3Scorer.Score(
            [new Cm3Record("A", "R", text)],
            [new Cm3Label("R", expected, Scope: scope, Version: version)],
            [new Cm3Prediction("R", predicted)]);

    [Fact]
    public void AlternativesNeedAnUnambiguousPathBinding()
    {
        // 多个许可码若给出路径，必须一一对应，否则无法确认具体哪个码的父链成立。
        Assert.Throws<InvalidDataException>(() => ScoreOne("操作",
            [new("操作", ["01.2", "02.1"], Paths: [[1], [2], [3]])], [new("操作", [new("01.2", [3])])]));
    }

    [Fact]
    public void SameNameCancelledAndCompleted_MustNotTakeEvidenceFromCancelledSpan()
    {
        var result = ScoreOne("未行甲术。后行甲术",
            [new("甲术", [], 2, 2, Performed:false), new("甲术", ["01.2"], 7, 2)],
            [new("甲术", [new("01.2")], 2, 2)]);
        result.Should().BeEquivalentTo(new { Matched = 0, Extra = 1, Missed = 1, Correct = 0 });
    }

    [Fact]
    public void SameNameWithoutEvidence_IsMarkedForAdjudication()
    {
        var result = ScoreOne("甲术与甲术", [new("甲术", ["01.2"]), new("甲术", ["02.1"])],
            [new("甲术", [new("02.1")]), new("甲术", [new("01.2")])]);
        Assert.Equal(0, result.EvaluableRecords);
        Assert.Equal(0, result.Comparable);
        Assert.Contains(result.Details, d => d.Outcome == "配对待核");
    }

    [Fact]
    public void SameCodeInTwoSessions_MissingOneCountsAsHalfRecall()
    {
        // 同一次住院，两个场次。故意调换预测顺序，避免按行对应或按住院编码去重。
        var result = Cm3Scorer.Score(
            [new("A", "R1", "首次肝活检", "S1"), new("A", "R2", "再次肝活检", "S2")],
            [new("R1", [new("肝活检", ["50.11"])], Version: "CM3"),
             new("R2", [new("肝活检", ["50.11"])], Version: "CM3")],
            [new("R2", []), new("R1", [new("肝活检", [new("50.11")])])]);

        result.Should().BeEquivalentTo(new
        {
            Expected = 2, Predicted = 1, Matched = 1, Missed = 1, Extra = 0,
            Comparable = 2, Correct = 1, AnyHit = 1, ExactRecords = 1, EvaluableRecords = 2
        });
    }

    [Fact]
    public void SixthCandidate_IsNeitherTopFiveNorDefinite()
    {
        var result = ScoreOne("肝活检", [new("肝活检", ["50.14"])],
            [new("肝活检", [new("50.11"), new("50.12"), new("50.13"),
                new("50.19"), new("50.10"), new("50.14")])]);

        result.Should().BeEquivalentTo(new
        {
            Matched = 1, Top1 = 0, Top5 = 0, AnyHit = 1, Definite = 0, Correct = 0, ExactRecords = 0
        });
    }

    [Fact]
    public void RightCodeWithWrongParent_DoesNotPassPathCheck()
    {
        // 末级相同，父节点错了一层，编码与路径应独立计分。
        var result = ScoreOne("腹腔镜下胆囊部分切除术",
            [new("胆囊部分切除术", ["51.24"], Paths: [[2695, 2696, 2697]])],
            [new("胆囊部分切除术", [new("51.24", [2695, 2698, 2697])])]);

        result.Should().BeEquivalentTo(new { Correct = 1, PathTotal = 1, PathHit = 0 });
    }

    [Fact]
    public void RightPathOnWrongCode_CannotBorrowCodeFromAnotherCandidate()
    {
        var result = ScoreOne("胆囊部分切除术",
            [new("胆囊部分切除术", ["51.24"], Paths: [[2695, 2696, 2697]])],
            [new("胆囊部分切除术", [new("51.23", [2695, 2696, 2697]), new("51.24", [2695])])]);

        result.Should().BeEquivalentTo(new { Top1 = 0, Top5 = 1, AnyHit = 1, PathTotal = 1, PathHit = 0 });
    }

    [Fact]
    public void MultiplePathsForSameCode_CountAsOneDefiniteResult()
    {
        var result = ScoreOne("肝活检",
            [new("肝活检", ["50.11"], Paths: [[5294, 5366]])],
            [new("肝活检", [new("50.11", [5294, 5366, 5367]), new("50.11", [5294, 5366])])]);

        result.Should().BeEquivalentTo(new { Definite = 1, Correct = 1, PathTotal = 1, PathHit = 1 });
    }

    [Fact]
    public void BodyOnlyOperation_RemainsInRecallDenominator()
    {
        var result = ScoreOne("手术名称：胆囊切除术\n手术经过：完成胆囊切除术，另行肝活检。",
            [new("胆囊切除术", ["51.22"]), new("肝活检", ["50.11"], Paths: [[5294, 5366]])],
            [new("胆囊切除术", [new("51.22")])]);

        result.Should().BeEquivalentTo(new
        {
            Expected = 2, Matched = 1, Missed = 1, Comparable = 2, AnyHit = 1,
            PathTotal = 1, PathHit = 0, ExactRecords = 0
        });
    }

    [Fact]
    public void CancelledProcedurePredictedAsPerformed_IsExtra()
    {
        var result = ScoreOne("完成胆囊切除术，拟行肝活检，最终未行。",
            [new("胆囊切除术", ["51.22"]), new("肝活检", [], Performed: false)],
            [new("胆囊切除术", [new("51.22")]), new("肝活检", [new("50.11")])]);

        result.Should().BeEquivalentTo(new
        {
            Expected = 1, Predicted = 2, Matched = 1, Extra = 1, Comparable = 1, ExactRecords = 0
        });
    }

    [Fact]
    public void RepeatedName_UsesEvidenceOffsetsInsteadOfCodeOrOrder()
    {
        // 两处肝活检顺序颠倒且编码互换。按编码或数组顺序配对会虚报两项全对。
        var result = ScoreOne("腹腔镜下肝活检；经皮肝活检",
            [new("肝活检", ["50.14"], 4, 3), new("肝活检", ["50.11"], 10, 3)],
            [new("肝活检", [new("50.14")], 10, 3), new("肝活检", [new("50.11")], 4, 3)]);

        result.Should().BeEquivalentTo(new { Matched = 2, Comparable = 2, Correct = 0, AnyHit = 0 });
    }

    [Fact]
    public void IncompleteSearch_SingleCandidateStillNeedsReview()
    {
        var result = ScoreOne("肝活检", [new("肝活检", ["50.11"])],
            [new("肝活检", [new("50.11")], Reason: "访问节点达到上限", Complete: false)]);

        result.Should().BeEquivalentTo(new { Definite = 0, Correct = 0, ExactRecords = 0 });
    }

    [Fact]
    public void DuplicatePrediction_CannotEarnTwoHitsForOneOperation()
    {
        // 标题和正文重复描述一次操作，预测若未合并，后者应为多报。
        var result = ScoreOne("手术名称：肝活检\n手术经过：肝活检",
            [new("肝活检", ["50.11"], 5, 3)],
            [new("肝活检", [new("50.11")], 5, 3), new("肝活检", [new("50.11")], 14, 3)]);

        result.Should().BeEquivalentTo(new
        {
            Expected = 1, Predicted = 2, Matched = 1, Extra = 1, AnyHit = 1, ExactRecords = 0
        });
    }

    [Fact]
    public void MultipleAllowedCodes_AreAlternativesForOneOperation()
    {
        var result = ScoreOne("操作甲", [new("操作甲", ["82.56", "82.79"])],
            [new("操作甲", [new("82.79")])]);

        result.Should().BeEquivalentTo(new { Comparable = 1, Correct = 1, AnyHit = 1, ExactRecords = 1 });
    }

    [Fact]
    public void CodeListOnly_DoesNotSupplyOperationOrPathLabels()
    {
        // 仅有记录级去重清单，两处均返回同一码也只能覆盖一项。
        var result = ScoreOne("首次肝活检。再次肝活检。",
            [new("", ["50.11"])],
            [new("肝活检", [new("50.11")], 2, 3), new("肝活检", [new("50.11")], 8, 3)],
            scope: "codes");

        Assert.Equal("50.11", Assert.Single(Assert.Single(result.Details).Actual!.Candidates).Code);
        result.Should().BeEquivalentTo(new
        {
            Expected = 0, Matched = 0, Missed = 0, Extra = 0, Comparable = 1, AnyHit = 1, PathTotal = 0
        });
    }

    [Theory]
    [InlineData(null)]
    [InlineData("未经核对的院内版")]
    public void UnverifiedVersion_ExcludesCodesButKeepsExtraction(string? version)
    {
        var result = ScoreOne("肝活检", [new("肝活检", ["50.11"])],
            [new("肝活检", [new("50.11")])], version: version);

        result.Should().BeEquivalentTo(new
        {
            Expected = 1, Matched = 1, Comparable = 0, Correct = 0, AnyHit = 0, EvaluableRecords = 0
        });
    }
}
