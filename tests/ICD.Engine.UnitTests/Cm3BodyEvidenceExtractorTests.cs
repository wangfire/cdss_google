using ICD.Engine.Parsing.Cm3;

namespace ICD.Engine.UnitTests;

public sealed class Cm3BodyEvidenceExtractorTests
{
    [Fact]
    public void OnlyUsesBodyAndPreservesOriginalUtf16Coordinates()
    {
        const string text = "😀记录\r\n姓名：模拟对象\r\n手术名称：结肠切除术\r\n术前诊断：拟行结肠切除\r\n   三、手术步骤：  切除回肠病灶。\r\n术者签名：模拟旁注切除肺组织";
        var result = Extract(text);
        var item = Assert.Single(result.Items);
        Evidence(item, "切除回肠病灶", "PerformedEvidence", "PotentialProcedure");
        Assert.Equal(text.IndexOf(item.Text, StringComparison.Ordinal), item.Start);
        Assert.Equal(item.Text.Length, item.Length);
        Assert.Equal(item.Text, text.Substring(item.Start, item.Length));
        Assert.Equal("EvidenceExtracted", result.Status);
    }

    [Theory]
    [InlineData("手术经过", "：")]
    [InlineData("（二）手术程序", ":")]
    [InlineData("四、手术过程", "\n")]
    [InlineData("4、操作步骤", "：")]
    public void ExplicitAnchoredBodyHeadersAreSupported(string header, string boundary)
        => Evidence(Assert.Single(Extract(header + boundary + "切除回肠病灶。").Items),
            "切除回肠病灶", "PerformedEvidence", "PotentialProcedure");

    [Theory]
    [InlineData("手术名称：回肠切除术\n切除回肠病灶。")]
    [InlineData("切除回肠病灶。")]
    [InlineData("术前诊断：手术步骤：切除回肠病灶。")]
    [InlineData("记录中提及手术经过：切除回肠病灶。")]
    [InlineData("手术名称：回肠切除术\n术前诊断：\n1、既往肠病。\n2、切除回肠病灶。")]
    public void AbstainsFromUnstructuredOrNonBodyText(string text)
    {
        var result = Extract(text);
        Assert.Empty(result.Items);
        Assert.Equal("NoStructuredBody", result.Status);
    }

    [Fact]
    public void AcceptsNumberedStepsOnlyWhenSurgerySetupAndNextActionAreExplicit()
    {
        var result = Extract("手术名称：回肠切除术\n一、麻醉后常规消毒铺巾。\n二、切除回肠病灶。\n术后医嘱：继续切除");
        Evidence(Assert.Single(result.Items, x => x.Role == "PotentialProcedure"),
            "切除回肠病灶", "PerformedEvidence", "PotentialProcedure");
        Assert.DoesNotContain(result.Items, x => x.Text.Contains("医嘱", StringComparison.Ordinal));
    }

    [Fact]
    public void KeepsHistoryPlanDenialObservationAndConfirmedActionSeparate()
    {
        var result = Extract("手术经过：曾行胃部手术；拟行肠段切除；未切除结肠病灶；建议终止手术；切除回肠病灶；术中见局部粘连；逐层缝合切口。");
        Evidence(At(result.Items, "曾行"), "曾行胃部手术", "History", "Context");
        Evidence(At(result.Items, "拟行"), "拟行肠段切除", "Planned", "PotentialProcedure");
        Evidence(At(result.Items, "未切除"), "未切除结肠病灶", "Negated", "PotentialProcedure");
        Evidence(At(result.Items, "建议"), "建议终止手术", "Planned", "Context");
        Evidence(At(result.Items, "切除回肠"), "切除回肠病灶", "PerformedEvidence", "PotentialProcedure");
        Evidence(At(result.Items, "术中见"), "术中见局部粘连", "Observation", "Context");
        Evidence(At(result.Items, "逐层"), "逐层缝合切口", "PerformedEvidence", "AuxiliaryStep");
    }

    [Fact]
    public void DoesNotConvertRepeatedOrConflictingTitleTextIntoPerformedEvidence()
    {
        var result = Extract("手术名称：肠段切除术+腹腔探查术\n手术方式：肠段切除术+腹腔探查术\n手术步骤：1.行肠段切除术+腹腔探查术。\n2.全胃切除术+腹腔探查术皮肤。");
        Assert.Equal("ReviewRequired", result.Status);
        Assert.Contains(result.Items, f => f.State == "Uncertain" && f.Text.Contains("肠段切除术", StringComparison.Ordinal));
        Assert.Contains(result.Items, f => f.State == "Uncertain" && f.Text.Contains("全胃切除术", StringComparison.Ordinal));
        Assert.DoesNotContain(result.Items, f => f.State == "PerformedEvidence");
    }

    [Fact]
    public void SeparatesRemovedTemporaryWireFromDefinitiveFixation()
    {
        var result = Extract("手术步骤：置入两枚克氏针固定，继以螺钉固定骨块，拔除克氏针。");
        Evidence(At(result.Items, "置入"), "置入两枚克氏针固定", "PerformedEvidence", "AuxiliaryStep");
        Evidence(At(result.Items, "继以"), "继以螺钉固定骨块", "PerformedEvidence", "PotentialProcedure");
        Evidence(At(result.Items, "拔除"), "拔除克氏针", "PerformedEvidence", "AuxiliaryStep");
    }

