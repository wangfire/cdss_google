using System.Text.Json;
using ICD.Engine.Parsing.Cm3;

namespace ICD.Engine.UnitTests;

public sealed class Cm3OperationManualReviewTests
{
    [Theory]
    [InlineData("乳腺癌保乳术", 1)]
    [InlineData("左侧乳腺癌保乳术", 1)]
    [InlineData("右侧乳腺癌保乳术", 1)]
    [InlineData("保乳术", 0)]
    [InlineData("右保乳术", 0)]
    public void ClosedBreastConservingTitleProducesManualCueWithoutCreatingAQueryOrChangingEvidence(
        string title, int queryCount)
    {
        var source = "🧪合成术语\r\n手术名称：" + title + "\r\n手术方式：" + title + "\r\n手术经过：仅有观察。";
        var op = ExistingTitleOperation(source);
        Assert.Equal("TitleOnlyReview", op.Status);
        Assert.Equal(queryCount, op.MatchTexts.Length);
        Assert.Equal(2, op.Evidence.Length);
        var frozen = JsonSerializer.Serialize(op);

        var result = Evaluate(source, op);
        AssertCue(result);
        Assert.Equal(frozen, JsonSerializer.Serialize(op));
        Assert.Equal(queryCount, op.MatchTexts.Length);
        Assert.Equal(2, op.Evidence.Length);
    }

    [Fact]
    public void DifferentUnlinkedBodyWorkRemainsSeparateAndDoesNotBecomeBodySupportOrAConflictingOperation()
    {
        const string source = "手术名称：乳腺癌保乳术\n手术经过：切除阑尾。";
        var result = Assemble(source);
        Assert.Equal("NeedsReview", result.Status);
        Assert.Collection(result.Operations,
            title =>
            {
                Assert.Equal("TitleOnlyReview", title.Status);
                Assert.Single(title.Evidence);
                AssertCue(Evaluate(source, title));
            },
            body =>
            {
                Assert.Equal("BodyOnlyReview", body.Status);
                Assert.Null(Evaluate(source, body));
            });
    }

    [Theory]
    [InlineData("乳腺癌根治术")]
    [InlineData("乳房肿物切除术")]
    [InlineData("乳腺癌保乳术合并切除术")]
    [InlineData("乳腺癌保乳术部分切除")]
    [InlineData("双侧乳腺癌保乳术")]
    [InlineData("左右乳腺癌保乳术")]
    [InlineData("（右侧）乳腺癌保乳术")]
    [InlineData("机器人辅助乳腺癌保乳术")]
    [InlineData("肺癌保乳术")]
    [InlineData("乳腺肿物保乳术")]
    [InlineData("广泛乳腺癌保乳术")]
    [InlineData("未行乳腺癌保乳术")]
    [InlineData("拟行乳腺癌保乳术")]
    [InlineData("既往乳腺癌保乳术")]
    [InlineData("疑似乳腺癌保乳术")]
    [InlineData("待核乳腺癌保乳术")]
    public void ParserDoesNotBroadenAProvenExtentContraindicatedOrContextOnlyTitle(string title)
    {
        var source = "手术名称：" + title;
        Assert.All(Assemble(source).Operations, op => Assert.Null(Evaluate(source, op)));
        Assert.Null(Evaluate(source, Forged(source, title)));
    }

    [Theory]
    [InlineData("手术经过：乳腺癌保乳术")]
    [InlineData("术前诊断：乳腺癌保乳术")]
    [InlineData("手术名称：乳腺癌保乳术\n手术方式：乳腺癌根治术")]
    [InlineData("手术名称：乳腺癌保乳术\n手术记录：\n第2次手术记录：\n手术名称：乳腺癌保乳术")]
    [InlineData("手术经过：所见。\n手术名称：乳腺癌保乳术")]
    public void AnEqualStringWithInventedOmittedOrConflictingTitleMetadataIsNotSufficient(string source)
    {
        Assert.Null(Evaluate(source, Forged(source, "乳腺癌保乳术")));
    }

    [Fact]
    public void MismatchingQueryLabelsDuplicatedOrOverlappingAndInvalidUtf16SpansAreRejected()
    {
        const string title = "乳腺癌保乳术";
        const string source = "🧪\r\n手术名称：" + title + "\r\n手术方式：" + title;
        var op = ExistingTitleOperation(source);
        var first = op.Evidence[0];
        var second = op.Evidence[1];
        AssertCue(Evaluate(source, op));

        Assert.Null(Evaluate(source, op with { MatchTexts = ["保乳术"] }));
        Assert.Null(Evaluate(source, op with { MatchTexts = [title, title] }));
        Assert.Null(Evaluate(source, op with { Evidence = [first, first] }));
        Assert.Null(Evaluate(source, op with { Evidence = [first] }));
        Assert.Null(Evaluate(source, op with { Evidence = [first, first with { Start = first.Start + 3, Length = first.Length - 3 }] }));
        Assert.Null(Evaluate(source, op with { Evidence = [first with { Start = int.MaxValue }, second] }));
        Assert.Null(Evaluate(source, op with { Evidence = [first with { Length = int.MaxValue }, second] }));
        Assert.Null(Evaluate(source, op with { Evidence = [first with { Start = first.Start - 1 }, second] }));
        Assert.Null(Evaluate(source, op with { Evidence = [first with { Role = "PotentialProcedure" }, second] }));
        Assert.Null(Evaluate(source, op with { Evidence = [first with { State = "Negated" }, second] }));
        Assert.Null(Evaluate(source, op with { Evidence = [first with { Source = "Body" }, second] }));
        Assert.Null(Evaluate(source, op with { Status = "ConflictReview" }));
        Assert.Null(Evaluate(source, op with { Actions = ["切除"] }));
        Assert.Null(Evaluate(source, op with { Targets = ["乳腺"] }));
        Assert.Null(Evaluate(source, op with { Approaches = ["开胸"] }));
        Assert.Null(Evaluate(source, op with { Lateralities = ["左侧"] }));
        Assert.Null(Evaluate(source, op with { Extents = ["部分"] }));
        Assert.Null(Evaluate(source, op with { Evidence = null! }));
    }

