using System.Collections.Frozen;
using System.Collections.Immutable;
using FluentAssertions;
using ICD.Engine.Application.Models;
using ICD.Engine.Domain.Enums;
using ICD.Engine.Rules;

namespace ICD.Engine.RuleTests;

public sealed class ClassificationRuleEngineTests
{
    private static IcdKnowledgeSnapshot CreateMinimalSnapshot() => new()
    {
        CommonIndexVersionId = 1,
        CommonIndexVersionCode = "TEST-IDX",
        ClinicalV2VersionId = 1,
        ClinicalV2VersionCode = "TEST-CLIN",
        TermDictVersionCode = "TEST-TERM",
        RuleSetVersionCode = "TEST-RULE",
        LoadedAtUtc = DateTime.UtcNow,
        NodesBySourceId = FrozenDictionary<int, IndexNodeRuntime>.Empty,
        ChildrenByParentId = FrozenDictionary<int, ImmutableArray<IndexNodeRuntime>>.Empty,
        RootNodesByTerm = FrozenDictionary<string, ImmutableArray<IndexNodeRuntime>>.Empty,
        RedirectEdgesBySourceId = FrozenDictionary<int, ImmutableArray<RedirectEdgeRuntime>>.Empty,
        SemanticTagsBySourceId = FrozenDictionary<int, ImmutableArray<NodeSemanticTagRuntime>>.Empty,
        ClinicalBySubcategory = FrozenDictionary<string, ImmutableArray<ClinicalCodeRuntime>>.Empty,
        ClinicalByCategory3 = FrozenDictionary<string, ImmutableArray<ClinicalCodeRuntime>>.Empty,
        ActiveRules = ImmutableArray<ClassificationRuleRuntime>.Empty
    };

    private static SubcategoryCandidateGroup DummyGroup(string code) => new(
        code, null, false, false, code[..3], CandidateDecisionStatus.ExactPathMatch,
        Array.Empty<PathSemanticValidation>(), Array.Empty<string>(), Array.Empty<string>(),
        new RuleValidationResultDto(RuleValidationStatus.Passed, Array.Empty<string>(), Array.Empty<string>()),
        new SpecificityReviewDto(false, "NOT_REQUIRED", null, null),
        Array.Empty<ClinicalV2CandidateDto>(),
        1, true, 2, 1, 0.95m, 0m);

    [Fact]
    public void RuleValidator_ShouldRejectA414_AndTriggerDot9ReviewForA049()
    {
        var parse = new DiagnosisParseResult(
            "肠道厌氧菌感染", "肠道厌氧菌感染",
            new[]
            {
                new ParsedEntity("e1", "CoreDisease", "感染", "感染", "DIS_INFECTION", ClinicalAssertionStatus.PresentPositive, 1m, "test", 0, 2),
                new ParsedEntity("e2", "Pathogen", "厌氧菌", "厌氧菌", "PATH_ANAEROBE", ClinicalAssertionStatus.PresentPositive, 1m, "test", 2, 3, "Bacteria")
            },
            Array.Empty<ParsedTestEvidence>(),
            Array.Empty<ParsedRelation>(),
            new Dictionary<string, ClinicalAssertionStatus> { ["Sepsis"] = ClinicalAssertionStatus.NotMentioned },
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), "General", 0.95m);

        var validator = new ClassificationRuleValidator();
        var results = validator.ValidateAndEnrich(
            new[] { DummyGroup("A04.9"), DummyGroup("A41.4") },
            parse,
            CreateMinimalSnapshot(),
            requireRuleValidation: true);

        results.Single(r => r.SubcategoryCode == "A41.4").DecisionStatus.Should().Be(CandidateDecisionStatus.RejectedByRule);
        var a049 = results.Single(r => r.SubcategoryCode == "A04.9");
        a049.SpecificityReview.Triggered.Should().BeTrue();
        a049.SpecificityReview.SuggestedMoreSpecificCode.Should().Be("A04.8");
        a049.RuleValidation.Status.Should().Be(RuleValidationStatus.ManualReviewRequired);
    }

    [Fact]
    public void RuleValidator_ShouldRejectT887_AndMarkT509Pending_WhenDrugOverdose()
    {
        var parse = new DiagnosisParseResult(
            "药物过量引起的局部过敏", "药物过量引起的局部过敏",
            new[]
            {
                new ParsedEntity("e1", "Etiology", "过量", "过量", "ETI_OVERDOSE", ClinicalAssertionStatus.PresentPositive, 1m, "test", 0, 2),
                new ParsedEntity("e2", "CoreDisease", "局部过敏", "局部过敏", "DIS_LOCAL_ALLERGY", ClinicalAssertionStatus.PresentPositive, 1m, "test", 7, 4)
            },
            Array.Empty<ParsedTestEvidence>(),
            Array.Empty<ParsedRelation>(),
            new Dictionary<string, ClinicalAssertionStatus> { ["SpecificDrug"] = ClinicalAssertionStatus.NotMentioned },
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), "DrugOverdoseOrPoisoning", 0.95m);

        var validator = new ClassificationRuleValidator();
        var results = validator.ValidateAndEnrich(
            new[] { DummyGroup("T50.9"), DummyGroup("T88.7") },
            parse,
            CreateMinimalSnapshot(),
            requireRuleValidation: true);

        results.Single(r => r.SubcategoryCode == "T88.7").DecisionStatus.Should().Be(CandidateDecisionStatus.RejectedByRule);
        var t509 = results.Single(r => r.SubcategoryCode == "T50.9");
        t509.DecisionStatus.Should().Be(CandidateDecisionStatus.RulePending);
        t509.SpecificityReview.Triggered.Should().BeTrue();
        t509.SpecificityReview.Result.Should().Be("RetainDot9_MissingDrugName");
    }

    [Fact]
    public void RuleValidator_ShouldMarkCombinationRulePending_ForT814AndB009()
    {
        var parse = new DiagnosisParseResult(
            "操作后疱疹感染；感染部位为手术切口", "操作后疱疹感染;感染部位为手术切口",
            new[]
            {
                new ParsedEntity("e1", "CoreDisease", "疱疹感染", "疱疹感染", "DIS_HERPES", ClinicalAssertionStatus.PresentPositive, 1m, "test", 0, 4)
            },
            Array.Empty<ParsedTestEvidence>(),
            new[] { new ParsedRelation("LOCATED_AT_WOUND", "e1", "e2", "手术切口") },
            new Dictionary<string, ClinicalAssertionStatus>(),
            Array.Empty<string>(), Array.Empty<string>(), Array.Empty<string>(), "Postprocedural", 0.95m);

        var validator = new ClassificationRuleValidator();
        var results = validator.ValidateAndEnrich(
            new[] { DummyGroup("T81.4"), DummyGroup("B00.9") },
            parse,
            CreateMinimalSnapshot(),
            requireRuleValidation: true);

        results.Should().AllSatisfy(r => r.DecisionStatus.Should().Be(CandidateDecisionStatus.RulePending));
    }
}
