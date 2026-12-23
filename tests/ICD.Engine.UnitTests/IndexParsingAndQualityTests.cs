using System.Text.Json;
using FluentAssertions;
using ICD.Engine.Application.Models;
using ICD.Engine.Domain.Entities;
using ICD.Engine.Domain.Enums;
using ICD.Engine.Infrastructure.Parsing;

namespace ICD.Engine.UnitTests;

public sealed class IndexParsingAndQualityTests
{
    [Fact]
    public void Parse_ShouldStripLeadingDashes_AndExtractBracketSynonyms_AndSeeAlso()
    {
        var res = IndexTextCleaningParser.Parse(
            "13三体综合征[帕套综合征](另见 三体性，13)",
            "Trisomy 13 syndrome (see also Trisomy, 13) Q91.7",
            "Q91.7",
            level: 0,
            isLeaf: true);

        res.CleanNameZh.Should().Be("13三体综合征");
        res.BracketSynonyms.Should().ContainSingle().Which.Should().Be("帕套综合征");
        res.RedirectType.Should().Be(RedirectType.SeeAlso);
        res.RedirectTargetText.Should().Be("三体性，13");
        res.NodeType.Should().Be(IndexNodeType.LeadTerm);
    }

    [Fact]
    public void Parse_ShouldExtractCurrentTranslationRedirect()
    {
        var res = IndexTextCleaningParser.Parse(
            "阿布勒米 - 现译名 阿布拉米",
            null,
            null,
            level: 0,
            isLeaf: true);

        res.CleanNameZh.Should().Be("阿布勒米");
        res.RedirectType.Should().Be(RedirectType.CurrentTranslation);
        res.RedirectTargetText.Should().Be("阿布拉米");
        res.NodeType.Should().Be(IndexNodeType.RedirectOnly);
    }

    [Fact]
    public void Parse_ShouldExtractMultipleNonEssentialModifiers_AndNec()
    {
        var res = IndexTextCleaningParser.Parse(
            "－－－传染性 NEC",
            "－infectious NEC A09.0",
            "A09.0",
            level: 1,
            isLeaf: false);

        res.CleanNameZh.Should().Be("传染性");
        res.HasNec.Should().BeTrue();
        res.HasNos.Should().BeFalse();

        var tb = IndexTextCleaningParser.Parse(
            "结核(病)，结核性(干酪样)(变性)",
            "Tuberculosis (caseous) A16.9",
            "A16.9",
            level: 0,
            isLeaf: false);
        tb.NonEssentialModifiers.Should().Contain(new[] { "病", "干酪样", "变性" });
    }

    [Fact]
    public void Parse_ShouldDetectRelationConnector_AndBracketAlias_Arthus()
    {
        var arthus = IndexTextCleaningParser.Parse(
            "阿蒂斯现象或反应[局部过敏]",
            "Arthus' phenomenon or reaction T78.4",
            "T78.4",
            level: 0,
            isLeaf: false);
        arthus.CleanNameZh.Should().Be("阿蒂斯现象或反应");
        arthus.BracketSynonyms.Should().Contain("局部过敏");

        var dueTo = IndexTextCleaningParser.Parse("－由于", "－due to", null, level: 1, isLeaf: false);
        dueTo.CleanNameZh.Should().Be("由于");
        dueTo.NodeType.Should().Be(IndexNodeType.RelationConnector);
    }

    [Fact]
    public void SplitIndexCodes_ShouldParseFiveDaggerStarPairs_OfMaxLength69()
    {
        const string raw69 = "E10.4† G63.2*;E11.4† G63.2*;E12.4† G63.2*;E13.4† G63.2*;E14.4† G63.2*";
        var codes = IndexCodeSplitter.SplitIndexCodes(1, 7933, raw69);

        codes.Should().HaveCount(5);
        codes[0].CodeForm.Should().Be(IcdCodeForm.DaggerStarPair);
        codes[0].PrimaryCode.Should().Be("E10.4");
        codes[0].SecondaryCode.Should().Be("G63.2");
        codes[0].SubcategoryPrefix.Should().Be("E10.4");
        codes[4].PrimaryCode.Should().Be("E14.4");
    }

    [Theory]
    [InlineData("E20.- † H28.1*")]
    [InlineData("E20.-†H28.1*")]
    [InlineData("E20.-\t+\tH28.1*")]
    public void SplitIndexCodes_ShouldKeepRangeAndManifestation(string raw)
    {
        // 分隔符两侧可有空白，范围仍是不完整主码。
        var pair = IndexCodeSplitter.SplitIndexCodes(1, 1, raw).Single();
        pair.PrimaryCode.Should().Be("E20.-");
        pair.SecondaryCode.Should().Be("H28.1");
        pair.IsIncomplete.Should().BeTrue();
        pair.RawGroupCode.Should().Be(raw);
    }

