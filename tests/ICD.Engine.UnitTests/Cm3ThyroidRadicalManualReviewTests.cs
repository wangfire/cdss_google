using System.Text.Json;
using ICD.Engine.Parsing.Cm3;

namespace ICD.Engine.UnitTests;

public sealed class Cm3ThyroidRadicalManualReviewTests
{
    private const string Reason = "ThyroidCancerRadicalExtentUnresolved";
    private const string OrganDiseaseName = "甲状腺癌";
    private const string RadicalName = "根治术";
    private const string SyntheticTitle = "左侧" + OrganDiseaseName + RadicalName;

    [Theory]
    [InlineData("")]
    [InlineData("左侧")]
    [InlineData("右")]
    public void RadicalThyroidTitleRequestsFourAuditsWithoutAddingScopeOrAccompanyingProcedures(string side)
    {
        var title = side + OrganDiseaseName + RadicalName;
        var source = "🧪合成词面\r\n手术名称：" + title;
        var op = Assert.Single(Assemble(source).Operations);
        Assert.Equal("TitleOnlyReview", op.Status);
        Assert.Equal(new[] { title }, op.MatchTexts);
        Assert.Single(op.Evidence);
        Assert.Empty(op.Actions);
        Assert.Empty(op.Targets);
        Assert.Empty(op.Approaches);
        Assert.Empty(op.Lateralities);
        Assert.Empty(op.Extents);
        var original = JsonSerializer.Serialize(op);

        AssertCue(Cm3OperationManualReview.Evaluate(source, op));
        Assert.Equal(original, JsonSerializer.Serialize(op));
    }

    [Fact]
    public void TheSameExactTitleRepeatedAtGenuineOffsetsRetainsOneCue()
    {
        var source = "手术名称：" + SyntheticTitle + "\n手术方式：" + SyntheticTitle;
        var op = Assert.Single(Assemble(source).Operations);
        Assert.Equal(2, op.Evidence.Length);
        Assert.Single(op.MatchTexts);
        AssertCue(Cm3OperationManualReview.Evaluate(source, op));
    }

    [Theory]
    [InlineData("右侧腓总神经探查术")]
    [InlineData("左侧股动脉修补术")]
    [InlineData("中央区淋巴结清扫术")]
    [InlineData("甲状腺癌前哨淋巴结切除术")]
    [InlineData("甲状腺癌根治性颈淋巴结清扫术")]
    [InlineData("甲状旁腺切除术")]
    [InlineData("甲状腺活检术")]
    [InlineData("肝癌根治术")]
    public void IndependentlyNamedNeighbourRemainsSeparateAndDoesNotExcludeTheReviewQuestion(string sibling)
    {
        var source = "手术名称：" + SyntheticTitle + "＋" + sibling;
        var ops = Assemble(source).Operations;
        Assert.Collection(ops,
            title => AssertCue(Cm3OperationManualReview.Evaluate(source, title)),
            other => Assert.NotEqual(Reason, Cm3OperationManualReview.Evaluate(source, other)?.Reason));
    }

    [Theory]
    [InlineData("左侧甲状腺切除术")]
    [InlineData("甲状腺右叶次全切除术")]
    [InlineData("甲状腺腺叶切除术")]
    [InlineData("切除右侧甲状腺峡部")]
    [InlineData("全甲状腺切除术")]
    [InlineData("甲状腺全切术")]
    [InlineData("甲状腺近全切除术")]
    [InlineData("甲状腺癌根治性切除术")]
    [InlineData("改良根治术")]
    [InlineData("部分切除术")]
    public void CompetingSameGlandOrUndefinedResectionTitleCannotBeRepresentedAsAnIsolatedExtentQuestion(string sibling)
    {
        var source = "手术名称：" + SyntheticTitle + "＋" + sibling;
        Assert.All(Assemble(source).Operations, op =>
            Assert.NotEqual(Reason, Cm3OperationManualReview.Evaluate(source, op)?.Reason));
    }

