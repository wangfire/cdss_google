using System.Text.Json;
using ICD.Engine.Parsing.Cm3;

namespace ICD.Engine.UnitTests;

public sealed class Cm3OperationAssemblerTests
{
    [Fact]
    public void RepeatedTitleAndMatchingPerformedClauseBecomeOneLimitedHypothesis()
    {
        const string text = "🧪记录\r\n手术名称：左侧肾囊肿部分切除术\r\n手术方式：左侧肾囊肿部分切除术\r\n手术步骤：切除左侧肾囊肿部分；缝合皮肤。";
        var result = Assemble(text);
        var op = Assert.Single(Items(result, "Operations"));
        Assert.Equal("NeedsReview", Value(result, "Status"));
        Assert.Equal("BodySupportedReview", Value(op, "Status"));
        Assert.Equal(new[] { "左侧肾囊肿部分切除术", "切除左侧肾囊肿部分" }, Words(op, "MatchTexts"));
        Assert.Equal(new[] { "切除" }, Words(op, "Actions"));
        Assert.Equal(new[] { "肾囊肿" }, Words(op, "Targets"));
        Assert.Equal(new[] { "左侧" }, Words(op, "Lateralities"));
        Assert.Equal(new[] { "部分" }, Words(op, "Extents"));
        Assert.Equal(new[] { "Title", "Title", "Body" }, Items(op, "Evidence").Select(e => Value(e, "Source")));
        Assert.Equal(1, Number(result, "AuxiliaryCount"));
        Assert.Equal(0, Number(result, "UnlinkedPotentialCount"));
        AssertLiteralEvidence(text, op);
    }

    [Fact]
    public void SharedPredicateDoesNotCreateUnwrittenProceduresOrTransferLaterality()
    {
        const string text = "手术名称：子宫、双侧输卵管切除术\n手术步骤：切除子宫；缝合皮肤。";
        var result = Assemble(text);
        var op = Assert.Single(Items(result, "Operations"));
        Assert.Equal("TitleOnlyReview", Value(op, "Status"));
        Assert.Equal(new[] { "子宫、双侧输卵管切除术" }, Words(op, "MatchTexts"));
        Assert.Equal(new[] { "子宫", "输卵管" }, Words(op, "Targets"));
        Assert.Empty(Words(op, "Lateralities"));
        Assert.Equal(1, Number(result, "UnlinkedPotentialCount"));
        AssertLiteralEvidence(text, op);
    }

    [Fact]
    public void StandalonePerformedEvidenceDeduplicatesButDoesNotPromoteRoutineOrNonCurrentClauses()
    {
        const string text = "手术步骤：修补肌腱缺损；修补肌腱缺损；缝合皮肤；既往切除阑尾；拟切除直肠病灶；未切除胆囊。";
        var result = Assemble(text);
        var op = Assert.Single(Items(result, "Operations"));
        Assert.Equal("BodyOnlyReview", Value(op, "Status"));
        Assert.Equal(new[] { "修补肌腱缺损" }, Words(op, "MatchTexts"));
        Assert.Equal(2, Items(op, "Evidence").Length);
        Assert.Equal(1, Number(result, "AuxiliaryCount"));
        Assert.Equal(1, Number(result, "ContextCount"));
        Assert.Equal(2, Number(result, "UnlinkedPotentialCount"));
        AssertLiteralEvidence(text, op);
    }

    [Fact]
    public void DifferentSidesAreNotMergedBySharedActionEvenWhenTargetIsTheSame()
    {
        const string text = "手术名称：左侧肾病灶切除术\n手术步骤：切除右侧肾病灶。";
        var result = Assemble(text);
        var operations = Items(result, "Operations");
        Assert.Collection(operations,
            first =>
            {
                Assert.Equal("ConflictReview", Value(first, "Status")); Assert.Empty(Words(first, "MatchTexts"));
                Assert.Equal(new[] { "左侧" }, Words(first, "Lateralities"));
            },
            second =>
            {
                Assert.Equal("ConflictReview", Value(second, "Status")); Assert.Empty(Words(second, "MatchTexts"));
                Assert.Equal(new[] { "右侧" }, Words(second, "Lateralities"));
            });
        Assert.All(operations, op => AssertLiteralEvidence(text, op));
    }

