using FluentAssertions;
using ICD.Engine.Application.Services;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.UnitTests;

public sealed class TestEvidenceExtractorTests
{
    [Theory]
    [InlineData("肺结核瘤，细胞学（组织学）（-）")]
    [InlineData("肺结核瘤，细胞学(组织学)(-)")]
    [InlineData("增殖型肺结核，细胞学（组织学）（阴性）")]
    public void Extract_CompoundCytologyHistologyNegative_ShouldProduceSingleCytologyEvidenceWithoutFabricatingBacteriology(string input)
    {
        var result = TestEvidenceExtractor.Extract(input);

        result.Evidences.Should().ContainSingle();
        var ev = result.Evidences[0];
        ev.TestType.Should().Be("Cytology");
        ev.Status.Should().Be(ClinicalAssertionStatus.PresentNegative);
        ev.EvidenceCategory.Should().Be(TestEvidenceCategories.HistologyCytology);
        ev.AliasTestType.Should().Be("Histology");
        result.Evidences.Should().NotContain(e => e.TestType == "Bacteriology");
    }

    [Fact]
    public void Extract_UnseparatedCytologyBracket_ShouldNotSwallowDiseasePrefix()
    {
        var norm = TestEvidenceExtractor.NormalizePunctuation("肺结核瘤细胞学（组织学）（-）");
        var result = TestEvidenceExtractor.Extract(norm);

        result.Evidences.Should().ContainSingle();
        var ev = result.Evidences[0];
        ev.SurfaceText.Should().Be("细胞学(组织学)(-)");
        norm.Substring(ev.TextStart, ev.TextLength).Should().Be("细胞学(组织学)(-)");
        ev.TextStart.Should().Be(4);
    }

    [Fact]
    public void Extract_GeneralizedMethodGrammars_ShouldWorkWithoutPerCasePatches()
    {
        var r1 = TestEvidenceExtractor.Extract("肺结核，细胞学(-)");
        r1.Evidences.Should().ContainSingle(e =>
            e.TestType == "Cytology" &&
            e.Status == ClinicalAssertionStatus.PresentNegative &&
            e.EvidenceCategory == TestEvidenceCategories.HistologyCytology);

        var r2 = TestEvidenceExtractor.Extract("肺结核，病理（组织学）（+）");
        r2.Evidences.Should().ContainSingle(e =>
            e.TestType == "Histology" &&
            e.Status == ClinicalAssertionStatus.PresentPositive &&
            e.EvidenceCategory == TestEvidenceCategories.HistologyCytology);

        var r3 = TestEvidenceExtractor.Extract("肺结核，经细胞学所证实");
        r3.Evidences.Should().ContainSingle(e =>
            e.TestType == "Cytology" &&
            e.Status == ClinicalAssertionStatus.PresentPositive);
    }

    [Theory]
    [InlineData("结核性肺炎，检查阴性")]
    [InlineData("肺结核，化验(-)")]
    [InlineData("肺结核，辅助检查阴性")]
    public void Extract_GenericUnqualifiedNegativeText_ShouldProduceNoSpecificTestEvidence(string input)
    {
        var result = TestEvidenceExtractor.Extract(input);
        result.Evidences.Should().BeEmpty();
    }
}