    [Fact]
    public void SplitIndexCodes_ShouldDetectIncompleteCode()
    {
        var codes = IndexCodeSplitter.SplitIndexCodes(1, 100, "W94.-");
        codes.Should().ContainSingle();
        codes[0].CodeForm.Should().Be(IcdCodeForm.Incomplete);
        codes[0].IsIncomplete.Should().BeTrue();
        codes[0].Category3Prefix.Should().Be("W94");
    }

    [Fact]
    public void ParseClinicalCode_ShouldSplitDaggerStar_AndExtractSubcategory()
    {
        var (p, s, ds, cat3, sub) = IndexCodeSplitter.ParseClinicalCode("A01.000x005+J17.0*");
        p.Should().Be("A01.000x005");
        s.Should().Be("J17.0*");
        ds.Should().BeTrue();
        cat3.Should().Be("A01");
        sub.Should().Be("A01.0");
    }

    [Fact]
    public void RedirectGraphResolver_ShouldResolveInternalMultiLevelAndExternalTable()
    {
        var nodes = new List<IcdIndexNode>
        {
            new() { SourceId = 1785, ParentSourceId = 0, Level = 0, CleanNameZh = "变态反应，变应性", RawIndexNameZh = "变态反应，变应性(反应)", NodeType = IndexNodeType.LeadTerm },
            new() { SourceId = 1825, ParentSourceId = 1785, Level = 1, CleanNameZh = "药物、药剂和生物学的", RawIndexNameZh = "－药物、药剂和生物学的", NodeType = IndexNodeType.Modifier },
            new() { SourceId = 14314, ParentSourceId = 14304, Level = 1, CleanNameZh = "药物", RawIndexNameZh = "－药物(另见 变态反应，药物)", RedirectType = RedirectType.SeeAlso, RedirectTargetText = "变态反应，药物", NodeType = IndexNodeType.Modifier },
            new() { SourceId = 61, ParentSourceId = 60, Level = 3, CleanNameZh = "特指的药物", RawIndexNameZh = "－－－特指的药物 - 见 药物和化学制剂表", RedirectType = RedirectType.See, RedirectTargetText = "药物和化学制剂表", NodeType = IndexNodeType.RedirectOnly }
        };

        var edges = RedirectGraphResolver.ResolveAll(1, nodes);
        edges.Should().HaveCount(2);

        var eExt = edges.Single(e => e.SourceId == 61);
        eExt.TargetKind.Should().Be("ExternalTable");
        eExt.TargetExternalTable.Should().Be("DRUG_TABLE");
        eExt.ResolutionStatus.Should().Be("ExternalTable");

        var eInt = edges.Single(e => e.SourceId == 14314);
        eInt.ResolutionStatus.Should().Be("Resolved");
        eInt.TargetSourceId.Should().Be(1825);
    }

    [Fact]
    public void NodeSemanticTagAutoTagger_AndQualityChecker_ShouldDetectOverdose_AndCrossTaxon()
    {
        var nodes = new List<IcdIndexNode>
        {
            new() { SourceId = 59, ParentSourceId = 58, Level = 1, CleanNameZh = "由于", RawIndexNameZh = "－由于", NodeType = IndexNodeType.RelationConnector },
            new() { SourceId = 60, ParentSourceId = 59, Level = 2, CleanNameZh = "过量或给错或服错药物", RawIndexNameZh = "－－过量或给错或服错药物", OriginalNameEn = "overdose or wrong substance given or taken", RawCode = "T50.9", NodeType = IndexNodeType.Modifier },
            new() { SourceId = 62, ParentSourceId = 59, Level = 2, CleanNameZh = "恰当使用正确的物质", RawIndexNameZh = "－－恰当使用正确的物质", OriginalNameEn = "correct substance properly administered", RawCode = "T88.7", NodeType = IndexNodeType.Modifier },
            new() { SourceId = 14316, ParentSourceId = 0, Level = 0, CleanNameZh = "过敏", RawIndexNameZh = "过敏", OriginalNameEn = "Anaphylaxis T78.2", RawCode = "T78.2", NodeType = IndexNodeType.LeadTerm },
            new() { SourceId = 42744, ParentSourceId = 0, Level = 0, CleanNameZh = "肠病毒", RawIndexNameZh = "－－－肠病毒", OriginalNameEn = "－－－enterovirus A08.3", RawCode = "A08.3", NodeType = IndexNodeType.LeadTerm },
            new() { SourceId = 42745, ParentSourceId = 42744, Level = 1, CleanNameZh = "肠病原性", RawIndexNameZh = "－－－－肠病原性", OriginalNameEn = "－－－－enteropathogenic A04.0", RawCode = "A04.0", IsLeaf = true, NodeType = IndexNodeType.CodeTerminal }
        };

        var treeReport = IndexClosureBuilder.BuildAndValidate(1, nodes);
        var tags = NodeSemanticTagAutoTagger.GenerateTags(1, nodes);
        var quality = KnowledgeQualityChecker.RunAllChecks(1, nodes, treeReport, Array.Empty<IcdIndexRedirectEdge>(), tags);

        tags.Should().Contain(t => t.SourceId == 59 && t.TagValue == "CausedBy");
        tags.Should().Contain(t => t.SourceId == 60 && t.TagValue == "OverdoseOrWrong");
        tags.Should().Contain(t => t.SourceId == 62 && t.TagValue == "ProperUseOnly");
        tags.Should().Contain(t => t.SourceId == 14316 && t.TagValue == "AnaphylaxisOnly");
        tags.Should().Contain(t => t.SourceId == 42744 && t.TagValue == "Virus");

        quality.SuspectCrossTaxonCount.Should().Be(1);
        nodes.Single(n => n.SourceId == 42745).DataQualityStatus.Should().Be("Suspect");
    }

