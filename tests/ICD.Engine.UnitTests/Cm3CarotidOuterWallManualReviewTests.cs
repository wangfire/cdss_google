using System.Text.Json;
using ICD.Engine.Parsing.Cm3;

namespace ICD.Engine.UnitTests;

public sealed class Cm3CarotidOuterWallManualReviewTests
{
    private const string Reason = "CarotidOuterWallProcedureUnresolved";
    private const string VesselWall = "颈总动脉外膜";
    private const string Action = "剥脱";
    private const string SyntheticTitle = "左" + VesselWall + Action + "术";

    [Theory]
    [InlineData("左")]
    [InlineData("右")]
    [InlineData("左侧")]
    [InlineData("右侧")]
    public void ClosedOriginalTitleAsksForActualProcedureVesselLayerAndActionWithoutChangingItsLiteralScope(string side)
    {
        var title = side + VesselWall + Action + "术";
        var source = "🧪合成词面\r\n手术名称：" + title;
        var op = Assert.Single(Assemble(source).Operations);
        Assert.Equal("TitleOnlyReview", op.Status);
        Assert.Equal(new[] { title }, op.MatchTexts);
        Assert.Equal(new[] { Action }, op.Actions);
        Assert.Equal(new[] { VesselWall }, op.Targets);
        Assert.Equal(new[] { side }, op.Lateralities);
        Assert.Empty(op.Approaches);
        Assert.Empty(op.Extents);
        var before = JsonSerializer.Serialize(op);
        AssertCue(Cm3OperationManualReview.Evaluate(source, op));
        Assert.Equal(before, JsonSerializer.Serialize(op));
    }

    [Fact]
    public void RepeatedOriginalTitleInBothFieldsOnlyGetsOneCue()
    {
        var source = "手术名称：" + SyntheticTitle + "\n手术方式：" + SyntheticTitle;
        var op = Assert.Single(Assemble(source).Operations);
        Assert.Equal(2, op.Evidence.Length);
        Assert.Single(op.MatchTexts);
        AssertCue(Cm3OperationManualReview.Evaluate(source, op));
    }

    [Theory]
    [InlineData("左颈总动脉内膜切除术")]
    [InlineData("颈动脉内膜剥脱术")]
    [InlineData("左侧颈动脉外壁剥离术")]
    [InlineData("双侧颈总动脉外膜切除术")]
    [InlineData("剥脱左颈动脉内膜")]
    [InlineData("切除颈总动脉外膜")]
    [InlineData("外膜剥脱术")]
    [InlineData("\u5355\u4fa7\u9888\u603b\u52a8\u8109\u5185\u819c\u5207\u9664\u672f")]
    [InlineData("\uff08\u5de6\u4fa7\uff09\u9888\u603b\u52a8\u8109\u5185\u819c\u5207\u9664\u672f")]
    [InlineData("\u5de6\u4fa7\u9888\u603b\u52a8\u8109\u5185\u819c\u90e8\u5206\u5207\u9664\u672f")]
    [InlineData("\u5207\u9664\u5de6\u4fa7\u9888\u603b\u52a8\u8109\u5916\u819c\u90e8\u5206")]
    public void CompetingSameVesselWallOrUndefinedStrippingIsNotSilentlyResolved(string sibling)
    {
        var source = "手术名称：" + SyntheticTitle + "＋" + sibling;
        var others = Assemble(source).Operations;
        Assert.Equal(2, others.Length);
        Assert.All(others, op => Assert.NotEqual(Reason, Cm3OperationManualReview.Evaluate(source, op)?.Reason));
    }

    [Theory]
    [InlineData("右颈总动脉内膜切除术")]
    [InlineData("剥脱右侧颈动脉内膜")]
    [InlineData("左颈外动脉内膜切除术")]
    [InlineData("左颈内动脉外膜切除术")]
    [InlineData("左颈总动脉探查术")]
    [InlineData("左颈动脉窦剥脱术")]
    [InlineData("右侧腓总神经探查术")]
    [InlineData("左侧甲状腺癌根治术")]
    [InlineData("(\u53f3\u4fa7)\u9888\u603b\u52a8\u8109\u5185\u819c\u5207\u9664\u672f")]
    public void IndependentNamedTargetsOrDefiniteOppositeSideDoNotLendOrRemoveEvidence(string sibling)
    {
        var source = "手术名称：" + SyntheticTitle + "＋" + sibling;
        Assert.Collection(Assemble(source).Operations,
            title => AssertCue(Cm3OperationManualReview.Evaluate(source, title)),
            other => Assert.NotEqual(Reason, Cm3OperationManualReview.Evaluate(source, other)?.Reason));
    }

