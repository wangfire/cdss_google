using ICD.Engine.Parsing.Cm3;

namespace ICD.Engine.UnitTests;

public sealed class Cm3TitleEvidenceExtractorTests
{
    [Fact]
    public void MatchingNameAndMethodMergeEachItemAndPreserveEveryUtf16Slice()
    {
        const string a = "腹腔镜肝病损切除术（示例𠀀+别名）";
        const string b = "胆道镜检查术";
        var text = "注释🌿\r\n   手术名称： " + a + " ＋ " + b + "\r\n" +
                   "　【手术方式】：\t" + a + "；" + b + "\r\n手术经过：见文书";
        var result = Extract(text);

        Assert.Equal("TitleEvidenceOnly", result.Status);
        Assert.Equal(2, result.FieldCount);
        Assert.Equal(new[] { a, b }, result.Items.Select(i => i.Text).ToArray());
        Assert.All(result.Items, i =>
        {
            Assert.Equal(2, i.Occurrences.Length);
            Assert.Equal("TitleEvidenceOnly", i.Status);
            Assert.InRange(i.Start, 0, text.Length);
            Assert.Equal(i.Text, text.Substring(i.Start, i.Length));
            Assert.Equal(i.Start, i.Occurrences[0].Start);
            foreach (var occurrence in i.Occurrences)
                Assert.Equal(i.Text, text.Substring(occurrence.Start, occurrence.Length));
            Assert.Equal(text.IndexOf(i.Text, StringComparison.Ordinal), i.Start);
            Assert.Equal(text.LastIndexOf(i.Text, StringComparison.Ordinal), i.Occurrences[1].Start);
        });
    }

    [Theory]
    [InlineData("软组织、筋膜切除术+皮肤修补术", "软组织、筋膜切除术", "皮肤修补术")]
    [InlineData("胃病损切除术、肠系膜、腹膜活检术", "胃病损切除术", "肠系膜、腹膜活检术")]
    [InlineData("切除瘢痕、坏死组织；神经探查术", "切除瘢痕、坏死组织", "神经探查术")]
    [InlineData("小肠切除术，腹壁修补术", "小肠切除术", "腹壁修补术")]
    [InlineData("（右侧）小肠松解术［规格：示例(甲+乙)、不影响括号内分隔］；腹膜活检术",
        "（右侧）小肠松解术［规格：示例(甲+乙)、不影响括号内分隔］", "腹膜活检术")]
    public void SplitsOnlyCompleteSeparateTitlesAndKeepsJointObjects(string field, string first, string second)
    {
        var text = "手术名称：" + field;
        var result = Extract(text);
        Assert.Equal("TitleEvidenceOnly", result.Status);
        Assert.Equal(1, result.FieldCount);
        Assert.Equal(new[] { first, second }, result.Items.Select(i => i.Text).ToArray());
        Assert.All(result.Items, i => Assert.Equal(i.Text, text.Substring(i.Start, i.Length)));
    }

    [Fact]
    public void ActionlessHardDelimitedSegmentDoesNotEraseOtherClearTitleEvidence()
    {
        const string text = "手术名称：开腹余段＋网膜、邻近脂肪组织切除术＋腹壁瘢痕修补术";
        var result = Extract(text);
        Assert.Equal("NeedsReview", result.Status);
        Assert.Equal(1, result.FieldCount);
        Assert.Equal(new[] { "网膜、邻近脂肪组织切除术", "腹壁瘢痕修补术" },
            result.Items.Select(i => i.Text).ToArray());
        Assert.All(result.Items, i =>
        {
            Assert.Equal("TitleEvidenceOnly", i.Status);
            Assert.Equal(i.Text, text.Substring(i.Start, i.Length));
        });
    }

    [Fact]
    public void AnExplicitSurgicalActionInATitleIsNotAnImplementationClaim()
    {
        const string text = "手术名称：术后切口清创术\r手术经过：仅用来验证标题证据";
        var result = Extract(text);
        var item = Assert.Single(result.Items);
        Assert.Equal("TitleEvidenceOnly", result.Status);
        Assert.Equal("TitleEvidenceOnly", item.Status);
        Assert.Equal("术后切口清创术", item.Text);
    }

    [Theory]
    [InlineData("手术名称：胃切除术\n手术方式：胃病损活检术")]
    [InlineData("手术名称：胃切除术+肝活检术\n手术方式：肝活检术+胃切除术")]
    [InlineData("手术名称：胃病损活检术\n手术方式：胃病损活检术+小肠修补术")]
    public void ConflictingNonemptyTitleFieldsAreNotCombined(string text)
    {
        var result = Extract(text);
        Assert.Equal("ConflictingTitles", result.Status);
        Assert.Equal(2, result.FieldCount);
        Assert.Empty(result.Items);
    }

