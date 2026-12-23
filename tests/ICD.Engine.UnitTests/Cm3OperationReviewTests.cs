using System.Reflection;
using System.Text.Json;
using ICD.Engine.ImportCli;
using ICD.Engine.ImportCli.Cm3;
using ICD.Engine.Infrastructure.Cm3;
using ICD.Engine.Parsing.Cm3;

namespace ICD.Engine.UnitTests;

public sealed class Cm3OperationReviewTests : IDisposable
{
    private static readonly string[] Headers =
        ["序号", "索引原始名称", "索引原始英文名称", "索引名称", "索引编码", "索引级别", "父节点", "完整索引名称", "主导词状态"];
    private readonly string _directory = Directory.CreateTempSubdirectory("cm3-operation-review-test-").FullName;
    private const string BodyCorroborates =
        "😀\r\n姓名：NAME_PRIVACY_SENTINEL\r\n手术名称：阑尾切除术\r\n手术步骤：切除阑尾。";

    [Fact]
    public void ProjectsAnonymousOperationEvidenceAndOfficialCandidatePathWithoutClinicalConclusion()
    {
        var records = Records(BodyCorroborates);
        var index = Workbook();
        var output = At("review.json");
        Assert.Equal(0, Run(Args(records, index, output), out var stdout, out var stderr));
        Assert.Empty(stderr);
        using var report = Read(output);
        var root = report.RootElement;
        Assert.Equal("cm3-unlabeled-operation-path-review-v1", root.GetProperty("schemaVersion").GetString());
        Assert.Equal("local", root.GetProperty("source").GetString());
        Assert.True(root.GetProperty("experimental").GetBoolean());
        Assert.True(root.GetProperty("reviewOnly").GetBoolean());
        Assert.False(root.GetProperty("labelsUsed").GetBoolean());
        Assert.False(root.GetProperty("scoringPerformed").GetBoolean());
        Assert.False(root.GetProperty("codeAssigned").GetBoolean());
        Assert.Equal("UTF-16", root.GetProperty("offsetUnit").GetString());
        Assert.Equal(0, root.GetProperty("offsetBase").GetInt32());
        Assert.Equal(2, root.GetProperty("index").GetProperty("nodeCount").GetInt32());

        var row = Assert.Single(root.GetProperty("records").EnumerateArray());
        Assert.Equal(1, row.GetProperty("recordOrdinal").GetInt32());
        Assert.Equal(1, row.GetProperty("title").GetProperty("fieldCount").GetInt32());
        Assert.Equal(1, row.GetProperty("title").GetProperty("itemCount").GetInt32());
        var op = Assert.Single(row.GetProperty("operations").EnumerateArray());
        Assert.Equal(1, op.GetProperty("operationOrdinal").GetInt32());
        Assert.Equal("BodySupportedReview", op.GetProperty("status").GetString());
        var spans = op.GetProperty("evidence").EnumerateArray().ToArray();
        var title = Assert.Single(spans, e => e.GetProperty("source").GetString() == "Title");
        var body = Assert.Single(spans, e => e.GetProperty("source").GetString() == "Body");
        Assert.Equal("阑尾切除术", Slice(BodyCorroborates, title));
        Assert.Equal("切除阑尾", Slice(BodyCorroborates, body));
        Assert.Equal("PerformedEvidence", body.GetProperty("state").GetString());
        Assert.All(op.GetProperty("qualifierCounts").EnumerateObject(),
            prop => Assert.Equal(JsonValueKind.Number, prop.Value.ValueKind));

        var pathReview = op.GetProperty("pathReview");
        Assert.True(pathReview.GetProperty("totalCandidateCount").GetInt32() >= 1);
        var candidate = Assert.Single(pathReview.GetProperty("candidates").EnumerateArray(),
            p => p.GetProperty("rawCodeE").GetString() == "11.11");
        Assert.Equal("阑尾切除术", candidate.GetProperty("originalPath").GetString());
        Assert.Equal(new[] { 42 }, Ints(candidate.GetProperty("sourceIds")));
        Assert.Equal(new[] { 2 }, Ints(candidate.GetProperty("excelRows")));
        Assert.Equal(new[] { 42 }, Ints(candidate.GetProperty("matchedNodeIds")));
        Assert.Empty(Ints(candidate.GetProperty("missingNodeIds")));
        foreach (var item in pathReview.GetProperty("candidates").EnumerateArray())
        {
            var chain = Ints(item.GetProperty("sourceIds"));
            var matched = Ints(item.GetProperty("matchedNodeIds"));
            var missing = Ints(item.GetProperty("missingNodeIds"));
            Assert.Empty(matched.Intersect(missing));
            Assert.Equal(chain.Order(), matched.Concat(missing).Order());
        }

        var summary = root.GetProperty("summary");
        Assert.Equal(1, summary.GetProperty("recordCount").GetInt32());
        Assert.Equal(1, summary.GetProperty("titleItemCount").GetInt32());
        Assert.Equal(1, summary.GetProperty("operationHypothesisCount").GetInt32());
        Assert.Equal(pathReview.GetProperty("candidates").GetArrayLength(), summary.GetProperty("candidateCount").GetInt32());
        AssertNoPrivateText(root, stdout + stderr);
    }

    [Fact]
    public void RepeatedAncestorAndLeafNameCannotBothBeSatisfiedByOneTitleOccurrence()
    {
        var output = At("review.json");
        var index = Workbook(withRepeatedChild: true);
        Assert.Equal(0, Run(Args(Records("手术名称：阑尾切除术"), index, output), out _, out _));
        using var report = Read(output);
        var row = Assert.Single(report.RootElement.GetProperty("records").EnumerateArray());
        var op = Assert.Single(row.GetProperty("operations").EnumerateArray());
        var path = Assert.Single(op.GetProperty("pathReview").GetProperty("candidates").EnumerateArray(),
            p => Ints(p.GetProperty("sourceIds")).SequenceEqual(new[] { 42, 82 }));
        Assert.Equal(new[] { 2, 4 }, Ints(path.GetProperty("excelRows")));
        Assert.Equal("33.33", path.GetProperty("rawCodeE").GetString());
        Assert.Equal("阑尾切除术$阑尾切除术", path.GetProperty("originalPath").GetString());
        Assert.Single(Ints(path.GetProperty("matchedNodeIds")));
        Assert.Single(Ints(path.GetProperty("missingNodeIds")));
        Assert.NotEqual("CompletePathReview", path.GetProperty("status").GetString());
    }