    [Fact]
    public void AnIndependentThyroidCueAndNeuralHypothesisSurviveInTheSameRecord()
    {
        const string thyroid = "右侧甲状腺癌根治术";
        const string nerve = "左腓总神经探查术";
        var source = "手术名称：" + thyroid + "＋" + nerve + "＋" + SyntheticTitle +
            "\n手术经过：探查左腓总神经；切除阑尾。";
        var ops = Assemble(source).Operations;
        var existingThyroid = Assert.Single(ops, op => op.MatchTexts.Contains(thyroid));
        Assert.Equal("ThyroidCancerRadicalExtentUnresolved", Cm3OperationManualReview.Evaluate(source, existingThyroid)?.Reason);
        var existingNerve = Assert.Single(ops, op => op.MatchTexts.Contains(nerve));
        Assert.Equal("BodySupportedReview", existingNerve.Status);
        Assert.Null(Cm3OperationManualReview.Evaluate(source, existingNerve));
        var target = Assert.Single(ops, op => op.MatchTexts.Contains(SyntheticTitle));
        Assert.Equal("TitleOnlyReview", target.Status);
        Assert.Single(target.Evidence);
        AssertCue(Cm3OperationManualReview.Evaluate(source, target));
    }

    [Theory]
    [InlineData("颈总动脉外膜剥脱术")]
    [InlineData("双侧颈总动脉外膜剥脱术")]
    [InlineData("（左侧）颈总动脉外膜剥脱术")]
    [InlineData("左颈总动脉外壁剥脱术")]
    [InlineData("左颈总动脉内膜剥脱术")]
    [InlineData("左颈总动脉外膜切除术")]
    [InlineData("左颈总动脉外膜剥离术")]
    [InlineData("左颈总动脉外膜游离术")]
    [InlineData("左颈总动脉周围组织剥脱术")]
    [InlineData("左颈动脉外膜剥脱术")]
    [InlineData("左颈内动脉外膜剥脱术")]
    [InlineData("左颈外动脉外膜剥脱术")]
    [InlineData("左颈动脉窦剥脱术")]
    [InlineData("左颈动脉体剥脱术")]
    [InlineData("右股动脉外膜剥脱术")]
    [InlineData("左颈总动脉部分外膜剥脱术")]
    [InlineData("左颈总动脉外膜剥脱术并修补")]
    [InlineData("拟行左颈总动脉外膜剥脱术")]
    [InlineData("未行左颈总动脉外膜剥脱术")]
    [InlineData("既往左颈总动脉外膜剥脱术")]
    [InlineData("左颈总动脉外膜剥脱术或血管切开术")]
    public void NearbyTissueLayersOtherTargetsDifferentActionsOrNonAtomicTitlesAreNotExpanded(string title)
    {
        var source = "手术名称：" + title;
        Assert.All(Assemble(source).Operations, op =>
            Assert.NotEqual(Reason, Cm3OperationManualReview.Evaluate(source, op)?.Reason));
    }

    [Fact]
    public void AllLiteralMetadataAndTheOriginalTitleOffsetsAreRequired()
    {
        var source = "🧪\r\n手术名称：" + SyntheticTitle;
        var op = Assert.Single(Assemble(source).Operations);
        AssertCue(Cm3OperationManualReview.Evaluate(source, op));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Status = "ConflictReview" }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Status = "BodySupportedReview" }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { MatchTexts = [] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { MatchTexts = [VesselWall + Action + "术"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Actions = ["切除"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Targets = ["颈总动脉内膜"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Targets = ["颈总动脉"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Lateralities = [] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Lateralities = ["左侧"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Lateralities = ["右"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Approaches = ["开放式"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Extents = ["部分"] }));
        var span = Assert.Single(op.Evidence);
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Evidence = [span, span] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Evidence = [span with { Start = span.Start - 1 }] }));
        var body = "手术经过：" + SyntheticTitle;
        Assert.Null(Cm3OperationManualReview.Evaluate(body, op with
            { Evidence = [span with { Start = body.IndexOf(SyntheticTitle, StringComparison.Ordinal) }] }));
    }

    private static Cm3OperationAssembly Assemble(string source) => Cm3OperationAssembler.Assemble(source,
        Cm3TitleEvidenceExtractor.Extract(source), Cm3BodyEvidenceExtractor.Extract(source));

    private static void AssertCue(Cm3ManualReviewCue? cue)
    {
        Assert.NotNull(cue);
        Assert.Equal(Reason, cue.Reason);
        Assert.Equal("TitleOnlyNoBoundBodyEvidence", cue.EvidenceScope);
        Assert.Equal(new[] { "PerformedProcedure", "VesselIdentityAndLaterality", "VesselWallLayer",
            "VascularTreatmentAction" }, cue.RequiredChecks);
        Assert.Equal(3, JsonSerializer.SerializeToElement(cue).EnumerateObject().Count());
    }
}
