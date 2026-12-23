using System.Text.Json;
using ICD.Engine.Parsing.Cm3;

namespace ICD.Engine.UnitTests;

public sealed class Cm3LimbHematomaManualReviewTests
{
    private const string Reason = "LimbHematomaClearanceDrainageUnresolved";
    private const string SyntheticTitle = "（左前臂）血肿清除引流术";

    [Theory]
    [InlineData("（左前臂）血肿清除引流术")]
    [InlineData("(右侧上臂)血肿清除引流术")]
    [InlineData("（右侧大腿）血肿清除引流术")]
    [InlineData("(左小腿)血肿清除引流术")]
    public void ExactLimbTitleProvidesOneReviewQuestionNotTwoClaimedOperations(string title)
    {
        var source = "🧪合成术语\r\n手术名称：" + title;
        var op = Single(source);
        Assert.Equal("TitleOnlyReview", op.Status);
        Assert.Equal(new[] { title }, op.MatchTexts);
        Assert.Single(op.Evidence);
        var before = JsonSerializer.Serialize(op);
        Assert.Empty(op.Actions);
        Assert.Empty(op.Targets);
        Assert.Empty(op.Approaches);
        Assert.Empty(op.Lateralities);
        Assert.Empty(op.Extents);

        AssertCue(Cm3OperationManualReview.Evaluate(source, op));
        Assert.Equal(before, JsonSerializer.Serialize(op));
    }

    [Fact]
    public void IdenticalOriginalTitleInBothFieldsDoesNotDuplicateTheCueOrAnyProcedure()
    {
        var source = "手术名称：" + SyntheticTitle + "\n手术方式：" + SyntheticTitle;
        var op = Single(source);
        Assert.Equal(2, op.Evidence.Length);
        Assert.Single(op.MatchTexts);
        AssertCue(Cm3OperationManualReview.Evaluate(source, op));
    }

    [Fact]
    public void UnboundDrainageAndIndependentBodyWorkDoNotConfirmThisTitleOrItsTissuePlane()
    {
        var source = "手术名称：" + SyntheticTitle + "\n手术经过：置入引流管；切除阑尾。";
        Assert.Collection(Assemble(source).Operations,
            title =>
            {
                Assert.Equal("TitleOnlyReview", title.Status);
                Assert.Single(title.Evidence);
                AssertCue(Cm3OperationManualReview.Evaluate(source, title));
            },
            body =>
            {
                Assert.Equal("BodyOnlyReview", body.Status);
                Assert.Null(Cm3OperationManualReview.Evaluate(source, body));
            });
    }

    [Theory]
    [InlineData("（前臂）血肿清除引流术")]
    [InlineData("（左侧）血肿清除引流术")]
    [InlineData("（双侧大腿）血肿清除引流术")]
    [InlineData("（左右大腿）血肿清除引流术")]
    [InlineData("（左侧颞叶）血肿清除引流术")]
    [InlineData("（右侧腹股沟区）血肿清除引流术")]
    [InlineData("（右侧前臂皮下）血肿清除引流术")]
    [InlineData("（左侧大腿筋膜下）血肿清除引流术")]
    [InlineData("（左上臂肌内）血肿清除引流术")]
    [InlineData("（右侧前臂）深部血肿清除引流术")]
    [InlineData("（右前臂）血肿引流术")]
    [InlineData("（左前臂）血肿清除术")]
    [InlineData("（右上臂）血肿切开引流术")]
    [InlineData("（左前臂）血肿清除及引流术")]
    [InlineData("（左前臂）血肿清除术＋引流术")]
    [InlineData("（右前臂）血肿清除引流管置入术")]
    [InlineData("（左前臂）积液清除引流术")]
    [InlineData("（左前臂）脓肿清除引流术")]
    [InlineData("（右前臂)血肿清除引流术")]
    [InlineData("（左侧前臂、右侧小腿）血肿清除引流术")]
    [InlineData("右侧前臂血肿清除引流术")]
    [InlineData("拟行（右前臂）血肿清除引流术")]
    [InlineData("未行（右前臂）血肿清除引流术")]
    [InlineData("既往（右前臂）血肿清除引流术")]
    [InlineData("（右前臂）血肿清除引流")]
    public void UnclearRegionDifferentObjectDifferentActionExplicitPlaneOrNonAtomicTitleIsNotThisCue(string title)
    {
        var source = "手术名称：" + title;
        Assert.All(Assemble(source).Operations, op =>
            Assert.NotEqual(Reason, Cm3OperationManualReview.Evaluate(source, op)?.Reason));
    }

    [Theory]
    [InlineData("＋鼻甲成形术")]
    [InlineData("＋（右前臂）血肿清除引流术")]
    [InlineData("或引流术")]
    [InlineData("\n手术方式：（右侧上臂）血肿清除引流术")]
    public void DistinctOrCompetingTitleCannotBorrowTheCompleteLimbName(string suffix)
    {
        var source = "手术名称：" + SyntheticTitle + suffix;
        Assert.All(Assemble(source).Operations, op =>
            Assert.NotEqual(Reason, Cm3OperationManualReview.Evaluate(source, op)?.Reason));
    }

    [Fact]
    public void NonStrictMetadataFakeOffsetsOrAnOtherwiseEqualBodySubstringCannotSupplyTheCue()
    {
        var source = "🧪\r\n手术名称：" + SyntheticTitle;
        var op = Single(source);
        AssertCue(Cm3OperationManualReview.Evaluate(source, op));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Status = "ConflictReview" }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Status = "BodySupportedReview" }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Actions = ["清除", "引流"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Targets = ["前臂"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Approaches = ["切开"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Lateralities = ["左"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Extents = ["部分"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { MatchTexts = [] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { MatchTexts = ["血肿清除引流术"] }));
        var claim = Assert.Single(op.Evidence);
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Evidence = [claim, claim] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Evidence = [claim with { Start = claim.Start - 1 }] }));
        var body = "手术经过：" + SyntheticTitle;
        Assert.Null(Cm3OperationManualReview.Evaluate(body,
            op with { Evidence = [claim with { Start = body.IndexOf(SyntheticTitle, StringComparison.Ordinal) }] }));
    }

    private static Cm3OperationAssembly Assemble(string source) => Cm3OperationAssembler.Assemble(source,
        Cm3TitleEvidenceExtractor.Extract(source), Cm3BodyEvidenceExtractor.Extract(source));

    private static Cm3OperationHypothesis Single(string source) => Assert.Single(Assemble(source).Operations);

    private static void AssertCue(Cm3ManualReviewCue? cue)
    {
        Assert.NotNull(cue);
        Assert.Equal(Reason, cue.Reason);
        Assert.Equal("TitleOnlyNoBoundBodyEvidence", cue.EvidenceScope);
        Assert.Equal(new[] { "PerformedProcedure", "HematomaCompartment", "HematomaTreatmentAction",
            "SeparateProcedureDocumentation" }, cue.RequiredChecks);
        Assert.Equal(3, JsonSerializer.SerializeToElement(cue).EnumerateObject().Count());
    }
}