    [Theory]
    [InlineData("\u4fdd\u4e73\u624b\u672f")]
    [InlineData("\u4fdd\u7559\u4e73\u623f\u624b\u672f")]
    [InlineData("\u4e73\u817a\u764c\u4fdd\u7559\u4e73\u623f\u624b\u672f")]
    public void ARecognizedTermDoesNotFabricateATitleHypothesisWhenTheExistingExtractorHasNone(string title)
    {
        var source = "\u624b\u672f\u540d\u79f0\uff1a" + title;
        Assert.Empty(Assemble(source).Operations);
        Assert.Null(Evaluate(source, Forged(source, title)));
    }

    [Theory]
    [InlineData("乳腺癌保乳术＋乳房切除术", true)]
    [InlineData("乳腺癌保乳术＋乳腺癌根治术", true)]
    [InlineData("乳腺癌保乳术＋切除右侧乳房", true)]
    [InlineData("乳腺癌保乳术＋改良根治术", true)]
    [InlineData("乳腺癌保乳术或乳房切除术", false)]
    public void CompetingBreastTitlesAreNotPresentedAsOneExtentQuestion(string titleField, bool hasDistinctTitleItems)
    {
        var source = "手术名称：" + titleField;
        var assembled = Assemble(source);
        if (hasDistinctTitleItems)
            Assert.Equal(2, assembled.Operations.Length);
        else
            Assert.Empty(assembled.Operations);
        Assert.All(assembled.Operations, op => Assert.Null(Evaluate(source, op)));
    }

    [Theory]
    [InlineData("鼻甲成形术")]
    [InlineData("二尖瓣乳头肌切除术")]
    [InlineData("乳腺癌前哨淋巴结活检术")]
    public void SeparateNonCompetingTitleRemainsIsolatedInTheSameField(string sibling)
    {
        var source = "手术名称：乳腺癌保乳术＋" + sibling;
        var ops = Assemble(source).Operations;
        Assert.Collection(ops,
            accepted => AssertCue(Evaluate(source, accepted)),
            other => Assert.Null(Evaluate(source, other)));
    }

    [Theory]
    [InlineData(false, 2)]
    [InlineData(true, 4)]
    public void ExactSameTitleRepeatedAtDifferentGenuineCoordinatesStillHasOnlyOneCue(bool bothFields, int evidenceCount)
    {
        const string field = "乳腺癌保乳术＋乳腺癌保乳术";
        var source = "手术名称：" + field + (bothFields ? "\n手术方式：" + field : "");
        var title = ExistingTitleOperation(source);
        Assert.Equal(evidenceCount, title.Evidence.Length);
        AssertCue(Evaluate(source, title));
    }

    private static Cm3OperationAssembly Assemble(string source) => Cm3OperationAssembler.Assemble(source,
        Cm3TitleEvidenceExtractor.Extract(source), Cm3BodyEvidenceExtractor.Extract(source));

    private static Cm3OperationHypothesis ExistingTitleOperation(string source) =>
        Assert.Single(Assemble(source).Operations, op => op.Status == "TitleOnlyReview");

    private static Cm3OperationHypothesis Forged(string source, string title) =>
        new("TitleOnlyReview", [title], [new(source.IndexOf(title, StringComparison.Ordinal), title.Length,
            "Title", "TitleEvidenceOnly", "Title")], [], [], [], [], []);

    private static JsonElement? Evaluate(string source, Cm3OperationHypothesis op)
    {
        var type = typeof(Cm3OperationAssembler).Assembly.GetType("ICD.Engine.Parsing.Cm3.Cm3OperationManualReview");
        var method = type?.GetMethod("Evaluate", [typeof(string), typeof(Cm3OperationHypothesis)]);
        var result = method?.Invoke(null, [source, op]);
        return result is null ? null : JsonSerializer.SerializeToElement(result);
    }

    private static void AssertCue(JsonElement? result)
    {
        var cue = Assert.IsType<JsonElement>(result);
        Assert.Equal(3, cue.EnumerateObject().Count());
        Assert.Equal("BreastConservingExtentUnresolved", cue.GetProperty("Reason").GetString());
        Assert.Equal("TitleOnlyNoBoundBodyEvidence", cue.GetProperty("EvidenceScope").GetString());
        Assert.Equal(new[] { "PerformedProcedure", "ResectionExtent" },
            cue.GetProperty("RequiredChecks").EnumerateArray().Select(x => x.GetString()));
    }
}