    [Fact]
    public void MissingApproachIsNotFilledByTheTitleOrAnAuxiliaryAccessStep()
    {
        const string text = "手术名称：腹腔镜下胆囊切除术\n手术步骤：操作置入腹腔镜；切除胆囊。";
        var result = Assemble(text);
        var op = Assert.Single(Items(result, "Operations"));
        Assert.Equal("TitleOnlyReview", Value(op, "Status"));
        Assert.Equal(new[] { "腹腔镜下" }, Words(op, "Approaches"));
        Assert.Equal(new[] { "腹腔镜下胆囊切除术" }, Words(op, "MatchTexts"));
        Assert.Equal(1, Number(result, "UnlinkedPotentialCount"));
        AssertLiteralEvidence(text, op);
    }

    [Fact]
    public void ConversionNarrativeDoesNotBindItsWordsToEitherSidedProcedure()
    {
        const string text = "手术名称：左肾病灶切除术\n手术步骤：术中改行开放右肾病灶切除；实际切除右肾病灶。";
        var result = Assemble(text);
        var operations = Items(result, "Operations");
        Assert.Equal(new[] { "ConflictReview", "ConflictReview" }, operations.Select(o => Value(o, "Status")));
        Assert.All(operations, op => Assert.Empty(Words(op, "MatchTexts")));
        Assert.Empty(Words(operations[1], "Approaches"));
        Assert.Equal(1, Number(result, "UnlinkedPotentialCount"));
        Assert.All(operations, op => AssertLiteralEvidence(text, op));
    }

    [Theory]
    [InlineData("手术名称：阑尾切除术\n手术方式：胆囊切除术\n手术步骤：切除阑尾。", "ConflictReview")]
    [InlineData("手术记录：\n手术名称：阑尾切除术\n手术步骤：切除阑尾。\n第2次手术记录：\n手术名称：阑尾切除术\n手术步骤：切除阑尾。", "ConflictReview")]
    [InlineData("手术名称：拟行阑尾切除术\n手术步骤：切除胆囊。", "NeedsReview")]
    public void SourceConflictOrBlockedTitleDoesNotSilentlyLinkBody(string text, string status)
    {
        var result = Assemble(text);
        Assert.Empty(Items(result, "Operations"));
        Assert.Equal(status, Value(result, "Status"));
        Assert.True(Number(result, "UnlinkedPotentialCount") >= 1);
    }

    [Fact]
    public void ExplicitDenialMarksOnlyThePreciselyContradictedOperationAndNeverSuppliesMatchText()
    {
        const string text = "手术步骤：切除阑尾；未切除阑尾；未切除胆囊；修补肌腱缺损。";
        var result = Assemble(text);
        Assert.Equal("ConflictReview", Value(result, "Status"));
        var operations = Items(result, "Operations");
        Assert.Collection(operations,
            first =>
            {
                Assert.Equal("ConflictReview", Value(first, "Status"));
                Assert.Empty(Words(first, "MatchTexts"));
                Assert.Equal(new[] { "PerformedEvidence", "Negated" }, Items(first, "Evidence").Select(e => Value(e, "State")));
            },
            second => Assert.Equal("BodyOnlyReview", Value(second, "Status")));
        Assert.Equal(1, Number(result, "UnlinkedPotentialCount"));
        Assert.All(operations, op => AssertLiteralEvidence(text, op));
    }

    [Fact]
    public void GenericNamedTitleRemainsVisibleButCannotQueryWithoutAConcreteObject()
    {
        const string text = "手术名称：清创术\n手术步骤：止血；缝合皮肤。";
        var result = Assemble(text);
        var op = Assert.Single(Items(result, "Operations"));
        Assert.Equal("TitleOnlyReview", Value(op, "Status"));
        Assert.Empty(Words(op, "MatchTexts"));
        Assert.Empty(Words(op, "Targets"));
        Assert.Equal(new[] { "清创" }, Words(op, "Actions"));
        Assert.Equal(2, Number(result, "AuxiliaryCount"));
        AssertLiteralEvidence(text, op);
    }

    [Fact]
    public void ExplicitSeparateRepetitionDoesNotPretendToBeTheSameAction()
    {
        const string text = "手术步骤：实际切除左侧肾囊肿；另行切除左侧肾囊肿。";
        var result = Assemble(text);
        var op = Assert.Single(Items(result, "Operations"));
        Assert.Equal(new[] { "实际切除左侧肾囊肿" }, Words(op, "MatchTexts"));
        Assert.Equal(1, Number(result, "UnlinkedPotentialCount"));
        AssertLiteralEvidence(text, op);
    }

