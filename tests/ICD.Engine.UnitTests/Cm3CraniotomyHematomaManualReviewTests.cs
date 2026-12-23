using System.Text.Json;
using ICD.Engine.Parsing.Cm3;

namespace ICD.Engine.UnitTests;

public sealed class Cm3CraniotomyHematomaManualReviewTests
{
    private const string Reason = "CraniotomyHematomaCompartmentUnresolved";
    private const string SyntheticTitle = "开颅颅内血肿清除术";

    [Fact]
    public void ExactCranialClearanceTitleAsksForUnconfirmedActionAndCompartmentWithoutPromotingEvidence()
    {
        var source = "🧪合成术语\r\n手术名称：" + SyntheticTitle + "\r\n手术经过：仅有观察。";
        var op = Single(source);
        Assert.Equal("TitleOnlyReview", op.Status);
        Assert.Equal(new[] { "清除" }, op.Actions);
        Assert.Equal(new[] { "开颅颅内血肿" }, op.Targets);
        Assert.Empty(op.Approaches);
        Assert.Empty(op.Lateralities);
        Assert.Empty(op.Extents);
        Assert.Equal(new[] { SyntheticTitle }, op.MatchTexts);
        var before = JsonSerializer.Serialize(op);
        AssertCue(Cm3OperationManualReview.Evaluate(source, op));
        Assert.Equal(before, JsonSerializer.Serialize(op));
    }

    [Theory]
    [InlineData(false, 1)]
    [InlineData(true, 2)]
    public void GenuineRepeatDoesNotChangeTheExistingScopeOrDuplicateTheCue(bool repeat, int spanCount)
    {
        var source = "手术名称：" + SyntheticTitle + (repeat ? "\n手术方式：" + SyntheticTitle : "");
        var op = Single(source);
        Assert.Equal(spanCount, op.Evidence.Length);
        AssertCue(Cm3OperationManualReview.Evaluate(source, op));
    }

    [Fact]
    public void AnUnboundPositiveBodyActionDoesNotProveTheTitleOrSupplyItsCompartment()
    {
        var source = "手术名称：" + SyntheticTitle + "\n手术经过：置入引流管；切除阑尾。";
        var assembled = Assemble(source);
        Assert.Collection(assembled.Operations,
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
    [InlineData("开颅硬膜下血肿清除术")]
    [InlineData("开颅硬膜外血肿清除术")]
    [InlineData("开颅脑实质内血肿清除术")]
    [InlineData("开颅脑室内血肿清除术")]
    [InlineData("开颅蛛网膜下血肿清除术")]
    [InlineData("开颅左颞部血肿清除术")]
    [InlineData("开颅部分血肿清除术")]
    [InlineData("开颅血肿切开术")]
    [InlineData("开颅血肿抽吸术")]
    [InlineData("开颅血肿引流术")]
    [InlineData("开颅血肿剥除术")]
    [InlineData("开颅血肿清除引流术")]
    [InlineData("血肿清除引流术")]
    [InlineData("钻孔颅内血肿清除术")]
    [InlineData("颅骨切开术")]
    [InlineData("开颅减压术")]
    [InlineData("再次开颅颅内血肿清除术")]
    [InlineData("显微镜下开颅颅内血肿清除术")]
    [InlineData("开颅颅内血肿清除术并引流")]
    [InlineData("拟施开颅颅内血肿清除术")]
    [InlineData("未行开颅颅内血肿清除术")]
    [InlineData("既往开颅颅内血肿清除术")]
    [InlineData("疑似开颅颅内血肿清除术")]
    [InlineData("开颅颅内血肿清除")]
    public void ExplicitCompartmentDifferentActionDifferentAccessOrNonAtomicContextDoesNotReceiveThisCue(string title)
    {
        var source = "手术名称：" + title;
        Assert.All(Assemble(source).Operations,
            op => Assert.Null(Cm3OperationManualReview.Evaluate(source, op)));
    }

    [Theory]
    [InlineData("＋鼻甲成形术")]
    [InlineData("＋脑室引流术")]
    [InlineData("或脑室引流术")]
    [InlineData("\n手术方式：开颅硬膜下血肿清除术")]
    public void DistinctOrCompetingTitleDoesNotGrantANarrowWholeTitleCue(string suffix)
    {
        var source = "手术名称：" + SyntheticTitle + suffix;
        Assert.All(Assemble(source).Operations,
            op => Assert.Null(Cm3OperationManualReview.Evaluate(source, op)));
    }

    [Fact]
    public void OriginalTitleQueryCompositeTargetAndNoStructuredRouteAreRequired()
    {
        var source = "手术名称：" + SyntheticTitle;
        var op = Single(source);
        AssertCue(Cm3OperationManualReview.Evaluate(source, op));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Actions = [] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Actions = ["引流"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Actions = ["清除", "引流"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Targets = ["血肿"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Targets = ["开颅颅内血肿", "硬膜下"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Approaches = ["开颅"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Lateralities = ["左"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Extents = ["部分"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { MatchTexts = [] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { MatchTexts = ["颅内血肿清除术"] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { MatchTexts = [SyntheticTitle, SyntheticTitle] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Status = "BodySupportedReview" }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Status = "ConflictReview" }));
    }

    [Fact]
    public void AnObservedBodySubstringForgedAsTitleOrAnUnprovenOffsetIsRejected()
    {
        var source = "🧪\n手术名称：" + SyntheticTitle;
        var op = Single(source);
        AssertCue(Cm3OperationManualReview.Evaluate(source, op));
        var claimed = Assert.Single(op.Evidence);
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Evidence = [claimed, claimed] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Evidence = [claimed with { Start = claimed.Start - 1 }] }));
        Assert.Null(Cm3OperationManualReview.Evaluate(source, op with { Evidence = [claimed with { Role = "PotentialProcedure" }] }));
        var observed = "手术经过：" + SyntheticTitle;
        Assert.Null(Cm3OperationManualReview.Evaluate(observed,
            op with { Evidence = [claimed with { Start = observed.IndexOf(SyntheticTitle, StringComparison.Ordinal) }] }));
    }

    private static Cm3OperationAssembly Assemble(string source) => Cm3OperationAssembler.Assemble(source,
        Cm3TitleEvidenceExtractor.Extract(source), Cm3BodyEvidenceExtractor.Extract(source));

    private static Cm3OperationHypothesis Single(string source) => Assert.Single(Assemble(source).Operations);

    private static void AssertCue(Cm3ManualReviewCue? cue)
    {
        Assert.NotNull(cue);
        Assert.Equal(Reason, cue.Reason);
        Assert.Equal("TitleOnlyNoBoundBodyEvidence", cue.EvidenceScope);
        Assert.Equal(new[] { "PerformedProcedure", "HematomaCompartment", "HematomaTreatmentAction" }, cue.RequiredChecks);
        Assert.Equal(3, JsonSerializer.SerializeToElement(cue).EnumerateObject().Count());
    }
}