    [Theory]
    [InlineData("手术名称：拟行胃切除术+肝活检术", 1)]
    [InlineData("术式：肠切除术（拟）", 1)]
    [InlineData("手术方式：胃切除术+未行肝活检术", 1)]
    [InlineData("手术名称：腹腔镜下胃切除术，改行开放修补术", 1)]
    [InlineData("手术名称：胃切除术（范围待核实）", 1)]
    [InlineData("手术名称：胃切除术（注释+修补术]", 1)]
    [InlineData("手术名称：胃切除术（未闭合+修补术", 1)]
    [InlineData("手术名称：网膜、肠系膜", 1)]
    [InlineData("手术名称：病灶（胃切除术）", 1)]
    [InlineData("手术名称：\n手术方式：胃切除术", 2)]
    [InlineData("手术名称：胃切除术\n手术名称：胃切除术", 2)]
    [InlineData("手术记录\n手术名称：胃切除术\n手术记录\n手术方式：胃切除术", 2)]
    [InlineData("手术时间：示例一\n手术名称：胃切除术\n手术时间：示例二\n手术方式：胃切除术", 2)]
    [InlineData("手术名称：胃切除术\n手术经过：另起正文\n手术方式：胃切除术", 2)]
    [InlineData("手术名称：胃切除术++肝活检术", 1)]
    [InlineData("手术名称：胃切除术、腹膜", 1)]
    public void AmbiguousTitlesNeverPretendAnActionWasEstablished(string text, int fields)
    {
        var result = Extract(text);
        Assert.Equal("NeedsReview", result.Status);
        Assert.Equal(fields, result.FieldCount);
        Assert.Empty(result.Items);
    }

    [Theory]
    [InlineData("手术名称：未切除病灶")]
    [InlineData("手术方式：不予切除残余组织")]
    [InlineData("手术方式：不做肝切除术")]
    [InlineData("手术名称：无法切除病灶")]
    [InlineData("手术名称：不能行肠切除术")]
    [InlineData("手术名称：未实施肠切除术")]
    [InlineData("术式：胃切除术+未进行活检")]
    [InlineData("术式：明确未能施行任何切除")]
    [InlineData("术式：暂不切除肿物")]
    public void ExplicitActionDenialDoesNotGenerateTitleEvidence(string title)
    {
        var result = Extract(title);
        Assert.Equal("NeedsReview", result.Status);
        Assert.Empty(result.Items);
    }

    [Theory]
    [InlineData("无张力疝修补术")]
    [InlineData("脑病损不完全切除术")]
    [InlineData("改良乳房根治术")]
    [InlineData("无创检查术")]
    public void LegitimateModifierIsNotAWholeActionDenial(string name)
    {
        var result = Extract("手术名称：" + name);
        Assert.Equal("TitleEvidenceOnly", result.Status);
        Assert.Equal(name, Assert.Single(result.Items).Text);
    }

    [Theory]
    [InlineData("")]
    [InlineData("普通备注：建议核对手术名称：胃切除术")]
    [InlineData("手术经过：行胃切除术。\n\t术前诊断：示例")]
    public void NoTitleIsSeparateFromAmbiguousTitle(string text)
    {
        var actual = Extract(text);
        Assert.Equal("NoTitle", actual.Status);
        Assert.Equal(0, actual.FieldCount);
        Assert.Empty(actual.Items);
    }


    [Theory]
    [InlineData("清创术", "清创术", null)]
    [InlineData("探查术＋切除术", "探查术", "切除术")]
    [InlineData("清创术+胆囊切除术", "清创术", "胆囊切除术")]
    [InlineData("肠系膜＋修补术", "修补术", null)]
    public void NamedGenericProcedureRetainsItsExactEvidenceButNeedsReview(string field, string first, string? second)
    {
        var text = "手术名称：" + field;
        var result = Extract(text);
        var expected = second is null ? new[] { first } : new[] { first, second };

        Assert.Equal("NeedsReview", result.Status);
        Assert.Equal(expected, result.Items.Select(i => i.Text).ToArray());
        Assert.All(result.Items, item =>
        {
            Assert.Equal("TitleEvidenceOnly", item.Status);
            Assert.Equal(item.Text, text.Substring(item.Start, item.Length));
        });
    }

    [Fact]
    public void TwoConsistentGenericFieldsRetainBothOriginalSpans()
    {
        const string text = "手术名称：探查术\r\n手术方式：探查术";
        var result = Extract(text);
        var item = Assert.Single(result.Items);
        Assert.Equal("NeedsReview", result.Status);
        Assert.Equal(2, result.FieldCount);
        Assert.Equal(2, item.Occurrences.Length);
        Assert.All(item.Occurrences, o => Assert.Equal("探查术", text.Substring(o.Start, o.Length)));
    }

    [Theory]
    [InlineData("清创")]
    [InlineData("双输卵管")]
    [InlineData("手术")]
    [InlineData("技术")]
    [InlineData("未行切除术")]
    [InlineData("切除术、双输卵管")]
    [InlineData("双输卵管、切除术")]
    public void GenericEvidenceDoesNotAcceptBareOrAmbiguouslyAttachedFragments(string field)
    {
        var result = Extract("手术名称：" + field);
        Assert.Equal("NeedsReview", result.Status);
        Assert.Empty(result.Items);
    }

    private static Cm3TitleExtraction Extract(string text) => Cm3TitleEvidenceExtractor.Extract(text);
}