    [Fact]
    public void ContradictoryOrOutOfBoundsEvidenceCannotSupplySearchText()
    {
        const string text = "切除阑尾";
        var title = new Cm3TitleExtraction([], "NoTitle", 0);
        var body = new Cm3BodyExtraction([
            new("切除阑尾", 0, 4, "PerformedEvidence", "PotentialProcedure"),
            new("切除阑尾", 0, 4, "Negated", "PotentialProcedure"),
            new("切除胆囊", 0, 4, "PerformedEvidence", "PotentialProcedure"),
            new("切除阑尾", int.MaxValue, 4, "PerformedEvidence", "PotentialProcedure")], "EvidenceExtracted");
        var result = Assemble(text, title, body);
        Assert.Equal("ConflictReview", Value(result, "Status"));
        Assert.Empty(Items(result, "Operations"));
        Assert.Equal(1, Number(result, "UnlinkedPotentialCount"));
    }

    [Fact]
    public void UnstructuredTextDoesNotCreateEvidenceOrCounts()
    {
        var result = Assemble("未结构化记录");
        Assert.Equal("NoOperations", Value(result, "Status"));
        Assert.Empty(Items(result, "Operations"));
        Assert.Equal(0, Number(result, "UnlinkedPotentialCount"));
        Assert.Equal(0, Number(result, "ContextCount"));
        Assert.Equal(0, Number(result, "AuxiliaryCount"));
    }


    [Fact]
    public void ExplicitSeparateDifferentSideRemainsTwoReviewHypothesesNotOne()
    {
        const string text = "手术名称：左侧肾病灶切除术\n手术步骤：另行切除右侧肾病灶。";
        var operations = Items(Assemble(text), "Operations");
        Assert.Equal(new[] { "TitleOnlyReview", "BodyOnlyReview" }, operations.Select(o => Value(o, "Status")));
        Assert.Equal(new[] { "另行切除右侧肾病灶" }, Words(operations[1], "MatchTexts"));
        Assert.All(operations, op => AssertLiteralEvidence(text, op));
    }

    [Fact]
    public void SameTargetWithOpposingApproachesCannotSupplyAReviewQuery()
    {
        const string text = "手术名称：腹腔镜下胆囊切除术\n手术步骤：开腹切除胆囊。";
        var result = Assemble(text);
        Assert.Equal("ConflictReview", Value(result, "Status"));
        var operations = Items(result, "Operations");
        Assert.Collection(operations,
            title => Assert.Equal(new[] { "腹腔镜下" }, Words(title, "Approaches")),
            body => Assert.Equal(new[] { "开腹" }, Words(body, "Approaches")));
        Assert.All(operations, op =>
        {
            Assert.Equal("ConflictReview", Value(op, "Status"));
            Assert.Empty(Words(op, "MatchTexts"));
            AssertLiteralEvidence(text, op);
        });
    }

    [Fact]
    public void EquivalentExplicitApproachRetainsEachOriginalPhrase()
    {
        const string text = "手术名称：腹腔镜下胆囊切除术\n手术步骤：经腹腔镜切除胆囊。";
        var op = Assert.Single(Items(Assemble(text), "Operations"));
        Assert.Equal("BodySupportedReview", Value(op, "Status"));
        Assert.Equal(new[] { "腹腔镜下胆囊切除术", "经腹腔镜切除胆囊" }, Words(op, "MatchTexts"));
        AssertLiteralEvidence(text, op);
    }

    [Theory]
    [InlineData("肠粘连松解术", "肠粘连", true)]
    [InlineData("胆囊粘连松解术", "胆囊粘连", true)]
    [InlineData("粘连松解术", "", false)]
    public void AdhesionNeedsALiterallySpecifiedAnatomicalObject(string title, string target, bool specific)
    {
        var text = "手术名称：" + title;
        var op = Assert.Single(Items(Assemble(text), "Operations"));
        Assert.Equal("TitleOnlyReview", Value(op, "Status"));
        Assert.Equal(specific ? new[] { title } : [], Words(op, "MatchTexts"));
        Assert.Equal(specific ? new[] { target } : [], Words(op, "Targets"));
        AssertLiteralEvidence(text, op);
    }

    [Fact]
    public void ControlledNegativeCanContradictATitleButCannotSearchIt()
    {
        const string text = "手术名称：阑尾切除术\n手术步骤：未切除阑尾。";
        var op = Assert.Single(Items(Assemble(text), "Operations"));
        Assert.Equal("ConflictReview", Value(op, "Status"));
        Assert.Empty(Words(op, "MatchTexts"));
        Assert.Equal(new[] { "TitleEvidenceOnly", "Negated" }, Items(op, "Evidence").Select(e => Value(e, "State")));
        AssertLiteralEvidence(text, op);
    }