    [Theory]
    [InlineData("双侧甲状腺癌根治术")]
    [InlineData("左右甲状腺癌根治术")]
    [InlineData("（左侧）甲状腺癌根治术")]
    [InlineData("甲状腺左叶癌根治术")]
    [InlineData("左侧甲状腺恶性肿瘤根治术")]
    [InlineData("左侧甲状腺癌改良根治术")]
    [InlineData("左侧甲状腺癌根治性切除术")]
    [InlineData("甲状腺癌甲状腺全切术")]
    [InlineData("左侧甲状腺癌根治术并颈清扫术")]
    [InlineData("拟行左侧甲状腺癌根治术")]
    [InlineData("未行左侧甲状腺癌根治术")]
    [InlineData("既往左侧甲状腺癌根治术")]
    [InlineData("左侧甲状腺癌根治术或切除术")]
    public void TitleModifiersDifferentWordingAndAssessmentAssertionsAreNotGeneralised(string title)
    {
        var source = "手术名称：" + title;
        Assert.All(Assemble(source).Operations, op =>
            Assert.NotEqual(Reason, Cm3OperationManualReview.Evaluate(source, op)?.Reason));
    }

    [Fact]
    public void SeparatelyObservedBodyWordsAndPathologyAreNotBoundIntoTheTitleOrItsExtent()
    {
        var source = "手术名称：" + SyntheticTitle +
            "\n手术经过：切除右侧甲状腺叶；切断甲状腺峡部。\n手术评估：病理仍需复核。";
        var actual = Assemble(source);
        var anchor = Assert.Single(actual.Operations, op => op.Status == "TitleOnlyReview");
        Assert.Single(anchor.Evidence);
        AssertCue(Cm3OperationManualReview.Evaluate(source, anchor));
        Assert.All(actual.Operations.Where(op => op != anchor),
            independent => Assert.NotEqual(Reason, Cm3OperationManualReview.Evaluate(source, independent)?.Reason));
    }

    [Fact]
    public void NonStrictMetadataInventedTitleOrOmittedEvidenceIsNotEnough()
    {
        var source = "🧪\r\n手术名称：" + SyntheticTitle + "\r\n手术方式：" + SyntheticTitle;
        var title = Assert.Single(Assemble(source).Operations);
        AssertCue(Cm3OperationManualReview.Evaluate(source, title));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, title with { Status = "ConflictReview" }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, title with { Status = "BodySupportedReview" }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, title with { MatchTexts = [] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, title with { MatchTexts = [RadicalName] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, title with { Actions = ["切除"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, title with { Targets = ["甲状腺"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, title with { Lateralities = ["左侧"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, title with { Approaches = ["经口"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, title with { Extents = ["全部"] }));
        var first = title.Evidence[0];
        Assert.Null(Cm3OperationManualReview.Evaluate(source, title with { Evidence = [first] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, title with { Evidence = [first, first] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, title with { Evidence = [first with { Start = first.Start - 1 }, title.Evidence[1]] }));
        var onlyBody = "手术经过：" + SyntheticTitle;
        Assert.Null(Cm3OperationManualReview.Evaluate(onlyBody, title with
            { Evidence = [first with { Start = onlyBody.IndexOf(SyntheticTitle, StringComparison.Ordinal) }] }));
    }

    private static Cm3OperationAssembly Assemble(string source) => Cm3OperationAssembler.Assemble(source,
        Cm3TitleEvidenceExtractor.Extract(source), Cm3BodyEvidenceExtractor.Extract(source));

    private static void AssertCue(Cm3ManualReviewCue? cue)
    {
        Assert.NotNull(cue);
        Assert.Equal(Reason, cue.Reason);
        Assert.Equal("TitleOnlyNoBoundBodyEvidence", cue.EvidenceScope);
        Assert.Equal(new[] { "PerformedProcedure", "ThyroidResectionExtent", "PathologyBasis",
            "LymphNodeDissectionDocumentation" }, cue.RequiredChecks);
        Assert.Equal(3, JsonSerializer.SerializeToElement(cue).EnumerateObject().Count());
    }
}