    [Fact]
    public void IndexClosureBuilder_ShouldDetectCycle_AndOrphan()
    {
        var nodes = new List<IcdIndexNode>
        {
            new() { SourceId = 10, ParentSourceId = 20, Level = 1, CleanNameZh = "A", RawIndexNameZh = "A", FullPathText = "A" },
            new() { SourceId = 20, ParentSourceId = 10, Level = 2, CleanNameZh = "B", RawIndexNameZh = "B", FullPathText = "B" },
            new() { SourceId = 30, ParentSourceId = 999, Level = 1, CleanNameZh = "C", RawIndexNameZh = "C", FullPathText = "C" }
        };

        var report = IndexClosureBuilder.BuildAndValidate(1, nodes);
        report.CycleCount.Should().Be(2);
        report.OrphanCount.Should().Be(1);
    }

    [Fact]
    public void DefaultMedicalDictionarySeed_ShouldCoverLatinTermsSynonymsAndRoundTripJsonWithinDbLimits()
    {
        var sorted = DefaultMedicalDictionarySeed.GetSortedDefaultTerms();
        sorted.Should().Contain(t => t.SurfaceType == "LatinName" && t.SurfaceText == "Salmonella typhimurium");
        sorted.Should().Contain(t => t.SurfaceType == "LatinName" && t.SurfaceText == "Shigella flexneri");

        foreach (var rule in DefaultMedicalDictionarySeed.DefaultCompoundExpansions)
        {
            var json = DefaultMedicalDictionarySeed.SerializeCompoundRule(rule);
            json.Length.Should().BeLessThanOrEqualTo(300, "dbo.MedicalTermMapping.TargetIndexText max length is 300");
            var parsed = DefaultMedicalDictionarySeed.DeserializeCompoundRule(json, rule.ConfidenceWeight);
            parsed.Should().NotBeNull();
            parsed!.Value.SourceKey.Should().Be(rule.SourceKey);
            parsed.Value.Rule.NormalizedValue.Should().Be(rule.NormalizedValue);
        }

        foreach (var (src, targets) in DefaultMedicalDictionarySeed.DefaultIndexSynonyms)
        {
            foreach (var t in targets)
            {
                var json = DefaultMedicalDictionarySeed.SerializePair(src, t);
                json.Length.Should().BeLessThanOrEqualTo(300);
                var pair = DefaultMedicalDictionarySeed.DeserializePair(json);
                pair.Should().NotBeNull();
                pair!.Value.Source.Should().Be(src);
                pair.Value.Target.Should().Be(t);
            }
        }
    }