    [Theory]
    [InlineData("因既往阑尾切除")]
    [InlineData("拟阑尾切除")]
    [InlineData("未对阑尾切除")]
    [InlineData("拒绝胆囊切除")]
    public void DiscourseBeforeASuffixActionIsNotPartOfTheAnatomicalObject(string clause)
    {
        var text = "手术步骤：" + clause + "；修补肌腱缺损。";
        var result = Assemble(text);
        var op = Assert.Single(Items(result, "Operations"));
        Assert.Equal("BodyOnlyReview", Value(op, "Status"));
        Assert.Equal(new[] { "修补肌腱缺损" }, Words(op, "MatchTexts"));
        Assert.True(Number(result, "UnlinkedPotentialCount") + Number(result, "ContextCount") >= 1);
        AssertLiteralEvidence(text, op);
    }

    [Theory]
    [InlineData("甲状腺峡部部分切除术", "切除", "甲状腺峡部", "", "部分")]
    [InlineData("右侧股动脉外膜剥脱术", "剥脱", "股动脉外膜", "右侧", "")]
    [InlineData("左前臂血肿清除术", "清除", "前臂血肿", "左", "")]
    [InlineData("（左侧）肾次全切除术", "切除", "肾", "左侧", "次全")]
    [InlineData("(右侧)肾部分切除术", "切除", "肾", "右侧", "部分")]
    public void StatedAnatomicalSubsiteAndBoundedQualifiersStayOnOneOriginalTitle(
        string title, string action, string target, string side, string extent)
    {
        var text = "🧪\r\n手术名称：" + title;
        var op = Assert.Single(Items(Assemble(text), "Operations"));
        Assert.Equal("TitleOnlyReview", Value(op, "Status"));
        Assert.Equal(new[] { title }, Words(op, "MatchTexts"));
        Assert.Equal(new[] { action }, Words(op, "Actions"));
        Assert.Equal(new[] { target }, Words(op, "Targets"));
        Assert.Equal(side.Length == 0 ? [] : new[] { side }, Words(op, "Lateralities"));
        Assert.Equal(extent.Length == 0 ? [] : new[] { extent }, Words(op, "Extents"));
        AssertLiteralEvidence(text, op);
    }

    [Theory]
    [InlineData("鼻甲成形术")]
    [InlineData("左侧肾癌根治术")]
    [InlineData("左侧乳腺癌保乳术")]
    [InlineData("胸腔镜检查")]
    [InlineData("右侧尺骨骨折闭合复位内固定术")]
    [InlineData("左侧前臂血肿清除引流术")]
    public void UnparsedButBoundedNameCanOnlySupplyItsOneWholeOriginalTitle(string title)
    {
        var text = "手术名称：" + title + "\n手术方式：" + title;
        var op = Assert.Single(Items(Assemble(text), "Operations"));
        Assert.Equal("TitleOnlyReview", Value(op, "Status"));
        Assert.Equal(new[] { title }, Words(op, "MatchTexts"));
        Assert.Empty(Words(op, "Actions"));
        Assert.Empty(Words(op, "Targets"));
        Assert.All(Items(op, "Evidence"), e => Assert.Equal("Title", Value(e, "Source")));
        AssertLiteralEvidence(text, op);
    }

    [Theory]
    [InlineData("峡部切除术")]
    [InlineData("外膜剥脱术")]
    [InlineData("根治术")]
    [InlineData("复位内固定术")]
    [InlineData("检查术")]
    [InlineData("鼻甲")]
    [InlineData("拟行鼻甲成形术")]
    [InlineData("既往鼻甲成形术")]
    [InlineData("（右某处）血肿清除引流术")]
    [InlineData("（左侧）右肾部分切除术")]
    [InlineData("（左侧）肾、输尿管切除术")]
    [InlineData("趾部旧伤术后感染清创修复术")]
    [InlineData("右侧尺骨骨折切开复位内固定器材植入术")]
    [InlineData("乳腺肿物切除并保留不同部位根治术")]
    public void ContextConflictingScopeAndMixedOperationsDoNotBecomeSearchableAsASubPhrase(string title)
    {
        var result = Assemble("手术名称：" + title);
        Assert.All(Items(result, "Operations"), op => Assert.Empty(Words(op, "MatchTexts")));
    }

    [Fact]
    public void WholeTitleHasNoBorrowedBodyWordsOrQualifiers()
    {
        const string text = "手术名称：鼻甲成形术\n手术步骤：切除阑尾。";
        var operations = Items(Assemble(text), "Operations");
        Assert.Collection(operations,
            title =>
            {
                Assert.Equal("TitleOnlyReview", Value(title, "Status"));
                Assert.Equal(new[] { "鼻甲成形术" }, Words(title, "MatchTexts"));
                Assert.Empty(Words(title, "Targets"));
                Assert.Single(Items(title, "Evidence"));
            },
            body =>
            {
                Assert.Equal("BodyOnlyReview", Value(body, "Status"));
                Assert.Equal(new[] { "切除阑尾" }, Words(body, "MatchTexts"));
            });
    }