    [Fact]
    public void DoesNotAssumeAnUnremovedWireWasTemporary()
    {
        var item = Assert.Single(Extract("手术经过：留置克氏针固定骨块。").Items);
        Evidence(item, "留置克氏针固定骨块", "PerformedEvidence", "PotentialProcedure");
    }

    [Fact]
    public void KeepsActualRepairAndCavityDrainVisibleSeparatelyFromClosure()
    {
        var result = Extract("手术程序：于脓腔内放置引流管；冲洗术野，逐层缝合切口；修补腹壁缺损。");
        Evidence(At(result.Items, "于脓腔"), "于脓腔内放置引流管", "PerformedEvidence", "PotentialProcedure");
        Evidence(At(result.Items, "逐层"), "逐层缝合切口", "PerformedEvidence", "AuxiliaryStep");
        Evidence(At(result.Items, "修补"), "修补腹壁缺损", "PerformedEvidence", "PotentialProcedure");
    }

    [Fact]
    public void MarksExplicitlyContradictoryEvidenceForReviewWithoutDeletingSpans()
    {
        var result = Extract("手术步骤：切除盲肠病灶；未切除盲肠病灶。");
        Assert.Equal("ReviewRequired", result.Status);
        Assert.Equal(new[]{"PerformedEvidence", "Negated"}, result.Items.Select(x => x.State).ToArray());
    }

    [Fact]
    public void AvoidsPromotingDiscussionOrBlankBody()
    {
        Assert.Equal("NoEvidence", Extract("手术经过：\n术者签字：演示").Status);
        var result = Extract("手术经过：处理方式表述不清。");
        Assert.Equal("ReviewRequired", result.Status);
        Assert.DoesNotContain(result.Items, x => x.State == "PerformedEvidence");
    }

    [Fact]
    public void StopsAtInlineAdministrativeFieldAndDoesNotReturnItsValue()
    {
        const string text = "手术步骤：切除回肠病灶；术者签名：演示切除结肠组织。";
        Evidence(Assert.Single(Extract(text).Items), "切除回肠病灶", "PerformedEvidence", "PotentialProcedure");
    }

    [Fact]
    public void NestedExplicitStepsCanResumeAfterNumberedGrossFindings()
    {
        const string text = "手术程序：\n（一）、大体病理：切除结肠病灶。\n（二）、手术步骤：切除回肠病灶。\n（三）手术评估：切除胃部病灶。";
        Evidence(Assert.Single(Extract(text).Items), "切除回肠病灶", "PerformedEvidence", "PotentialProcedure");
    }

    [Theory]
    [InlineData("术者签名：示例")]
    [InlineData("第二场次：示例")]
    public void NeverResumesAfterAnAdministrativeOrSecondSessionBoundary(string boundary)
    {
        var result = Extract("手术程序：\n（一）大体所见：切除胃部病灶。\n" + boundary + "\n（二）手术步骤：切除回肠病灶。");
        Assert.Empty(result.Items);
        Assert.Equal("NoEvidence", result.Status);
    }

    [Fact]
    public void BareCourseHeaderRequiresPriorSurgicalTitleContext()
    {
        Assert.Equal("NoStructuredBody", Extract("经过：切除回肠病灶。").Status);
        Evidence(Assert.Single(Extract("手术名称：回肠切除术\n经过：切除回肠病灶。").Items),
            "切除回肠病灶", "PerformedEvidence", "PotentialProcedure");
    }

    [Fact]
    public void DoesNotReadAdministrativeValueImmediatelyAfterBodyHeader()
    {
        var extraction = Extract("手术步骤：术者签名：示例，切除回肠病灶。");
        Assert.Empty(extraction.Items);
        Assert.Equal("NoEvidence", extraction.Status);
    }

    [Fact]
    public void DetectsNoninitialDenialInabilityAndActualAbortingWithoutBlockingNextAction()
    {
        var result = Extract("手术步骤：不予切除病灶。肿物未切除。因病变范围无法切除。计划外停止手术。实际清除血肿。");
        Assert.Equal(new[] { "Negated", "Negated", "Negated", "Uncertain", "PerformedEvidence" },
            result.Items.Select(x => x.State).ToArray());
        Assert.Equal("Context", result.Items[3].Role);
    }

    [Fact]
    public void RoutineAccessIsNotAnIndependentProcedureWhileTissueRemovalRemainsVisible()
    {
        var result = Extract("手术步骤：置入一次性套管，放入分离钳，修剪坏死皮下组织。");
        Assert.Equal(new[] { "AuxiliaryStep", "AuxiliaryStep", "PotentialProcedure" },
            result.Items.Select(x => x.Role).ToArray());
        Assert.All(result.Items, item => Assert.Equal("PerformedEvidence", item.State));
    }

    private static Cm3BodyEvidence At(Cm3BodyEvidence[] items, string prefix)
        => Assert.Single(items, x => x.Text.StartsWith(prefix, StringComparison.Ordinal));

    private static void Evidence(Cm3BodyEvidence item, string text, string state, string role)
        => Assert.Equal((text, state, role), (item.Text, item.State, item.Role));

    private static Cm3BodyExtraction Extract(string text) => Cm3BodyEvidenceExtractor.Extract(text);
}