    [Fact]
    public void IndexTermSplitter_ShouldExpandBracketVariants_AndSplitOrAndSegments()
    {
        IndexTermSplitter.BuildBracketExpandedVariants("－－－二尖(瓣)(慢性)(非活动性)", "二尖")
            .Should().Contain("二尖瓣");
        IndexTermSplitter.BuildBracketExpandedVariants("－呼吸(道) NEC J98.8", "呼吸")
            .Should().Contain("呼吸道");
        IndexTermSplitter.BuildBracketExpandedVariants("－脑(脊)膜", "脑膜")
            .Should().Contain("脑脊膜");
        IndexTermSplitter.BuildBracketExpandedVariants("－眼睑(和眼周区) S00.1", "眼睑")
            .Should().Contain("眼周区");
        IndexTermSplitter.BuildBracketExpandedVariants("土拉菌病(又称 兔热病) A21.9", "土拉菌病")
            .Should().Contain("兔热病");
        IndexTermSplitter.BuildBracketExpandedVariants("弗-沃综合征或病[出血性肾上腺综合征] A39.1", "弗-沃综合征或病")
            .Should().Contain("弗-沃综合征");

        IndexTermSplitter.ExpandSegmentsWithSharedPrefix("非活动性或急性")
            .Should().Contain(new[] { "非活动性", "急性" });
        IndexTermSplitter.ExpandSegmentsWithSharedPrefix("生殖道或盆腔")
            .Should().Contain(new[] { "生殖道", "盆腔" });
        IndexTermSplitter.IsExplicitQualifierSegment("由于辐射").Should().BeTrue();
    }

    [Fact]
    public void Parse_ShouldExtractCodeAsBySiteRedirect_AndIgnoreCodedOrFourthDigitEntries()
    {
        IndexTextCleaningParser.TryParseCodeAsBySiteRedirect("结核性 - 作为结核病，按部位编码", out var b1, out var t1)
            .Should().BeTrue();
        b1.Should().Be("结核性");
        t1.Should().Be("结核病");

        var parsed = IndexTextCleaningParser.Parse(
            "－结核性 - 作为结核病，按部位编码",
            "－tuberculous －code as Tuberculosis, by site",
            rawCode: null,
            level: 1,
            isLeaf: true);
        parsed.CleanNameZh.Should().Be("结核性");
        parsed.RedirectType.Should().Be(RedirectType.See);
        parsed.RedirectTargetText.Should().Be("结核病");
        parsed.NodeType.Should().Be(IndexNodeType.RedirectOnly);

        var coded = IndexTextCleaningParser.Parse(
            "－溃疡 - 作为溃疡，按部位，伴有出血编码 K27.4",
            null,
            rawCode: "K27.4",
            level: 1,
            isLeaf: true);
        coded.RedirectType.Should().Be(RedirectType.None);

        IndexTextCleaningParser.TryParseCodeAsBySiteRedirect("一度 - 作为腐蚀伤，按部位编码，伴有第四位数.5", out _, out _)
            .Should().BeFalse();
        IndexTextCleaningParser.TryParseCodeAsBySiteRedirect("骨骺(生长)，创伤性 - 作为骨折，按部位编码", out _, out _)
            .Should().BeFalse();
    }

    [Fact]
    public void RedirectGraphResolver_ShouldResolveTargetsContainingOrConjunction()
    {
        var nodes = new List<IcdIndexNode>
        {
            new() { SourceId = 18793, ParentSourceId = 0, Level = 0, CleanNameZh = "结核，结核性", RawIndexNameZh = "结核(病)，结核性(干酪样)", NodeType = IndexNodeType.LeadTerm },
            new() { SourceId = 18976, ParentSourceId = 18793, Level = 1, CleanNameZh = "淋巴", RawIndexNameZh = "－淋巴(腺)(管) - 见 结核，淋巴腺", RedirectType = RedirectType.See, RedirectTargetText = "结核，淋巴腺", NodeType = IndexNodeType.RedirectOnly },
            new() { SourceId = 18980, ParentSourceId = 18793, Level = 1, CleanNameZh = "淋巴腺或淋巴结", RawIndexNameZh = "－淋巴腺或淋巴结(周围) A18.2", RawCode = "A18.2", NodeType = IndexNodeType.Modifier }
        };

        var edges = RedirectGraphResolver.ResolveAll(1, nodes);
        var edge = edges.Should().ContainSingle().Subject;
        edge.SourceId.Should().Be(18976);
        edge.ResolutionStatus.Should().Be("Resolved");
        edge.TargetSourceId.Should().Be(18980);
    }

    [Fact]
    public void Parse_ShouldStripBareTrailingSeeConditionSuffix()
    {
        var seq = IndexTextCleaningParser.Parse(
            "后遗症 - 另见情况",
            "Sequelae - see condition",
            rawCode: null,
            level: 0,
            isLeaf: false);
        seq.CleanNameZh.Should().Be("后遗症");
        seq.RedirectType.Should().Be(RedirectType.SeeCondition);
        seq.RedirectTargetText.Should().BeNull();

        var patho = IndexTextCleaningParser.Parse(
            "病理性 – 另见情况",
            null,
            rawCode: null,
            level: 0,
            isLeaf: false);
        patho.CleanNameZh.Should().Be("病理性");
        patho.RedirectType.Should().Be(RedirectType.SeeCondition);
    }
}
