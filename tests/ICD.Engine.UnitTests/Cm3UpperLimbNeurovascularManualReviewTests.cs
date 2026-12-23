using System.Text.Json;
using ICD.Engine.Parsing.Cm3;

namespace ICD.Engine.UnitTests;

public sealed class Cm3UpperLimbNeurovascularManualReviewTests
{
    private const string Reason = "UpperLimbNeurovascularExplorationUnresolved";
    private const string Target = "上肢神经血管";
    private const string Action = "探查";
    private const string SyntheticTitle = "左侧" + Target + Action + "术";

    [Theory]
    [InlineData("左")]
    [InlineData("右")]
    [InlineData("左侧")]
    [InlineData("右侧")]
    public void OneSharedExplorationTitleRequestsReviewWithoutAssertingTwoProcedures(string side)
    {
        var title = side + Target + Action + "术";
        var source = "🧪术语对照\r\n手术名称：" + title;
        var op = Assert.Single(Assemble(source).Operations);
        Assert.Equal("TitleOnlyReview", op.Status);
        Assert.Single(op.Evidence);
        Assert.Equal(new[] { title }, op.MatchTexts);
        Assert.Equal(new[] { Action }, op.Actions);
        Assert.Equal(new[] { Target }, op.Targets);
        Assert.Equal(new[] { side }, op.Lateralities);
        Assert.Empty(op.Approaches);
        Assert.Empty(op.Extents);
        var before = JsonSerializer.Serialize(op);
        AssertCue(Cm3OperationManualReview.Evaluate(source, op));
        Assert.Equal(before, JsonSerializer.Serialize(op));
    }

    [Fact]
    public void GenuineDuplicateTitlesAndAnIndependentBreastCueStaySeparate()
    {
        const string breast = "乳腺癌保乳术";
        var field = breast + "＋" + SyntheticTitle;
        var source = "手术名称：" + field + "\n手术方式：" + field;
        Assert.Collection(Assemble(source).Operations,
            existing =>
            {
                Assert.Equal("TitleOnlyReview", existing.Status);
                Assert.Equal(2, existing.Evidence.Length);
                Assert.Equal("BreastConservingExtentUnresolved", Cm3OperationManualReview.Evaluate(source, existing)?.Reason);
            },
            current =>
            {
                Assert.Equal("TitleOnlyReview", current.Status);
                Assert.Equal(2, current.Evidence.Length);
                Assert.Single(current.MatchTexts);
                AssertCue(Cm3OperationManualReview.Evaluate(source, current));
            });
    }

    [Theory]
    [InlineData("右侧上肢血管探查术")]
    [InlineData("（右侧）上肢神经松解术")]
    [InlineData("左侧上肢正中神经探查术")]
    [InlineData("左侧桡动脉切开术")]
    [InlineData("左侧下肢神经血管探查术")]
    [InlineData("鼻甲成形术")]
    public void AnIndependentlyNamedTargetOrOppositeSideCannotSupplyOrBlockTheCue(string sibling)
    {
        var source = "手术名称：" + SyntheticTitle + "＋" + sibling;
        Assert.Collection(Assemble(source).Operations,
            anchor => AssertCue(Cm3OperationManualReview.Evaluate(source, anchor)),
            other => Assert.NotEqual(Reason, Cm3OperationManualReview.Evaluate(source, other)?.Reason));
    }

    [Theory]
    [InlineData("左上肢神经探查术")]
    [InlineData("上肢周围血管切开术")]
    [InlineData("单侧上肢神经松解术")]
    [InlineData("（左侧）上肢血管神经探查术")]
    [InlineData("切开左侧上肢血管")]
    [InlineData("双侧上肢神经血管解除术")]
    [InlineData("神经探查术")]
    public void CompetingBroadTargetsCannotBeUsedToCompleteOrCertifyTheSharedExploration(string sibling)
    {
        var source = "手术名称：" + SyntheticTitle + "＋" + sibling;
        var ops = Assemble(source).Operations;
        Assert.Equal(2, ops.Length);
        Assert.All(ops, op => Assert.NotEqual(Reason, Cm3OperationManualReview.Evaluate(source, op)?.Reason));
    }