    [Fact]
    public void ExactTitleExplicitlyNegatedInBodyIsNotAQuery()
    {
        const string text = "手术名称：鼻甲成形术\n手术步骤：未行鼻甲成形术；修补肌腱缺损。";
        var operations = Items(Assemble(text), "Operations");
        Assert.Collection(operations,
            title =>
            {
                Assert.Equal("ConflictReview", Value(title, "Status"));
                Assert.Empty(Words(title, "MatchTexts"));
                Assert.Equal(new[] { "TitleEvidenceOnly", "Negated" }, Items(title, "Evidence").Select(e => Value(e, "State")));
            },
            body => Assert.Equal("BodyOnlyReview", Value(body, "Status")));
    }

    [Fact]
    public void IndependentNamedInspectionsUseSeparatePerformedParentsAndExactUtf16Children()
    {
        const string text = "🧪记录\r\n手术名称：宫腔镜及膀胱镜检查\r\n手术步骤：实际行宫腔镜检查宫腔；另行膀胱镜检查膀胱腔。";
        var body = Cm3BodyEvidenceExtractor.Extract(text);
        var parents = body.Items.Where(e => e.State == "PerformedEvidence" && e.Role == "PotentialProcedure").ToArray();
        Assert.Equal(2, parents.Length);
        var result = Assemble(text, Cm3TitleEvidenceExtractor.Extract(text), body);
        var operations = Items(result, "Operations");
        var title = Assert.Single(operations, o => Value(o, "Status") == "TitleOnlyReview");
        Assert.Empty(Words(title, "MatchTexts"));
        var current = operations.Where(o => Value(o, "Status") == "BodyOnlyReview").ToArray();
        Assert.Equal(2, current.Length);
        Assert.Equal(0, Number(result, "UnlinkedPotentialCount"));
        AssertChild(current[0], parents[0], "宫腔镜检查宫腔", "宫腔镜", "宫腔");
        AssertChild(current[1], parents[1], "膀胱镜检查膀胱腔", "膀胱镜", "膀胱腔");

        void AssertChild(JsonElement op, Cm3BodyEvidence parent, string expected, string modality, string target)
        {
            var child = Assert.Single(Items(op, "Evidence"));
            Assert.Equal("Body", Value(child, "Source"));
            Assert.Equal("PerformedEvidence", Value(child, "State"));
            Assert.Equal("PotentialProcedure", Value(child, "Role"));
            Assert.InRange(Number(child, "Start"), parent.Start + 1, parent.Start + parent.Length - expected.Length);
            Assert.Equal(expected.Length, Number(child, "Length"));
            Assert.Equal(expected, text.Substring(Number(child, "Start"), Number(child, "Length")));
            Assert.Equal(new[] { expected }, Words(op, "MatchTexts"));
            Assert.Equal(new[] { "检查" }, Words(op, "Actions"));
            Assert.Equal(new[] { modality }, Words(op, "Approaches"));
            Assert.Equal(new[] { target }, Words(op, "Targets"));
            AssertLiteralEvidence(text, op);
        }
    }

    [Theory]
    [InlineData("宫腔镜下检查宫腔")]
    [InlineData("先检查子宫底；再检查子宫角和输卵管开口")]
    [InlineData("置入宫腔镜；检查宫腔")]
    [InlineData("实际行宫腔镜检查宫腔并行膀胱镜检查膀胱腔")]
    [InlineData("另行腹腔镜检查腹腔")]
    [InlineData("实际行宫腔镜检查膀胱腔")]
    public void ExaminationContinuationWeakEvidenceAndUnboundModalityNeverCreateOperativeItems(string narrative)
    {
        var result = Assemble("手术步骤：" + narrative + "。");
        Assert.Empty(Items(result, "Operations"));
    }

    [Theory]
    [InlineData("Uncertain", "PotentialProcedure")]
    [InlineData("History", "PotentialProcedure")]
    [InlineData("Planned", "PotentialProcedure")]
    [InlineData("Negated", "PotentialProcedure")]
    [InlineData("PerformedEvidence", "AuxiliaryStep")]
    [InlineData("PerformedEvidence", "Context")]
    public void OnlyPositivePotentialParentsMaySupplyAChild(string state, string role)
    {
        const string text = "实际行宫腔镜检查宫腔";
        var result = Assemble(text, new([], "NoTitle", 0), new([new(text, 0, text.Length, state, role)], "EvidenceExtracted"));
        Assert.Empty(Items(result, "Operations"));
    }

