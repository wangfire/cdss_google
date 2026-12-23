using System.Globalization;
using System.Runtime.CompilerServices;
using ICD.Engine.ImportCli;
using ICD.Engine.Infrastructure.Cm3;

namespace ICD.Engine.UnitTests;

public sealed class Cm3NamedNerveNecPathTests
{
    private const string Exploration = "探查术―另见 切开术";
    private const string ExplorationEn = "Exploration-see also Incision";
    private const string Nerves = "神经（颅的）（周围的） NEC";
    private const string NervesEn = "nerve(cranial)(peripheral) NEC";
    private const string Division = "切断（分开）";
    private const string Named = "喉的神经（外）（复发性）（上）";
    private const string NamedEn = "laryngeal nerve(external)(recurrent)(superior)";
    private const string Grouped = "喉的（外的） （复发性） （复发性） （上）";
    private const string GroupedEn = "laryngeal(external)(recurrent)(superior)";
    private const string EvidenceFlag = "SourceNamedNerveNecEvidence";
    private static readonly string[] Headers =
        ["序号", "索引原始名称", "索引原始英文名称", "索引名称", "索引编码", "索引级别", "父节点", "完整索引名称", "主导词状态"];

    [Fact]
    public void OfficialExplorationNeglectsNeitherTheTrueRootNorTheUnstatedSpecificNerveAndNecScope()
    {
        var index = Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(OfficialPath()).Snapshot);
        string[] original = ["左侧喉返神经探查术", "探查左喉返神经"];
        var result = Cm3OperationPathReviewer.Review(index, original);
        Assert.Equal("ReviewOnly", result.Status);
        Assert.Equal(1, result.TotalCandidateCount);
        var candidate = Assert.Single(result.Candidates);
        Assert.Equal(new[] { 14271, 14402 }, candidate.SourceIds);
        Assert.Equal(new[] { 14272, 14403 }, candidate.ExcelRows);
        Assert.Equal("04.04", candidate.RawCodeE);
        Assert.Equal(Exploration + "$" + Nerves, candidate.OriginalPath);
        Assert.Equal("UnresolvedIndexEvidence", candidate.Status);
        Assert.Empty(candidate.MatchedNodeIds);
        Assert.Equal(candidate.SourceIds, candidate.MissingNodeIds);
        Assert.Null(candidate.DirectiveReferral);
        Assert.Equal(new[] { "Directive:SeeAlso", "IndexDirective", "IndexDirectiveUnconsumed",
            "MissingPathEvidence", "NecApplicabilityUnverified", "SourceLateralityUnspecified",
            EvidenceFlag, "SpecificNerveUnverified", "SurfaceFormUnverified" }, candidate.QualityFlags);
        Assert.True(Verify(index, candidate, original));
    }

    [Fact]
    public void NamedNerveReviewUsesOpaqueIdsAndLiteralRawCodeButDoesNotInferSideFromAnotherPiece()
    {
        var index = Fixture("normal");
        string[] original = ["喉返神经探查术", "施行探查喉返神经"];
        var item = Assert.Single(Cm3OperationPathReviewer.Review(index, original).Candidates);
        Assert.Equal(new[] { 601, 182 }, item.SourceIds);
        Assert.Equal("12.34", item.RawCodeE);
        Assert.Equal(item.SourceIds, item.MissingNodeIds);
        Assert.Empty(item.MatchedNodeIds);
        Assert.DoesNotContain("SourceLateralityUnspecified", item.QualityFlags);
        Assert.True(Verify(index, item, original));
        Assert.False(Verify(index, item, ["右侧喉返神经探查术"]));
        Assert.False(Verify(index, item, ["未行喉返神经探查术"]));
        Assert.False(Verify(index, item, ["喉返神经", "探查术"]));
        Assert.False(Verify(index, item with { Status = "CompletePathReview" }, original));
        Assert.False(Verify(index, item with { MissingNodeIds = [182] }, original));
        Assert.False(Verify(index, item with { ExcelRows = [2, 808] }, original));
        Assert.False(Verify(index, item with { RawCodeE = "04.04" }, original));
        Assert.False(Verify(index, item with { QualityFlags = item.QualityFlags.Where(x => x != "IndexDirectiveUnconsumed").ToArray() }, original));
        Assert.False(Verify(index, item with { QualityFlags = [.. item.QualityFlags, "SourceBilingualExtentEvidence"] }, original));
        Assert.False(Verify(Fixture("no-grouped-witness"), item, original));
    }

    [Theory]
    [InlineData("no-witness")]
    [InlineData("no-grouped-witness")]
    [InlineData("different-witness-english")]
    [InlineData("bad-grouped-layout")]
    [InlineData("witness-english-code-conflict")]
    [InlineData("target-english-code-conflict")]
    [InlineData("not-nec")]
    [InlineData("see-not-see-also")]
    [InlineData("duplicate-target")]
    [InlineData("padded-target")]
    [InlineData("padded-witness")]
    [InlineData("duplicate-grouped")]
    [InlineData("specific-child")]
    [InlineData("missing-auditory-branch")]
    [InlineData("missing-spinal-nec-branch")]
    [InlineData("missing-spinal-root-sibling")]
    [InlineData("duplicate-spinal-root-sibling")]
    [InlineData("unknown-child")]
    [InlineData("unknown-grandchild")]
    [InlineData("another-nerve-sibling")]
    [InlineData("different-action-same-anatomy")]
    [InlineData("specific-in-another-exploration")]
    public void NamedNerveReviewDeclinesAmbiguousUnverifiedOrMoreSpecificSourceBranches(string shape)
    {
        Assert.DoesNotContain(Cm3OperationPathReviewer.Review(Fixture(shape), ["喉返神经探查术"]).Candidates, Bridge);
    }

    [Theory]
    [InlineData("喉上神经探查术")]
    [InlineData("喉下神经探查术")]
    [InlineData("迷走神经探查术")]
    [InlineData("不明神经探查术")]
    [InlineData("喉返神经切断术")]
    [InlineData("喉返神经修补术")]
    [InlineData("喉返神经松解术")]
    [InlineData("喉返神经显露术")]
    [InlineData("神经监测下喉返神经探查术")]
    [InlineData("甲状腺旁喉返神经探查术")]
    [InlineData("显微镜下喉返神经探查术")]
    [InlineData("广泛喉返神经探查术")]
    [InlineData("双侧喉返神经探查术")]
    [InlineData("未行喉返神经探查术")]
    [InlineData("拟行喉返神经探查术")]
    [InlineData("既往喉返神经探查术")]
    [InlineData("疑似喉返神经探查术")]
    [InlineData("喉返神经探查并修补术")]
    [InlineData("喉返神经，探查术")]
    public void NamedNerveReviewDoesNotRewriteTheAnatomyActionQualifiersOrState(string text) =>
        Assert.DoesNotContain(Cm3OperationPathReviewer.Review(Fixture("normal"), [text]).Candidates, Bridge);

    [Fact]
    public void NamedNerveReviewDoesNotJoinEvidenceOrWidenExactTitleOrChangeOrdinaryResults()
    {
        var index = Fixture("ordinary");
        Assert.DoesNotContain(Cm3OperationPathReviewer.Review(index, ["喉返神经", "探查术"]).Candidates, Bridge);
        Assert.DoesNotContain(Cm3OperationPathReviewer.Review(index, ["左侧喉返神经探查术", "探查右喉返神经"]).Candidates, Bridge);
        Assert.DoesNotContain(Cm3OperationPathReviewer.Review(index, ["左侧喉返神经探查术", "探查喉返神经"]).Candidates, Bridge);
        Assert.DoesNotContain(Cm3OperationPathReviewer.Review(index, ["左侧喉返神经探查术", "未行探查左喉返神经"]).Candidates, Bridge);
        Assert.DoesNotContain(Cm3OperationPathReviewer.Review(index, ["左侧喉返神经探查术", "甲状腺旁探查左喉返神经"]).Candidates, Bridge);
        Assert.Empty(Cm3OperationPathReviewer.ReviewExactTitle(index, ["左侧喉返神经探查术"]).Candidates);
        var ordinary = Assert.Single(Cm3OperationPathReviewer.Review(index, ["皮肤切除术"]).Candidates);
        var retained = Assert.Single(Cm3OperationPathReviewer.Review(index, ["左侧喉返神经探查术", "皮肤切除术"]).Candidates);
        Assert.Equal(ordinary.SourceIds, retained.SourceIds);
        Assert.Equal(ordinary.QualityFlags, retained.QualityFlags);
        Assert.False(Bridge(retained));
    }

    private static bool Bridge(Cm3PathCandidate item) => item.QualityFlags.Contains(EvidenceFlag);

    private static bool Verify(Cm3IndexSnapshot snapshot, Cm3PathCandidate item, string[] evidence)
    {
        var method = typeof(Cm3OperationPathReviewer).GetMethod("VerifyNamedNerveNec",
            [typeof(Cm3IndexSnapshot), typeof(Cm3PathCandidate), typeof(string[])]);
        Assert.NotNull(method);
        return Assert.IsType<bool>(method.Invoke(null, [snapshot, item, evidence]));
    }

    private static string OfficialPath([CallerFilePath] string file = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", "..", "knowledge", "CM3手术索引表.xlsx"));

    private static Cm3IndexSnapshot Fixture(string shape)
    {
        var explorer = shape switch
        {
            "see-not-see-also" => ("探查术―见 切开术", "Exploration-see Incision"),
            "different-action-same-anatomy" => ("切开术", "Incision"),
            _ => (Exploration, ExplorationEn)
        };
        var generic = shape == "not-nec" ? ("神经（颅的）（周围的）", "nerve(cranial)(peripheral)") : (Nerves, NervesEn);
        var actualPath = explorer.Item1 + "$" + generic.Item1;
        var rows = new List<XlsxCell[]>
        {
            Row(601, 0, 0, explorer.Item1, explorer.Item2, explorer.Item1),
            Row(38, 1, 601, "喉（经切开）", "larynx(by incision)", explorer.Item1 + "$喉（经切开）", "31.3"),
            Row(2, 0, 0, Division, "Division", Division),
            Row(901, 1, 2, Nerves, NervesEn, Division + "$" + Nerves, "48.56"),
            Row(8, 0, 0, "异物去除术", "Removal of foreign body", "异物去除术"),
            Row(13, 1, 8, Nerves, NervesEn, "异物去除术$" + Nerves, "12.34")
        };
        if (shape != "missing-spinal-root-sibling") rows.Add(Row(181, 1, 601, "脊髓的（管）（神经根）", "spinal(canal)(nerve root)", explorer.Item1 + "$脊髓的（管）（神经根）", "03.09"));
        if (shape == "duplicate-spinal-root-sibling") rows.Add(Row(180, 1, 601, "脊髓的（管）（神经根）", "spinal(canal)(nerve root)", explorer.Item1 + "$脊髓的（管）（神经根）", "03.09"));
        if (shape != "missing-auditory-branch") rows.Add(Row(77, 2, 182, "耳的", "auditory", actualPath + "$耳的", "22.01"));
        if (shape != "missing-spinal-nec-branch") rows.Add(Row(78, 2, 182, "根（脊髓的）", "root(spinal)", actualPath + "$根（脊髓的）", "03.09"));
        var candidate = Row(182, 1, 601, generic.Item1, generic.Item2, actualPath, "12.34");
        if (shape == "target-english-code-conflict") candidate[2] = new("– " + NervesEn + " 12.31");
        rows.Add(candidate);
        if (shape != "no-witness")
        {
            var named = Row(72, 1, 2, Named, shape == "different-witness-english" ?
                "laryngeal nerve(external)(superior)" : NamedEn, Division + "$" + Named, "33.67");
            if (shape == "witness-english-code-conflict") named[2] = new("– " + NamedEn + " 88.82");
            rows.Add(named);
        }
        if (shape != "no-grouped-witness")
        {
            var grouped = Row(58, 2, 901, Grouped, GroupedEn, Division + "$" + Nerves + "$" + Grouped, "33.67");
            if (shape != "bad-grouped-layout") grouped[1] = new("――" + Grouped + "33.67");
            rows.Add(grouped);
        }
        if (shape == "duplicate-target")
            rows.Add(Row(201, 1, 601, Nerves, NervesEn, actualPath, "12.34"));
        if (shape == "padded-target")
        {
            var padded = Row(201, 1, 601, Nerves + "\u3000", NervesEn, actualPath + "\u3000", "12.34");
            padded[1] = new("―" + Nerves + " 12.34 ");
            padded[2] = new("– " + NervesEn + " 12.34 ");
            rows.Add(padded);
        }
        if (shape == "padded-witness")
        {
            var padded = Row(73, 1, 2, Named + "\u3000", NamedEn, Division + "$" + Named + "\u3000", "33.67");
            padded[1] = new("―" + Named + " 33.67 ");
            padded[2] = new("– " + NamedEn + " 33.67 ");
            rows.Add(padded);
        }
        if (shape == "duplicate-grouped")
            rows.Add(Row(59, 2, 901, Grouped, GroupedEn, Division + "$" + Nerves + "$" + Grouped, "33.67"));
        if (shape == "specific-child")
            rows.Add(Row(981, 2, 182, "喉返神经", "recurrent laryngeal nerve", actualPath + "$喉返神经", "08.96"));
        if (shape == "unknown-child")
            rows.Add(Row(981, 2, 182, "颈部的", "cervical", actualPath + "$颈部的", "08.96"));
        if (shape == "unknown-grandchild")
            rows.Add(Row(981, 3, 77, "特定的", "specific", actualPath + "$耳的$特定的", "08.96"));
        if (shape == "another-nerve-sibling")
            rows.Add(Row(981, 1, 601, "颈部神经", "cervical nerve", explorer.Item1 + "$颈部神经", "08.96"));
        if (shape == "specific-in-another-exploration")
            rows.Add(Row(981, 0, 0, "喉返神经探查", "Exploration of recurrent laryngeal nerve", "喉返神经探查", "08.96"));
        if (shape == "ordinary")
            rows.Add(Row(7, 0, 0, "皮肤切除术", "Excision of skin", "皮肤切除术", "07.21"));

        var folder = Directory.CreateTempSubdirectory("cm3-nerve-nec-synthetic-").FullName;
        var file = Path.Combine(folder, "nerve-terms.xlsx");
        try
        {
            SimpleXlsxWriter.WriteWorkbook(file,
                [new(Cm3IndexWorkbookLoader.SheetName, Headers, Enumerable.Repeat(18d, 9).ToArray(), rows)]);
            return Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(file).Snapshot);
        }
        finally
        {
            if (File.Exists(file)) File.Delete(file);
            Directory.Delete(folder);
        }
    }

    private static XlsxCell[] Row(int id, int level, int parent, string name, string english, string path, string code = "")
    {
        var raw = new string('―', level) + name;
        var en = new string('–', level) + (level > 0 ? " " : "") + english;
        var suffix = code.Length > 0 ? " " + code : "";
        return [new(id.ToString(CultureInfo.InvariantCulture)), new(raw + suffix), new(en + suffix), new(raw),
            new(code), new(level.ToString(CultureInfo.InvariantCulture)), new(parent.ToString(CultureInfo.InvariantCulture)), new(path), new("0")];
    }
}
