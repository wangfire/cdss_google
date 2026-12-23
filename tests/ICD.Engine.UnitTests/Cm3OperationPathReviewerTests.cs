using System.Globalization;
using System.Runtime.CompilerServices;
using ICD.Engine.ImportCli;
using ICD.Engine.Infrastructure.Cm3;

namespace ICD.Engine.UnitTests;

public sealed class Cm3OperationPathReviewerTests
{
    private static readonly string[] Headers =
        ["序号", "索引原始名称", "索引原始英文名称", "索引名称", "索引编码", "索引级别", "父节点", "完整索引名称", "主导词状态"];
    private static readonly Lazy<Cm3IndexSnapshot> Official = new(() =>
        Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(OfficialPath()).Snapshot));

    [Fact]
    public void UsesTheValidatedA_G_F_HPathAndIndependentOrdinalOccurrences()
    {
        var snapshot = Fixture([
            Node(721, 0, 0, "脾窝修补术（伴覆盖）", "脾窝修补术（伴覆盖）"),
            Node(82, 1, 721, "开放腹路", "脾窝修补术（伴覆盖）$开放腹路", "08.20")
        ]);
        var result = Review(snapshot, "开放腹路；脾窝修补术（伴覆盖）");
        Assert.Equal("ReviewOnly", result.Status);
        var item = Assert.Single(result.Candidates);
        Assert.Equal(new[] { 721, 82 }, item.SourceIds);
        Assert.Equal(new[] { 2, 3 }, item.ExcelRows);
        Assert.Equal(item.SourceIds, item.MatchedNodeIds);
        Assert.Empty(item.MissingNodeIds);
        Assert.Equal("脾窝修补术（伴覆盖）$开放腹路", item.OriginalPath);
        Assert.Equal("08.20", item.RawCodeE);
        Assert.Equal("CompletePathReview", item.Status);
    }

    [Fact]
    public void ExactLeafDoesNotFillAParentOrBorrowAnotherAnatomicTopic()
    {
        var snapshot = Fixture([
            Node(11, 0, 0, "鼓室修补术", "鼓室修补术"),
            Node(18, 1, 11, "显微补片置入", "鼓室修补术$显微补片置入", "19.10")
        ]);
        var item = Assert.Single(Review(snapshot, "显微补片置入", "肾盂修补术").Candidates);
        Assert.Equal(new[] { 18 }, item.MatchedNodeIds);
        Assert.Equal(new[] { 11 }, item.MissingNodeIds);
        Assert.Equal("MissingPathEvidence", item.Status);
        Assert.Contains("MissingPathEvidence", item.QualityFlags);
    }

    [Fact]
    public void NestedOrDuplicateSnippetsCannotCountTwiceButDisjointOccurrencesCan()
    {
        var snapshot = Fixture([
            Node(1, 0, 0, "肝段切除", "肝段切除"),
            Node(2, 1, 1, "肝段切除术", "肝段切除$肝段切除术", "50.20"),
            Node(3, 0, 0, "脾窝冲洗术", "脾窝冲洗术"),
            Node(4, 1, 3, "脾窝冲洗术", "脾窝冲洗术$脾窝冲洗术", "54.25")
        ]);
        var nested = Terminal(Review(snapshot, "肝段切除术", "肝段切除"), 2);
        Assert.Equal(new[] { 2 }, nested.MatchedNodeIds);
        Assert.Equal(new[] { 1 }, nested.MissingNodeIds);
        Assert.Empty(Terminal(Review(snapshot, "肝段切除；肝段切除术"), 2).MissingNodeIds);
        var duplicate = Terminal(Review(snapshot, "脾窝冲洗术", "脾窝冲洗术"), 4);
        Assert.Equal(new[] { 4 }, duplicate.MatchedNodeIds);
        Assert.Equal(new[] { 3 }, duplicate.MissingNodeIds);
        Assert.Empty(Terminal(Review(snapshot, "脾窝冲洗术；脾窝冲洗术"), 4).MissingNodeIds);
    }

    [Fact]
    public void KeepsParentheticalQualifierMissingWhenOnlyBaseNameIsWritten()
    {
        var snapshot = Fixture([
            Node(22, 0, 0, "胫段修补术（伴装置）", "胫段修补术（伴装置）", "78.20"),
            Node(33, 1, 22, "腹腔镜", "胫段修补术（伴装置）$腹腔镜", "78.23")
        ]);
        var item = Terminal(Review(snapshot, "胫段修补术", "腹腔镜"), 33);
        Assert.Equal("MissingPathEvidence", item.Status);
        Assert.Contains("ParentheticalQualifierUnverified", item.QualityFlags);
        Assert.Equal(new[] { 33 }, item.MatchedNodeIds);
        Assert.Equal(new[] { 22 }, item.MissingNodeIds);
    }

    [Fact]
    public void OrdinaryActionsLoneQualifiersCodeStringsAndUnboundedSubstringsDoNotSeed()
    {
        var snapshot = Fixture([
            Node(1, 0, 0, "切除术", "切除术", "78.20"),
            Node(2, 1, 1, "腹腔镜", "切除术$腹腔镜", "78.23"),
            Node(3, 0, 0, "脾窝修补术", "脾窝修补术", "54.61"),
            Node(4, 0, 0, "胃周修补术 NEC", "胃周修补术 NEC", "54.62")
        ]);
        var result = Review(snapshot, "切除术", "腹腔镜", "78.23", "非脾窝修补术相关讨论", "胃周修补术");
        Assert.Equal("NoCandidates", result.Status);
        Assert.Empty(result.Candidates);
    }

    [Fact]
    public void ExplicitCandidateCapDoesNotHideTotalOrReorderByACode()
    {
        var snapshot = Fixture(Enumerable.Range(1, 70).Reverse()
            .Select(id => Node(id, 0, 0, "皮瓣成型术", "皮瓣成型术", "01.20")).ToArray());
        var result = Review(snapshot, "皮瓣成型术");
        Assert.Equal("CandidateLimitExceeded", result.Status);
        Assert.Equal(70, result.TotalCandidateCount);
        Assert.Equal(64, result.Candidates.Length);
        Assert.Equal(Enumerable.Range(2, 64), result.Candidates.Select(c => Assert.Single(c.ExcelRows)));
        Assert.Equal(70, Assert.Single(result.Candidates[0].SourceIds));
    }

    [Fact]
    public void EmptyOrExcessEvidenceProducesExplicitAbstention()
    {
        var snapshot = Fixture([Node(1, 0, 0, "皮瓣成型术", "皮瓣成型术", "01.20")]);
        Assert.Equal("NoUsableEvidence", Review(snapshot, " ").Status);
        var limited = Review(snapshot, Enumerable.Repeat("皮瓣成型术", 33).ToArray());
        Assert.Equal("EvidenceLimitExceeded", limited.Status);
        Assert.Empty(limited.Candidates);
    }

    [Fact]
    public void OfficialAppendicectomySeparatesUnstatedIncidentalQualifierAndStandaloneApproach()
    {
        var snapshot = Official.Value;
        var result = Review(snapshot, "阑尾切除术（伴引流）", "腹腔镜");
        var full = Terminal(result, 7223);
        Assert.Equal(new[] { 7220, 7223 }, full.SourceIds);
        Assert.Equal(new[] { 7221, 7224 }, full.ExcelRows);
        Assert.Equal("47.01", full.RawCodeE);
        Assert.Equal("阑尾切除术（伴引流）$腹腔镜", full.OriginalPath);
        Assert.Equal("CompletePathReview", full.Status);
        Assert.Equal(full.SourceIds, full.MatchedNodeIds);
        Assert.Empty(full.MissingNodeIds);
        var incidental = Terminal(result, 7222);
        Assert.Equal("MissingPathEvidence", incidental.Status);
        Assert.Equal(new[] { 7221 }, incidental.MissingNodeIds);
        Assert.DoesNotContain(Review(snapshot, "阑尾切除术（伴引流）").Candidates, c => c.SourceIds[^1] == 7223);
        Assert.Empty(Review(snapshot, "腹腔镜").Candidates);
        Assert.Equal("CompletePathReview", Terminal(Review(snapshot, "肠粘连松解术"), 1879).Status);
    }

    [Fact]
    public void OfficialRangeRedirectCombinationAndBilingualConflictAreUnresolvedSourceEvidence()
    {
        var snapshot = Official.Value;
        var range = Terminal(Review(snapshot, "刺激（电的）", "除颤器", "仅装置感知而不诱发心律失常（床旁检查）"), 2549);
        Assert.Equal(new[] { 2544, 2546, 2549 }, range.SourceIds);
        Assert.Equal(new[] { 2544, 2549 }, range.MissingNodeIds);
        Assert.Equal("89.49", range.RawCodeE);
        Assert.Equal("UnresolvedIndexEvidence", range.Status);
        Assert.Contains("CodeRange", range.QualityFlags);
        Assert.Contains("CodeColumnIncomplete", range.QualityFlags);
        Assert.Contains("IndexCodeAnnotationUnconsumed", range.QualityFlags);

        var conflict = Terminal(Review(snapshot, "吻合术", "腹动脉与冠状动脉"), 14966);
        Assert.Equal("37.17", conflict.RawCodeE);
        Assert.Equal("UnresolvedIndexEvidence", conflict.Status);
        Assert.Contains("CodeConflict", conflict.QualityFlags);
        Assert.Empty(conflict.MissingNodeIds);

        var combination = Terminal(Review(snapshot, "转流术,分流术", "胆胰的（BPD）"), 19420);
        Assert.Empty(combination.RawCodeE);
        Assert.Equal("UnresolvedIndexEvidence", combination.Status);
        Assert.Contains("CodeCombination", combination.QualityFlags);
        Assert.Contains("NoCodeInColumn", combination.QualityFlags);

        var redirect = Terminal(Review(snapshot, "切除的活组织检查"), 8760);
        Assert.Empty(redirect.RawCodeE);
        Assert.Equal("UnresolvedIndexEvidence", redirect.Status);
        Assert.Contains("Directive:See", redirect.QualityFlags);
        Assert.Empty(redirect.MatchedNodeIds);
        Assert.Equal(new[] { 8760 }, redirect.MissingNodeIds);
    }

    [Fact]
    public void OfficialIdenticalDisplayPathsPreserveBothActualRows()
    {
        var result = Review(Official.Value, "修补术；腱；手；经；移植或植入（腱）");
        var first = Terminal(result, 15825);
        var second = Terminal(result, 15826);
        Assert.Equal(first.OriginalPath, second.OriginalPath);
        Assert.Equal(("82.56", "82.79"), (first.RawCodeE, second.RawCodeE));
        Assert.Equal("UnresolvedIndexEvidence", first.Status);
        Assert.Contains("AmbiguousPathCodes", first.QualityFlags);
        Assert.Contains("AmbiguousPathCodes", second.QualityFlags);
        Assert.Equal(first.SourceIds, first.MatchedNodeIds);
        Assert.Equal(second.SourceIds, second.MatchedNodeIds);
    }

    [Fact]
    public void BareAnatomicTermCannotAloneCompleteAPathWithAnECell()
    {
        var snapshot = Fixture([
            Node(100, 0, 0, "脾周动脉", "脾周动脉", "38.20"),
            Node(200, 0, 0, "血管修补术", "血管修补术"),
            Node(201, 1, 200, "脾周动脉", "血管修补术$脾周动脉", "39.31")
        ]);
        var weak = Review(snapshot, "脾周动脉");
        Assert.Equal(1, weak.TotalCandidateCount);
        Assert.DoesNotContain(weak.Candidates, c => c.SourceIds[^1] == 100);
        Assert.Equal(new[] { 200 }, Terminal(weak, 201).MissingNodeIds);
        Assert.Equal("MissingPathEvidence", Terminal(weak, 201).Status);
        Assert.Equal("CompletePathReview", Terminal(Review(snapshot, "血管修补术", "脾周动脉"), 201).Status);
    }


    [Fact]
    public void ExactTitleModeDoesNotResortToAliasesSplitOrSurfaceForms()
    {
        var index = Fixture([
            Node(1, 0, 0, "鼻甲成形术", "鼻甲成形术", "21.61"),
            Node(2, 0, 0, "耳甲成形术（显微）", "耳甲成形术（显微）", "18.71"),
            Node(3, 0, 0, "髂腰动脉", "髂腰动脉", "38.20"),
            Node(4, 0, 0, "唇腭修补术", "唇腭修补术"),
            Node(5, 1, 4, "上颌骨截除术", "唇腭修补术$上颌骨截除术", "76.31")
        ]);
        Assert.Equal("CompletePathReview", Terminal(ExactTitle(index, "鼻甲成形术"), 1).Status);
        Assert.Empty(ExactTitle(index, "耳甲成形术").Candidates);
        Assert.Empty(ExactTitle(index, "鼻甲成形").Candidates);
        Assert.Empty(ExactTitle(index, "鼻甲成形术；耳甲成形术（显微）").Candidates);
        Assert.Empty(ExactTitle(index, "鼻甲成形术", "耳甲成形术（显微）").Candidates);
        Assert.Empty(ExactTitle(index, "髂腰动脉").Candidates);
        Assert.Equal(new[] { 4 }, Terminal(ExactTitle(index, "上颌骨截除术"), 5).MissingNodeIds);
    }

    [Fact]
    public void SameLiteralActionAndObjectCanSeedADirectRedirectButNotABranchWithAnotherRequiredSubject()
    {
        var index = Fixture([
            Node(1, 0, 0, "修补术", "修补术"),
            Node(2, 1, 1, "肌腱―另见 腱成形术", "修补术$肌腱―另见 腱成形术", "83.88"),
            Node(3, 1, 1, "手", "修补术$手"),
            Node(4, 2, 3, "肌腱", "修补术$手$肌腱", "82.89")
        ]);
        var review = Review(index, "肌腱修补术");
        var candidate = Assert.Single(review.Candidates);
        Assert.Equal(new[] { 1, 2 }, candidate.SourceIds);
        Assert.Equal(new[] { 1 }, candidate.MatchedNodeIds);
        Assert.Equal(new[] { 2 }, candidate.MissingNodeIds);
        Assert.Equal("83.88", candidate.RawCodeE);
        Assert.Equal("UnresolvedIndexEvidence", candidate.Status);
        Assert.Contains("SurfaceFormUnverified", candidate.QualityFlags);
        Assert.Contains("Directive:SeeAlso", candidate.QualityFlags);
        Assert.Contains("IndexDirectiveUnconsumed", candidate.QualityFlags);
        Assert.Equal(1, review.TotalCandidateCount);
    }

    [Fact]
    public void SameSourceCommaAnatomyRelationIsConditionalAndCannotBorrowExtentOrOppositeSide()
    {
        var index = Fixture([
            Node(8, 0, 0, "尾部切除术,胰腺―另见 胰腺切除术", "尾部切除术,胰腺―另见 胰腺切除术", "52.59"),
            Node(9, 0, 0, "右侧肾盂减压术", "右侧肾盂减压术", "55.17")
        ]);
        var candidate = Assert.Single(Review(index, "予行切除胰腺尾部").Candidates);
        Assert.Equal(new[] { 8 }, candidate.MissingNodeIds);
        Assert.Empty(candidate.MatchedNodeIds);
        Assert.Contains("SurfaceFormUnverified", candidate.QualityFlags);
        Assert.Equal("UnresolvedIndexEvidence", candidate.Status);
        Assert.Empty(Review(index, "切除胰腺头部").Candidates);
        Assert.Empty(Review(index, "胰腺尾部次全切除术").Candidates);
        Assert.Empty(Review(index, "减压左侧肾盂").Candidates);
        Assert.Equal(new[] { 9 }, Assert.Single(Review(index, "减压右侧肾盂").Candidates).MissingNodeIds);
        Assert.Empty(Review(index, "右侧肾盂减压", "肾盂减压").Candidates);
    }

    [Fact]
    public void SuffixRemovalIsOnlyAConditionalSurfaceLinkAndCannotChangeTheAction()
    {
        var index = Fixture([
            Node(1, 0, 0, "肾盂减压术", "肾盂减压术", "55.17"),
            Node(2, 0, 0, "鼻甲成形术", "鼻甲成形术", "21.61")
        ]);
        var candidate = Assert.Single(Review(index, "肾盂减压").Candidates);
        Assert.Equal("MissingPathEvidence", candidate.Status);
        Assert.Empty(candidate.MatchedNodeIds);
        Assert.Equal(new[] { 1 }, candidate.MissingNodeIds);
        Assert.Contains("SurfaceFormUnverified", candidate.QualityFlags);
        Assert.Empty(Review(index, "左肾盂减压").Candidates);
        Assert.Empty(Review(index, "肾盂").Candidates);
        Assert.Empty(Review(index, "左肾盂扩张术").Candidates);
        Assert.Empty(Review(index, "未行左肾盂减压").Candidates);
        Assert.Empty(Review(index, "左肾盂减压＋鼻甲成形").Candidates);
        Assert.Equal(new[] { 2 }, Assert.Single(Review(index, "鼻甲成形术", "左肾盂减压").Candidates).SourceIds);
    }

    [Fact]
    public void ActualRelevantRedirectsRetainOriginalCodeButDoNotFollowTargetsOrInventRoute()
    {
        var ligament = Terminal(Review(Official.Value, "施行韧带修补术"), 16079);
        Assert.Equal(new[] { 15484, 16079 }, ligament.SourceIds);
        Assert.Equal(new[] { 16079 }, ligament.MissingNodeIds);
        Assert.Equal("81.96", ligament.RawCodeE);
        Assert.Contains("SurfaceFormUnverified", ligament.QualityFlags);
        Assert.Contains("Directive:SeeAlso", ligament.QualityFlags);

        var isthmus = Terminal(Review(Official.Value, "施行切除甲状腺峡部"), 15194);
        Assert.Equal(new[] { 15195 }, isthmus.ExcelRows);
        Assert.Equal(new[] { 15194 }, isthmus.MissingNodeIds);
        Assert.Equal("06.39", isthmus.RawCodeE);
        Assert.Equal("UnresolvedIndexEvidence", isthmus.Status);
        Assert.DoesNotContain(Review(Official.Value, "右侧甲状腺活检术").Candidates, c => c.Status == "CompletePathReview");
    }

    [Fact]
    public void AnatomyAndBareActionDoNotJumpOverUnestablishedMiddleNodes()
    {
        var snapshot = Fixture([
            Node(1, 0, 0, "切除术", "切除术"),
            Node(2, 1, 1, "部分", "切除术$部分"),
            Node(3, 2, 2, "胆囊", "切除术$部分$胆囊", "51.21"),
            Node(4, 2, 2, "胆囊颈部", "切除术$部分$胆囊颈部", "51.21")
        ]);
        Assert.Empty(Review(snapshot, "切除胆囊").Candidates);
        Assert.Empty(Review(snapshot, "胆囊颈部切除术").Candidates);
    }

    private static Cm3OperationPathReview ExactTitle(Cm3IndexSnapshot index, params string[] input) =>
        Cm3OperationPathReviewer.ReviewExactTitle(index, input);

    [Fact]
    public void VerifiedBilingualExtentAndUnstatedSourceLateralityStayUnconsumed()
    {
        var snapshot = ExtentFixture("verified");
        var review = Review(snapshot, "双侧肾上腺次全切除术");
        var item = Assert.Single(review.Candidates);
        Assert.Equal(new[] { 10, 11 }, item.SourceIds);
        Assert.Equal(item.SourceIds, item.MissingNodeIds);
        Assert.Empty(item.MatchedNodeIds);
        Assert.Equal("07.21", item.RawCodeE);
        Assert.Equal("MissingPathEvidence", item.Status);
        Assert.Contains("SurfaceFormUnverified", item.QualityFlags);
        Assert.Contains("SourceBilingualExtentEvidence", item.QualityFlags);
        Assert.Contains("SourceLateralityUnspecified", item.QualityFlags);
        Assert.DoesNotContain("SourceLateralityUnspecified",
            Assert.Single(Review(snapshot, "肾上腺次全切除术").Candidates).QualityFlags);
        Assert.Empty(Review(snapshot, "双侧肾上腺次全切除术", "肾上腺次全切除术").Candidates);
    }

    [Theory]
    [InlineData("one-witness", "双侧肾上腺次全切除术")]
    [InlineData("same-root", "双侧肾上腺次全切除术")]
    [InlineData("fuzzy-witness", "双侧肾上腺次全切除术")]
    [InlineData("single-alternative", "双侧肾上腺次全切除术")]
    [InlineData("fuzzy-source", "双侧肾上腺次全切除术")]
    [InlineData("source-c-side-only", "双侧肾上腺次全切除术")]
    [InlineData("verified", "双侧肾上腺亚全切除术")]
    [InlineData("verified", "双侧肾上腺次全修补术")]
    [InlineData("verified", "双侧甲状腺次全切除术")]
    [InlineData("source-left", "右侧肾上腺次全切除术")]
    [InlineData("source-left", "肾上腺次全切除术")]
    public void MissingPreciseWitnessWrongHierarchyMeaningOrUnmatchedQualifierRefusesNewBridge(string fixture, string text)
    {
        Assert.Empty(Review(ExtentFixture(fixture), text).Candidates);
    }

    [Fact]
    public void ExplicitMatchedSourceSideIsNotFlaggedAsUnspecified()
    {
        var item = Assert.Single(Review(ExtentFixture("source-left"), "左侧肾上腺次全切除术").Candidates);
        Assert.Contains("SourceBilingualExtentEvidence", item.QualityFlags);
        Assert.DoesNotContain("SourceLateralityUnspecified", item.QualityFlags);
        Assert.Equal(item.SourceIds, item.MissingNodeIds);
    }

    [Fact]
    public void OfficialVerifiedSubtotalAlternativeIsNotPartialSynonymOrBiopsyOrNerveRoute()
    {
        var index = Official.Value;
        var item = Terminal(Review(index, "左侧甲状腺次全切除术"), 5800);
        Assert.Equal(new[] { 5798, 5800 }, item.SourceIds);
        Assert.Equal(new[] { 5799, 5801 }, item.ExcelRows);
        Assert.Equal("06.39", item.RawCodeE);
        Assert.Equal("甲状腺切除术 NEC$部分或大部 NEC", item.OriginalPath);
        Assert.Equal(item.SourceIds, item.MissingNodeIds);
        Assert.Empty(item.MatchedNodeIds);
        Assert.Equal("MissingPathEvidence", item.Status);
        Assert.Contains("SourceBilingualExtentEvidence", item.QualityFlags);
        Assert.Contains("SourceLateralityUnspecified", item.QualityFlags);
        Assert.Empty(ExactTitle(index, "右侧甲状腺活检术").Candidates);
        Assert.DoesNotContain(Review(index, "左侧喉返神经探查术").Candidates, c => c.QualityFlags.Contains("SourceBilingualExtentEvidence"));
        Assert.DoesNotContain(Review(index, "盆腔粘连松解术").Candidates, c => c.QualityFlags.Contains("SourceBilingualExtentEvidence"));
    }

    private static Cm3IndexSnapshot ExtentFixture(string shape)
    {
        var root = (shape == "source-left" ? "左侧" : "") + "肾上腺切除术 NEC";
        var rootEn = (shape is "source-left" or "source-c-side-only" ? "left " : "") + "adrenalectomy NEC";
        var limit = shape == "single-alternative" ? "subtotal NEC" :
            shape == "fuzzy-source" ? "partial or nearly subtotal NEC" : "partial or subtotal NEC";
        var rows = new List<XlsxCell[]>
        {
            BilingualNode(10, 0, 0, root, rootEn, root, "07.21"),
            BilingualNode(11, 1, 10, "部分或大部 NEC", limit, root + "$部分或大部 NEC", "07.21")
        };
        if (shape == "same-root")
        {
            rows.Add(Node(30, 0, 0, "共同术式", "共同术式"));
            rows.Add(Node(32, 1, 30, "胃切除术", "共同术式$胃切除术"));
            rows.Add(Node(33, 1, 30, "胰腺切除术", "共同术式$胰腺切除术"));
            rows.Add(BilingualNode(31, 2, 32, "次全的", "subtotal", "共同术式$胃切除术$次全的", "43.89"));
            rows.Add(BilingualNode(41, 2, 33, "次全的", "subtotal", "共同术式$胰腺切除术$次全的", "52.53"));
        }
        else
        {
            rows.Add(Node(30, 0, 0, "胃切除术", "胃切除术"));
            rows.Add(BilingualNode(31, 1, 30, "次全的", "subtotal", "胃切除术$次全的", "43.89"));
            if (shape != "one-witness")
            {
                rows.Add(Node(40, 0, 0, "胰腺切除术", "胰腺切除术"));
                rows.Add(BilingualNode(41, 1, 40, "次全的", shape == "fuzzy-witness" ? "near subtotal" : "subtotal",
                    "胰腺切除术$次全的", "52.53"));
            }
        }
        return Fixture(rows);
    }

    private static XlsxCell[] BilingualNode(int id, int depth, int parent, string chinese, string english, string path, string code)
    {
        var row = Node(id, depth, parent, chinese, path, code);
        row[1] = new(new string('―', depth) + chinese + " " + code);
        row[2] = new(new string('–', depth) + english + " " + code);
        return row;
    }

    [Fact]
    public void OfficialBiopsyAliasOnlyRecallsTheExactRouteNeutralOrganChild()
    {
        var result = Review(Official.Value, "左侧甲状腺活检术");
        var item = Assert.Single(result.Candidates);
        Assert.Equal(new[] { 5294, 5426 }, item.SourceIds);
        Assert.Equal(new[] { 5295, 5427 }, item.ExcelRows);
        Assert.Equal("06.11", item.RawCodeE);
        Assert.Equal("活组织检查$甲状腺 NEC", item.OriginalPath);
        Assert.Equal("MissingPathEvidence", item.Status);
        Assert.Equal(item.SourceIds, item.MissingNodeIds);
        Assert.Empty(item.MatchedNodeIds);
        Assert.Contains("SourceTerminologyAliasEvidence", item.QualityFlags);
        Assert.Contains("SurfaceFormUnverified", item.QualityFlags);
        Assert.Contains("SourceLateralityUnspecified", item.QualityFlags);
        Assert.DoesNotContain("SourceBilingualExtentEvidence", item.QualityFlags);
    }

    [Fact]
    public void RouteNeutralAliasGeneralizesAcrossVerifiedSourceOrgansWithoutUsingDescendantCodes()
    {
        var index = BiopsyFixture("verified");
        var item = Assert.Single(Review(index, "右侧肾上腺活检术").Candidates);
        Assert.Equal(new[] { 10, 11 }, item.SourceIds);
        Assert.Equal(new[] { 10, 11 }, item.MissingNodeIds);
        Assert.Empty(item.MatchedNodeIds);
        Assert.Equal("07.11", item.RawCodeE);
        Assert.Contains("SourceTerminologyAliasEvidence", item.QualityFlags);
        Assert.Contains("SourceLateralityUnspecified", item.QualityFlags);
        Assert.DoesNotContain("SourceLateralityUnspecified",
            Assert.Single(Review(index, "活检肾上腺").Candidates).QualityFlags);
        Assert.Empty(Review(index, "右侧肾上腺活检术", "肾上腺活检术").Candidates);
        Assert.Empty(ExactTitle(index, "右侧肾上腺活检术").Candidates);
    }

    [Theory]
    [InlineData("wrong-action-root", "右侧肾上腺活检术")]
    [InlineData("typographic-source-root", "右侧肾上腺活检术")]
    [InlineData("intervening-parent", "右侧肾上腺活检术")]
    [InlineData("source-directive", "右侧肾上腺活检术")]
    [InlineData("source-route", "右侧肾上腺活检术")]
    [InlineData("source-code-conflict", "右侧肾上腺活检术")]
    [InlineData("source-left", "右侧肾上腺活检术")]
    [InlineData("source-english-right-only", "左侧肾上腺活检术")]
    [InlineData("verified", "右侧甲状腺活检术")]
    [InlineData("verified", "经皮右侧肾上腺活检术")]
    [InlineData("verified", "右侧肾上腺液体活检术")]
    [InlineData("verified", "右侧肾上腺部分活检术")]
    [InlineData("verified", "未行右侧肾上腺活检术")]
    [InlineData("verified", "右侧肾上腺活检术＋鼻甲成形")]
    public void TerminologyAliasCannotBorrowOtherSitesRoutesOperationsOrConflictingSource(string shape, string text)
    {
        Assert.Empty(Review(BiopsyFixture(shape), text).Candidates);
    }

    [Fact]
    public void TerminologyAliasKeepsAnExplicitMatchingSourceSideWithoutInventingUnknownSide()
    {
        var index = BiopsyFixture("source-left");
        var item = Assert.Single(Review(index, "左侧肾上腺活检术").Candidates);
        Assert.Contains("SourceTerminologyAliasEvidence", item.QualityFlags);
        Assert.DoesNotContain("SourceLateralityUnspecified", item.QualityFlags);
        Assert.Equal(item.SourceIds, item.MissingNodeIds);
        Assert.Empty(Review(index, "肾上腺活检术").Candidates);
    }

    private static Cm3IndexSnapshot BiopsyFixture(string kind)
    {
        var root = kind == "wrong-action-root" ? "穿刺" : "活组织检查";
        var english = kind == "typographic-source-root" ? "Blopsy" : "Biopsy";
        var child = kind switch
        {
            "source-left" => "左侧肾上腺 NEC",
            "source-directive" => "肾上腺 NEC―见 引流",
            "source-route" => "经皮肾上腺 NEC",
            _ => "肾上腺 NEC"
        };
        var childEn = kind switch
        {
            "source-left" => "left adrenal gland NEC",
            "source-english-right-only" => "right adrenal gland NEC",
            "source-route" => "percutaneous adrenal gland NEC",
            _ => "adrenal gland NEC"
        };
        var rows = new List<XlsxCell[]> { BilingualNode(10, 0, 0, root, english, root, "") };
        var parentId = 10;
        var level = 1;
        var parentPath = root;
        if (kind == "intervening-parent")
        {
            parentId = 21;
            level = 2;
            parentPath = root + "$肿物";
            rows.Add(BilingualNode(21, 1, 10, "肿物", "mass", parentPath, ""));
        }
        var path = parentPath + "$" + child;
        var row = BilingualNode(11, level, parentId, child, childEn, path, "07.11");
        if (kind == "source-code-conflict") row[2] = new("– adrenal gland NEC 07.99");
        rows.Add(row);
        rows.Add(BilingualNode(12, level + 1, 11, "经皮", "percutaneous", path + "$经皮", "07.11"));
        rows.Add(BilingualNode(13, level + 1, 11, "开放", "open", path + "$开放", "07.12"));
        return Fixture(rows);
    }

    [Fact]
    public void OfficialSeeReferralRetainsBothTrueChainsAndDoesNotConsumeOpenDefaultOrLocalQualifiers()
    {
        var snapshot = Official.Value;
        var item = Assert.Single(ExactTitle(snapshot, "左内踝骨折切开复位内固定装置植入术").Candidates);
        Assert.Equal(new[] { 4011, 4041, 4115, 4117, 4118 }, item.SourceIds);
        Assert.Equal(new[] { 4012, 4042, 4116, 4118, 4119 }, item.ExcelRows);
        Assert.Equal("79.36", item.RawCodeE);
        Assert.Empty(item.MatchedNodeIds);
        Assert.Equal(item.SourceIds, item.MissingNodeIds);
        Assert.Equal("UnresolvedIndexEvidence", item.Status);
        Assert.Contains("SourceSeeReferralEvidence", item.QualityFlags);
        Assert.Contains("SurfaceFormUnverified", item.QualityFlags);
        Assert.Contains("SourceLateralityUnspecified", item.QualityFlags);
        Assert.Contains("SourceSubsiteUnspecified", item.QualityFlags);
        Assert.Contains("Directive:See", item.QualityFlags);
        Assert.Contains("Directive:SeeAlso", item.QualityFlags);
        Assert.Contains("IndexDirectiveUnconsumed", item.QualityFlags);
        Assert.DoesNotContain(4116, item.SourceIds);

        var edge = ReferralOf(item);
        Assert.NotNull(edge);
        Assert.Equal("See", ReferralMember<string>(edge, "Kind"));
        Assert.Equal(new[] { 4011, 4041, 4080 }, ReferralMember<int[]>(edge, "SourceIds"));
        Assert.Equal(new[] { 4012, 4042, 4081 }, ReferralMember<int[]>(edge, "SourceExcelRows"));
        Assert.Equal("", ReferralMember<string>(edge, "SourceRawCodeE"));
        Assert.Equal("D", ReferralMember<string>(edge, "DirectiveColumn"));
        Assert.Equal("――踝―见 复位,骨折,腿", ReferralMember<string>(edge, "DirectiveRawText"));
        Assert.Equal(new[] { 4011, 4041, 4115 }, ReferralMember<int[]>(edge, "TargetAnchorIds"));
        Assert.Equal(new[] { 4012, 4042, 4116 }, ReferralMember<int[]>(edge, "TargetAnchorExcelRows"));
        Assert.EndsWith("$腿（闭合的） NEC", ReferralMember<string>(edge, "TargetAnchorOriginalPath"), StringComparison.Ordinal);
        Assert.True(VerifyReferral(snapshot, item));
        Assert.False(VerifyReferral(snapshot, item with { SourceIds = [4011, 4041, 4115, 4116] }));
        Assert.False(VerifyReferral(snapshot, item with { MatchedNodeIds = [4118], MissingNodeIds = [4011, 4041, 4115, 4117] }));
        foreach (var required in new[] { "Directive:SeeAlso", "IndexDirectiveUnconsumed", "Directive:See", "IndexDirective" })
            Assert.False(VerifyReferral(snapshot, item with { QualityFlags = item.QualityFlags.Where(f => f != required).ToArray() }));
        foreach (var foreign in new[] { "SourceBilingualExtentEvidence", "SourceTerminologyAliasEvidence" })
            Assert.False(VerifyReferral(snapshot, item with { QualityFlags = [..item.QualityFlags, foreign] }));
    }

    [Fact]
    public void DirectSeeFollowsRealAncestryRegardlessOfOpaqueIdsAndKeepsTheOtherReductionRootOut()
    {
        var snapshot = ReferralFixture("verified");
        var item = Assert.Single(Review(snapshot, "踝骨折开放复位伴内固定术").Candidates);
        Assert.Equal(new[] { 100, 200, 400, 500, 600 }, item.SourceIds);
        Assert.Equal("39.93", item.RawCodeE);
        Assert.Equal(item.SourceIds, item.MissingNodeIds);
        Assert.Empty(item.MatchedNodeIds);
        Assert.DoesNotContain("SourceLateralityUnspecified", item.QualityFlags);
        Assert.DoesNotContain("SourceSubsiteUnspecified", item.QualityFlags);
        Assert.True(VerifyReferral(snapshot, item));
        Assert.False(VerifyReferral(ReferralFixture("different-valid-code"), item));
    }

    [Theory]
    [InlineData("see-also")]
    [InlineData("consult")]
    [InlineData("source-b-conflict")]
    [InlineData("source-c-conflict")]
    [InlineData("source-code")]
    [InlineData("duplicate-source")]
    [InlineData("other-target-root")]
    [InlineData("duplicate-anchor")]
    [InlineData("duplicate-open")]
    [InlineData("cyclic-see-target")]
    [InlineData("no-open-fixation")]
    [InlineData("target-code-conflict")]
    public void UnprovenAmbiguousCyclicOrInconsistentSeeNeverRetrievesTheTarget(string shape)
    {
        Assert.Empty(ExactTitle(ReferralFixture(shape), "右外踝骨折切开复位内固定术").Candidates);
    }

    [Theory]
    [InlineData("左胫骨骨折切开复位内固定术")]
    [InlineData("左踝榫骨折切开复位内固定术")]
    [InlineData("左踝关节脱离切开复位内固定术")]
    [InlineData("左踝关节骨折切开复位内固定术")]
    [InlineData("左踝韧带切开复位内固定术")]
    [InlineData("左双踝骨折切开复位内固定术")]
    [InlineData("左踝骨折切开复位内固定取出术")]
    [InlineData("左踝开放性骨折复位内固定术")]
    [InlineData("左踝骨折复位内固定术")]
    [InlineData("左踝骨折闭合复位内固定术")]
    [InlineData("左踝骨折手法复位内固定术")]
    [InlineData("左踝骨折切开复位术")]
    [InlineData("右踝骨折切开复位外固定术")]
    [InlineData("未行左踝骨折切开复位内固定术")]
    [InlineData("拟行左踝骨折切开复位内固定术")]
    [InlineData("左踝骨折切开复位内固定术＋韧带修补术")]
    public void NoSeeForDifferentObjectsApproachesManipulationMissingEvidenceOrMultipleOperations(string text)
    {
        Assert.Empty(ExactTitle(ReferralFixture("verified"), text).Candidates);
    }

    [Fact]
    public void SeeDoesNotJoinFragmentsOrDivergentSideAndNeverAppendsToAnOlderCandidateSet()
    {
        var index = ReferralFixture("verified");
        Assert.Empty(Review(index, "左踝骨折切开复位", "内固定术").Candidates);
        Assert.Empty(Review(index, "左踝骨折切开复位内固定术", "右踝骨折切开复位内固定术").Candidates);
        Assert.Empty(Review(index, "左内踝骨折切开复位内固定术", "左外踝骨折切开复位内固定术").Candidates);
        Assert.Empty(Review(index, "左踝骨折切开复位内固定术", "踝骨折切开复位内固定术").Candidates);

        var both = ReferralFixture("ordinary-first");
        var exact = Assert.Single(ExactTitle(both, "左踝骨折切开复位内固定术").Candidates);
        Assert.Equal(new[] { 900 }, exact.SourceIds);
        Assert.Null(ReferralOf(exact));
        Assert.Null(ReferralOf(Assert.Single(Review(both, "左踝骨折切开复位内固定术").Candidates)));
    }

    [Fact]
    public void SeeWithNoTargetAncestorSeeAlsoDoesNotInventTheUnconsumedOptionalDirective()
    {
        var snapshot = ReferralFixture("plain-root");
        var item = Assert.Single(ExactTitle(snapshot, "右踝骨折切开复位内固定术").Candidates);
        Assert.DoesNotContain("IndexDirectiveUnconsumed", item.QualityFlags);
        Assert.DoesNotContain("Directive:SeeAlso", item.QualityFlags);
        Assert.True(VerifyReferral(snapshot, item));
        Assert.False(VerifyReferral(snapshot, item with { QualityFlags = [..item.QualityFlags, "IndexDirectiveUnconsumed"] }));
    }

    private static Cm3IndexSnapshot ReferralFixture(string shape)
    {
        var root = shape == "plain-root" ? "复位术,减缩术" : "复位术,减缩术―另见 切除术,按部位";
        const string fracture = "骨折（骨） （伴石膏管型） （伴夹板） （伴牵引装置）（闭合的）";
        const string fractureEn = "fracture(bone)(with cast)(with splint)(withtraction device)(closed)";
        var fracturePath = root + "$" + fracture;
        var source = shape == "see-also" ? "踝―另见 复位,骨折,腿" :
            shape == "consult" ? "踝―参见 复位,骨折,腿" : "踝―见 复位,骨折,腿";
        var sourceEn = shape is "see-also" ? "ankle-see also Reduction, fracture, leg" :
            shape is "source-c-conflict" ? "ankle-see Reduction, fracture, foot" : "ankle-see Reduction, fracture, leg";
        var sourceNode = BilingualNode(300, 2, 200, source, sourceEn, fracturePath + "$" + source,
            shape == "source-code" ? "39.97" : "");
        if (shape == "source-b-conflict") sourceNode[1] = new("――踝―见 复位,骨折,足");
        var target = shape == "cyclic-see-target" ? "腿（闭合的） NEC―见 复位,骨折,踝" : "腿（闭合的） NEC";
        var targetEn = shape == "cyclic-see-target" ? "leg(closed) NEC-see Reduction, fracture, ankle" : "leg(closed) NEC";
        var legPath = fracturePath + "$" + target;
        var openPath = legPath + "$开放性";
        var rows = new List<XlsxCell[]>
        {
            BilingualNode(100, 0, 0, root, shape == "plain-root" ? "Reduction" : "Reduction-see also Excision, by site", root, ""),
            BilingualNode(200, 1, 100, fracture, fractureEn, fracturePath, "39.90"),
            sourceNode,
            BilingualNode(400, 2, 200, target, targetEn, legPath, "39.91"),
            BilingualNode(500, 3, 400, "开放性", "open", openPath, "39.92"),
            BilingualNode(550, 3, 400, "伴内固定", "with internal fixation", legPath + "$伴内固定", "39.94"),
            BilingualNode(110, 0, 0, "复位", "Reposition", "复位", "")
        };
        if (shape != "no-open-fixation")
        {
            var fixation = BilingualNode(600, 4, 500, "伴内固定", "with internal fixation", openPath + "$伴内固定",
                shape == "different-valid-code" ? "39.9" : "39.93");
            if (shape == "target-code-conflict") fixation[2] = new("–––– with internal fixation 39.99");
            rows.Add(fixation);
        }
        if (shape == "duplicate-source")
            rows.Add(BilingualNode(301, 2, 200, source, sourceEn, fracturePath + "$" + source, ""));
        if (shape == "duplicate-anchor")
            rows.Add(BilingualNode(410, 2, 200, "腿（闭合的） NEC", "leg(closed) NEC", fracturePath + "$腿（闭合的） NEC", "39.98"));
        if (shape == "duplicate-open")
            rows.Add(BilingualNode(510, 3, 400, "开放性", "open", openPath, "39.98"));
        if (shape == "other-target-root")
        {
            const string reversed = "减缩术,复位术―另见 切除术,按部位";
            rows.Add(BilingualNode(101, 0, 0, reversed, "Reduction-see also Excision, by site", reversed, ""));
            rows.Add(BilingualNode(201, 1, 101, fracture, fractureEn, reversed + "$" + fracture, "39.90"));
            rows.Add(BilingualNode(401, 2, 201, "腿（闭合的） NEC", "leg(closed) NEC", reversed + "$" + fracture + "$腿（闭合的） NEC", "39.91"));
        }
        if (shape == "ordinary-first")
            rows.Add(Node(900, 0, 0, "左踝骨折切开复位内固定术", "左踝骨折切开复位内固定术", "39.99"));
        return Fixture(rows);
    }

    private static object? ReferralOf(Cm3PathCandidate item)
    {
        var member = typeof(Cm3PathCandidate).GetProperty("DirectiveReferral");
        Assert.NotNull(member);
        return member.GetValue(item);
    }

    private static T ReferralMember<T>(object edge, string name)
        => Assert.IsType<T>(edge.GetType().GetProperty(name)!.GetValue(edge));

    private static bool VerifyReferral(Cm3IndexSnapshot snapshot, Cm3PathCandidate item)
    {
        var verifier = typeof(Cm3OperationPathReviewer).GetMethod("VerifyDirectSeeReferral",
            [typeof(Cm3IndexSnapshot), typeof(Cm3PathCandidate)]);
        Assert.NotNull(verifier);
        return Assert.IsType<bool>(verifier.Invoke(null, [snapshot, item]));
    }


    [Fact]
    public void OfficialPelvicAdhesiolysisUsesOnlyTheUniqueRegionChainAndKeepsEveryNodeMissing()
    {
        var snapshot = Official.Value;
        var result = Review(snapshot, "盆腔粘连松解术");
        var item = Assert.Single(result.Candidates);
        Assert.Equal("ReviewOnly", result.Status);
        Assert.Equal(1, result.TotalCandidateCount);
        Assert.Equal(new[] { 13995, 13999, 14020 }, item.SourceIds);
        Assert.Equal(new[] { 13996, 14000, 14021 }, item.ExcelRows);
        Assert.Equal("54.59", item.RawCodeE);
        Assert.Equal("松解术$粘连$骨盆", item.OriginalPath);
        Assert.Equal("MissingPathEvidence", item.Status);
        Assert.Equal(new[] { "MissingPathEvidence", "SourceBilingualPelvicRegionEvidence", "SurfaceFormUnverified" }, item.QualityFlags);
        Assert.Empty(item.MatchedNodeIds);
        Assert.Equal(item.SourceIds, item.MissingNodeIds);
        Assert.Null(item.DirectiveReferral);
        Assert.True(VerifyPelvicRegion(snapshot, item));
    }

    [Fact]
    public void BilingualPelvicRegionDoesNotDependOnSourceIdsCodesOrTheOrderOfWholeOperationWords()
    {
        var index = PelvicRegionFixture("normal");
        var item = Assert.Single(Review(index, "施行松解盆腔粘连", "盆腔粘连松解术").Candidates);
        Assert.Equal(new[] { 301, 501, 801 }, item.SourceIds);
        Assert.Equal("43.89", item.RawCodeE);
        Assert.Equal(item.SourceIds, item.MissingNodeIds);
        Assert.Empty(item.MatchedNodeIds);
        Assert.True(VerifyPelvicRegion(index, item));
        Assert.False(VerifyPelvicRegion(index, item with { Status = "CompletePathReview" }));
        Assert.False(VerifyPelvicRegion(index, item with { MissingNodeIds = [801] }));
        Assert.False(VerifyPelvicRegion(index, item with { ExcelRows = [2, 3, 4] }));
        Assert.False(VerifyPelvicRegion(index, item with { RawCodeE = "54.59" }));
        Assert.False(VerifyPelvicRegion(index, item with { QualityFlags = ["MissingPathEvidence", "SurfaceFormUnverified"] }));
        Assert.False(VerifyPelvicRegion(index, item with { QualityFlags = [.. item.QualityFlags, "SourceTerminologyAliasEvidence"] }));
        Assert.False(VerifyPelvicRegion(PelvicRegionFixture("missing-witness"), item));
    }

    [Theory]
    [InlineData("missing-witness")]
    [InlineData("different-witness-english")]
    [InlineData("different-witness-parent")]
    [InlineData("witness-pelvic-wall")]
    [InlineData("conflicting-witness-bilingual-code")]
    [InlineData("duplicate-witness")]
    [InlineData("different-target-english")]
    [InlineData("different-target-chinese")]
    [InlineData("conflicting-target-bilingual-code")]
    [InlineData("conflicting-target-chinese-code")]
    [InlineData("only-route-coded")]
    [InlineData("coded-intermediate")]
    [InlineData("duplicate-target")]
    [InlineData("duplicate-english-target")]
    [InlineData("padded-target-d")]
    [InlineData("padded-target-bilingual")]
    [InlineData("padded-witness-d")]
    [InlineData("padded-witness-bilingual")]
    [InlineData("target-behind-middle")]
    public void BilingualPelvicRegionRefusesAnUnprovenOrAmbiguousLocalWitnessAndTarget(string shape)
    {
        var result = Review(PelvicRegionFixture(shape), "盆腔粘连松解术");
        Assert.DoesNotContain(result.Candidates, HasPelvicRegionEvidence);
    }

    [Theory]
    [InlineData("腹腔镜盆腔粘连松解术")]
    [InlineData("开腹盆腔粘连松解术")]
    [InlineData("盆腔粘连镜下松解术")]
    [InlineData("盆腔腹膜粘连松解术")]
    [InlineData("盆腔输卵管粘连松解术")]
    [InlineData("盆腔及卵巢粘连松解术")]
    [InlineData("盆底粘连松解术")]
    [InlineData("骨盆粘连松解术")]
    [InlineData("广泛盆腔粘连松解术")]
    [InlineData("左侧盆腔粘连松解术")]
    [InlineData("盆腔黏连松解术")]
    [InlineData("盆腔粘连")]
    [InlineData("未行盆腔粘连松解术")]
    [InlineData("拟行盆腔粘连松解术")]
    [InlineData("既往盆腔粘连松解术")]
    [InlineData("疑似盆腔粘连松解术")]
    [InlineData("盆腔粘连松解术及阑尾切除术")]
    [InlineData("盆腔粘连，松解术")]
    public void BilingualPelvicRegionDoesNotStripOrBorrowAQualifierOrInterpretAnotherOperation(string text) =>
        Assert.DoesNotContain(Review(PelvicRegionFixture("normal"), text).Candidates, HasPelvicRegionEvidence);

    [Fact]
    public void BilingualPelvicRegionDoesNotJoinClipsWidenWholeTitleFallbackOrDisplaceOrdinaryCandidates()
    {
        var index = PelvicRegionFixture("existing-candidate");
        Assert.DoesNotContain(Review(index, "盆腔粘连", "松解术").Candidates, HasPelvicRegionEvidence);
        Assert.DoesNotContain(Review(index, "盆腔粘连松解术", "腹腔镜盆腔粘连松解术").Candidates, HasPelvicRegionEvidence);
        Assert.DoesNotContain(Review(index, "盆腔粘连松解术", "疑似盆腔粘连松解术").Candidates, HasPelvicRegionEvidence);
        Assert.Empty(ExactTitle(index, "盆腔粘连松解术").Candidates);
        var original = Assert.Single(Review(index, "皮肤切除术").Candidates);
        var retained = Assert.Single(Review(index, "盆腔粘连松解术", "皮肤切除术").Candidates);
        Assert.Equal(original.SourceIds, retained.SourceIds);
        Assert.Equal(original.QualityFlags, retained.QualityFlags);
        Assert.False(HasPelvicRegionEvidence(retained));
    }

    private static bool HasPelvicRegionEvidence(Cm3PathCandidate item) =>
        item.QualityFlags.Contains("SourceBilingualPelvicRegionEvidence");

    private static bool VerifyPelvicRegion(Cm3IndexSnapshot snapshot, Cm3PathCandidate item)
    {
        var verifier = typeof(Cm3OperationPathReviewer).GetMethod("VerifyBilingualPelvicRegion",
            [typeof(Cm3IndexSnapshot), typeof(Cm3PathCandidate)]);
        Assert.NotNull(verifier);
        return Assert.IsType<bool>(verifier.Invoke(null, [snapshot, item]));
    }

    private static Cm3IndexSnapshot PelvicRegionFixture(string shape)
    {
        const string middle = "松解术$粘连";
        var targetD = shape == "different-target-chinese" ? "盆骨" : "骨盆";
        var targetC = shape == "different-target-english" ? "pelvic bone" : "pelvic";
        var targetParent = shape == "target-behind-middle" ? 711 : 501;
        var targetPath = (shape == "target-behind-middle" ? middle + "$附器" : middle) + "$" + targetD;
        var rows = new List<XlsxCell[]>
        {
            PelvicRow(301, 0, 0, "松解术", "Lysis", "松解术"),
            PelvicRow(501, 1, 301, "粘连", "adhesions", middle, shape == "coded-intermediate" ? "11.55" : ""),
            PelvicRow(900, 2, 501, "腹膜（骨盆）", "peritoneum(pelvic)", middle + "$腹膜（骨盆）", "43.89"),
            PelvicRow(901, 3, 900, "腹腔镜的", "laparoscopic", middle + "$腹膜（骨盆）$腹腔镜的", "12.38")
        };
        if (shape == "target-behind-middle")
            rows.Add(PelvicRow(711, 2, 501, "附器", "adnexa", middle + "$附器"));
        var target = PelvicRow(801, targetParent == 501 ? 2 : 3, targetParent, targetD, targetC, targetPath, shape == "only-route-coded" ? "" : "43.89");
        if (shape == "conflicting-target-bilingual-code") target[2] = new("–– pelvic 41.23");
        if (shape == "conflicting-target-chinese-code") target[1] = new("\u2015\u2015\u9aa8\u76c6 41.23");
        rows.Add(target);
        rows.Add(PelvicRow(802, targetParent == 501 ? 3 : 4, 801, "腹腔镜的", "laparoscopic", targetPath + "$腹腔镜的", "13.81"));
        if (shape == "duplicate-target")
            rows.Add(PelvicRow(810, 2, 501, "骨盆", "pelvic", middle + "$骨盆", "22.17"));
        if (shape == "duplicate-english-target")
            rows.Add(PelvicRow(811, 2, 501, "盆骨", "pelvic", middle + "$盆骨", "22.17"));
        if (shape is "padded-target-d" or "padded-target-bilingual")
        {
            // Preserve the real workbook's boundary rules: D/H strip only ASCII padding,
            // so this edge remains structurally valid with a Unicode-padded segment.
            var name = shape == "padded-target-d" ? "\u9aa8\u76c6\u3000" : "\u76c6\u9aa8";
            var padded = PelvicRow(812, 2, 501, name, "pelvic", middle + "$" + name, "43.89");
            padded[1] = new("\u2015\u2015\u9aa8\u76c6 43.89 ");
            padded[2] = new("\u2013\u2013 pelvic 43.89 ");
            rows.Add(padded);
        }
        var witnessRootD = shape == "different-witness-parent" ? "固定术" : "闭塞术";
        var witnessRootC = shape == "different-witness-parent" ? "Fixation" : "Obliteration";
        rows.Add(PelvicRow(111, 0, 0, witnessRootD, witnessRootC, witnessRootD));
        if (shape != "missing-witness")
        {
            var witnessD = shape == "witness-pelvic-wall" ? "盆腔壁" : "盆腔";
            var witnessC = shape == "witness-pelvic-wall" ? "pelvic wall" : shape == "different-witness-english" ? "pelvic cavity" : "pelvic";
            var witness = PelvicRow(112, 1, 111, witnessD, witnessC, witnessRootD + "$" + witnessD, "39.11");
            if (shape == "conflicting-witness-bilingual-code") witness[1] = new("―盆腔 39.12");
            rows.Add(witness);
        }
        if (shape == "duplicate-witness")
            rows.Add(PelvicRow(113, 1, 111, "盆腔", "pelvic", "闭塞术$盆腔", "33.25"));
        if (shape is "padded-witness-d" or "padded-witness-bilingual")
        {
            var name = shape == "padded-witness-d" ? "\u76c6\u8154\u3000" : "\u9aa8\u76c6";
            var padded = PelvicRow(114, 1, 111, name, "pelvic", witnessRootD + "$" + name, "39.11");
            padded[1] = new("\u2015\u76c6\u8154 39.11 ");
            padded[2] = new("\u2013 pelvic 39.11 ");
            rows.Add(padded);
        }
        if (shape == "existing-candidate")
            rows.Add(PelvicRow(101, 0, 0, "皮肤切除术", "Excision of skin", "皮肤切除术", "22.22"));
        return Fixture(rows);
    }

    private static XlsxCell[] PelvicRow(int id, int depth, int parent, string chinese, string english, string path, string code = "")
    {
        var row = Node(id, depth, parent, chinese, path, code);
        var suffix = code.Length == 0 ? "" : " " + code;
        row[1] = new(new string('―', depth) + chinese + suffix);
        row[2] = new(new string('–', depth) + (depth > 0 ? " " : "") + english + suffix);
        return row;
    }

    private static string OfficialPath([CallerFilePath] string file = "") =>
        Path.GetFullPath(Path.Combine(Path.GetDirectoryName(file)!, "..", "..", "knowledge", "CM3手术索引表.xlsx"));

    private static Cm3IndexSnapshot Fixture(IReadOnlyList<XlsxCell[]> cells)
    {
        var dir = Directory.CreateTempSubdirectory("cm3-path-review-fixture-").FullName;
        var path = Path.Combine(dir, "synthetic-index.xlsx");
        try
        {
            SimpleXlsxWriter.WriteWorkbook(path,
                [new(Cm3IndexWorkbookLoader.SheetName, Headers, Enumerable.Repeat(18d, 9).ToArray(), cells)]);
            return Assert.IsType<Cm3IndexSnapshot>(Cm3IndexWorkbookLoader.Load(path).Snapshot);
        }
        finally
        {
            if (File.Exists(path)) File.Delete(path);
            Directory.Delete(dir);
        }
    }

    private static XlsxCell[] Node(int id, int level, int parent, string name, string h, string code = "") =>
    [
        new(id.ToString(CultureInfo.InvariantCulture)), new($"{name} {code}"), new($"Example {code}"),
        new(new string('―', level) + name), new(code), new(level.ToString(CultureInfo.InvariantCulture)),
        new(parent.ToString(CultureInfo.InvariantCulture)), new(h), new("0")
    ];

    private static Cm3PathCandidate Terminal(Cm3OperationPathReview review, int id) =>
        Assert.Single(review.Candidates, c => c.SourceIds[^1] == id);

    private static Cm3OperationPathReview Review(Cm3IndexSnapshot snapshot, params string[] matchTexts) =>
        Cm3OperationPathReviewer.Review(snapshot, matchTexts);
}