    [Fact]
    public void ExactNegativeCancelsASeparatedCurrentInspectionQueryButNotAnIndependentOtherProcedure()
    {
        const string text = "手术步骤：实际行宫腔镜检查宫腔；未行宫腔镜检查宫腔；修补肌腱缺损。";
        var result = Assemble(text);
        var operations = Items(result, "Operations");
        Assert.Collection(operations,
            first =>
            {
                Assert.Equal("ConflictReview", Value(first, "Status"));
                Assert.Empty(Words(first, "MatchTexts"));
                Assert.Equal(new[] { "PerformedEvidence", "Negated" }, Items(first, "Evidence").Select(e => Value(e, "State")));
                AssertLiteralEvidence(text, first);
            },
            second => Assert.Equal(new[] { "修补肌腱缺损" }, Words(second, "MatchTexts")));
    }

    [Fact]
    public void ExistingSingleNamedInspectionTitleDoesNotGetADuplicateBodyOnlyHypothesis()
    {
        const string text = "手术名称：宫腔镜检查\n手术步骤：实际行宫腔镜检查宫腔。";
        var result = Assemble(text);
        var op = Assert.Single(Items(result, "Operations"));
        Assert.Equal("TitleOnlyReview", Value(op, "Status"));
        Assert.Equal(new[] { "宫腔镜检查" }, Words(op, "MatchTexts"));
        Assert.Equal(1, Number(result, "UnlinkedPotentialCount"));
    }

    [Fact]
    public void FullAnatomicalBracketWithOneSharedObjectAllowsOnlyTheLiteralCompoundName()
    {
        const string text = "手术名称：（左侧颞叶）血肿清除引流术";
        var op = Assert.Single(Items(Assemble(text), "Operations"));
        Assert.Equal("TitleOnlyReview", Value(op, "Status"));
        Assert.Equal(new[] { "（左侧颞叶）血肿清除引流术" }, Words(op, "MatchTexts"));
        Assert.Empty(Words(op, "Actions"));
        Assert.Empty(Words(op, "Targets"));
        Assert.Empty(Words(op, "Lateralities"));
        AssertLiteralEvidence(text, op);
    }

    [Theory]
    [InlineData("（右侧）左侧颞叶血肿清除引流术")]
    [InlineData("（前次手术）血肿清除引流术")]
    [InlineData("（左侧颞叶或脑干）血肿清除引流术")]
    [InlineData("（左侧颞叶）右侧血肿清除引流术")]
    [InlineData("（开放后原位）血肿清除引流术")]
    [InlineData("（左侧颞叶）血肿切除及引流管置入术")]
    [InlineData("足部旧伤术后感染清创肌腱修复术")]
    public void CompetingOrHistoricalBracketOrCompoundTitlesRemainBlocked(string title)
    {
        var result = Assemble("手术名称：" + title);
        Assert.All(Items(result, "Operations"), op => Assert.Empty(Words(op, "MatchTexts")));
    }

    [Fact]
    public void RepeatingInspectionOfTheSameModalitySubregionDoesNotClaimAnotherIndependentOperation()
    {
        const string text = "手术步骤：实际行宫腔镜检查宫腔；另行宫腔镜检查子宫角。";
        var result = Assemble(text);
        var op = Assert.Single(Items(result, "Operations"));
        Assert.Equal(new[] { "宫腔镜检查宫腔" }, Words(op, "MatchTexts"));
        Assert.Equal(1, Number(result, "UnlinkedPotentialCount"));
        AssertLiteralEvidence(text, op);
    }

    [Theory]
    [InlineData("（右前臂）脓腔清除引流术")]
    [InlineData("左侧尺骨骨折闭合复位内固定装置植入术")]
    public void BoundedSharedObjectOrIntegratedFixationDeviceKeepsExactlyOneWholeName(string title)
    {
        var text = "手术名称：" + title;
        var op = Assert.Single(Items(Assemble(text), "Operations"));
        Assert.Equal("TitleOnlyReview", Value(op, "Status"));
        Assert.Equal(new[] { title }, Words(op, "MatchTexts"));
        Assert.Empty(Words(op, "Actions"));
        Assert.Empty(Words(op, "Targets"));
        Assert.Empty(Words(op, "Approaches"));
        AssertLiteralEvidence(text, op);
    }