    [Fact]
    public void ConflictingPerformedAndNegatedEvidenceNeverProducesAnIndexCandidate()
    {
        const string text = "😀\r\n手术步骤：切除阑尾；未切除阑尾。";
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records(text), Workbook(), output), out _, out _));
        using var report = Read(output);
        var row = Assert.Single(report.RootElement.GetProperty("records").EnumerateArray());
        var conflict = Assert.Single(row.GetProperty("operations").EnumerateArray());
        Assert.Equal("ConflictReview", conflict.GetProperty("status").GetString());
        Assert.Contains(conflict.GetProperty("evidence").EnumerateArray(),
            e => e.GetProperty("state").GetString() == "Negated" &&
                 Slice(text, e).Contains("切除阑尾", StringComparison.Ordinal));
        var path = conflict.GetProperty("pathReview");
        Assert.Equal("BlockedConflict", path.GetProperty("status").GetString());
        Assert.Equal(0, path.GetProperty("totalCandidateCount").GetInt32());
        Assert.Empty(path.GetProperty("candidates").EnumerateArray());
        Assert.Equal(0, report.RootElement.GetProperty("summary").GetProperty("candidateCount").GetInt32());
    }

    [Fact]
    public void StandalonePlanNegationAndHistoryCannotBecomePositiveCandidates()
    {
        const string text = "手术步骤：拟行阑尾切除术；未行阑尾切除术；既往行阑尾切除术。";
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records(text), Workbook(), output), out _, out _));
        using var report = Read(output);
        var row = Assert.Single(report.RootElement.GetProperty("records").EnumerateArray());
        foreach (var operation in row.GetProperty("operations").EnumerateArray())
            Assert.Empty(operation.GetProperty("pathReview").GetProperty("candidates").EnumerateArray());
        Assert.Equal(0, report.RootElement.GetProperty("summary").GetProperty("candidateCount").GetInt32());
    }

    [Fact]
    public void ExactTitleOnlyReviewCanUseCompleteOriginalIndexedNameWithoutAStructuredObject()
    {
        var output = At("review.json");
        var index = ExactTitleWorkbook("鼻甲成形术");
        Assert.Equal(0, Run(Args(Records("手术名称：鼻甲成形术"), index, output, "synthetic"), out _, out _));
        using var report = Read(output);
        var record = Assert.Single(report.RootElement.GetProperty("records").EnumerateArray());
        var operation = Assert.Single(record.GetProperty("operations").EnumerateArray());
        Assert.Equal("TitleOnlyReview", operation.GetProperty("status").GetString());
        var evidence = Assert.Single(operation.GetProperty("evidence").EnumerateArray());
        Assert.Equal("Title", evidence.GetProperty("source").GetString());
        var qualifiers = operation.GetProperty("qualifierCounts");
        Assert.Equal(0, qualifiers.GetProperty("actions").GetInt32());
        Assert.Equal(0, qualifiers.GetProperty("targets").GetInt32());
        var path = operation.GetProperty("pathReview");
        var candidate = Assert.Single(path.GetProperty("candidates").EnumerateArray());
        Assert.Equal("鼻甲成形术", candidate.GetProperty("originalPath").GetString());
        Assert.Equal(new[] { 73 }, Ints(candidate.GetProperty("sourceIds")));
        Assert.Equal(new[] { 73 }, Ints(candidate.GetProperty("matchedNodeIds")));
        Assert.Empty(Ints(candidate.GetProperty("missingNodeIds")));
        Assert.False(report.RootElement.GetProperty("codeAssigned").GetBoolean());
    }

    [Fact]
    public void ExactTitleOnlyReviewDoesNotBroadenToAParentheticalAlias()
    {
        var output = At("review.json");
        var index = ExactTitleWorkbook("鼻甲成形术（显微）");
        Assert.Equal(0, Run(Args(Records("手术名称：鼻甲成形术"), index, output, "synthetic"), out _, out _));
        using var report = Read(output);
        var record = Assert.Single(report.RootElement.GetProperty("records").EnumerateArray());
        var operation = Assert.Single(record.GetProperty("operations").EnumerateArray());
        var path = operation.GetProperty("pathReview");
        // A valid literal query that did not equal D, not absence of title evidence.
        Assert.NotEqual("BlockedEvidence", path.GetProperty("status").GetString());
        Assert.Equal(0, path.GetProperty("totalCandidateCount").GetInt32());
        Assert.Empty(path.GetProperty("candidates").EnumerateArray());
    }

    [Fact]
    public void ExactTitleOnlyReviewDoesNotPromoteAnActionWithAnUnspecifiedObject()
    {
        var output = At("review.json");
        var index = ExactTitleWorkbook("清创术");
        Assert.Equal(0, Run(Args(Records("手术名称：清创术"), index, output, "synthetic"), out _, out _));
        using var report = Read(output);
        var record = Assert.Single(report.RootElement.GetProperty("records").EnumerateArray());
        var operation = Assert.Single(record.GetProperty("operations").EnumerateArray());
        Assert.Equal("BlockedEvidence", operation.GetProperty("pathReview").GetProperty("status").GetString());
        Assert.Empty(operation.GetProperty("pathReview").GetProperty("candidates").EnumerateArray());
    }

    [Fact]
    public void StructurallyInvalidIndexFailsClosedBeforeReport()
    {
        var index = Workbook(invalidPath: true);
        var output = At("report.json");
        Assert.Equal(2, Run(Args(Records(BodyCorroborates), index, output), out var stdout, out var stderr));
        Assert.False(File.Exists(output));
        Assert.Empty(stdout);
        Assert.NotEmpty(stderr);
        Assert.DoesNotContain(index, stderr);
        Assert.DoesNotContain("NAME_PRIVACY_SENTINEL", stderr);
    }

    [Fact]
    public void NeutralReportIsDeterministicAcrossTwoOutputNames()
    {
        var records = Records(BodyCorroborates, "手术步骤：拟行阑尾切除术。");
        var index = Workbook();
        var first = At("a.json");
        var second = At("b.json");
        Assert.Equal(0, Run(Args(records, index, first, "synthetic"), out _, out _));
        Assert.Equal(0, Run(Args(records, index, second, "synthetic"), out _, out _));
        Assert.Equal(File.ReadAllBytes(first), File.ReadAllBytes(second));
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("wrong-source")]
    [InlineData("mixed-command")]
    [InlineData("labels")]
    [InlineData("duplicate-index")]
    [InlineData("unknown")]
    [InlineData("unc-output")]
    [InlineData("unc-index")]
    [InlineData("bad-index-extension")]
    public void RejectsWrongArgumentsAndUnsafePathsWithoutAnyReport(string variant)
    {
        var records = Records(BodyCorroborates);
        var index = Workbook();
        var normal = At("report.json");
        string[] args = variant switch
        {
            "missing" => ["--cm3-review","--source","local","--records",records,"--index",index,"--output"],
            "wrong-source" => Args(records,index,normal,"clinical"),
            "mixed-command" => ["--cm3-extract", ..Args(records,index,normal)],
            "labels" => [..Args(records,index,normal),"--labels", At("labels.json")],
            "duplicate-index" => ["--cm3-review","--source","local","--index", index,"--index",index,"--output",normal],
            "unknown" => ["--cm3-review-unknown","--source","local","--records",records,"--index",index,"--output",normal],
            "unc-output" => Args(records,index,@"\\example.invalid\share\must-not-write.json"),
            "unc-index" => Args(records,@"\\example.invalid\share\must-not-read.xlsx",normal),
            "bad-index-extension" => Args(records, At("not-a-workbook.xls"),normal),
            _ => throw new InvalidOperationException()
        };
        Assert.Equal(2, Run(args, out var stdout, out var stderr));
        Assert.Empty(stdout);
        Assert.NotEmpty(stderr);
        Assert.DoesNotContain(records, stderr);
        Assert.False(File.Exists(normal));
    }

    [Fact]
    public void RejectsSameCanonicalPathOrExistingReport()
    {
        var records = Records(BodyCorroborates);
        var index = Workbook();
        var bytes = File.ReadAllBytes(records);
        var alias = Path.Combine(_directory, ".", Path.GetFileName(records));
        Assert.Equal(2, Run(Args(records, index, alias), out _, out _));
        Assert.Equal(bytes, File.ReadAllBytes(records));
        var target = At("occupied.json");
        File.WriteAllText(target, "protected");
        Assert.Equal(2, Run(Args(records, index, target), out _, out _));
        Assert.Equal("protected", File.ReadAllText(target));
    }

    [Fact]
    public void RejectsMalformedRecordWithoutEchoingBytesOrLeavingPartialReport()
    {
        var input = At("malformed.json");
        File.WriteAllText(input, "[{\"text\":\"DO_NOT_PRINT_RECORD_VALUE\"},{\"recordId\":\"DO_NOT_PRINT_ID\"}]");
        var target = At("report.json");
        Assert.Equal(2, Run(Args(input, Workbook(), target), out var stdout, out var stderr));
        Assert.Empty(stdout);
        Assert.NotEmpty(stderr);
        Assert.DoesNotContain("DO_NOT_PRINT", stderr);
        Assert.DoesNotContain(input, stderr);
        Assert.False(File.Exists(target));
    }

    private static void AssertNoPrivateText(JsonElement root, string logs)
    {
        var forbidden = new[] { "recordId","admissionId","patientId","patientName","sessionId",
            "text","matchTexts","procedureText","sourceText","acceptedCode","finalCode","clinicalCode","name","label" };
        var markers = new[] { "NAME_PRIVACY_SENTINEL","RECORD_PRIVACY_SENTINEL","CASE_PRIVACY_SENTINEL",
            "EXTRA_PRIVACY_SENTINEL","手术步骤：","切除阑尾。",BodyCorroborates };
        foreach (var marker in markers) Assert.DoesNotContain(marker, logs);
        foreach (var child in Properties(root))
        {
            Assert.DoesNotContain(forbidden, key => string.Equals(key, child.Name, StringComparison.OrdinalIgnoreCase));
            if (child.Value.ValueKind == JsonValueKind.String)
                foreach (var marker in markers) Assert.DoesNotContain(marker, child.Value.GetString()!);
        }
    }

    private static IEnumerable<JsonProperty> Properties(JsonElement node)
    {
        if (node.ValueKind == JsonValueKind.Object)
        {
            foreach (var child in node.EnumerateObject())
            {
                yield return child;
                foreach (var prop in Properties(child.Value)) yield return prop;
            }
        }
        else if (node.ValueKind == JsonValueKind.Array)
        {
            foreach (var child in node.EnumerateArray())
                foreach (var prop in Properties(child)) yield return prop;
        }
    }

    private static int[] Ints(JsonElement array) =>
        array.EnumerateArray().Select(p => p.GetInt32()).ToArray();

    private static string Slice(string text, JsonElement span) =>
        text.Substring(span.GetProperty("start").GetInt32(), span.GetProperty("length").GetInt32());

    private string At(string name) => Path.Combine(_directory, name);
    private static JsonDocument Read(string file) => JsonDocument.Parse(File.ReadAllBytes(file));

    private string Records(params string[] texts)
    {
        var path = At("records.json");
        File.WriteAllText(path, JsonSerializer.Serialize(texts.Select((value, n) => new
        {
            recordOrdinal = 500 + n, recordId = $"RECORD_PRIVACY_SENTINEL-{n}",
            admissionId = "CASE_PRIVACY_SENTINEL", patientName = "EXTRA_PRIVACY_SENTINEL", text = value
        })));
        return path;
    }

    [Theory]
    [InlineData(false, "MissingPathEvidence")]
    [InlineData(true, "UnresolvedIndexEvidence")]
    public void SurfaceFormReviewNeverConsumesTheTargetOrHidesSourceQuality(bool conflictingSource, string expectedStatus)
    {
        var output = At("review.json");
        var index = ExactTitleWorkbook("切除阑尾", conflictingSource);
        Assert.Equal(0, Run(Args(Records("手术名称：阑尾切除术"), index, output, "synthetic"), out _, out _));
        using var report = Read(output);
        var op = Assert.Single(Assert.Single(report.RootElement.GetProperty("records").EnumerateArray())
            .GetProperty("operations").EnumerateArray());
        Assert.Equal(1, op.GetProperty("qualifierCounts").GetProperty("actions").GetInt32());
        Assert.Equal(1, op.GetProperty("qualifierCounts").GetProperty("targets").GetInt32());
        var candidate = Assert.Single(op.GetProperty("pathReview").GetProperty("candidates").EnumerateArray());
        Assert.Equal(expectedStatus, candidate.GetProperty("status").GetString());
        Assert.Equal("切除阑尾", candidate.GetProperty("originalPath").GetString());
        Assert.Equal(new[] { 73 }, Ints(candidate.GetProperty("sourceIds")));
        Assert.Empty(Ints(candidate.GetProperty("matchedNodeIds")));
        Assert.Equal(new[] { 73 }, Ints(candidate.GetProperty("missingNodeIds")));
        Assert.Contains(candidate.GetProperty("qualityFlags").EnumerateArray(),
            flag => flag.GetString() == "SurfaceFormUnverified");
        if (conflictingSource)
            Assert.Contains(candidate.GetProperty("qualityFlags").EnumerateArray(), flag => flag.GetString() == "CodeConflict");
        Assert.False(report.RootElement.GetProperty("codeAssigned").GetBoolean());
    }

    [Fact]
    public void SurfaceFormOutputGateOnlyAcceptsAnActuallyMissingNodeAndRetainsUnresolvedSourcePriority()
    {
        var handler = typeof(Cm3Benchmark).Assembly.GetType("ICD.Engine.ImportCli.Cm3.Cm3OperationReview");
        Assert.NotNull(handler);
        var project = handler.GetMethod("ProjectCandidate", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(project);

        var clean = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(ExactTitleWorkbook("切除阑尾")).Snapshot);
        var valid = new Cm3PathCandidate([73], [2], "12.34", "切除阑尾", "MissingPathEvidence",
            [], [73], ["SurfaceFormUnverified", "MissingPathEvidence"]);
        Assert.NotNull(project.Invoke(null, [clean, valid]));
        Reject(clean, valid with { MatchedNodeIds = [73], MissingNodeIds = [] });
        Reject(clean, valid with { Status = "CompletePathReview" });

        var conflicting = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(
            ExactTitleWorkbook("切除阑尾", true)).Snapshot);
        var issue = valid with { QualityFlags = ["SurfaceFormUnverified", "MissingPathEvidence", "CodeConflict"] };
        Reject(conflicting, issue);
        Assert.NotNull(project.Invoke(null, [conflicting, issue with { Status = "UnresolvedIndexEvidence" }]));
        return;

        void Reject(Cm3IndexSnapshot snapshot, Cm3PathCandidate candidate)
        {
            var exception = Assert.Throws<TargetInvocationException>(() => project.Invoke(null, [snapshot, candidate]));
            Assert.IsType<InvalidDataException>(exception.InnerException);
        }
    }


    [Fact]
    public void AllowsAWholeOriginalSubspanOnlyWithinOnePositivePotentialParent()
    {
        const string text = "😀实际行切除阑尾；随后再次准备";
        const string child = "切除阑尾";
        var clip = new Cm3OperationEvidence(text.IndexOf(child, StringComparison.Ordinal), child.Length,
            "Body", "PerformedEvidence", "PotentialProcedure");
        var parent = clip with { Start = 2, Length = clip.Start + clip.Length - 2 };
        var harness = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(Workbook()).Snapshot);
        var operation = new Cm3OperationHypothesis("BodyOnlyReview", [child], [clip], ["切除"], ["阑尾"], [], [], []);

        var projected = Assert.IsType<JsonElement>(ProjectOperationForTest(text, operation, harness, [parent]));
        var evidence = Assert.Single(projected.GetProperty("evidence").EnumerateArray());
        Assert.Equal(child, Slice(text, evidence));
        Assert.Equal("PerformedEvidence", evidence.GetProperty("state").GetString());
        Assert.Equal("PotentialProcedure", evidence.GetProperty("role").GetString());
        var review = projected.GetProperty("pathReview");
        Assert.Equal("ReviewOnly", review.GetProperty("status").GetString());
        var candidate = Assert.Single(review.GetProperty("candidates").EnumerateArray());
        Assert.Equal(new[] { 55 }, Ints(candidate.GetProperty("sourceIds")));

        foreach (var wrong in new[] { "阑尾", "实际行切除阑尾", "阑尾切除术" })
        {
            var blocked = Assert.IsType<JsonElement>(
                ProjectOperationForTest(text, operation with { MatchTexts = [wrong] }, harness, [parent]));
            Assert.Equal("BlockedEvidence", blocked.GetProperty("pathReview").GetProperty("status").GetString());
            Assert.Empty(blocked.GetProperty("pathReview").GetProperty("candidates").EnumerateArray());
        }
    }

    [Theory]
    [InlineData("Uncertain", "PotentialProcedure")]
    [InlineData("History", "PotentialProcedure")]
    [InlineData("Planned", "PotentialProcedure")]
    [InlineData("Negated", "PotentialProcedure")]
    [InlineData("PerformedEvidence", "AuxiliaryStep")]
    [InlineData("PerformedEvidence", "Context")]
    public void CannotPromoteABodySubspanFromANonPositiveParent(string state, string role)
    {
        const string text = "😀实际行切除阑尾";
        const string child = "切除阑尾";
        var clip = new Cm3OperationEvidence(text.IndexOf(child, StringComparison.Ordinal), child.Length,
            "Body", "PerformedEvidence", "PotentialProcedure");
        var parent = clip with { Start = 2, Length = text.Length - 2, State = state, Role = role };
        var snapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(Workbook()).Snapshot);
        var op = new Cm3OperationHypothesis("BodyOnlyReview", [child], [clip], ["切除"], ["阑尾"], [], [], []);
        AssertProjectionRejected(text, op, snapshot, [parent]);
    }

    [Fact]
    public void CannotStitchBodySubspanAcrossParentSpansOrSplitUtf16Surrogate()
    {
        const string text = "实际😀切除阑尾";
        var child = new Cm3OperationEvidence(4, 4, "Body", "PerformedEvidence", "PotentialProcedure");
        var first = child with { Start = 0, Length = 6 };
        var second = child with { Start = 6, Length = 2 };
        var op = new Cm3OperationHypothesis("BodyOnlyReview", ["切除阑尾"], [child], ["切除"], ["阑尾"], [], [], []);
        var snapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(Workbook()).Snapshot);
        AssertProjectionRejected(text, op, snapshot, [first, second]);

        var split = child with { Start = 3, Length = 5 };
        AssertProjectionRejected(text,
            op with { Evidence = [split], MatchTexts = [text.Substring(split.Start, split.Length)] },
            snapshot, [child with { Start = 0, Length = text.Length }]);

        var opaqueOverlap = child with { State = "Negated", Start = 6, Length = 2 };
        AssertProjectionRejected(text, op, snapshot, [child with { Start = 0, Length = text.Length }, opaqueOverlap]);

        var claimedNegative = child with { State = "Negated" };
        AssertProjectionRejected(text, op with { Evidence = [claimedNegative] }, snapshot,
            [child with { Start = 0, Length = text.Length }]);
    }

    [Fact]
    public void BilingualExtentOutputRequiresUnconsumedEntireChainAndRetainsSourceQuality()
    {
        var project = typeof(Cm3OperationReview).GetMethod("ProjectCandidate", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(project);
        var clean = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(Workbook(withRepeatedChild: true)).Snapshot);
        string[] flags = ["SurfaceFormUnverified", "MissingPathEvidence", "SourceBilingualExtentEvidence", "SourceLateralityUnspecified"];
        var valid = new Cm3PathCandidate([42, 82], [2, 4], "33.33", "阑尾切除术$阑尾切除术",
            "MissingPathEvidence", [], [42, 82], flags);
        Assert.NotNull(project.Invoke(null, [clean, valid]));
        Assert.NotNull(project.Invoke(null, [clean, valid with { QualityFlags = flags[..3] }]));
        Reject(clean, valid with { MatchedNodeIds = [42], MissingNodeIds = [82] });
        Reject(clean, valid with { Status = "CompletePathReview" });
        Reject(clean, valid with { QualityFlags = ["MissingPathEvidence", "SourceBilingualExtentEvidence"] });
        Reject(clean, valid with { QualityFlags = ["SurfaceFormUnverified", "MissingPathEvidence", "SourceLateralityUnspecified"] });

        var bad = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(ExactTitleWorkbook("切除阑尾", true)).Snapshot);
        var conflicting = new Cm3PathCandidate([73], [2], "12.34", "切除阑尾",
            "MissingPathEvidence", [], [73], [.. flags, "CodeConflict"]);
        Reject(bad, conflicting);
        Assert.NotNull(project.Invoke(null, [bad, conflicting with { Status = "UnresolvedIndexEvidence" }]));
        return;

        void Reject(Cm3IndexSnapshot snapshot, Cm3PathCandidate candidate)
        {
            var exception = Assert.Throws<TargetInvocationException>(() => project.Invoke(null, [snapshot, candidate]));
            Assert.IsType<InvalidDataException>(exception.InnerException);
        }
    }

    private static JsonElement ProjectOperationForTest(string text, Cm3OperationHypothesis operation,
        Cm3IndexSnapshot snapshot, Cm3OperationEvidence[] available)
    {
        var type = typeof(Cm3OperationReview);
        var project = type.GetMethod("ProjectOperation", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(project);
        // Only the original and proposed metadata differ; the same production projection/reviewer runs.
        var evidenceType = type.GetNestedType("EvidenceProjection", BindingFlags.NonPublic);
        Assert.NotNull(evidenceType);
        var setType = typeof(HashSet<>).MakeGenericType(evidenceType);
        var set = Activator.CreateInstance(setType);
        var add = setType.GetMethod("Add");
        Assert.NotNull(add);
        foreach (var piece in available)
        {
            var value = Activator.CreateInstance(evidenceType, piece.Start, piece.Length, piece.Source, piece.State, piece.Role);
            add.Invoke(set, [value]);
        }
        var actual = project.Invoke(null, [1, text, set, operation, snapshot]);
        return JsonSerializer.SerializeToElement(actual, new JsonSerializerOptions(JsonSerializerDefaults.Web));
    }

    private static void AssertProjectionRejected(string text, Cm3OperationHypothesis operation,
        Cm3IndexSnapshot snapshot, Cm3OperationEvidence[] available)
    {
        var exception = Assert.Throws<TargetInvocationException>(
            () => ProjectOperationForTest(text, operation, snapshot, available));
        Assert.IsType<InvalidDataException>(exception.InnerException);
    }


    [Fact]
    public void WholeUncertainBodyParentIsAnAnonymousContextItemButNeverQueriesItsLiteralIndexLeaf()
    {
        const string text = "😀切除阑尾";
        var source = new Cm3OperationEvidence(2, 4, "Body", "Uncertain", "PotentialProcedure");
        var snapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(Workbook()).Snapshot);
        var op = new Cm3OperationHypothesis("BodyContextReview", [], [source], ["切除"], ["阑尾"], [], [], []);
        var projected = ProjectOperationForTest(text, op, snapshot, [source]);

        Assert.Equal("BodyContextReview", projected.GetProperty("status").GetString());
        var evidence = Assert.Single(projected.GetProperty("evidence").EnumerateArray());
        Assert.Equal(2, evidence.GetProperty("start").GetInt32());
        Assert.Equal(4, evidence.GetProperty("length").GetInt32());
        Assert.Equal("切除阑尾", Slice(text, evidence));
        Assert.Equal("Uncertain", evidence.GetProperty("state").GetString());
        Assert.Equal("PotentialProcedure", evidence.GetProperty("role").GetString());
        var review = projected.GetProperty("pathReview");
        Assert.Equal("BlockedEvidence", review.GetProperty("status").GetString());
        Assert.Equal(0, review.GetProperty("totalCandidateCount").GetInt32());
        Assert.Empty(review.GetProperty("candidates").EnumerateArray());
        Assert.DoesNotContain("切除阑尾", projected.ToString(), StringComparison.Ordinal);
        AssertProjectionRejected(text, op with { MatchTexts = ["切除阑尾"] }, snapshot, [source]);
    }

    [Theory]
    [InlineData("PerformedEvidence", "PotentialProcedure")]
    [InlineData("Planned", "PotentialProcedure")]
    [InlineData("Negated", "PotentialProcedure")]
    [InlineData("History", "PotentialProcedure")]
    [InlineData("Observation", "PotentialProcedure")]
    [InlineData("Uncertain", "AuxiliaryStep")]
    [InlineData("Uncertain", "Context")]
    public void ContextModeRefusesAnyOtherOriginalStateOrRoleEvenIfCoordinatesExist(string state, string role)
    {
        const string text = "😀切除阑尾";
        var source = new Cm3OperationEvidence(2, 4, "Body", state, role);
        var snapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(Workbook()).Snapshot);
        var op = new Cm3OperationHypothesis("BodyContextReview", [], [source], ["切除"], ["阑尾"], [], [], []);
        AssertProjectionRejected(text, op, snapshot, [source]);
    }

    [Fact]
    public void ContextEvidenceCannotContaminateAnExistingPositiveOperationOrBeStitchedFromOtherSpans()
    {
        const string text = "😀阑尾切除术；切除阑尾";
        var title = new Cm3OperationEvidence(2, 5, "Title", "TitleEvidenceOnly", "Title");
        var context = new Cm3OperationEvidence(8, 4, "Body", "Uncertain", "PotentialProcedure");
        var snapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(Workbook()).Snapshot);

        var positive = new Cm3OperationHypothesis("TitleOnlyReview", ["阑尾切除术"], [title], ["切除"], ["阑尾"], [], [], []);
        Assert.Equal("ReviewOnly", ProjectOperationForTest(text, positive, snapshot, [title, context])
            .GetProperty("pathReview").GetProperty("status").GetString());
        AssertProjectionRejected(text, positive with { Evidence = [title, context] }, snapshot, [title, context]);

        var standalone = positive with { Status = "BodyContextReview", MatchTexts = [], Evidence = [context] };
        AssertProjectionRejected(text, standalone with { Evidence = [title, context] }, snapshot, [title, context]);
        AssertProjectionRejected(text, standalone with { Evidence = [context with { Start = 9, Length = 3 }] },
            snapshot, [title, context]); // proper subspan is not the original 3A context parent
        AssertProjectionRejected(text, standalone, snapshot,
            [context with { Length = 2 }, context with { Start = 10, Length = 2 }]); // two contiguous original parents
        AssertProjectionRejected(text, standalone with { Evidence = [context with { Start = 1, Length = 2 }] },
            snapshot, [context with { Start = 1, Length = 2 }]); // can't split UTF-16 even with matching metadata

        var doubleClassified = context with { State = "PerformedEvidence" };
        AssertProjectionRejected(text, standalone, snapshot, [context, doubleClassified]);
    }


    [Fact]
    public void KeepsContextItemsAfterExistingOptionsAndOutOfOperationAndCandidateCounts()
    {
        const string uncertainRecord = "😀\n手术步骤：局部情况尚待核，本次已切除左侧肾囊肿。";
        const string mixed = "手术名称：阑尾切除术\n手术步骤：局部情况尚待核，本次已切除左侧肾囊肿。";
        var output = At("context-review.json");
        Assert.Equal(0, Run(Args(Records(uncertainRecord, mixed), Workbook(), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var root = report.RootElement;
        var records = root.GetProperty("records");
        var context = Assert.Single(records[0].GetProperty("operations").EnumerateArray());
        var both = records[1].GetProperty("operations");
        Assert.Equal(2, both.GetArrayLength());
        Assert.Equal("TitleOnlyReview", both[0].GetProperty("status").GetString());
        Assert.Equal(1, both[0].GetProperty("operationOrdinal").GetInt32());
        Assert.Equal("ReviewOnly", both[0].GetProperty("pathReview").GetProperty("status").GetString());
        Assert.Equal(new[] { 42 }, Ints(Assert.Single(both[0].GetProperty("pathReview").GetProperty("candidates")
            .EnumerateArray()).GetProperty("sourceIds")));
        foreach (var item in new[] { context, both[1] })
        {
            Assert.Equal("BodyContextReview", item.GetProperty("status").GetString());
            var body = Assert.Single(item.GetProperty("evidence").EnumerateArray());
            Assert.Equal("Uncertain", body.GetProperty("state").GetString());
            Assert.Equal("PotentialProcedure", body.GetProperty("role").GetString());
            Assert.Equal("BlockedEvidence", item.GetProperty("pathReview").GetProperty("status").GetString());
            Assert.Empty(item.GetProperty("pathReview").GetProperty("candidates").EnumerateArray());
        }
        Assert.Equal("本次已切除左侧肾囊肿", Slice(uncertainRecord, Assert.Single(context.GetProperty("evidence").EnumerateArray())));
        var summary = root.GetProperty("summary");
        Assert.Equal(1, summary.GetProperty("recordsWithOperations").GetInt32());
        Assert.Equal(1, summary.GetProperty("operationHypothesisCount").GetInt32());
        Assert.Equal(2, summary.GetProperty("bodyContextReviewCount").GetInt32());
        Assert.Equal(3, summary.GetProperty("reviewItemCount").GetInt32());
        Assert.Equal(3, summary.GetProperty("operationEvidenceCount").GetInt32());
        Assert.Equal(2, summary.GetProperty("operationStatuses").GetProperty("BodyContextReview").GetInt32());
        Assert.Equal(2, summary.GetProperty("pathReviewStatuses").GetProperty("BlockedEvidence").GetInt32());
        Assert.Equal(1, summary.GetProperty("candidateCount").GetInt32());
        Assert.Equal(1, summary.GetProperty("recordsWithCandidates").GetInt32());
        Assert.Equal(1, summary.GetProperty("operationsWithCandidates").GetInt32());
        Assert.False(root.GetProperty("codeAssigned").GetBoolean());
    }

    [Fact]
    public void TerminologyAliasProjectionRequiresAllPathNodesMissingAndKeepsUnresolvedSourcePriority()
    {
        var project = typeof(Cm3OperationReview).GetMethod("ProjectCandidate", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(project);
        var clean = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(TerminologyWorkbook(false)).Snapshot);
        string[] flags = ["SurfaceFormUnverified", "MissingPathEvidence", "SourceTerminologyAliasEvidence", "SourceLateralityUnspecified"];
        var valid = new Cm3PathCandidate([21, 22], [2, 3], "12.34", "活组织检查$胰腺", "MissingPathEvidence", [], [21, 22], flags);
        Assert.NotNull(project.Invoke(null, [clean, valid]));
        Assert.NotNull(project.Invoke(null, [clean, valid with { QualityFlags = flags[..3] }]));
        Reject(clean, valid with { MatchedNodeIds = [21], MissingNodeIds = [22] });
        Reject(clean, valid with { Status = "CompletePathReview" });
        Reject(clean, valid with { QualityFlags = ["MissingPathEvidence", "SourceTerminologyAliasEvidence"] });
        Reject(clean, valid with { QualityFlags = [.. flags, "SourceBilingualExtentEvidence"] });
        Reject(clean, valid with { QualityFlags = ["SurfaceFormUnverified", "MissingPathEvidence", "SourceLateralityUnspecified"] });

        var conflicted = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(TerminologyWorkbook(true)).Snapshot);
        var issue = valid with { QualityFlags = [.. flags, "CodeConflict"] };
        Reject(conflicted, issue);
        Assert.NotNull(project.Invoke(null, [conflicted, issue with { Status = "UnresolvedIndexEvidence" }]));
        return;

        void Reject(Cm3IndexSnapshot snapshot, Cm3PathCandidate candidate)
        {
            var error = Assert.Throws<TargetInvocationException>(() => project.Invoke(null, [snapshot, candidate]));
            Assert.IsType<InvalidDataException>(error.InnerException);
        }
    }

    private string TerminologyWorkbook(bool conflictingEnglishCode)
    {
        var path = At(conflictingEnglishCode ? "terminology-conflicting.xlsx" : "terminology-index.xlsx");
        XlsxCell[][] rows =
        [
            [new("21"), new("活组织检查"), new("Biopsy"), new("活组织检查"), new(""), new("0"), new("0"),
                new("活组织检查"), new("0")],
            [new("22"), new("―胰腺 12.34"), new(conflictingEnglishCode ? "–Pancreas 12.98" : "–Pancreas 12.34"),
                new("―胰腺"), new("12.34"), new("1"), new("21"), new("活组织检查$胰腺"), new("0")]
        ];
        SimpleXlsxWriter.WriteWorkbook(path, [new("索引中英对照", Headers, Enumerable.Repeat(22d, 9).ToArray(), rows)]);
        return path;
    }


    [Theory]
    [InlineData("右踝骨折切开复位内固定术", false)]
    [InlineData("右外踝骨折切开复位内固定装置植入术", true)]
    public void DirectSeeReferralProjectsDistinctOfficialSourceAndTargetWithoutConsumingEither(string title, bool subsite)
    {
        var output = At("direct-see-review.json");
        var records = Records("😀\n手术名称：" + title);
        Assert.Equal(0, Run(Args(records, ReferralWorkbook(), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var root = report.RootElement;
        var op = Assert.Single(root.GetProperty("records")[0].GetProperty("operations").EnumerateArray());
        var candidate = Assert.Single(op.GetProperty("pathReview").GetProperty("candidates").EnumerateArray());
        Assert.Equal("UnresolvedIndexEvidence", candidate.GetProperty("status").GetString());
        Assert.Equal(new[] { 901, 902, 904, 905, 906 }, Ints(candidate.GetProperty("sourceIds")));
        Assert.Equal(new[] { 2, 3, 5, 6, 7 }, Ints(candidate.GetProperty("excelRows")));
        Assert.Equal("71.36", candidate.GetProperty("rawCodeE").GetString());
        Assert.Equal(ReferralTargetPath, candidate.GetProperty("originalPath").GetString());
        Assert.Empty(Ints(candidate.GetProperty("matchedNodeIds")));
        Assert.Equal(new[] { 901, 902, 904, 905, 906 }, Ints(candidate.GetProperty("missingNodeIds")));

        var flags = candidate.GetProperty("qualityFlags").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Contains("SourceSeeReferralEvidence", flags);
        Assert.Contains("SurfaceFormUnverified", flags);
        Assert.Contains("SourceLateralityUnspecified", flags);
        Assert.Contains("Directive:See", flags);
        Assert.Contains("Directive:SeeAlso", flags);
        Assert.Contains("IndexDirectiveUnconsumed", flags);
        Assert.Equal(subsite, flags.Contains("SourceSubsiteUnspecified"));
        Assert.DoesNotContain("SourceBilingualExtentEvidence", flags);
        Assert.DoesNotContain("SourceTerminologyAliasEvidence", flags);

        var r = candidate.GetProperty("directiveReferral");
        Assert.Equal("See", r.GetProperty("kind").GetString());
        Assert.Equal(new[] { 901, 902, 903 }, Ints(r.GetProperty("sourceIds")));
        Assert.Equal(new[] { 2, 3, 4 }, Ints(r.GetProperty("sourceExcelRows")));
        Assert.Equal(string.Empty, r.GetProperty("sourceRawCodeE").GetString());
        Assert.Equal(ReferralSourcePath, r.GetProperty("sourceOriginalPath").GetString());
        Assert.Equal("D", r.GetProperty("directiveColumn").GetString());
        Assert.Equal(ReferralRawDirective, r.GetProperty("directiveRawText").GetString());
        Assert.Equal(new[] { 901, 902, 904 }, Ints(r.GetProperty("targetAnchorIds")));
        Assert.Equal(new[] { 2, 3, 5 }, Ints(r.GetProperty("targetAnchorExcelRows")));
        Assert.Equal(ReferralAnchorPath, r.GetProperty("targetAnchorOriginalPath").GetString());
        Assert.False(root.GetProperty("codeAssigned").GetBoolean());
        Assert.DoesNotContain(Properties(r), p => p.Name is "text" or "matchTexts" or "recordId");
    }

    [Theory]
    [InlineData("右踝关节骨折切开复位内固定术", false)]
    [InlineData("右踝开放性骨折复位内固定术", false)]
    [InlineData("右踝骨折闭合复位内固定术", false)]
    [InlineData("右踝骨折切开复位内固定术", true)]
    public void DirectSeeReferralDoesNotInventRouteOrTreatSeeAlsoAsAReferral(string title, bool seeAlso)
    {
        var output = At("negative-direct-see-review.json");
        Assert.Equal(0, Run(Args(Records("手术名称：" + title), ReferralWorkbook(seeAlso), output, "synthetic"),
            out _, out _));
        using var report = Read(output);
        var candidates = report.RootElement.GetProperty("records")[0].GetProperty("operations").EnumerateArray()
            .SelectMany(o => o.GetProperty("pathReview").GetProperty("candidates").EnumerateArray()).ToArray();
        Assert.DoesNotContain(candidates, c => c.TryGetProperty("directiveReferral", out _));
    }

    [Fact]
    public void DirectSeeProjectionRequiresOfficialRawCellsAnUnconsumedPathAndAnActualTargetAnchor()
    {
        var snapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(ReferralWorkbook()).Snapshot);
        var valid = Assert.Single(Cm3OperationPathReviewer.ReviewExactTitle(snapshot, ["右踝骨折切开复位内固定术"]).Candidates);
        var project = typeof(Cm3OperationReview).GetMethod("ProjectCandidate", BindingFlags.Static | BindingFlags.NonPublic);
        Assert.NotNull(project);
        var property = typeof(Cm3PathCandidate).GetProperty("DirectiveReferral");
        Assert.NotNull(property);
        Assert.NotNull(property.GetValue(valid));
        Assert.NotNull(project.Invoke(null, [snapshot, valid]));

        Reject(AlterReferral(2, new[] { 2, 3, 5 })); // wrong physical source row
        Reject(AlterReferral(3, "91.91")); // no code in official redirect E
        Reject(AlterReferral(4, "FREE_TEXT_SENTINEL")); // not official H
        Reject(AlterReferral(5, "C")); // D proof must not be relabelled
        Reject(AlterReferral(6, "FREE_TEXT_SENTINEL")); // not official D
        Reject(AlterReferral(7, new[] { 901, 902, 903 })); // source masquerading as target
        Reject(AlterReferral(8, new[] { 2, 3, 6 })); // wrong physical anchor row
        Reject(AlterReferral(9, ReferralTargetPath)); // substituted descendant H

        var noObject = valid with { };
        property.SetValue(noObject, null);
        Reject(noObject);
        Reject(valid with { QualityFlags = valid.QualityFlags.Where(s => s != "SourceSeeReferralEvidence").ToArray() });
        Reject(valid with { QualityFlags = [.. valid.QualityFlags, "SourceTerminologyAliasEvidence"] });
        Reject(valid with { QualityFlags = valid.QualityFlags.Where(s => s != "Directive:SeeAlso").ToArray() });
        Reject(valid with { QualityFlags = valid.QualityFlags.Where(s => s != "IndexDirectiveUnconsumed").ToArray() });
        Reject(valid with { Status = "MissingPathEvidence" }); // the directive remains unresolved
        Reject(valid with { MatchedNodeIds = [906], MissingNodeIds = [901, 902, 904, 905] });
        Reject(valid with
        {
            SourceIds = [901, 902, 904, 907], ExcelRows = [2, 3, 5, 8], OriginalPath = ReferralAnchorPath + "$伴内固定",
            MissingNodeIds = [901, 902, 904, 907]
        }); // Same E and leaf words, but the true branch never went through open reduction.

        return;
        Cm3PathCandidate AlterReferral(int ordinal, object value)
        {
            var copy = valid with { };
            object[] args = ["See", new[] { 901, 902, 903 }, new[] { 2, 3, 4 }, string.Empty,
                ReferralSourcePath, "D", ReferralRawDirective, new[] { 901, 902, 904 }, new[] { 2, 3, 5 }, ReferralAnchorPath];
            args[ordinal] = value;
            property.SetValue(copy, Activator.CreateInstance(property.PropertyType, args));
            return copy;
        }
        void Reject(Cm3PathCandidate candidate)
        {
            var e = Assert.Throws<TargetInvocationException>(() => project.Invoke(null, [snapshot, candidate]));
            Assert.IsType<InvalidDataException>(e.InnerException);
        }
    }

    [Fact]
    public void OrdinaryCandidateKeepsOldJsonShapeWithoutEvenANullReferralProperty()
    {
        var output = At("ordinary-no-referral.json");
        Assert.Equal(0, Run(Args(Records("手术名称：阑尾切除术"), Workbook(), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var candidate = Assert.Single(report.RootElement.GetProperty("records")[0].GetProperty("operations")[0]
            .GetProperty("pathReview").GetProperty("candidates").EnumerateArray());
        Assert.Equal(new[] { 42 }, Ints(candidate.GetProperty("sourceIds")));
        Assert.False(candidate.TryGetProperty("directiveReferral", out _));
    }

    private const string ReferralRoot = "复位术,减缩术―另见 切除术,按部位";
    private const string ReferralFracture = "骨折（骨） （伴石膏管型） （伴夹板） （伴牵引装置）（闭合的）";
    private const string ReferralRawDirective = "――踝―见 复位,骨折,腿";
    private const string ReferralSourcePath = ReferralRoot + "$" + ReferralFracture + "$踝―见 复位,骨折,腿";
    private const string ReferralAnchorPath = ReferralRoot + "$" + ReferralFracture + "$腿（闭合的） NEC";
    private const string ReferralTargetPath = ReferralAnchorPath + "$开放性$伴内固定";

    private string ReferralWorkbook(bool seeAlso = false)
    {
        var path = At("direct-see.xlsx");
        var raw = seeAlso ? "――踝―另见 复位,骨折,腿" : ReferralRawDirective;
        var sourceH = ReferralRoot + "$" + ReferralFracture + "$" + raw[2..];
        XlsxCell[][] rows =
        [
            [new("901"), new(ReferralRoot), new("Reduction-see also Excision, by site"), new(ReferralRoot), new(""), new("0"),
             new("0"), new(ReferralRoot), new("0")],
            [new("902"), new("―" + ReferralFracture + " 71.00"), new("– fracture(bone)(with cast)(with splint)(withtraction device)(closed) 71.00"),
             new("―" + ReferralFracture), new("71.00"), new("1"), new("901"), new(ReferralRoot + "$" + ReferralFracture), new("0")],
            [new("903"), new(raw), new(seeAlso ? "–– ankle-see also Reduction, fracture, leg" : "–– ankle-see Reduction, fracture, leg"),
             new(raw), new(""), new("2"), new("902"), new(sourceH), new("0")],
            [new("904"), new("――腿（闭合的） NEC 71.06"), new("–– leg(closed) NEC 71.06"), new("――腿（闭合的） NEC"),
             new("71.06"), new("2"), new("902"), new(ReferralAnchorPath), new("0")],
            [new("905"), new("―――开放性 71.26"), new("––– open 71.26"), new("―――开放性"), new("71.26"), new("3"),
             new("904"), new(ReferralAnchorPath + "$开放性"), new("0")],
            [new("906"), new("――――伴内固定 71.36"), new("–––– with internal fixation 71.36"), new("――――伴内固定"), new("71.36"),
             new("4"), new("905"), new(ReferralTargetPath), new("0")],
            [new("907"), new("―――伴内固定 71.36"), new("––– with internal fixation 71.36"), new("―――伴内固定"), new("71.36"),
             new("3"), new("904"), new(ReferralAnchorPath + "$伴内固定"), new("0")]
        ];
        SimpleXlsxWriter.WriteWorkbook(path, [new("索引中英对照", Headers, Enumerable.Repeat(22d, 9).ToArray(), rows)]);
        return path;
    }


    [Fact]
    public void BilingualPelvicRegionProjectsOnlyTheRouteNeutralOfficialParentChain()
    {
        var output = At("pelvic-region-review.json");
        var input = Records("😀\n手术名称：盆腔粘连松解术");
        Assert.Equal(0, Run(Args(input, PelvicRegionWorkbook(), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var root = report.RootElement;
        var op = Assert.Single(root.GetProperty("records")[0].GetProperty("operations").EnumerateArray());
        var review = op.GetProperty("pathReview");
        Assert.Equal("ReviewOnly", review.GetProperty("status").GetString());
        var candidate = Assert.Single(review.GetProperty("candidates").EnumerateArray());
        Assert.Equal(new[] { 201, 202, 203 }, Ints(candidate.GetProperty("sourceIds")));
        Assert.Equal(new[] { 2, 3, 4 }, Ints(candidate.GetProperty("excelRows")));
        Assert.Equal("松解术$粘连$骨盆", candidate.GetProperty("originalPath").GetString());
        Assert.Equal("23.45", candidate.GetProperty("rawCodeE").GetString());
        Assert.Equal("MissingPathEvidence", candidate.GetProperty("status").GetString());
        Assert.Empty(Ints(candidate.GetProperty("matchedNodeIds")));
        Assert.Equal(new[] { 201, 202, 203 }, Ints(candidate.GetProperty("missingNodeIds")));
        var flags = candidate.GetProperty("qualityFlags").EnumerateArray().Select(f => f.GetString()).ToArray();
        Assert.Equal(new[] { "MissingPathEvidence", "SourceBilingualPelvicRegionEvidence", "SurfaceFormUnverified" }, flags);
        Assert.False(candidate.TryGetProperty("directiveReferral", out _));
        Assert.False(root.GetProperty("codeAssigned").GetBoolean());
        Assert.DoesNotContain(Properties(candidate), p => p.Name is "text" or "matchTexts" or "recordId");
    }

    [Theory]
    [InlineData("腹腔镜下盆腔粘连松解术", true)]
    [InlineData("开腹盆腔粘连松解术", true)]
    [InlineData("盆腔腹膜粘连松解术", true)]
    [InlineData("盆腔附件粘连松解术", true)]
    [InlineData("双侧盆腔粘连松解术", true)]
    [InlineData("未行盆腔粘连松解术", true)]
    [InlineData("拟行盆腔粘连松解术", true)]
    [InlineData("骨盆粘连松解术", true)]
    [InlineData("盆腔粘连松解术", false)]
    public void BilingualPelvicRegionDoesNotRemoveExplicitQualifiersOrProceedWithoutAnIndependentWitness(string title, bool witness)
    {
        var output = At("pelvic-negative.json");
        Assert.Equal(0, Run(Args(Records("手术名称：" + title), PelvicRegionWorkbook(witness), output, "synthetic"),
            out _, out _));
        using var report = Read(output);
        var operations = report.RootElement.GetProperty("records")[0].GetProperty("operations").EnumerateArray();
        var candidates = operations.SelectMany(o => o.GetProperty("pathReview").GetProperty("candidates").EnumerateArray());
        Assert.DoesNotContain(candidates, c => c.GetProperty("qualityFlags").EnumerateArray()
            .Any(f => f.GetString() == "SourceBilingualPelvicRegionEvidence"));
    }

    [Fact]
    public void BilingualPelvicProjectionRejectsFalseConsumptionOtherBranchesAndConflictingBridgeFlags()
    {
        var snapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(PelvicRegionWorkbook()).Snapshot);
        var valid = Assert.Single(Cm3OperationPathReviewer.Review(snapshot, ["盆腔粘连松解术"]).Candidates);
        var project = typeof(Cm3OperationReview).GetMethod("ProjectCandidate", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(project);
        Assert.NotNull(project.Invoke(null, [snapshot, valid]));
        Assert.DoesNotContain(Cm3OperationPathReviewer.ReviewExactTitle(snapshot, ["盆腔粘连松解术"]).Candidates,
            candidate => candidate.QualityFlags.Contains("SourceBilingualPelvicRegionEvidence", StringComparer.Ordinal));

        Reject(snapshot, valid with { MatchedNodeIds = [201], MissingNodeIds = [202, 203] });
        Reject(snapshot, valid with { Status = "CompletePathReview", MatchedNodeIds = [201, 202, 203], MissingNodeIds = [] });
        Reject(snapshot, valid with { Status = "UnresolvedIndexEvidence" });
        Reject(snapshot, valid with { QualityFlags = valid.QualityFlags.Where(f => f != "SurfaceFormUnverified").ToArray() });
        foreach (var flag in new[] { "SourceBilingualExtentEvidence", "SourceTerminologyAliasEvidence", "SourceSeeReferralEvidence",
                                     "SourceLateralityUnspecified", "SourceSubsiteUnspecified" })
            Reject(snapshot, valid with { QualityFlags = [.. valid.QualityFlags, flag] });

        var referralIndex = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(ReferralWorkbook()).Snapshot);
        var foreignReferral = Assert.Single(Cm3OperationPathReviewer.ReviewExactTitle(referralIndex,
            ["右踝骨折切开复位内固定术"]).Candidates).DirectiveReferral;
        Assert.NotNull(foreignReferral);
        Reject(snapshot, valid with { DirectiveReferral = foreignReferral });

        Reject(snapshot, valid with
        {
            SourceIds = [201, 202, 205], ExcelRows = [2, 3, 6], OriginalPath = "松解术$粘连$腹膜（骨盆）",
            MissingNodeIds = [201, 202, 205]
        }); // True same-code sibling is a different organ.
        Reject(snapshot, valid with
        {
            SourceIds = [201, 202, 203, 204], ExcelRows = [2, 3, 4, 5], OriginalPath = "松解术$粘连$骨盆$腹腔镜的",
            RawCodeE = "23.46", MissingNodeIds = [201, 202, 203, 204]
        }); // True descendant adds an unproven operative route.
        var noProof = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(PelvicRegionWorkbook(false)).Snapshot);
        Reject(noProof, valid); // Same target cells, but no independently documented bilingual use.
        return;

        void Reject(Cm3IndexSnapshot context, Cm3PathCandidate candidate)
        {
            var ex = Assert.Throws<TargetInvocationException>(() => project.Invoke(null, [context, candidate]));
            Assert.IsType<InvalidDataException>(ex.InnerException);
        }
    }


    [Fact]
    public void BilingualPelvicOperationScopeGateOmitsOnlyTheNewCandidateIfTheOperationHasKnownQualifiers()
    {
        const string text = "盆腔粘连松解术";
        var evidence = new Cm3OperationEvidence(0, text.Length, "Title", "TitleEvidenceOnly", "Title");
        var snapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(PelvicRegionWorkbook()).Snapshot);
        var op = new Cm3OperationHypothesis("TitleOnlyReview", [text], [evidence], ["松解"], ["盆腔粘连"], [], [], []);
        Assert.Equal("ReviewOnly", ProjectOperationForTest(text, op, snapshot, [evidence])
            .GetProperty("pathReview").GetProperty("status").GetString());

        foreach (var qualified in new[]
        {
            op with { Approaches = ["腹腔镜"] },
            op with { Lateralities = ["左侧"] },
            op with { Extents = ["部分"] },
            op with { Actions = ["松解", "切除"] },
            op with { Targets = ["盆腔粘连", "附件"] }
        })
        {
            var path = ProjectOperationForTest(text, qualified, snapshot, [evidence]).GetProperty("pathReview");
            Assert.Equal("NoCandidates", path.GetProperty("status").GetString());
            Assert.Equal(0, path.GetProperty("totalCandidateCount").GetInt32());
            Assert.Empty(path.GetProperty("candidates").EnumerateArray());
        }

        const string ordinary = "阑尾切除术";
        var oldEvidence = evidence with { Length = ordinary.Length };
        var oldSnapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(Workbook()).Snapshot);
        var oldOperation = new Cm3OperationHypothesis("TitleOnlyReview", [ordinary], [oldEvidence], ["切除"], ["阑尾"],
            ["腹腔镜"], [], []);
        Assert.Equal("ReviewOnly", ProjectOperationForTest(ordinary, oldOperation, oldSnapshot, [oldEvidence])
            .GetProperty("pathReview").GetProperty("status").GetString());
    }

    private string PelvicRegionWorkbook(bool witness = true)
    {
        var path = At(witness ? "pelvic-region-proof.xlsx" : "pelvic-region-no-proof.xlsx");
        List<XlsxCell[]> rows =
        [
            [new("201"), new("松解术"), new("Lysis"), new("松解术"), new(""), new("0"), new("0"), new("松解术"), new("0")],
            [new("202"), new("―粘连"), new("– adhesions"), new("―粘连"), new(""), new("1"), new("201"), new("松解术$粘连"), new("0")],
            [new("203"), new("――骨盆 23.45"), new("–– pelvic 23.45"), new("――骨盆"), new("23.45"), new("2"), new("202"),
             new("松解术$粘连$骨盆"), new("0")],
            [new("204"), new("―――腹腔镜的 23.46"), new("––– laparoscopic 23.46"), new("―――腹腔镜的"), new("23.46"),
             new("3"), new("203"), new("松解术$粘连$骨盆$腹腔镜的"), new("0")],
            [new("205"), new("――腹膜（骨盆） 23.45"), new("–– peritoneum(pelvic) 23.45"), new("――腹膜（骨盆）"),
             new("23.45"), new("2"), new("202"), new("松解术$粘连$腹膜（骨盆）"), new("0")],
            [new("206"), new("――附件 23.45"), new("–– adnexa 23.45"), new("――附件"), new("23.45"), new("2"), new("202"),
             new("松解术$粘连$附件"), new("0")]
        ];
        if (witness)
        {
            rows.Add([new("301"), new("闭塞术"), new("Obliteration"), new("闭塞术"), new(""), new("0"), new("0"), new("闭塞术"), new("0")]);
            rows.Add([new("302"), new("―盆腔 17.21"), new("– pelvic 17.21"), new("―盆腔"), new("17.21"), new("1"), new("301"),
                new("闭塞术$盆腔"), new("0")]);
        }
        SimpleXlsxWriter.WriteWorkbook(path, [new("索引中英对照", Headers, Enumerable.Repeat(22d, 9).ToArray(), rows)]);
        return path;
    }


    [Theory]
    [InlineData("手术名称：左侧喉返神经探查术\n手术步骤：探查左喉返神经。", true)]
    [InlineData("手术名称：喉返神经探查术", false)]
    public void NamedNerveNecProjectsOfficialSameActionOnlyWithoutConsumingNamedNerve(string text, bool hasSide)
    {
        var output = At("named-nerve-review.json");
        Assert.Equal(0, Run(Args(Records(text), NamedNerveNecWorkbook(), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var op = Assert.Single(report.RootElement.GetProperty("records")[0].GetProperty("operations").EnumerateArray());
        Assert.Equal(hasSide ? "BodySupportedReview" : "TitleOnlyReview", op.GetProperty("status").GetString());
        Assert.Equal(hasSide ? 2 : 0, op.GetProperty("qualifierCounts").GetProperty("lateralities").GetInt32());
        Assert.Equal(hasSide ? 2 : 1, op.GetProperty("evidence").GetArrayLength());
        var review = op.GetProperty("pathReview");
        Assert.Equal("ReviewOnly", review.GetProperty("status").GetString());
        var candidate = Assert.Single(review.GetProperty("candidates").EnumerateArray());
        Assert.Equal(new[] { 701, 702 }, Ints(candidate.GetProperty("sourceIds")));
        Assert.Equal(new[] { 2, 3 }, Ints(candidate.GetProperty("excelRows")));
        Assert.Equal(NamedNerveNecRoot + "$" + NamedNerveNecLabel, candidate.GetProperty("originalPath").GetString());
        Assert.Equal("11.11", candidate.GetProperty("rawCodeE").GetString());
        Assert.Equal("UnresolvedIndexEvidence", candidate.GetProperty("status").GetString());
        Assert.Empty(Ints(candidate.GetProperty("matchedNodeIds")));
        Assert.Equal(new[] { 701, 702 }, Ints(candidate.GetProperty("missingNodeIds")));
        var flags = candidate.GetProperty("qualityFlags").EnumerateArray().Select(x => x.GetString()).ToArray();
        Assert.Contains("SourceNamedNerveNecEvidence", flags);
        Assert.Contains("SpecificNerveUnverified", flags);
        Assert.Contains("NecApplicabilityUnverified", flags);
        Assert.Contains("SurfaceFormUnverified", flags);
        Assert.Contains("MissingPathEvidence", flags);
        Assert.Contains("IndexDirectiveUnconsumed", flags);
        Assert.Contains("Directive:SeeAlso", flags);
        Assert.Equal(hasSide, flags.Contains("SourceLateralityUnspecified"));
        Assert.False(candidate.TryGetProperty("directiveReferral", out _));
        Assert.False(report.RootElement.GetProperty("codeAssigned").GetBoolean());
        Assert.DoesNotContain(Properties(candidate), p => p.Name is "text" or "matchTexts" or "recordId");
    }

    [Theory]
    [InlineData("腹腔镜下喉返神经探查术", true)]
    [InlineData("喉返神经切断术", true)]
    [InlineData("喉返神经修复术", true)]
    [InlineData("喉返神经与颈动脉探查术", true)]
    [InlineData("喉返神经探查并切断术", true)]
    [InlineData("未行喉返神经探查术", true)]
    [InlineData("拟行喉返神经探查术", true)]
    [InlineData("听神经探查术", true)]
    [InlineData("脊神经根探查术", true)]
    [InlineData("喉返神经探查术", false)]
    public void NamedNerveNecDoesNotBorrowAProcedureRouteOtherActionOrMissingWitness(string title, bool witness)
    {
        var output = At("named-nerve-negative.json");
        Assert.Equal(0, Run(Args(Records("手术名称：" + title), NamedNerveNecWorkbook(witness), output, "synthetic"),
            out _, out _));
        using var report = Read(output);
        var operations = report.RootElement.GetProperty("records")[0].GetProperty("operations").EnumerateArray();
        var candidates = operations.SelectMany(x => x.GetProperty("pathReview").GetProperty("candidates").EnumerateArray());
        Assert.DoesNotContain(candidates, c => c.GetProperty("qualityFlags").EnumerateArray()
            .Any(f => f.GetString() == "SourceNamedNerveNecEvidence"));
    }

    [Fact]
    public void NamedNerveNecProjectionRequiresVerifiedOriginalClipsBothWitnessesAndTheActualSameAction()
    {
        string[] clips = ["左侧喉返神经探查术", "探查左喉返神经"];
        var snapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(NamedNerveNecWorkbook()).Snapshot);
        var valid = Assert.Single(Cm3OperationPathReviewer.Review(snapshot, clips).Candidates);
        var scoped = typeof(Cm3OperationReview).GetMethod("ProjectCandidateFromScope", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(scoped);
        Assert.NotNull(scoped.Invoke(null, [snapshot, valid, clips]));

        var plain = typeof(Cm3OperationReview).GetMethod("ProjectCandidate", BindingFlags.NonPublic | BindingFlags.Static);
        Assert.NotNull(plain);
        var noScope = Assert.Throws<TargetInvocationException>(() => plain.Invoke(null, [snapshot, valid]));
        Assert.IsType<InvalidDataException>(noScope.InnerException);
        Reject(snapshot, valid, ["左侧喉返神经探查术", "探查右喉返神经"]); // contradictory side
        Reject(snapshot, valid, ["左侧喉返神经探查术", "探查喉返神经"]); // mixed specified/unspecified side
        Reject(snapshot, valid, ["左侧喉返神经探查术", "未探查左喉返神经"]); // no borrowing a negative
        Reject(snapshot, valid, ["探查左喉返神经及颈动脉"]);
        Reject(snapshot, valid, []);
        Reject(snapshot, valid with { Status = "CompletePathReview", MatchedNodeIds = [701, 702], MissingNodeIds = [] }, clips);
        Reject(snapshot, valid with { MatchedNodeIds = [701], MissingNodeIds = [702] }, clips);
        foreach (var flag in new[] { "SpecificNerveUnverified", "NecApplicabilityUnverified", "SourceLateralityUnspecified",
                                     "IndexDirectiveUnconsumed", "Directive:SeeAlso" })
            Reject(snapshot, valid with { QualityFlags = valid.QualityFlags.Where(f => f != flag).ToArray() }, clips);
        foreach (var flag in new[] { "SourceBilingualExtentEvidence", "SourceTerminologyAliasEvidence", "SourceSeeReferralEvidence",
                                     "SourceBilingualPelvicRegionEvidence", "SourceSubsiteUnspecified" })
            Reject(snapshot, valid with { QualityFlags = [.. valid.QualityFlags, flag] }, clips);
        Reject(snapshot, valid with
        {
            SourceIds = [711, 712], ExcelRows = [6, 7], OriginalPath = "切断（分开）$" + NamedNerveAnatomicalDirect,
            MissingNodeIds = [711, 712]
        }, clips); // Qualified anatomical witness shares the fake E but is a different action.
        Reject(snapshot, valid with
        {
            SourceIds = [701, 702, 703], ExcelRows = [2, 3, 4], OriginalPath = NamedNerveNecRoot + "$" + NamedNerveNecLabel + "$耳的",
            RawCodeE = "11.12", MissingNodeIds = [701, 702, 703]
        }, clips);
        var noWitness = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(NamedNerveNecWorkbook(false)).Snapshot);
        Reject(noWitness, valid, clips);
        return;
        void Reject(Cm3IndexSnapshot context, Cm3PathCandidate candidate, string[] source)
        {
            var error = Assert.Throws<TargetInvocationException>(() => scoped.Invoke(null, [context, candidate, source]));
            Assert.IsType<InvalidDataException>(error.InnerException);
        }
    }

    [Fact]
    public void NamedNerveNecProjectionNormalizesTwoSameSideSpellingsButOmitsAContradictoryScope()
    {
        const string title = "左侧喉返神经探查术";
        const string body = "探查左喉返神经";
        const string text = title + "；" + body;
        var titleSpan = new Cm3OperationEvidence(0, title.Length, "Title", "TitleEvidenceOnly", "Title");
        var bodySpan = new Cm3OperationEvidence(title.Length + 1, body.Length, "Body", "PerformedEvidence", "PotentialProcedure");
        var op = new Cm3OperationHypothesis("BodySupportedReview", [title, body], [titleSpan, bodySpan], ["探查"],
            ["喉返神经"], [], ["左侧", "左"], []);
        var snapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(NamedNerveNecWorkbook()).Snapshot);
        var available = new[] { titleSpan, bodySpan };
        Assert.Equal("ReviewOnly", ProjectOperationForTest(text, op, snapshot, available).GetProperty("pathReview").GetProperty("status").GetString());

        foreach (var different in new[]
        {
            op with { Lateralities = ["左", "右侧"] }, op with { Lateralities = ["右", "右侧"] },
            op with { Lateralities = [] }, op with { Approaches = ["镜下"] }, op with { Extents = ["全段"] },
            op with { Actions = ["切断"] }, op with { Targets = ["腓总神经"] }
        })
        {
            var review = ProjectOperationForTest(text, different, snapshot, available).GetProperty("pathReview");
            Assert.Equal("NoCandidates", review.GetProperty("status").GetString());
            Assert.Equal(0, review.GetProperty("totalCandidateCount").GetInt32());
            Assert.Empty(review.GetProperty("candidates").EnumerateArray());
        }
    }

    private const string NamedNerveNecRoot = "探查术―另见 切开术";
    private const string NamedNerveNecLabel = "神经（颅的）（周围的） NEC";
    private const string NamedNerveAnatomicalDirect = "喉的神经（外）（复发性）（上）";
    private const string NamedNerveAnatomicalNested = "喉的（外的） （复发性） （复发性） （上）";

    [Theory]
    [InlineData("703")]
    [InlineData("704")]
    [InlineData("705")]
    public void NamedNerveNecRejectsATruncatedDifferentialOfSpecificOfficialBranches(string omitted)
    {
        var output = At("named-nerve-truncated.json");
        Assert.Equal(0, Run(Args(Records("手术名称：喉返神经探查术"), NamedNerveNecWorkbook(omitted: omitted), output,
            "synthetic"), out _, out _));
        using var report = Read(output);
        var operation = Assert.Single(report.RootElement.GetProperty("records")[0].GetProperty("operations").EnumerateArray());
        Assert.Equal("NoCandidates", operation.GetProperty("pathReview").GetProperty("status").GetString());
    }

    private string NamedNerveNecWorkbook(bool witness = true, string? omitted = null)
    {
        var path = At($"named-nerve-{(witness ? "proof" : "no-proof")}-{omitted ?? "complete"}.xlsx");
        var target = NamedNerveNecRoot + "$" + NamedNerveNecLabel;
        const string division = "切断（分开）";
        List<XlsxCell[]> rows =
        [
            [new("701"), new(NamedNerveNecRoot), new("Exploration-see also Incision"), new(NamedNerveNecRoot), new(""),
             new("0"), new("0"), new(NamedNerveNecRoot), new("0")],
            [new("702"), new("―" + NamedNerveNecLabel + " 11.11"), new("– nerve(cranial)(peripheral) NEC 11.11"),
             new("―" + NamedNerveNecLabel), new("11.11"), new("1"), new("701"), new(target), new("0")],
            [new("703"), new("――耳的 11.12"), new("–– auditory 11.12"), new("――耳的"), new("11.12"), new("2"), new("702"),
             new(target + "$耳的"), new("0")],
            [new("704"), new("――根（脊髓的） 11.13"), new("–– root(spinal) 11.13"), new("――根（脊髓的）"), new("11.13"),
             new("2"), new("702"), new(target + "$根（脊髓的）"), new("0")],
            [new("711"), new(division), new("Division"), new(division), new(""), new("0"), new("0"), new(division), new("0")],
            [new("712"), new("―" + NamedNerveAnatomicalDirect + " 11.11"), new("– laryngeal nerve(external)(recurrent)(superior) 11.11"),
             new("―" + NamedNerveAnatomicalDirect), new("11.11"), new("1"), new("711"), new(division + "$" + NamedNerveAnatomicalDirect), new("0")],
            [new("713"), new("―" + NamedNerveNecLabel + " 11.14"), new("– nerve(cranial)(peripheral) NEC 11.14"),
             new("―" + NamedNerveNecLabel), new("11.14"), new("1"), new("711"), new(division + "$" + NamedNerveNecLabel), new("0")]
        ];
        if (witness)
            rows.Add([new("714"), new("――" + NamedNerveAnatomicalNested + "11.11"), new("–– laryngeal(external)(recurrent)(superior) 11.11"),
                new("――" + NamedNerveAnatomicalNested), new("11.11"), new("2"), new("713"),
                new(division + "$" + NamedNerveNecLabel + "$" + NamedNerveAnatomicalNested), new("0")]);
        rows.Add([new("705"), new("―脊髓的（管）（神经根） 11.15"), new("– spinal(canal)(nerve root) 11.15"),
            new("―脊髓的（管）（神经根）"), new("11.15"), new("1"), new("701"),
            new(NamedNerveNecRoot + "$脊髓的（管）（神经根）"), new("0")]);
        if (omitted is not null)
            rows.RemoveAll(row => row[0].Text == omitted);
        SimpleXlsxWriter.WriteWorkbook(path, [new("索引中英对照", Headers, Enumerable.Repeat(22d, 9).ToArray(), rows)]);
        return path;
    }

    private const string BreastConservingSyntheticTitle = "乳腺癌保乳术";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BreastConservingManualReviewEmitsAClosedCueWithoutCandidatesOrNewEvidence(bool twoOccurrences)
    {
        const string sentinel = "CM3_MANUAL_REVIEW_PRIVATE_FIELD";
        var text = "😀\r\n姓名：" + sentinel + "\r\n手术名称：" + BreastConservingSyntheticTitle;
        if (twoOccurrences) text += "\r\n手术方式：" + BreastConservingSyntheticTitle;
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records(text), Workbook(), output, "synthetic"), out _, out var stderr));
        Assert.Empty(stderr);

        using var report = Read(output);
        var root = report.RootElement;
        var row = Assert.Single(root.GetProperty("records").EnumerateArray());
        var operation = Assert.Single(row.GetProperty("operations").EnumerateArray());
        Assert.Equal("TitleOnlyReview", operation.GetProperty("status").GetString());
        var evidence = operation.GetProperty("evidence").EnumerateArray().ToArray();
        Assert.Equal(twoOccurrences ? 2 : 1, evidence.Length);
        Assert.All(evidence, ev =>
        {
            Assert.Equal("Title", ev.GetProperty("source").GetString());
            Assert.Equal("TitleEvidenceOnly", ev.GetProperty("state").GetString());
            Assert.Equal("Title", ev.GetProperty("role").GetString());
            Assert.Equal(BreastConservingSyntheticTitle, Slice(text, ev));
        });
        Assert.Equal(text.IndexOf(BreastConservingSyntheticTitle, StringComparison.Ordinal),
            evidence[0].GetProperty("start").GetInt32());

        var review = operation.GetProperty("pathReview");
        Assert.Equal("NoCandidates", review.GetProperty("status").GetString());
        Assert.Empty(review.GetProperty("candidates").EnumerateArray());
        Assert.Equal(0, review.GetProperty("totalCandidateCount").GetInt32());
        Assert.True(review.TryGetProperty("manualReview", out var cue), "Expected a separate no-candidate manual-review cue");
        Assert.Equal(new[] { "evidenceScope", "reason", "requiredChecks" },
            cue.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("BreastConservingExtentUnresolved", cue.GetProperty("reason").GetString());
        Assert.Equal("TitleOnlyNoBoundBodyEvidence", cue.GetProperty("evidenceScope").GetString());
        Assert.Equal(new[] { "PerformedProcedure", "ResectionExtent" },
            cue.GetProperty("requiredChecks").EnumerateArray().Select(j => j.GetString()).ToArray());

        var summary = root.GetProperty("summary");
        Assert.Equal(1, summary.GetProperty("operationHypothesisCount").GetInt32());
        Assert.Equal(evidence.Length, summary.GetProperty("operationEvidenceCount").GetInt32());
        Assert.Equal(0, summary.GetProperty("candidateCount").GetInt32());
        Assert.Equal(0, summary.GetProperty("operationsWithCandidates").GetInt32());
        Assert.False(summary.TryGetProperty("manualReview", out _));
        Assert.False(root.GetProperty("codeAssigned").GetBoolean());
        Assert.DoesNotContain(sentinel, root.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(JsonEncodedText.Encode(BreastConservingSyntheticTitle).ToString(),
            root.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BreastConservingManualReviewDoesNotDecorateAnExistingLiteralIndexResult(bool sourceHasIssue)
    {
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records("手术名称：" + BreastConservingSyntheticTitle),
            ExactTitleWorkbook(BreastConservingSyntheticTitle, sourceHasIssue), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var row = Assert.Single(report.RootElement.GetProperty("records").EnumerateArray());
        var operation = Assert.Single(row.GetProperty("operations").EnumerateArray());
        var path = operation.GetProperty("pathReview");
        Assert.Equal("ReviewOnly", path.GetProperty("status").GetString());
        var candidate = Assert.Single(path.GetProperty("candidates").EnumerateArray());
        Assert.Equal(sourceHasIssue ? "UnresolvedIndexEvidence" : "CompletePathReview", candidate.GetProperty("status").GetString());
        Assert.Equal(new[] { 73 }, Ints(candidate.GetProperty("sourceIds")));
        Assert.False(path.TryGetProperty("manualReview", out _));
    }

    [Theory]
    [InlineData("拟行乳腺癌保乳术")]
    [InlineData("未行乳腺癌保乳术")]
    [InlineData("乳腺癌保乳术或乳房切除术")]
    [InlineData("乳腺癌保乳术（切除范围待定）")]
    [InlineData("乳房病灶保乳术")]
    [InlineData("乳腺癌保乳术后")]
    [InlineData("乳房象限切除术")]
    public void BreastConservingManualReviewDoesNotTreatAffixedOrDifferentTitlesAsTheWholeShorthand(string title)
    {
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records("手术名称：" + title), Workbook(), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var row = Assert.Single(report.RootElement.GetProperty("records").EnumerateArray());
        Assert.All(row.GetProperty("operations").EnumerateArray(), operation =>
            Assert.False(operation.GetProperty("pathReview").TryGetProperty("manualReview", out _)));
    }

    [Fact]
    public void BreastConservingManualReviewRequiresOriginalWholeDistinctTitleEvidenceAndUnqualifiedMetadata()
    {
        var title = BreastConservingSyntheticTitle;
        var text = "😀\n手术名称：" + title + "\n手术方式：" + title;
        var first = new Cm3OperationEvidence(text.IndexOf(title, StringComparison.Ordinal), title.Length, "Title", "TitleEvidenceOnly", "Title");
        var second = first with { Start = text.LastIndexOf(title, StringComparison.Ordinal) };
        var body = second with { Source = "Body", State = "PerformedEvidence", Role = "PotentialProcedure" };
        var available = new Cm3OperationEvidence[] { first, second, body };
        var assembled = new Cm3OperationHypothesis("TitleOnlyReview", [title], [first, second], [], [], [], [], []);
        var snapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(Workbook()).Snapshot);

        foreach (var altered in new[]
        {
            assembled with { Actions = ["切除"] },
            assembled with { Targets = ["乳腺"] },
            assembled with { Approaches = ["开放"] },
            assembled with { Lateralities = ["左侧"] },
            assembled with { Extents = ["部分"] },
            assembled with { MatchTexts = [title + " "] },
            assembled with { MatchTexts = [title, title] },
            assembled with { Evidence = [first, first] },
            assembled with { Evidence = [first, body] },
            assembled with { Status = "BodySupportedReview" },
            assembled with { Status = "ConflictReview" }
        })
            Assert.False(ProjectOperationForTest(text, altered, snapshot, available)
                .GetProperty("pathReview").TryGetProperty("manualReview", out _));
        AssertProjectionRejected(text, assembled with { Evidence = [first, second with { Start = 1 }] }, snapshot, available);
        Assert.True(ProjectOperationForTest(text, assembled, snapshot, available)
            .GetProperty("pathReview").TryGetProperty("manualReview", out _));
    }

    [Fact]
    public void BreastConservingManualReviewCanAnnotateTheExistingNoQueryWithoutChangingBlockedEvidence()
    {
        const string title = "保乳术";
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records("手术名称：" + title), Workbook(), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var root = report.RootElement;
        var row = Assert.Single(root.GetProperty("records").EnumerateArray());
        var operation = Assert.Single(row.GetProperty("operations").EnumerateArray());
        Assert.Equal("TitleOnlyReview", operation.GetProperty("status").GetString());
        var review = operation.GetProperty("pathReview");
        Assert.Equal("BlockedEvidence", review.GetProperty("status").GetString());
        Assert.Equal(0, review.GetProperty("totalCandidateCount").GetInt32());
        Assert.Empty(review.GetProperty("candidates").EnumerateArray());
        Assert.True(review.TryGetProperty("manualReview", out var cue), "Expected manual clarification without opening a blocked query");
        Assert.Equal("BreastConservingExtentUnresolved", cue.GetProperty("reason").GetString());
        Assert.Equal(0, root.GetProperty("summary").GetProperty("candidateCount").GetInt32());
        Assert.False(root.GetProperty("codeAssigned").GetBoolean());
    }

    [Fact]
    public void BreastConservingManualReviewDoesNotCreateAnOperationOrHideContradictoryTitleEvidence()
    {
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records("手术名称：保留乳房手术"), Workbook(), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var row = Assert.Single(report.RootElement.GetProperty("records").EnumerateArray());
        Assert.Empty(row.GetProperty("operations").EnumerateArray());

        var title = BreastConservingSyntheticTitle;
        const string prefix = "手术名称：";
        var text = prefix + title + "\n手术方式：乳房象限切除术";
        var first = new Cm3OperationEvidence(prefix.Length, title.Length, "Title", "TitleEvidenceOnly", "Title");
        var fabricated = new Cm3OperationHypothesis("TitleOnlyReview", [], [first], [], [], [], [], []);
        var snapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(Workbook()).Snapshot);
        var review = ProjectOperationForTest(text, fabricated, snapshot, [first]).GetProperty("pathReview");
        Assert.Equal("BlockedEvidence", review.GetProperty("status").GetString());
        Assert.False(review.TryGetProperty("manualReview", out _));
    }

    private const string CraniotomyHematomaSyntheticTitle = "开颅颅内血肿清除术";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CraniotomyHematomaManualReviewAddsOnlyClosedClarificationWhenOrdinarySearchIsEmpty(bool repeated)
    {
        const string sentinel = "CM3_CRANIAL_PRIVATE_FIELD";
        var text = "😀\r\n姓名：" + sentinel + "\r\n手术名称：" + CraniotomyHematomaSyntheticTitle;
        if (repeated) text += "\r\n手术方式：" + CraniotomyHematomaSyntheticTitle;
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records(text), Workbook(), output, "synthetic"), out _, out var stderr));
        Assert.Empty(stderr);

        using var report = Read(output);
        var root = report.RootElement;
        var row = Assert.Single(root.GetProperty("records").EnumerateArray());
        var op = Assert.Single(row.GetProperty("operations").EnumerateArray());
        Assert.Equal("TitleOnlyReview", op.GetProperty("status").GetString());
        var qualifiers = op.GetProperty("qualifierCounts");
        Assert.Equal(1, qualifiers.GetProperty("actions").GetInt32());
        Assert.Equal(1, qualifiers.GetProperty("targets").GetInt32());
        Assert.Equal(0, qualifiers.GetProperty("approaches").GetInt32());
        Assert.Equal(0, qualifiers.GetProperty("lateralities").GetInt32());
        Assert.Equal(0, qualifiers.GetProperty("extents").GetInt32());
        var evidence = op.GetProperty("evidence").EnumerateArray().ToArray();
        Assert.Equal(repeated ? 2 : 1, evidence.Length);
        Assert.All(evidence, ev =>
        {
            Assert.Equal("Title", ev.GetProperty("source").GetString());
            Assert.Equal("TitleEvidenceOnly", ev.GetProperty("state").GetString());
            Assert.Equal("Title", ev.GetProperty("role").GetString());
            Assert.Equal(CraniotomyHematomaSyntheticTitle, Slice(text, ev));
        });
        Assert.Equal(text.IndexOf(CraniotomyHematomaSyntheticTitle, StringComparison.Ordinal), evidence[0].GetProperty("start").GetInt32());
        var review = op.GetProperty("pathReview");
        Assert.Equal("NoCandidates", review.GetProperty("status").GetString());
        Assert.Equal(0, review.GetProperty("totalCandidateCount").GetInt32());
        Assert.Empty(review.GetProperty("candidates").EnumerateArray());
        Assert.True(review.TryGetProperty("manualReview", out var cue), "Expected compartment/action clarification without a candidate");
        Assert.Equal(new[] { "evidenceScope", "reason", "requiredChecks" },
            cue.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("CraniotomyHematomaCompartmentUnresolved", cue.GetProperty("reason").GetString());
        Assert.Equal("TitleOnlyNoBoundBodyEvidence", cue.GetProperty("evidenceScope").GetString());
        Assert.Equal(new[] { "PerformedProcedure", "HematomaCompartment", "HematomaTreatmentAction" },
            cue.GetProperty("requiredChecks").EnumerateArray().Select(j => j.GetString()).ToArray());
        Assert.Equal(0, root.GetProperty("summary").GetProperty("candidateCount").GetInt32());
        Assert.Equal(1, root.GetProperty("summary").GetProperty("operationHypothesisCount").GetInt32());
        Assert.Equal(evidence.Length, root.GetProperty("summary").GetProperty("operationEvidenceCount").GetInt32());
        Assert.False(root.GetProperty("codeAssigned").GetBoolean());
        Assert.DoesNotContain(sentinel, root.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(JsonEncodedText.Encode(CraniotomyHematomaSyntheticTitle).ToString(),
            root.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CraniotomyHematomaManualReviewCannotDecorateAnExistingOrdinaryCandidate(bool sourceHasIssue)
    {
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records("手术名称：" + CraniotomyHematomaSyntheticTitle),
            ExactTitleWorkbook(CraniotomyHematomaSyntheticTitle, sourceHasIssue), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var record = Assert.Single(report.RootElement.GetProperty("records").EnumerateArray());
        var operation = Assert.Single(record.GetProperty("operations").EnumerateArray());
        var path = operation.GetProperty("pathReview");
        Assert.Equal("ReviewOnly", path.GetProperty("status").GetString());
        var candidate = Assert.Single(path.GetProperty("candidates").EnumerateArray());
        Assert.Equal(new[] { 73 }, Ints(candidate.GetProperty("sourceIds")));
        Assert.Equal(sourceHasIssue ? "UnresolvedIndexEvidence" : "CompletePathReview", candidate.GetProperty("status").GetString());
        Assert.False(path.TryGetProperty("manualReview", out _));
    }

    [Theory]
    [InlineData("开颅硬膜下血肿清除术")]
    [InlineData("开颅硬膜外血肿清除术")]
    [InlineData("开颅脑内血肿清除术")]
    [InlineData("颅内血肿清除术")]
    [InlineData("开颅颅内血肿引流术")]
    [InlineData("开颅颅内血肿清除引流术")]
    [InlineData("开颅颅内血肿清除术或血肿引流术")]
    [InlineData("未行开颅颅内血肿清除术")]
    [InlineData("拟行开颅颅内血肿清除术")]
    [InlineData("再次开颅颅内血肿清除术")]
    [InlineData("开颅颅内血肿清除术＋修补胃缺损")]
    public void CraniotomyHematomaManualReviewDoesNotInferCompartmentOrHandleOtherActionsOrMixedTitles(string title)
    {
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records("手术名称：" + title), Workbook(), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var record = Assert.Single(report.RootElement.GetProperty("records").EnumerateArray());
        Assert.All(record.GetProperty("operations").EnumerateArray(), op =>
            Assert.False(op.GetProperty("pathReview").TryGetProperty("manualReview", out _)));
    }

    [Fact]
    public void CraniotomyHematomaManualReviewCannotOpenTheExistingBlockedRouteOrBorrowBodyText()
    {
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records("手术名称：开颅清除血肿术"), Workbook(), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var record = Assert.Single(report.RootElement.GetProperty("records").EnumerateArray());
        var operation = Assert.Single(record.GetProperty("operations").EnumerateArray());
        var path = operation.GetProperty("pathReview");
        Assert.Equal("BlockedEvidence", path.GetProperty("status").GetString());
        Assert.False(path.TryGetProperty("manualReview", out _));

        const string bodyPrefix = "手术步骤：";
        var text = bodyPrefix + CraniotomyHematomaSyntheticTitle;
        var fakeTitle = new Cm3OperationEvidence(bodyPrefix.Length, CraniotomyHematomaSyntheticTitle.Length,
            "Title", "TitleEvidenceOnly", "Title");
        var fake = new Cm3OperationHypothesis("TitleOnlyReview", [CraniotomyHematomaSyntheticTitle], [fakeTitle],
            ["清除"], ["开颅颅内血肿"], [], [], []);
        var snapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(Workbook()).Snapshot);
        Assert.False(ProjectOperationForTest(text, fake, snapshot, [fakeTitle])
            .GetProperty("pathReview").TryGetProperty("manualReview", out _));
    }

    [Fact]
    public void CraniotomyHematomaManualReviewRequiresExactSingleActionObjectAndAuthenticatedTitleSpans()
    {
        var title = CraniotomyHematomaSyntheticTitle;
        var text = "😀\n手术名称：" + title + "\n手术方式：" + title;
        var first = new Cm3OperationEvidence(text.IndexOf(title, StringComparison.Ordinal),
            title.Length, "Title", "TitleEvidenceOnly", "Title");
        var second = first with { Start = text.LastIndexOf(title, StringComparison.Ordinal) };
        var body = second with { Source = "Body", State = "PerformedEvidence", Role = "PotentialProcedure" };
        Cm3OperationEvidence[] available = [first, second, body];
        var actual = new Cm3OperationHypothesis("TitleOnlyReview", [title], [first, second],
            ["清除"], ["开颅颅内血肿"], [], [], []);
        var snapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(Workbook()).Snapshot);

        foreach (var forged in new[]
        {
            actual with { Actions = ["引流"] },
            actual with { Actions = ["清除", "引流"] },
            actual with { Targets = ["颅内血肿"] },
            actual with { Targets = ["硬膜下血肿"] },
            actual with { Approaches = ["开颅"] },
            actual with { Lateralities = ["左侧"] },
            actual with { Extents = ["部分"] },
            actual with { Actions = [], Targets = [] },
            actual with { MatchTexts = [] },
            actual with { MatchTexts = [title, title] },
            actual with { MatchTexts = [title + " "] },
            actual with { Evidence = [first, first] },
            actual with { Evidence = [first] },
            actual with { Evidence = [first, body] },
            actual with { Status = "BodySupportedReview" },
            actual with { Status = "ConflictReview" }
        })
            Assert.False(ProjectOperationForTest(text, forged, snapshot, available)
                .GetProperty("pathReview").TryGetProperty("manualReview", out _));
        AssertProjectionRejected(text, actual with { Evidence = [first, second with { Start = 1 }] }, snapshot, available);
        Assert.True(ProjectOperationForTest(text, actual, snapshot, available)
            .GetProperty("pathReview").TryGetProperty("manualReview", out _));
    }

    private const string LimbHematomaSyntheticTitle = "（左前臂）血肿清除引流术";

    [Theory]
    [InlineData(LimbHematomaSyntheticTitle, false)]
    [InlineData(LimbHematomaSyntheticTitle, true)]
    [InlineData("(右侧上臂)血肿清除引流术", false)]
    public void LimbHematomaManualReviewKeepsExistingExactSearchEmptyAndAddsOnlyFourClarifications(string title, bool repeated)
    {
        const string sentinel = "CM3_LIMB_MANUAL_PRIVATE_FIELD";
        var text = "😀\r\n姓名：" + sentinel + "\r\n手术名称：" + title;
        if (repeated) text += "\r\n手术方式：" + title;
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records(text), Workbook(), output, "synthetic"), out _, out var stderr));
        Assert.Empty(stderr);

        using var report = Read(output);
        var root = report.RootElement;
        var record = Assert.Single(root.GetProperty("records").EnumerateArray());
        var operation = Assert.Single(record.GetProperty("operations").EnumerateArray());
        Assert.Equal("TitleOnlyReview", operation.GetProperty("status").GetString());
        Assert.All(operation.GetProperty("qualifierCounts").EnumerateObject(), count => Assert.Equal(0, count.Value.GetInt32()));

        var evidence = operation.GetProperty("evidence").EnumerateArray().ToArray();
        Assert.Equal(repeated ? 2 : 1, evidence.Length);
        Assert.All(evidence, ev =>
        {
            Assert.Equal("Title", ev.GetProperty("source").GetString());
            Assert.Equal("TitleEvidenceOnly", ev.GetProperty("state").GetString());
            Assert.Equal("Title", ev.GetProperty("role").GetString());
            Assert.Equal(title, Slice(text, ev));
        });
        Assert.Equal(text.IndexOf(title, StringComparison.Ordinal), evidence[0].GetProperty("start").GetInt32());

        var review = operation.GetProperty("pathReview");
        Assert.Equal("NoCandidates", review.GetProperty("status").GetString());
        Assert.Equal(0, review.GetProperty("totalCandidateCount").GetInt32());
        Assert.Empty(review.GetProperty("candidates").EnumerateArray());
        Assert.True(review.TryGetProperty("manualReview", out var cue), "Expected a non-coding clarification for the one compound title");
        Assert.Equal(new[] { "evidenceScope", "reason", "requiredChecks" },
            cue.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("LimbHematomaClearanceDrainageUnresolved", cue.GetProperty("reason").GetString());
        Assert.Equal("TitleOnlyNoBoundBodyEvidence", cue.GetProperty("evidenceScope").GetString());
        Assert.Equal(new[] { "PerformedProcedure", "HematomaCompartment", "HematomaTreatmentAction", "SeparateProcedureDocumentation" },
            cue.GetProperty("requiredChecks").EnumerateArray().Select(j => j.GetString()).ToArray());
        var summary = root.GetProperty("summary");
        Assert.Equal(0, summary.GetProperty("candidateCount").GetInt32());
        Assert.Equal(1, summary.GetProperty("operationHypothesisCount").GetInt32());
        Assert.Equal(evidence.Length, summary.GetProperty("operationEvidenceCount").GetInt32());
        Assert.False(root.GetProperty("codeAssigned").GetBoolean());
        Assert.DoesNotContain(sentinel, root.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(JsonEncodedText.Encode(title).ToString(), root.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LimbHematomaManualReviewDoesNotDecorateAnExistingExactTitleIndexMatch(bool sourceHasIssue)
    {
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records("手术名称：" + LimbHematomaSyntheticTitle),
            ExactTitleWorkbook(LimbHematomaSyntheticTitle, sourceHasIssue), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var row = Assert.Single(report.RootElement.GetProperty("records").EnumerateArray());
        var operation = Assert.Single(row.GetProperty("operations").EnumerateArray());
        var path = operation.GetProperty("pathReview");
        Assert.Equal("ReviewOnly", path.GetProperty("status").GetString());
        var candidate = Assert.Single(path.GetProperty("candidates").EnumerateArray());
        Assert.Equal(new[] { 73 }, Ints(candidate.GetProperty("sourceIds")));
        Assert.Equal(sourceHasIssue ? "UnresolvedIndexEvidence" : "CompletePathReview", candidate.GetProperty("status").GetString());
        Assert.False(path.TryGetProperty("manualReview", out _));
    }

    [Theory]
    [InlineData("（左前臂）血肿清除术")]
    [InlineData("（左前臂）血肿引流术")]
    [InlineData("（左前臂）血肿切开引流术")]
    [InlineData("（左前臂）血肿清除并引流术")]
    [InlineData("（左前臂）血肿清除术及（右上臂）切开引流术")]
    [InlineData("（左前臂）皮下血肿清除引流术")]
    [InlineData("（左前臂肌间）血肿清除引流术")]
    [InlineData("（前臂）血肿清除引流术")]
    [InlineData("（双侧前臂）血肿清除引流术")]
    [InlineData("（左手掌）血肿清除引流术")]
    [InlineData("左前臂血肿清除引流术")]
    [InlineData("（左前臂)血肿清除引流术")]
    [InlineData("（左前臂） 血肿清除引流术")]
    [InlineData("计划（左前臂）血肿清除引流术")]
    [InlineData("未行（左前臂）血肿清除引流术")]
    [InlineData("（左前臂）血肿清除引流术＋胆囊切除术")]
    public void LimbHematomaManualReviewRejectsUnprovenTitleScopeAndActions(string title)
    {
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records("手术名称：" + title), Workbook(), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var row = Assert.Single(report.RootElement.GetProperty("records").EnumerateArray());
        Assert.All(row.GetProperty("operations").EnumerateArray(), op =>
            Assert.False(op.GetProperty("pathReview").TryGetProperty("manualReview", out _)));
    }

    [Fact]
    public void LimbHematomaManualReviewCannotOpenBlockedOrOrdinarySearchOrBorrowMixedEvidence()
    {
        const string title = LimbHematomaSyntheticTitle;
        var text = "😀\n手术名称：" + title + "\n手术方式：" + title;
        var first = new Cm3OperationEvidence(text.IndexOf(title, StringComparison.Ordinal),
            title.Length, "Title", "TitleEvidenceOnly", "Title");
        var second = first with { Start = text.LastIndexOf(title, StringComparison.Ordinal) };
        var body = second with { Source = "Body", State = "PerformedEvidence", Role = "PotentialProcedure" };
        Cm3OperationEvidence[] available = [first, second, body];
        var actual = new Cm3OperationHypothesis("TitleOnlyReview", [title], [first, second], [], [], [], [], []);
        var snapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(Workbook()).Snapshot);

        var blocked = ProjectOperationForTest(text, actual with { MatchTexts = [] }, snapshot, available).GetProperty("pathReview");
        Assert.Equal("BlockedEvidence", blocked.GetProperty("status").GetString());
        Assert.False(blocked.TryGetProperty("manualReview", out _));
        var ordinary = actual with { Actions = ["清除"], Targets = ["前臂血肿"] };
        var ordinaryPath = ProjectOperationForTest(text, ordinary, snapshot, available).GetProperty("pathReview");
        Assert.Equal("NoCandidates", ordinaryPath.GetProperty("status").GetString());
        Assert.False(ordinaryPath.TryGetProperty("manualReview", out _));

        foreach (var forged in new[]
        {
            actual with { Approaches = ["切开"] },
            actual with { Lateralities = ["左侧"] },
            actual with { Extents = ["皮下"] },
            actual with { MatchTexts = [title, title] },
            actual with { MatchTexts = [title + " "] },
            actual with { Evidence = [first, first] },
            actual with { Evidence = [first] },
            actual with { Evidence = [first, body] },
            actual with { Status = "BodySupportedReview" },
            actual with { Status = "ConflictReview" }
        })
            Assert.False(ProjectOperationForTest(text, forged, snapshot, available)
                .GetProperty("pathReview").TryGetProperty("manualReview", out _));
        AssertProjectionRejected(text, actual with { Evidence = [first, second with { Start = 1 }] }, snapshot, available);
        Assert.True(ProjectOperationForTest(text, actual, snapshot, available)
            .GetProperty("pathReview").TryGetProperty("manualReview", out _));
    }

    private const string ThyroidRadicalSyntheticTitle = "左侧甲状腺癌根治术";

    [Theory]
    [InlineData(ThyroidRadicalSyntheticTitle, false)]
    [InlineData(ThyroidRadicalSyntheticTitle, true)]
    [InlineData("右甲状腺癌根治术", false)]
    public void ThyroidRadicalManualReviewOnlyAddsFourClarificationsToAnEmptyOriginalExactSearch(string title, bool repeated)
    {
        const string sentinel = "CM3_THYROID_PRIVATE_FIELD";
        var text = "😀\r\n姓名：" + sentinel + "\r\n手术名称：" + title;
        if (repeated) text += "\r\n手术方式：" + title;
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records(text), Workbook(), output, "synthetic"), out _, out var stderr));
        Assert.Empty(stderr);

        using var report = Read(output);
        var root = report.RootElement;
        var row = Assert.Single(root.GetProperty("records").EnumerateArray());
        var operation = Assert.Single(row.GetProperty("operations").EnumerateArray());
        Assert.Equal("TitleOnlyReview", operation.GetProperty("status").GetString());
        Assert.All(operation.GetProperty("qualifierCounts").EnumerateObject(), p => Assert.Equal(0, p.Value.GetInt32()));

        var evidence = operation.GetProperty("evidence").EnumerateArray().ToArray();
        Assert.Equal(repeated ? 2 : 1, evidence.Length);
        Assert.All(evidence, e =>
        {
            Assert.Equal("Title", e.GetProperty("source").GetString());
            Assert.Equal("TitleEvidenceOnly", e.GetProperty("state").GetString());
            Assert.Equal("Title", e.GetProperty("role").GetString());
            Assert.Equal(title, Slice(text, e));
        });
        Assert.Equal(text.IndexOf(title, StringComparison.Ordinal), evidence[0].GetProperty("start").GetInt32());
        AssertThyroidRadicalManualReview(operation);

        var summary = root.GetProperty("summary");
        Assert.Equal(0, summary.GetProperty("candidateCount").GetInt32());
        Assert.Equal(1, summary.GetProperty("operationHypothesisCount").GetInt32());
        Assert.Equal(evidence.Length, summary.GetProperty("operationEvidenceCount").GetInt32());
        Assert.False(root.GetProperty("codeAssigned").GetBoolean());
        Assert.DoesNotContain(sentinel, root.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(JsonEncodedText.Encode(title).ToString(), root.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ThyroidRadicalManualReviewDoesNotBorrowOrEraseAnIndependentNamedOperationCandidate()
    {
        const string otherTitle = "阑尾切除术";
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records("手术名称：" + ThyroidRadicalSyntheticTitle + "＋" + otherTitle),
            Workbook(), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var root = report.RootElement;
        var row = Assert.Single(root.GetProperty("records").EnumerateArray());
        var ops = row.GetProperty("operations").EnumerateArray().ToArray();
        Assert.Equal(2, ops.Length);
        var resolution = ops[1].GetProperty("pathReview");
        Assert.Equal("ReviewOnly", resolution.GetProperty("status").GetString());
        var oldPath = Assert.Single(resolution.GetProperty("candidates").EnumerateArray());
        Assert.Equal(new[] { 42 }, Ints(oldPath.GetProperty("sourceIds")));
        Assert.False(resolution.TryGetProperty("manualReview", out _));
        Assert.Equal(1, root.GetProperty("summary").GetProperty("candidateCount").GetInt32());
        AssertThyroidRadicalManualReview(ops[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ThyroidRadicalManualReviewCannotDecorateAnExistingForRealExactTitleIndexResult(bool indexHasIssue)
    {
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records("手术名称：" + ThyroidRadicalSyntheticTitle),
            ExactTitleWorkbook(ThyroidRadicalSyntheticTitle, indexHasIssue), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var row = Assert.Single(report.RootElement.GetProperty("records").EnumerateArray());
        var op = Assert.Single(row.GetProperty("operations").EnumerateArray());
        var path = op.GetProperty("pathReview");
        Assert.Equal("ReviewOnly", path.GetProperty("status").GetString());
        var candidate = Assert.Single(path.GetProperty("candidates").EnumerateArray());
        Assert.Equal(new[] { 73 }, Ints(candidate.GetProperty("sourceIds")));
        Assert.Equal(indexHasIssue ? "UnresolvedIndexEvidence" : "CompletePathReview", candidate.GetProperty("status").GetString());
        Assert.False(path.TryGetProperty("manualReview", out _));
    }

    [Theory]
    [InlineData("拟行左侧甲状腺癌根治术")]
    [InlineData("未行左侧甲状腺癌根治术")]
    [InlineData("甲状腺癌根治术后")]
    [InlineData("双侧甲状腺癌根治术")]
    [InlineData("左侧甲状旁腺癌根治术")]
    [InlineData("左侧甲状腺肿瘤根治术")]
    [InlineData("左侧甲状腺乳头状癌根治术")]
    [InlineData("左侧甲状腺癌根治术同时行淋巴结清扫")]
    [InlineData("左侧甲状腺癌根治术（伴颈淋巴结清扫）")]
    [InlineData("左侧甲状腺癌根治术或单侧腺叶切除术")]
    [InlineData("左侧甲状腺癌根治术＋甲状腺峡部切除术")]
    [InlineData("左侧甲状腺癌根治术＋甲状腺全切除术")]
    [InlineData("左侧甲状腺癌根治术＋右侧甲状腺癌根治术")]
    [InlineData("左侧甲状腺癌根治术＋部分切除术")]
    [InlineData("左侧甲状腺癌根治术＋根治术")]
    [InlineData("左侧甲状腺全切除术")]
    public void ThyroidRadicalManualReviewRejectsOtherScopeAndCompetingOrUnsupportedHeadings(string title)
    {
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records("手术名称：" + title), Workbook(), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var row = Assert.Single(report.RootElement.GetProperty("records").EnumerateArray());
        Assert.All(row.GetProperty("operations").EnumerateArray(), op =>
            Assert.False(op.GetProperty("pathReview").TryGetProperty("manualReview", out _)));
    }

    [Fact]
    public void ThyroidRadicalManualReviewRejectsWrongRouteOrMetadataAndUnauthenticatedTitleEvidence()
    {
        const string title = ThyroidRadicalSyntheticTitle;
        var text = "😀\n手术名称：" + title + "\n手术方式：" + title;
        var first = new Cm3OperationEvidence(text.IndexOf(title, StringComparison.Ordinal),
            title.Length, "Title", "TitleEvidenceOnly", "Title");
        var second = first with { Start = text.LastIndexOf(title, StringComparison.Ordinal) };
        var body = second with { Source = "Body", State = "PerformedEvidence", Role = "PotentialProcedure" };
        Cm3OperationEvidence[] available = [first, second, body];
        var genuine = new Cm3OperationHypothesis("TitleOnlyReview", [title], [first, second], [], [], [], [], []);
        var snapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(Workbook()).Snapshot);

        var blocked = ProjectOperationForTest(text, genuine with { MatchTexts = [] }, snapshot, available)
            .GetProperty("pathReview");
        Assert.Equal("BlockedEvidence", blocked.GetProperty("status").GetString());
        Assert.False(blocked.TryGetProperty("manualReview", out _));
        var normal = ProjectOperationForTest(text, genuine with { Actions = ["清除"], Targets = ["甲状腺"] }, snapshot, available)
            .GetProperty("pathReview");
        Assert.Equal("NoCandidates", normal.GetProperty("status").GetString());
        Assert.False(normal.TryGetProperty("manualReview", out _));
        foreach (var mocked in new[]
        {
            genuine with { Lateralities = ["左侧"] },
            genuine with { Extents = ["全部"] },
            genuine with { Approaches = ["切开"] },
            genuine with { MatchTexts = [title + " "] },
            genuine with { MatchTexts = [title, title] },
            genuine with { Evidence = [first, first] },
            genuine with { Evidence = [first] },
            genuine with { Evidence = [first, body] },
            genuine with { Status = "BodySupportedReview" },
            genuine with { Status = "ConflictReview" }
        })
            Assert.False(ProjectOperationForTest(text, mocked, snapshot, available)
                .GetProperty("pathReview").TryGetProperty("manualReview", out _));

        const string bodyPrefix = "手术步骤：";
        var fakeTitle = first with { Start = bodyPrefix.Length };
        Assert.False(ProjectOperationForTest(bodyPrefix + title, genuine with { Evidence = [fakeTitle] }, snapshot, [fakeTitle])
            .GetProperty("pathReview").TryGetProperty("manualReview", out _));
        AssertProjectionRejected(text, genuine with { Evidence = [first, second with { Start = 1 }] }, snapshot, available);
        AssertThyroidRadicalManualReview(ProjectOperationForTest(text, genuine, snapshot, available));
    }

    private static void AssertThyroidRadicalManualReview(JsonElement operation)
    {
        var path = operation.GetProperty("pathReview");
        Assert.Equal("NoCandidates", path.GetProperty("status").GetString());
        Assert.Equal(0, path.GetProperty("totalCandidateCount").GetInt32());
        Assert.Empty(path.GetProperty("candidates").EnumerateArray());
        Assert.True(path.TryGetProperty("manualReview", out var cue), "Expected a non-coding title-based clarification");
        Assert.Equal(new[] { "evidenceScope", "reason", "requiredChecks" },
            cue.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("ThyroidCancerRadicalExtentUnresolved", cue.GetProperty("reason").GetString());
        Assert.Equal("TitleOnlyNoBoundBodyEvidence", cue.GetProperty("evidenceScope").GetString());
        Assert.Equal(new[] { "PerformedProcedure", "ThyroidResectionExtent", "PathologyBasis", "LymphNodeDissectionDocumentation" },
            cue.GetProperty("requiredChecks").EnumerateArray().Select(j => j.GetString()).ToArray());
    }

    private const string CarotidAdventitiaSyntheticTitle = "左颈总动脉外膜剥脱术";

    [Theory]
    [InlineData(CarotidAdventitiaSyntheticTitle, false)]
    [InlineData(CarotidAdventitiaSyntheticTitle, true)]
    [InlineData("右颈总动脉外膜剥脱术", false)]
    public void CarotidAdventitiaManualReviewOnlyAnnotatesAnEmptyOrdinaryOriginalSearch(string title, bool repeated)
    {
        const string sentinel = "CM3_VESSEL_PRIVATE_FIELD";
        var text = "😀\r\n姓名：" + sentinel + "\r\n手术名称：" + title;
        if (repeated) text += "\r\n手术方式：" + title;
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records(text), Workbook(), output, "synthetic"), out _, out var stderr));
        Assert.Empty(stderr);

        using var report = Read(output);
        var root = report.RootElement;
        var row = Assert.Single(root.GetProperty("records").EnumerateArray());
        var operation = Assert.Single(row.GetProperty("operations").EnumerateArray());
        Assert.Equal("TitleOnlyReview", operation.GetProperty("status").GetString());
        var q = operation.GetProperty("qualifierCounts");
        Assert.Equal(1, q.GetProperty("actions").GetInt32());
        Assert.Equal(1, q.GetProperty("targets").GetInt32());
        Assert.Equal(1, q.GetProperty("lateralities").GetInt32());
        Assert.Equal(0, q.GetProperty("approaches").GetInt32());
        Assert.Equal(0, q.GetProperty("extents").GetInt32());
        var evidence = operation.GetProperty("evidence").EnumerateArray().ToArray();
        Assert.Equal(repeated ? 2 : 1, evidence.Length);
        Assert.All(evidence, e =>
        {
            Assert.Equal("Title", e.GetProperty("source").GetString());
            Assert.Equal("TitleEvidenceOnly", e.GetProperty("state").GetString());
            Assert.Equal("Title", e.GetProperty("role").GetString());
            Assert.Equal(title, Slice(text, e));
        });
        Assert.Equal(text.IndexOf(title, StringComparison.Ordinal), evidence[0].GetProperty("start").GetInt32());
        AssertCarotidAdventitiaManualReview(operation);

        var summary = root.GetProperty("summary");
        Assert.Equal(0, summary.GetProperty("candidateCount").GetInt32());
        Assert.Equal(1, summary.GetProperty("operationHypothesisCount").GetInt32());
        Assert.Equal(evidence.Length, summary.GetProperty("operationEvidenceCount").GetInt32());
        Assert.False(root.GetProperty("codeAssigned").GetBoolean());
        Assert.DoesNotContain(sentinel, root.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(JsonEncodedText.Encode(title).ToString(), root.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("阑尾切除术")]
    [InlineData("右侧颈总动脉内膜切除术")]
    public void CarotidAdventitiaManualReviewDoesNotBorrowOrEraseAnIndependentNamedOppositeSideOrOtherOrgan(string otherTitle)
    {
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records("手术名称：" + CarotidAdventitiaSyntheticTitle + "＋" + otherTitle),
            ExactTitleWorkbook(otherTitle), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var root = report.RootElement;
        var row = Assert.Single(root.GetProperty("records").EnumerateArray());
        var ops = row.GetProperty("operations").EnumerateArray().ToArray();
        Assert.Equal(2, ops.Length);
        var resolution = ops[1].GetProperty("pathReview");
        Assert.Equal("ReviewOnly", resolution.GetProperty("status").GetString());
        var oldPath = Assert.Single(resolution.GetProperty("candidates").EnumerateArray());
        Assert.Equal(new[] { 73 }, Ints(oldPath.GetProperty("sourceIds")));
        Assert.False(resolution.TryGetProperty("manualReview", out _));
        Assert.Equal(1, root.GetProperty("summary").GetProperty("candidateCount").GetInt32());
        AssertCarotidAdventitiaManualReview(ops[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CarotidAdventitiaManualReviewCannotDecorateAnExistingOrdinaryIndexCandidate(bool indexHasIssue)
    {
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records("手术名称：" + CarotidAdventitiaSyntheticTitle),
            ExactTitleWorkbook(CarotidAdventitiaSyntheticTitle, indexHasIssue), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var row = Assert.Single(report.RootElement.GetProperty("records").EnumerateArray());
        var op = Assert.Single(row.GetProperty("operations").EnumerateArray());
        var path = op.GetProperty("pathReview");
        Assert.Equal("ReviewOnly", path.GetProperty("status").GetString());
        var candidate = Assert.Single(path.GetProperty("candidates").EnumerateArray());
        Assert.Equal(new[] { 73 }, Ints(candidate.GetProperty("sourceIds")));
        Assert.Equal(indexHasIssue ? "UnresolvedIndexEvidence" : "CompletePathReview", candidate.GetProperty("status").GetString());
        Assert.False(path.TryGetProperty("manualReview", out _));
    }

    [Theory]
    [InlineData("颈总动脉外膜剥脱术")]
    [InlineData("双侧颈总动脉外膜剥脱术")]
    [InlineData("左颈动脉外膜剥脱术")]
    [InlineData("左颈内动脉外膜剥脱术")]
    [InlineData("左颈外动脉外膜剥脱术")]
    [InlineData("左颈总动脉外壁剥脱术")]
    [InlineData("左颈总动脉内膜剥脱术")]
    [InlineData("左颈总动脉中膜剥脱术")]
    [InlineData("左颈总动脉外膜剥离术")]
    [InlineData("左颈总动脉外膜切除术")]
    [InlineData("左颈总动脉窦剥脱术")]
    [InlineData("左颈总动脉周围软组织游离术")]
    [InlineData("左颈总动脉周围交感神经切除术")]
    [InlineData("左动脉静脉神经束松解术")]
    [InlineData("拟行左颈总动脉外膜剥脱术")]
    [InlineData("未行左颈总动脉外膜剥脱术")]
    [InlineData("左颈总动脉外膜剥脱术后")]
    [InlineData("左颈总动脉外膜剥脱术（内膜切除待核）")]
    [InlineData("左颈总动脉外膜剥脱术＋左侧颈总动脉内膜切除术")]
    [InlineData("左颈总动脉外膜剥脱术＋颈总动脉内膜切除术")]
    [InlineData("左颈总动脉外膜剥脱术＋剥脱术")]
    public void CarotidAdventitiaManualReviewDoesNotInferLayerOrActionOrResolveCompetingTitles(string title)
    {
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records("手术名称：" + title), Workbook(), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var row = Assert.Single(report.RootElement.GetProperty("records").EnumerateArray());
        Assert.All(row.GetProperty("operations").EnumerateArray(), op =>
            Assert.False(op.GetProperty("pathReview").TryGetProperty("manualReview", out _)));
    }

    [Fact]
    public void CarotidAdventitiaManualReviewRequiresVerifiedOrdinaryModeAndOriginalSideActionAndObject()
    {
        const string title = CarotidAdventitiaSyntheticTitle;
        var text = "😀\n手术名称：" + title + "\n手术方式：" + title;
        var first = new Cm3OperationEvidence(text.IndexOf(title, StringComparison.Ordinal),
            title.Length, "Title", "TitleEvidenceOnly", "Title");
        var second = first with { Start = text.LastIndexOf(title, StringComparison.Ordinal) };
        var body = second with { Source = "Body", State = "PerformedEvidence", Role = "PotentialProcedure" };
        Cm3OperationEvidence[] available = [first, second, body];
        var real = new Cm3OperationHypothesis("TitleOnlyReview", [title], [first, second],
            ["剥脱"], ["颈总动脉外膜"], [], ["左"], []);
        var snapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(Workbook()).Snapshot);

        var blocked = ProjectOperationForTest(text, real with { MatchTexts = [] }, snapshot, available).GetProperty("pathReview");
        Assert.Equal("BlockedEvidence", blocked.GetProperty("status").GetString());
        Assert.False(blocked.TryGetProperty("manualReview", out _));
        var strict = ProjectOperationForTest(text, real with { Actions = [], Targets = [], Lateralities = [] }, snapshot, available)
            .GetProperty("pathReview");
        Assert.Equal("NoCandidates", strict.GetProperty("status").GetString());
        Assert.False(strict.TryGetProperty("manualReview", out _));
        foreach (var forged in new[]
        {
            real with { Actions = ["切除"] },
            real with { Targets = ["颈总动脉内膜"] },
            real with { Targets = ["颈总动脉"] },
            real with { Approaches = ["切开"] },
            real with { Extents = ["全部"] },
            real with { Lateralities = [] },
            real with { Lateralities = ["右"] },
            real with { Lateralities = ["左侧"] },
            real with { Lateralities = ["左", "右"] },
            real with { MatchTexts = [title + " "] },
            real with { MatchTexts = [title, title] },
            real with { Evidence = [first, first] },
            real with { Evidence = [first] },
            real with { Evidence = [first, body] },
            real with { Status = "BodySupportedReview" },
            real with { Status = "ConflictReview" }
        })
            Assert.False(ProjectOperationForTest(text, forged, snapshot, available)
                .GetProperty("pathReview").TryGetProperty("manualReview", out _));

        const string bodyPrefix = "手术步骤：";
        var fakeTitle = first with { Start = bodyPrefix.Length };
        Assert.False(ProjectOperationForTest(bodyPrefix + title, real with { Evidence = [fakeTitle] }, snapshot, [fakeTitle])
            .GetProperty("pathReview").TryGetProperty("manualReview", out _));
        AssertProjectionRejected(text, real with { Evidence = [first, second with { Start = 1 }] }, snapshot, available);
        AssertCarotidAdventitiaManualReview(ProjectOperationForTest(text, real, snapshot, available));
    }

    private static void AssertCarotidAdventitiaManualReview(JsonElement operation)
    {
        var path = operation.GetProperty("pathReview");
        Assert.Equal("NoCandidates", path.GetProperty("status").GetString());
        Assert.Equal(0, path.GetProperty("totalCandidateCount").GetInt32());
        Assert.Empty(path.GetProperty("candidates").EnumerateArray());
        Assert.True(path.TryGetProperty("manualReview", out var cue), "Expected non-coding clarification for the exact outer-wall title");
        Assert.Equal(new[] { "evidenceScope", "reason", "requiredChecks" },
            cue.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("CarotidOuterWallProcedureUnresolved", cue.GetProperty("reason").GetString());
        Assert.Equal("TitleOnlyNoBoundBodyEvidence", cue.GetProperty("evidenceScope").GetString());
        Assert.Equal(new[] { "PerformedProcedure", "VesselIdentityAndLaterality", "VesselWallLayer", "VascularTreatmentAction" },
            cue.GetProperty("requiredChecks").EnumerateArray().Select(j => j.GetString()).ToArray());
    }

    private const string UpperLimbNeurovascularSyntheticTitle = "右侧上肢神经血管探查术";

    [Theory]
    [InlineData(UpperLimbNeurovascularSyntheticTitle, false)]
    [InlineData(UpperLimbNeurovascularSyntheticTitle, true)]
    [InlineData("左侧上肢神经血管探查术", false)]
    public void UpperLimbNeurovascularManualReviewAnnotatesOnlyTheExistingEmptyOrdinaryTitle(string title, bool repeated)
    {
        const string sentinel = "CM3_NEUROVASCULAR_PRIVATE_FIELD";
        var text = "😀\r\n姓名：" + sentinel + "\r\n手术名称：" + title;
        if (repeated) text += "\r\n手术方式：" + title;
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records(text), Workbook(), output, "synthetic"), out _, out var stderr));
        Assert.Empty(stderr);

        using var report = Read(output);
        var root = report.RootElement;
        var row = Assert.Single(root.GetProperty("records").EnumerateArray());
        var op = Assert.Single(row.GetProperty("operations").EnumerateArray());
        Assert.Equal("TitleOnlyReview", op.GetProperty("status").GetString());
        var q = op.GetProperty("qualifierCounts");
        Assert.Equal(1, q.GetProperty("actions").GetInt32());
        Assert.Equal(1, q.GetProperty("targets").GetInt32());
        Assert.Equal(1, q.GetProperty("lateralities").GetInt32());
        Assert.Equal(0, q.GetProperty("approaches").GetInt32());
        Assert.Equal(0, q.GetProperty("extents").GetInt32());
        var evidence = op.GetProperty("evidence").EnumerateArray().ToArray();
        Assert.Equal(repeated ? 2 : 1, evidence.Length);
        Assert.All(evidence, ev =>
        {
            Assert.Equal("Title", ev.GetProperty("source").GetString());
            Assert.Equal("TitleEvidenceOnly", ev.GetProperty("state").GetString());
            Assert.Equal("Title", ev.GetProperty("role").GetString());
            Assert.Equal(title, Slice(text, ev));
        });
        Assert.Equal(text.IndexOf(title, StringComparison.Ordinal), evidence[0].GetProperty("start").GetInt32());
        AssertUpperLimbNeurovascularManualReview(op);

        var summary = root.GetProperty("summary");
        Assert.Equal(0, summary.GetProperty("candidateCount").GetInt32());
        Assert.Equal(1, summary.GetProperty("operationHypothesisCount").GetInt32());
        Assert.Equal(evidence.Length, summary.GetProperty("operationEvidenceCount").GetInt32());
        Assert.False(root.GetProperty("codeAssigned").GetBoolean());
        Assert.DoesNotContain(sentinel, root.GetRawText(), StringComparison.Ordinal);
        Assert.DoesNotContain(JsonEncodedText.Encode(title).ToString(), root.GetRawText(), StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void UpperLimbNeurovascularManualReviewKeepsExistingIndependentBreastConservationClarification()
    {
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records("手术名称：" + BreastConservingSyntheticTitle + "＋" + UpperLimbNeurovascularSyntheticTitle),
            Workbook(), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var root = report.RootElement;
        var row = Assert.Single(root.GetProperty("records").EnumerateArray());
        var ops = row.GetProperty("operations").EnumerateArray().ToArray();
        Assert.Equal(2, ops.Length);
        var breast = ops[0].GetProperty("pathReview");
        Assert.Equal("NoCandidates", breast.GetProperty("status").GetString());
        Assert.Empty(breast.GetProperty("candidates").EnumerateArray());
        var priorCue = breast.GetProperty("manualReview");
        Assert.Equal("BreastConservingExtentUnresolved", priorCue.GetProperty("reason").GetString());
        Assert.Equal(new[] { "PerformedProcedure", "ResectionExtent" },
            priorCue.GetProperty("requiredChecks").EnumerateArray().Select(j => j.GetString()).ToArray());
        AssertUpperLimbNeurovascularManualReview(ops[1]);
    }

    [Theory]
    [InlineData("阑尾切除术")]
    [InlineData("左侧上肢血管探查术")]
    public void UpperLimbNeurovascularManualReviewDoesNotBorrowOrEraseIndependentOppositeSideOrOtherSiteEvidence(string otherTitle)
    {
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records("手术名称：" + UpperLimbNeurovascularSyntheticTitle + "＋" + otherTitle),
            ExactTitleWorkbook(otherTitle), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var root = report.RootElement;
        var row = Assert.Single(root.GetProperty("records").EnumerateArray());
        var ops = row.GetProperty("operations").EnumerateArray().ToArray();
        Assert.Equal(2, ops.Length);
        var resolution = ops[1].GetProperty("pathReview");
        Assert.Equal("ReviewOnly", resolution.GetProperty("status").GetString());
        var oldPath = Assert.Single(resolution.GetProperty("candidates").EnumerateArray());
        Assert.Equal(new[] { 73 }, Ints(oldPath.GetProperty("sourceIds")));
        Assert.False(resolution.TryGetProperty("manualReview", out _));
        Assert.Equal(1, root.GetProperty("summary").GetProperty("candidateCount").GetInt32());
        AssertUpperLimbNeurovascularManualReview(ops[0]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UpperLimbNeurovascularManualReviewCannotDecorateAnExistingOrdinaryIndexCandidate(bool indexHasIssue)
    {
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records("手术名称：" + UpperLimbNeurovascularSyntheticTitle),
            ExactTitleWorkbook(UpperLimbNeurovascularSyntheticTitle, indexHasIssue), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var row = Assert.Single(report.RootElement.GetProperty("records").EnumerateArray());
        var op = Assert.Single(row.GetProperty("operations").EnumerateArray());
        var path = op.GetProperty("pathReview");
        Assert.Equal("ReviewOnly", path.GetProperty("status").GetString());
        var candidate = Assert.Single(path.GetProperty("candidates").EnumerateArray());
        Assert.Equal(new[] { 73 }, Ints(candidate.GetProperty("sourceIds")));
        Assert.Equal(indexHasIssue ? "UnresolvedIndexEvidence" : "CompletePathReview", candidate.GetProperty("status").GetString());
        Assert.False(path.TryGetProperty("manualReview", out _));
    }

    [Theory]
    [InlineData("上肢神经血管探查术")]
    [InlineData("双侧上肢神经血管探查术")]
    [InlineData("右侧下肢神经血管探查术")]
    [InlineData("右侧前臂神经血管探查术")]
    [InlineData("右侧上肢血管神经探查术")]
    [InlineData("右侧上肢神经血管束探查术")]
    [InlineData("右侧上肢神经探查术")]
    [InlineData("右侧上肢血管探查术")]
    [InlineData("右侧上肢神经血管松解术")]
    [InlineData("右侧上肢神经血管清扫术")]
    [InlineData("右侧上肢神经血管切开术")]
    [InlineData("右侧上肢神经、血管探查术")]
    [InlineData("右侧上肢神经及血管探查术")]
    [InlineData("拟行右侧上肢神经血管探查术")]
    [InlineData("未行右侧上肢神经血管探查术")]
    [InlineData("右侧上肢神经血管探查术后")]
    [InlineData("右侧上肢神经血管探查术（待核动脉）")]
    [InlineData("右侧上肢神经血管探查术＋右上肢血管探查术")]
    [InlineData("右侧上肢神经血管探查术＋上肢神经探查术")]
    [InlineData("右侧上肢神经血管探查术＋右上肢血管松解术")]
    [InlineData("右侧上肢神经血管探查术＋探查术")]
    [InlineData("右侧上肢神经血管探查术并另行神经松解")]
    public void UpperLimbNeurovascularManualReviewRejectsOtherVesselsOrActionsOrCompetingHeadings(string title)
    {
        var output = At("review.json");
        Assert.Equal(0, Run(Args(Records("手术名称：" + title), Workbook(), output, "synthetic"), out _, out _));
        using var report = Read(output);
        var row = Assert.Single(report.RootElement.GetProperty("records").EnumerateArray());
        Assert.All(row.GetProperty("operations").EnumerateArray(), op =>
            Assert.False(op.GetProperty("pathReview").TryGetProperty("manualReview", out _)));
    }

    [Fact]
    public void UpperLimbNeurovascularManualReviewRequiresOriginalOrdinaryModeAndLiteralSideActionAndCombinedTarget()
    {
        const string title = UpperLimbNeurovascularSyntheticTitle;
        var text = "😀\n手术名称：" + title + "\n手术方式：" + title;
        var first = new Cm3OperationEvidence(text.IndexOf(title, StringComparison.Ordinal),
            title.Length, "Title", "TitleEvidenceOnly", "Title");
        var second = first with { Start = text.LastIndexOf(title, StringComparison.Ordinal) };
        var body = second with { Source = "Body", State = "PerformedEvidence", Role = "PotentialProcedure" };
        Cm3OperationEvidence[] available = [first, second, body];
        var genuine = new Cm3OperationHypothesis("TitleOnlyReview", [title], [first, second],
            ["探查"], ["上肢神经血管"], [], ["右侧"], []);
        var snapshot = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(Workbook()).Snapshot);

        var blocked = ProjectOperationForTest(text, genuine with { MatchTexts = [] }, snapshot, available).GetProperty("pathReview");
        Assert.Equal("BlockedEvidence", blocked.GetProperty("status").GetString());
        Assert.False(blocked.TryGetProperty("manualReview", out _));
        var strict = ProjectOperationForTest(text, genuine with { Actions = [], Targets = [], Lateralities = [] }, snapshot, available)
            .GetProperty("pathReview");
        Assert.Equal("NoCandidates", strict.GetProperty("status").GetString());
        Assert.False(strict.TryGetProperty("manualReview", out _));
        foreach (var forged in new[]
        {
            genuine with { Actions = ["松解"] },
            genuine with { Targets = ["上肢神经"] },
            genuine with { Targets = ["上肢血管"] },
            genuine with { Targets = ["上肢神经", "上肢血管"] },
            genuine with { Approaches = ["切开"] },
            genuine with { Extents = ["部分"] },
            genuine with { Lateralities = [] },
            genuine with { Lateralities = ["左侧"] },
            genuine with { Lateralities = ["右"] },
            genuine with { Lateralities = ["右侧", "左侧"] },
            genuine with { MatchTexts = [title + " "] },
            genuine with { MatchTexts = [title, title] },
            genuine with { Evidence = [first, first] },
            genuine with { Evidence = [first] },
            genuine with { Evidence = [first, body] },
            genuine with { Status = "BodySupportedReview" },
            genuine with { Status = "ConflictReview" }
        })
            Assert.False(ProjectOperationForTest(text, forged, snapshot, available)
                .GetProperty("pathReview").TryGetProperty("manualReview", out _));

        const string bodyPrefix = "手术步骤：";
        var fakeTitle = first with { Start = bodyPrefix.Length };
        Assert.False(ProjectOperationForTest(bodyPrefix + title, genuine with { Evidence = [fakeTitle] }, snapshot, [fakeTitle])
            .GetProperty("pathReview").TryGetProperty("manualReview", out _));
        AssertProjectionRejected(text, genuine with { Evidence = [first, second with { Start = 1 }] }, snapshot, available);
        AssertUpperLimbNeurovascularManualReview(ProjectOperationForTest(text, genuine, snapshot, available));
    }

    private static void AssertUpperLimbNeurovascularManualReview(JsonElement op)
    {
        var path = op.GetProperty("pathReview");
        Assert.Equal("NoCandidates", path.GetProperty("status").GetString());
        Assert.Equal(0, path.GetProperty("totalCandidateCount").GetInt32());
        Assert.Empty(path.GetProperty("candidates").EnumerateArray());
        Assert.True(path.TryGetProperty("manualReview", out var cue), "Expected non-coding clarification of the combined exploration title");
        Assert.Equal(new[] { "evidenceScope", "reason", "requiredChecks" },
            cue.EnumerateObject().Select(p => p.Name).Order(StringComparer.Ordinal).ToArray());
        Assert.Equal("UpperLimbNeurovascularExplorationUnresolved", cue.GetProperty("reason").GetString());
        Assert.Equal("TitleOnlyNoBoundBodyEvidence", cue.GetProperty("evidenceScope").GetString());
        Assert.Equal(new[] { "PerformedProcedure", "NeurovascularTargetAndLaterality", "ExplorationScopeAndAction", "SeparateProcedureDocumentation" },
            cue.GetProperty("requiredChecks").EnumerateArray().Select(j => j.GetString()).ToArray());
    }

    private string ExactTitleWorkbook(string title, bool conflictingEnglishCode = false)
    {
        var path = At("exact-title-index.xlsx");
        XlsxCell[][] rows =
        [
            [new("73"), new(title + " 12.34"), new(conflictingEnglishCode ? "Synthetic example 12.99" : "Synthetic example 12.34"), new(title), new("12.34"),
             new("0"), new("0"), new(title), new("0")]
        ];
        SimpleXlsxWriter.WriteWorkbook(path, [new("索引中英对照", Headers,
            Enumerable.Repeat(22d, 9).ToArray(), rows)]);
        return path;
    }

    private string Workbook(bool invalidPath = false, bool withRepeatedChild = false)
    {
        var path = At("index.xlsx");
        List<XlsxCell[]> rows =
        [
            [new("42"), new("阑尾切除术 11.11"), new("Example 11.11"), new("阑尾切除术"), new("11.11"),
             new("0"), new("0"), new(invalidPath ? "错误根路径" : "阑尾切除术"), new("0")],
            [new("55"), new("切除阑尾 22.22"), new("Example 22.22"), new("切除阑尾"), new("22.22"),
             new("0"), new("0"), new("切除阑尾"), new("0")]
        ];
        if (withRepeatedChild)
            rows.Add([new("82"), new("―阑尾切除术 33.33"), new("Example 33.33"), new("―阑尾切除术"), new("33.33"),
                new("1"), new("42"), new("阑尾切除术$阑尾切除术"), new("0")]);
        SimpleXlsxWriter.WriteWorkbook(path,
            [new("索引中英对照", Headers, Enumerable.Repeat(22d, 9).ToArray(), rows)]);
        return path;
    }

    private static string[] Args(string records, string index, string output, string source = "local") =>
        ["--cm3-review","--source",source,"--records",records,"--index",index,"--output",output];

    private static int Run(string[] args, out string stdout, out string stderr)
    {
        // Keeps the pre-feature test executable against the genuine archived CLI.
        var type = typeof(Cm3Benchmark).Assembly.GetType("ICD.Engine.ImportCli.Cm3.Cm3OperationReview");
        Assert.NotNull(type);
        var method = type.GetMethod("Run", BindingFlags.Public | BindingFlags.Static);
        Assert.NotNull(method);
        using var output = new StringWriter();
        using var error = new StringWriter();
        var status = Assert.IsType<int>(method.Invoke(null, [args, output, error]));
        stdout = output.ToString();
        stderr = error.ToString();
        return status;
    }

    public void Dispose()
    {
        foreach (var file in Directory.EnumerateFiles(_directory)) File.Delete(file);
        Directory.Delete(_directory);
    }
}