    [Theory]
    [InlineData("上肢神经血管探查术")]
    [InlineData("双侧上肢神经血管探查术")]
    [InlineData("（左侧）上肢神经血管探查术")]
    [InlineData("左侧上肢血管神经探查术")]
    [InlineData("左侧上肢神经血管束探查术")]
    [InlineData("左侧上肢动脉静脉神经束探查术")]
    [InlineData("左侧上肢神经探查术")]
    [InlineData("左侧上肢血管探查术")]
    [InlineData("左侧上肢神经和血管探查术")]
    [InlineData("左侧上肢神经探查术＋左侧上肢血管探查术")]
    [InlineData("左侧上肢神经血管松解术")]
    [InlineData("左侧上肢神经血管解除术")]
    [InlineData("左侧上肢神经血管切开术")]
    [InlineData("左侧上肢神经血管清扫术")]
    [InlineData("左侧上肢神经血管探查术并松解")]
    [InlineData("左侧下肢神经血管探查术")]
    [InlineData("左侧前臂神经血管探查术")]
    [InlineData("显微镜下左侧上肢神经血管探查术")]
    [InlineData("拟行左侧上肢神经血管探查术")]
    [InlineData("未行左侧上肢神经血管探查术")]
    [InlineData("既往左侧上肢神经血管探查术")]
    [InlineData("左侧上肢神经血管探查术或切开术")]
    public void DifferentRegionWordOrderBundleSingleActionOrWeakContextDoesNotEnterTheRule(string title)
    {
        var source = "手术名称：" + title;
        Assert.All(Assemble(source).Operations, op =>
            Assert.NotEqual(Reason, Cm3OperationManualReview.Evaluate(source, op)?.Reason));
    }

    [Fact]
    public void BodyObservationsAndIndependentPerformedWorkDoNotSupplyThisScope()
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

    [Fact]
    public void ForgedMetadataOrUnverifiedTitleCoordinatesCannotSupplyTheCue()
    {
        var source = "🧪\r\n手术名称：" + SyntheticTitle;
        var op = Assert.Single(Assemble(source).Operations);
        AssertCue(Cm3OperationManualReview.Evaluate(source, op));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Status = "ConflictReview" }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Status = "BodySupportedReview" }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { MatchTexts = [] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { MatchTexts = [Target + Action + "术"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Actions = ["切开"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Actions = ["探查", "松解"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Targets = ["上肢神经", "上肢血管"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Targets = ["上肢神经血管束"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Lateralities = ["左"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Lateralities = ["右侧"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Approaches = ["开放式"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Extents = ["部分"] }));
        var claim = Assert.Single(op.Evidence);
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Evidence = [claim, claim] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Evidence = [claim with { Start = claim.Start - 1 }] }));
        var body = "手术经过：" + SyntheticTitle;
        Assert.Null(Cm3OperationManualReview.Evaluate(body, op with
            { Evidence = [claim with { Start = body.IndexOf(SyntheticTitle, StringComparison.Ordinal) }] }));
    }

    private static Cm3OperationAssembly Assemble(string source) => Cm3OperationAssembler.Assemble(source,
        Cm3TitleEvidenceExtractor.Extract(source), Cm3BodyEvidenceExtractor.Extract(source));

    private static void AssertCue(Cm3ManualReviewCue? cue)
    {
        Assert.NotNull(cue);
        Assert.Equal(Reason, cue.Reason);
        Assert.Equal("TitleOnlyNoBoundBodyEvidence", cue.EvidenceScope);
        Assert.Equal(new[] { "PerformedProcedure", "NeurovascularTargetAndLaterality", "ExplorationScopeAndAction",
            "SeparateProcedureDocumentation" }, cue.RequiredChecks);
        Assert.Equal(3, JsonSerializer.SerializeToElement(cue).EnumerateObject().Count());
    }
}