    [Theory]
    [InlineData("（左）血肿清除引流术")]
    [InlineData("（右侧）积液清除引流术")]
    [InlineData("（部位未明）血肿清除引流术")]
    [InlineData("（左小腿）前臂血肿清除引流术")]
    [InlineData("复位内固定装置植入术")]
    [InlineData("右侧桡骨骨折复位内固定并置入左侧装置植入术")]
    [InlineData("右侧桡骨骨折复位内固定人工骨植入术")]
    public void BareSideBareDeviceAndAdditionalTargetsDoNotSupplyAWholeQuery(string title)
    {
        var result = Assemble("手术名称：" + title);
        Assert.All(Items(result, "Operations"), op => Assert.Empty(Words(op, "MatchTexts")));
    }

    [Theory]
    [InlineData("本次已切除左侧肾囊肿", "切除", "肾囊肿", "左侧")]
    [InlineData("现已修补前臂肌腱缺损", "修补", "前臂肌腱缺损", "")]
    public void ExplicitCurrentSelfReportAfterAnUncertainClauseIsOnlyAContextNote(
        string selfReport, string action, string target, string side)
    {
        var text = "🧪记录\r\n手术步骤：局部情况尚待核，" + selfReport + "。";
        var body = Cm3BodyEvidenceExtractor.Extract(text);
        var parent = Assert.Single(body.Items, e => e.State == "Uncertain" && e.Role == "PotentialProcedure");
        Assert.Equal(selfReport, parent.Text);
        var assembled = Assemble(text, Cm3TitleEvidenceExtractor.Extract(text), body);
        Assert.Equal("NeedsReview", Value(assembled, "Status"));
        Assert.Equal(0, Number(assembled, "UnlinkedPotentialCount"));
        var item = Assert.Single(Items(assembled, "Operations"));
        ContextEvidence(text, item, parent);
        Assert.Equal(new[] { action }, Words(item, "Actions"));
        Assert.Equal(new[] { target }, Words(item, "Targets"));
        Assert.Equal(side.Length == 0 ? [] : new[] { side }, Words(item, "Lateralities"));
    }

    [Fact]
    public void ContextNoteIsAppendedWithoutChangingAnExistingSearchableOperation()
    {
        const string text = "手术步骤：情况尚待核，本次已切除阑尾；修补肌腱缺损。";
        var result = Assemble(text);
        var ops = Items(result, "Operations");
        Assert.Collection(ops,
            existing =>
            {
                Assert.Equal("BodyOnlyReview", Value(existing, "Status"));
                Assert.Equal(new[] { "修补肌腱缺损" }, Words(existing, "MatchTexts"));
                AssertLiteralEvidence(text, existing);
            },
            context =>
            {
                Assert.Equal("BodyContextReview", Value(context, "Status"));
                Assert.Empty(Words(context, "MatchTexts"));
            });
    }

    [Fact]
    public void SameBodyContextScopeIsOneFullParentAndOtherOccurrencesStayUnlinked()
    {
        const string text = "手术步骤：局部情况待核，本次已切除阑尾；范围尚待核，本次已切除阑尾。";
        var body = Cm3BodyEvidenceExtractor.Extract(text);
        var matching = body.Items.Where(e => e.State == "Uncertain" && e.Role == "PotentialProcedure").ToArray();
        Assert.Equal(2, matching.Length);
        var result = Assemble(text, Cm3TitleEvidenceExtractor.Extract(text), body);
        Assert.Equal(1, Number(result, "UnlinkedPotentialCount"));
        ContextEvidence(text, Assert.Single(Items(result, "Operations")), matching[0]);
    }

    [Fact]
    public void SameClearlyTitledScopePreservesItsQueryAndDoesNotDuplicateAnUncertainNote()
    {
        const string text = "手术名称：阑尾切除术\n手术步骤：情况尚待核，本次已切除阑尾。";
        var result = Assemble(text);
        var item = Assert.Single(Items(result, "Operations"));
        Assert.Equal("TitleOnlyReview", Value(item, "Status"));
        Assert.Equal(new[] { "阑尾切除术" }, Words(item, "MatchTexts"));
        Assert.Single(Items(item, "Evidence"));
        Assert.Equal(1, Number(result, "UnlinkedPotentialCount"));
    }

    [Theory]
    [InlineData("情况尚待核，切除阑尾")]
    [InlineData("情况尚待核，拟切除阑尾")]
    [InlineData("情况尚待核，本次已考虑切除阑尾")]
    [InlineData("情况尚待核，本次已切除阑尾但仍未确认")]
    [InlineData("情况尚待核，本次已清创")]
    [InlineData("情况尚待核，予行黏连分离术")]
    [InlineData("情况尚待核，本次已复位桡骨骨折")]
    [InlineData("情况尚待核，本次已临时固定桡骨骨折")]
    [InlineData("情况尚待核，本次已解除既往修补部位的粘连")]
    [InlineData("情况尚待核，本次已切除阑尾及部分结肠")]
    [InlineData("情况尚待核；本次已切除阑尾")]
    [InlineData("情况尚待核，\n本次已切除阑尾")]
    [InlineData("计划切除直肠病灶，本次已切除阑尾")]
    [InlineData("情况尚待核，本次已切除阑尾；未切除阑尾")]
    [InlineData("情况尚待核，本次已不予阑尾切除")]
    [InlineData("情况尚待核，本次已无须阑尾切除")]
    [InlineData("情况尚待核，本次已择期阑尾切除")]
    [InlineData("情况尚待核，本次已是原先阑尾切除")]
    [InlineData("情况尚待核，本次已切除阑尾且检查肝囊肿")]
    [InlineData("情况尚待核，本次已切除阑尾并且检查肝囊肿")]
    [InlineData("情况尚待核，本次已切除阑尾另有肝囊肿")]
    [InlineData("情况尚待核，本次已切除阑尾之后复查肝囊肿")]
    public void WeakCompoundHistoricalTemporaryAndNegatedCasesDoNotBecomeContextNotes(string body)
    {
        var result = Assemble("手术步骤：" + body + "。");
        Assert.DoesNotContain(Items(result, "Operations"), item => Value(item, "Status") == "BodyContextReview");
    }

    private static void ContextEvidence(string text, JsonElement item, Cm3BodyEvidence parent)
    {
        Assert.Equal("BodyContextReview", Value(item, "Status"));
        Assert.Empty(Words(item, "MatchTexts"));
        var location = Assert.Single(Items(item, "Evidence"));
        Assert.Equal("Body", Value(location, "Source"));
        Assert.Equal("Uncertain", Value(location, "State"));
        Assert.Equal("PotentialProcedure", Value(location, "Role"));
        Assert.Equal(parent.Start, Number(location, "Start"));
        Assert.Equal(parent.Length, Number(location, "Length"));
        Assert.Equal(parent.Text, text.Substring(parent.Start, parent.Length));
        foreach (var property in new[] { "Actions", "Targets", "Approaches", "Lateralities", "Extents" })
            Assert.All(Words(item, property), value => Assert.Contains(value, parent.Text, StringComparison.Ordinal));
    }
    private static JsonElement Assemble(string text)
        => Assemble(text, Cm3TitleEvidenceExtractor.Extract(text), Cm3BodyEvidenceExtractor.Extract(text));

    private static JsonElement Assemble(string text, Cm3TitleExtraction title, Cm3BodyExtraction body)
    {
        var type = typeof(Cm3TitleEvidenceExtractor).Assembly.GetType("ICD.Engine.Parsing.Cm3.Cm3OperationAssembler");
        Assert.NotNull(type);
        var method = type.GetMethod("Assemble", [typeof(string), typeof(Cm3TitleExtraction), typeof(Cm3BodyExtraction)]);
        Assert.NotNull(method);
        var result = method.Invoke(null, [text, title, body]);
        Assert.NotNull(result);
        return JsonSerializer.SerializeToElement(result);
    }

    private static void AssertLiteralEvidence(string text, JsonElement operation)
    {
        var evidence = Items(operation, "Evidence");
        var positive = new List<string>();
        var coordinates = new HashSet<(int Start, int Length)>();
        foreach (var e in evidence)
        {
            var start = Number(e, "Start");
            var length = Number(e, "Length");
            Assert.InRange(start, 0, text.Length - 1);
            Assert.InRange(length, 1, text.Length - start);
            Assert.True(coordinates.Add((start, length)));
            if (Value(e, "State") is "PerformedEvidence" or "TitleEvidenceOnly")
                positive.Add(text.Substring(start, length));
        }
        Assert.All(Words(operation, "MatchTexts"), match => Assert.Contains(match, positive));
        foreach (var property in new[] { "Actions", "Targets", "Approaches", "Lateralities", "Extents" })
            Assert.All(Words(operation, property),
                word => Assert.Contains(positive, literal => literal.Contains(word, StringComparison.Ordinal)));
    }

    private static string Value(JsonElement data, string property) => data.GetProperty(property).GetString()!;
    private static int Number(JsonElement data, string property) => data.GetProperty(property).GetInt32();
    private static JsonElement[] Items(JsonElement data, string property) => data.GetProperty(property).EnumerateArray().ToArray();
    private static string[] Words(JsonElement data, string property) => Items(data, property).Select(x => x.GetString()!).ToArray();
}
