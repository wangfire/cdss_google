using System.Collections.Frozen;
using System.Collections.Immutable;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Application.Options;
using ICD.Engine.Application.Services;
using ICD.Engine.Domain.Enums;
using ICD.Engine.Matching;
using ICD.Engine.Parsing;
using ICD.Engine.Rules;
using Microsoft.Extensions.Options;

namespace ICD.Engine.IntegrationTests;

public sealed class ZContextWrapperMatchingTests
{
    private const string Core = "岗位排班冲突";
    private const string ShortWrapper = "与" + Core + "有关的问题";
    private const string LongWrapper = "与" + Core + "有关，具有潜在健康问题";

    [Theory]
    [InlineData(ShortWrapper)]
    [InlineData(LongWrapper)]
    public async Task KnownWrapper_UsesIndexedCoreAndPreservesInput(string text)
    {
        var response = await MatchAsync(BuildEngine(), text);

        var candidate = Assert.Single(response.CandidateGroups);
        Assert.Equal("Z56.5", candidate.SubcategoryCode);
        Assert.Contains(candidate.PathEvidence, path => path.SourceIds.SequenceEqual(new[] { 1, 2 }));
        Assert.Equal(text, response.Input);
        Assert.Equal(text, response.ParsedDiagnosis.OriginalText);
    }

    [Fact]
    public async Task ExistingFullTextMatch_IsNotReplacedOrSupplemented()
    {
        var response = await MatchAsync(BuildEngine(withFullTextMatch: true), ShortWrapper);

        Assert.Equal("Z62.4", Assert.Single(response.CandidateGroups).SubcategoryCode);
    }

    [Theory]
    [InlineData("Z55.0")]
    [InlineData("Z63.0")]
    [InlineData("R51.0")]
    public async Task Wrapper_DoesNotPromoteCoreOutsideApprovedCategories(string code)
    {
        var engine = BuildEngine(code);
        Assert.Equal(code, Assert.Single((await MatchAsync(engine, Core)).CandidateGroups).SubcategoryCode);
        Assert.Empty((await MatchAsync(engine, ShortWrapper)).CandidateGroups);
    }

    [Theory]
    [InlineData("关于" + Core + "的问题")]
    [InlineData(ShortWrapper + "待核实")]
    [InlineData("与" + ShortWrapper + "有关的问题")]
    [InlineData("与无" + Core + "有关的问题")]
    [InlineData("与" + Core + "，其他描述有关的问题")]
    public async Task NearbyPhrasing_IsNotTreatedAsTheApprovedWrapper(string text)
    {
        Assert.Empty((await MatchAsync(BuildEngine(), text)).CandidateGroups);
    }


    [Theory]
    [InlineData("其他居住变动", "失去住所", false)]
    [InlineData("其他情况中的失去住所", "失去住所", true)]
    [InlineData("居住变动", "失去住所", true)]
    public async Task OtherWrapper_RequiresTheInvertedTopPathLeafToBeStated(
        string core, string leaf, bool expectedCandidate)
    {
        var engine = BuildEngine(router: new StrategyRouter([new SyntheticStrategy(core, leaf)]));
        var response = await MatchAsync(engine, "与" + core + "有关的问题");

        if (expectedCandidate)
            Assert.Equal("Z59.0", Assert.Single(response.CandidateGroups).SubcategoryCode);
        else
            Assert.Empty(response.CandidateGroups);
    }


    [Theory]
    [InlineData("不涉及换工作适应问题", "换工作适应问题")]
    [InlineData("不涉及 换工作适应问题。", "换工作适应问题")]
    public async Task StandaloneNoInvolvement_DoesNotPromoteAnExactCandidate(string text, string target)
    {
        var engine = BuildEngine(router: new StrategyRouter([new SyntheticStrategy(text, target, direct: true)]));
        var response = await MatchAsync(engine, text);

        Assert.Equal(text, response.Input);
        Assert.Equal("CONTEXT_ONLY", response.StrategyCode);
        Assert.Empty(response.CandidateGroups);
        var excluded = Assert.Single(response.ParsedDiagnosis.Entities, e =>
            e.Status == ClinicalAssertionStatus.PresentNegative);
        Assert.Equal(target, excluded.SurfaceText);
        Assert.Equal(target, response.NormalizedInput.Substring(excluded.TextStart, excluded.TextLength));
    }

    [Theory]
    [InlineData("适应换工作问题")]
    [InlineData("不适应换工作")]
    [InlineData("无家可归问题")]
    [InlineData("不涉及换工作适应问题;另有住房问题")]
    [InlineData("不涉及换工作适应问题但存在住房问题")]
    [InlineData("不涉及神经的局部损伤")]
    [InlineData("不涉及神经的局部活动问题")]
    public async Task AffirmativeOrMixedText_IsNotSuppressedByTheStandaloneGuard(string text)
    {
        var engine = BuildEngine(router: new StrategyRouter([new SyntheticStrategy(text, "问题", direct: true)]));
        var response = await MatchAsync(engine, text);

        Assert.Equal(CandidateDecisionStatus.ExactPathMatch, Assert.Single(response.CandidateGroups).DecisionStatus);
    }


    [Theory]
    [InlineData("有关，具有潜在健康问题", "有关,具有潜在健康问题")]
    [InlineData("有关的问题", "有关的问题")]
    public async Task WrappedNoInvolvement_IsNotPromotedByTheOriginalOrRetryPath(string suffix, string normalizedSuffix)
    {
        const string core = "不涉及换工作适应问题";
        var router = new StrategyRouter([new SyntheticStrategy("与" + core + normalizedSuffix, "适应问题", direct: true)]);
        var result = await MatchAsync(BuildEngine(router: router), "与" + core + suffix);

        Assert.Equal("CONTEXT_ONLY", result.StrategyCode);
        Assert.Empty(result.CandidateGroups);
        var excluded = Assert.Single(result.ParsedDiagnosis.Entities, e => e.Status == ClinicalAssertionStatus.PresentNegative);
        Assert.Equal("换工作适应问题", result.NormalizedInput.Substring(excluded.TextStart, excluded.TextLength));
    }


    [Theory]
    [InlineData("无换工作问题", "换工作问题")]
    [InlineData("无 换工作问题。", "换工作问题")]
    [InlineData("无换工作问题.", "换工作问题")]
    [InlineData("无生活周期转换问题", "生活周期转换问题")]
    public async Task StandaloneAbsenceOfAnIndexedAdjustmentIssue_IsNotMatchedAsPositive(
        string text, string target)
    {
        var response = await MatchAsync(BuildEngine(withAdjustmentIndex: true), text);

        Assert.True(response.CandidateGroups.Count == 0,
            $"Supposedly absent issue recalled {string.Join(", ", response.CandidateGroups.Select(g => g.SubcategoryCode))}.");
        Assert.Equal("CONTEXT_ONLY", response.StrategyCode);
        Assert.Equal(text, response.Input);
        var excluded = Assert.Single(response.ParsedDiagnosis.Entities, e =>
            e.Dimension == "ExclusionContext" && e.Status == ClinicalAssertionStatus.PresentNegative);
        Assert.Equal(target, excluded.SurfaceText);
        Assert.Equal(target, response.NormalizedInput.Substring(excluded.TextStart, excluded.TextLength));
    }

    [Theory]
    [InlineData("无家可归问题")]
    [InlineData("无业")]
    [InlineData("无业问题")]
    [InlineData("不适应换工作")]
    [InlineData("无换工作适应问题")]
    [InlineData("无\r\n换工作问题")]
    [InlineData("无\n换工作问题")]
    [InlineData("无换工作问题。。")]
    [InlineData("无换工作问题...")]
    [InlineData("无换工作问题。 .")]
    [InlineData("无养老者问题")]
    [InlineData("无换工作或退休问题")]
    [InlineData("无换工作问题;另有住房问题")]
    [InlineData("无换工作问题但存在住房问题")]
    public async Task NativeTermsAndCompositeStatements_AreNotMarkedAsWholeIssueAbsence(string text)
    {
        var router = new StrategyRouter([new SyntheticStrategy(text, "问题", direct: true)]);
        var response = await MatchAsync(BuildEngine(router: router, withAdjustmentIndex: true), text);

        Assert.Equal(CandidateDecisionStatus.ExactPathMatch, Assert.Single(response.CandidateGroups).DecisionStatus);
        Assert.DoesNotContain(response.ParsedDiagnosis.Entities, e => e.Dimension == "ExclusionContext");
    }

    [Theory]
    [InlineData("无家可归")]
    [InlineData("与无家可归有关的问题")]
    [InlineData("与无家可归有关，具有潜在健康问题")]
    public async Task NativeHomelessnessRemainsAnIndexedPositiveFact(string text)
    {
        var response = await MatchAsync(BuildEngine(withAdjustmentIndex: true), text);

        Assert.Equal("Z59.0", Assert.Single(response.CandidateGroups).SubcategoryCode);
        Assert.DoesNotContain(response.ParsedDiagnosis.Entities, e => e.Dimension == "ExclusionContext");
    }

    [Fact]
    public async Task IssueAbsence_RequiresAnIndexedEventInTheAdjustmentBranch()
    {
        const string text = "无换工作问题";
        var router = new StrategyRouter([new SyntheticStrategy(text, "问题", direct: true)]);
        var response = await MatchAsync(BuildEngine(router: router), text);

        Assert.Equal(CandidateDecisionStatus.ExactPathMatch, Assert.Single(response.CandidateGroups).DecisionStatus);
    }

    [Fact]
    public async Task NativeExactLeafWithoutAnExpressionAlias_IsNotMarkedAsWholeIssueAbsence()
    {
        const string text = "无换工作问题";
        var router = new StrategyRouter([new SyntheticStrategy(text, "无换工作", direct: true)]);
        var response = await MatchAsync(BuildEngine(router: router, withAdjustmentIndex: true, withNativeNoTerm: true), text);

        Assert.Equal(CandidateDecisionStatus.ExactPathMatch, Assert.Single(response.CandidateGroups).DecisionStatus);
        Assert.DoesNotContain(response.ParsedDiagnosis.Entities, e => e.Dimension == "ExclusionContext");
    }


    [Theory]
    [InlineData("与就业有关的其他的问题和住房问题")]
    [InlineData("与就业有关的其他的问题，另有住房问题")]
    [InlineData("住房问题和与就业有关的其他的问题")]
    [InlineData("住房问题，但与就业有关的其他问题")]
    [InlineData("住房问题，并有与就业有关的其他问题")]
    [InlineData("与就业有关的其他问题，否认其他住房问题，另有住房问题")]
    [InlineData("不涉及与住房有关的其他问题，另有住房问题")]
    [InlineData("与就业有关的其他特指问题，另有住房问题")]
    [InlineData("住房问题和与外界环境有关的其他问题和住房问题")]
    [InlineData("其他就业问题和住房问题")]
    [InlineData("其他问题，住房问题")]
    [InlineData("住房问题，其他")]
    [InlineData("不是其他住房问题，另有住房问题")]
    public async Task OtherProblemModifier_DoesNotReachAnUnrelatedHousingMention(string text)
    {
        var response = await MatchAsync(BuildOtherProblemEngine().Engine, text);

        if (text.Contains("其他特指", StringComparison.Ordinal))
            Assert.Contains(response.ParsedDiagnosis.Entities, e => e.CanonicalConceptId == "MOD_OTHER_SPECIFIED");
        Assert.Contains(response.CandidateGroups, c => c.PathEvidence.Any(p => p.SourceIds.Last() == 101));
        Assert.DoesNotContain(response.CandidateGroups.SelectMany(c => c.PathEvidence), p => p.SourceIds.Last() == 102);
    }

    [Theory]
    [InlineData("其他住房问题")]
    [InlineData("与住房有关的其他问题")]
    [InlineData("与住房有关的其他问题和就业问题")]
    [InlineData("与就业有关的其他问题，另有其他住房问题")]
    [InlineData("与住房有关的其他特指问题")]
    [InlineData("就业问题，但与住房有关的其他问题")]
    [InlineData("与就业有关的其他问题，否认其他住房问题，另有其他住房问题")]
    [InlineData("不涉及与住房有关的其他问题，另有其他住房问题")]
    [InlineData("住房其他问题")]
    [InlineData("不是其他住房问题，另有其他住房问题")]
    public async Task OtherProblemModifier_StillAppliesToItsOwnHousingMention(string text)
    {
        var response = await MatchAsync(BuildOtherProblemEngine().Engine, text);

        Assert.Equal("Z59.8", response.CandidateGroups[0].SubcategoryCode);
        Assert.Contains(response.CandidateGroups[0].PathEvidence, p => p.SourceIds.Last() == 102);
    }

    [Theory]
    [InlineData("与外界环境有关的其他问题", 106)]
    [InlineData("与教育有关的其他问题", 108)]
    [InlineData("与社会环境有关的其他问题", 112)]
    [InlineData("其他教育问题", 108)]
    [InlineData("社会的其他环境问题", 112)]
    public async Task OtherProblemModifier_PreservesKnownSingleTopicNec(string text, int leaf)
    {
        var response = await MatchAsync(BuildOtherProblemEngine().Engine, text);

        Assert.Contains(response.CandidateGroups.SelectMany(c => c.PathEvidence), p => p.SourceIds.Last() == leaf);
    }

    [Fact]
    public async Task OtherProblemModifier_PreservesBothScopedTopicsAndIndexedSynonyms()
    {
        var engine = BuildOtherProblemEngine().Engine;
        var joined = await MatchAsync(engine, "与住房和经济情况有关的其他问题");
        var separatelyBound = await MatchAsync(engine, "与住房有关的其他问题和与外界环境有关的其他问题");
        var competing = await MatchAsync(engine, "与就业有关的其他问题，另有其他经济问题，住房问题");

        var joinedPaths = joined.CandidateGroups.SelectMany(c => c.PathEvidence).ToList();
        Assert.Contains(joinedPaths, p => p.SourceIds.Last() == 102);
        Assert.Contains(joinedPaths, p => p.SourceIds.Last() == 104);
        var separatePaths = separatelyBound.CandidateGroups.SelectMany(c => c.PathEvidence).ToList();
        Assert.Contains(separatePaths, p => p.SourceIds.Last() == 102);
        Assert.Contains(separatePaths, p => p.SourceIds.Last() == 106);
        var competingPaths = competing.CandidateGroups.SelectMany(c => c.PathEvidence).ToList();
        Assert.Contains(competingPaths, p => p.SourceIds.Last() == 104);
        Assert.Contains(competingPaths, p => p.SourceIds.Last() == 101);
        Assert.DoesNotContain(competingPaths, p => p.SourceIds.Last() == 102);
    }

    [Fact]
    public async Task OtherProblemModifier_DoesNotCreateAnEmploymentPathWithoutAnIndexedTopic()
    {
        const string text = "与就业有关的其他的问题，具有潜在健康问题";
        var response = await MatchAsync(BuildOtherProblemEngine().Engine, text);

        Assert.Empty(response.CandidateGroups);
    }

    [Theory]
    [InlineData("与就业有关的其他的问题和住房租赁合同租金补贴保障资格登记问题", false)]
    [InlineData("与住房租赁合同租金补贴保障资格登记有关的其他问题", true)]
    [InlineData("其他就业问题和住房租赁合同租金补贴保障资格登记问题", false)]
    public async Task InvertedOtherProblemPath_RequiresTheSameTopicEvidence(string text, bool expectedNec)
    {
        var snapshot = BuildOtherProblemEngine().Snapshot;
        var parsed = await new RuleAndDictionaryDiagnosisParser().ParseAsync(text, null, snapshot, CancellationToken.None);
        var paths = new IndexTreeMatcher().SearchAndExpand([], parsed, snapshot, new MatchingLimitsOptions());

        Assert.Contains(paths, p => p.PathChannel == "InvertedFallback" && p.Nodes[^1].SourceId == 113);
        Assert.Equal(expectedNec, paths.Any(p => p.PathChannel == "InvertedFallback" && p.Nodes[^1].SourceId == 114));
    }



    [Theory]
    [InlineData("不是其他住房租赁合同租金补贴保障资格登记问题，另有就业问题")]
    [InlineData("否认其他住房租赁合同租金补贴保障资格登记问题，另有就业问题")]
    [InlineData("不涉及其他住房租赁合同租金补贴保障资格登记问题，另有就业问题")]
    public async Task InvertedOtherProblemPath_DoesNotRecoverAnExplicitlyDeniedTopic(string text)
    {
        var snapshot = BuildOtherProblemEngine().Snapshot;
        var parsed = await new RuleAndDictionaryDiagnosisParser().ParseAsync(text, null, snapshot, CancellationToken.None);
        var paths = new IndexTreeMatcher().SearchAndExpand([], parsed, snapshot, new MatchingLimitsOptions());

        Assert.DoesNotContain(paths, p => p.Nodes.Any(node => node.SourceId == 113));
    }

    [Fact]
    public async Task BareDisjunctiveOtherProblem_OnlyLeavesHousingForReview()
    {
        var result = await MatchAsync(BuildOtherProblemEngine().Engine, "其他就业或住房问题");

        var group = Assert.Single(result.CandidateGroups);
        Assert.Equal("Z59.9", group.SubcategoryCode);
        Assert.Equal(CandidateDecisionStatus.ConditionalCandidate, group.DecisionStatus);
        Assert.True(result.RequiresManualReview);
    }

    [Theory]
    [InlineData("不是其他住房问题，另有就业问题", false)]
    [InlineData("不是其他住房问题，另有教育问题", true)]
    public async Task ExplicitlyDeniedOtherProblem_DoesNotAffirmItsOrdinaryTopic(
        string text, bool hasIndependentEducation)
    {
        var result = await MatchAsync(BuildOtherProblemEngine().Engine, text);
        var paths = result.CandidateGroups.SelectMany(c => c.PathEvidence).ToList();

        Assert.DoesNotContain(paths, p => p.SourceIds.Contains(101));
        if (hasIndependentEducation)
            Assert.Contains(paths, p => p.SourceIds.Last() == 107);
    }

    [Theory]
    [InlineData("否认其他住房问题，另有其他教育问题", 108)]
    [InlineData("不涉及其他住房问题，另有其他教育问题", 108)]
    [InlineData("否认其他住房问题，另有住房问题", 101)]
    [InlineData("不涉及其他住房问题，另有住房问题", 101)]
    [InlineData("否认其他住房问题，另有其他住房问题", 102)]
    [InlineData("不涉及其他住房问题，另有其他住房问题", 102)]
    [InlineData("不是其他住房问题，另有住房其他问题", 102)]
    [InlineData("否认其他住房问题，另有住房其他问题", 102)]
    [InlineData("不涉及其他住房问题，另有住房其他问题", 102)]
    [InlineData("否认其他住房问题，另有住房其他的问题", 102)]
    public async Task CompleteOtherTopicDenial_DoesNotAffectASeparatePositiveClause(string text, int affirmativeLeaf)
    {
        var result = await MatchAsync(BuildOtherProblemEngine().Engine, text);
        var paths = result.CandidateGroups.SelectMany(c => c.PathEvidence).ToList();

        Assert.Contains(paths, p => p.SourceIds.Last() == affirmativeLeaf);
        if (affirmativeLeaf == 108)
            Assert.DoesNotContain(paths, p => p.SourceIds.Contains(101));
        if (affirmativeLeaf == 101)
            Assert.DoesNotContain(paths, p => p.SourceIds.Last() == 102);
    }

    [Fact]
    public async Task IndependentBareOtherMentions_BothKeepTheirOwnTopics()
    {
        var engine = BuildOtherProblemEngine().Engine;
        var result = await MatchAsync(engine, "其他住房问题和其他教育问题");
        var paths = result.CandidateGroups.SelectMany(c => c.PathEvidence).ToList();

        Assert.Contains(paths, p => p.SourceIds.Last() == 102);
        Assert.Contains(paths, p => p.SourceIds.Last() == 108);
    }


    [Theory]
    [InlineData("其他教育问题或住房问题", 108, 101)]
    [InlineData("其他住房问题或教育问题", 102, 107)]
    [InlineData("教育问题或者住房问题", 107, 101)]
    [InlineData("住房问题或其他教育问题", 101, 108)]
    public async Task CompleteProblemAlternatives_KeepBothIndexedPathsOnlyForReview(string text, int left, int right)
    {
        var result = await MatchAsync(BuildOtherProblemEngine().Engine, text);

        Assert.True(result.RequiresManualReview);
        Assert.Equal(RequestMatchStatus.NeedReview, result.RequestStatus);
        Assert.All(result.CandidateGroups, group => Assert.Equal(CandidateDecisionStatus.ConditionalCandidate, group.DecisionStatus));
        var paths = result.CandidateGroups.SelectMany(c => c.PathEvidence).ToList();
        Assert.Equal(new[] { left, right }.Order().ToArray(), paths.Select(p => p.SourceIds.Last()).Order().ToArray());
    }

    [Theory]
    [InlineData("住房问题或经济问题", "Z59.9", 101, 103)]
    [InlineData("其他住房问题或其他经济问题", "Z59.8", 102, 104)]
    public async Task SameCodeCompleteAlternatives_DoNotBecomeAConfirmedMultiPathMatch(
        string text, string code, int left, int right)
    {
        var result = await MatchAsync(BuildOtherProblemEngine().Engine, text);

        var group = Assert.Single(result.CandidateGroups);
        Assert.Equal(code, group.SubcategoryCode);
        Assert.Equal(CandidateDecisionStatus.ConditionalCandidate, group.DecisionStatus);
        Assert.True(result.RequiresManualReview);
        Assert.Equal(new[] { left, right }, group.PathEvidence.Select(p => p.SourceIds.Last()).Order().ToArray());
        Assert.All(group.PathEvidence, p => Assert.Equal(PathSemanticStatus.Conditional, p.SemanticStatus));
    }

    [Theory]
    [InlineData("其他教育问题或住房问题，另有教育问题", 107, 108)]
    [InlineData("其他教育问题或住房问题，另有其他教育问题", 108, 101)]
    [InlineData("其他教育问题或住房问题，另有教育其他问题", 108, 101)]
    public async Task IndependentAffirmation_DoesNotConfirmADifferentSpecificity(string text, int confirmed, int uncertain)
    {
        var result = await MatchAsync(BuildOtherProblemEngine().Engine, text);
        var paths = result.CandidateGroups.SelectMany(c => c.PathEvidence).ToList();

        Assert.Contains(paths, p => p.SourceIds.Last() == confirmed && p.SemanticStatus == PathSemanticStatus.Valid);
        Assert.Contains(paths, p => p.SourceIds.Last() == uncertain && p.SemanticStatus == PathSemanticStatus.Conditional);
        Assert.Contains(paths, p => p.SourceIds.Last() == 101 && p.SemanticStatus == PathSemanticStatus.Conditional);
        if (confirmed == 108) Assert.DoesNotContain(paths, p => p.SourceIds.Last() == 107);
    }

    [Fact]
    public async Task CompleteProblemAlternatives_ReachTheInvertedPathWithoutInventingASpecificMatch()
    {
        var snapshot = BuildOtherProblemEngine().Snapshot;
        const string text = "其他住房租赁合同租金补贴保障资格登记问题或教育问题";
        var parsed = await new RuleAndDictionaryDiagnosisParser().ParseAsync(text, null, snapshot, CancellationToken.None);
        var paths = new IndexTreeMatcher().SearchAndExpand([], parsed, snapshot, new MatchingLimitsOptions());

        var path = Assert.Single(paths, p => p.PathChannel == "InvertedFallback" && p.Nodes[^1].SourceId == 114);
        Assert.Equal(PathSemanticStatus.Conditional, path.InitialSemanticStatus);
        Assert.Contains(path.ConditionWarnings, w => w.Contains("ProblemAlternativeScope", StringComparison.Ordinal));
        Assert.DoesNotContain(paths, p => p.Nodes[^1].SourceId == 113);
    }

    [Fact]
    public async Task VerifiedWholeProblemTitle_IsNotReinterpretedAsAChoice()
    {
        const string text = "其他教育问题或住房问题";
        var result = await MatchAsync(BuildOtherProblemEngine(withVerifiedAlternativeTitle: true).Engine, text);
        var paths = result.CandidateGroups.SelectMany(c => c.PathEvidence).ToList();

        Assert.Contains(paths, p => p.SourceIds.Last() == 108);
        Assert.DoesNotContain(paths.SelectMany(p => p.ValidationMessages),
            w => w.Contains("ProblemAlternativeScope", StringComparison.Ordinal));
    }


    [Theory]
    [InlineData("住房问题或教育问题，否认经济问题")]
    [InlineData("住房问题或教育问题，不涉及经济问题")]
    [InlineData("住房问题或教育问题，不是经济问题")]
    public async Task CompleteProblemChoice_DoesNotGainAnExactCandidateFromASeparateDenial(string text)
    {
        var result = await MatchAsync(BuildOtherProblemEngine().Engine, text);
        var paths = result.CandidateGroups.SelectMany(group => group.PathEvidence).ToList();

        Assert.Equal(RequestMatchStatus.NeedReview, result.RequestStatus);
        Assert.All(result.CandidateGroups, group => Assert.Equal(CandidateDecisionStatus.ConditionalCandidate, group.DecisionStatus));
        Assert.Equal(new[] { 101, 107 }, paths.Select(p => p.SourceIds.Last()).Order().ToArray());
    }

    [Theory]
    [InlineData("住房问题或教育问题，否认住房问题", 101, 107)]
    [InlineData("住房问题或经济问题，否认经济问题", 101, 103)]
    [InlineData("否认其他住房问题，另有住房问题或教育问题", 101, 107)]
    public async Task CompleteProblemChoice_PreservesAnExplicitlyStatedArmAsConditional(
        string text, int left, int right)
    {
        var result = await MatchAsync(BuildOtherProblemEngine().Engine, text);
        var paths = result.CandidateGroups.SelectMany(group => group.PathEvidence).ToList();

        Assert.Equal(RequestMatchStatus.NeedReview, result.RequestStatus);
        Assert.Equal(new[] { left, right }.Order().ToArray(), paths.Select(p => p.SourceIds.Last()).Order().ToArray());
        Assert.All(paths, path => Assert.Equal(PathSemanticStatus.Conditional, path.SemanticStatus));
    }

    [Theory]
    [InlineData("住房问题或教育问题，否认经济问题，另有经济问题", PathSemanticStatus.Conditional)]
    [InlineData("住房问题，否认经济问题", PathSemanticStatus.Valid)]
    public async Task ChoiceDenial_RequiresAChoiceAndNoIndependentAffirmation(
        string text, PathSemanticStatus housingStatus)
    {
        var result = await MatchAsync(BuildOtherProblemEngine().Engine, text);
        var paths = result.CandidateGroups.SelectMany(group => group.PathEvidence).ToList();

        Assert.Contains(paths, p => p.SourceIds.Last() == 103 && p.SemanticStatus == PathSemanticStatus.Valid);
        Assert.Contains(paths, p => p.SourceIds.Last() == 101 && p.SemanticStatus == housingStatus);
    }

    [Theory]
    [InlineData("住房问题或住房问题", "Z59.9")]
    [InlineData("其他住房问题或其他住房问题", "Z59.8")]
    public async Task IdenticalCompleteAlternatives_DoNotCreateUncertainty(string text, string code)
    {
        var result = await MatchAsync(BuildOtherProblemEngine().Engine, text);

        var group = Assert.Single(result.CandidateGroups);
        Assert.Equal(code, group.SubcategoryCode);
        Assert.Equal(CandidateDecisionStatus.ExactPathMatch, group.DecisionStatus);
    }

    [Fact]
    public async Task SameTopicWithDifferentSpecificity_IsStillAChoice()
    {
        var result = await MatchAsync(BuildOtherProblemEngine().Engine, "住房问题或其他住房问题");

        var paths = result.CandidateGroups.SelectMany(group => group.PathEvidence).ToList();
        Assert.Equal(new[] { 101, 102 }, paths.Select(p => p.SourceIds.Last()).Order().ToArray());
        Assert.All(paths, path => Assert.Equal(PathSemanticStatus.Conditional, path.SemanticStatus));
    }

    [Fact]
    public async Task ChoiceDenial_CannotBeRecoveredAsAnUnrelatedInvertedPath()
    {
        var snapshot = BuildOtherProblemEngine().Snapshot;
        const string text = "住房问题或教育问题，否认住房租赁合同租金补贴保障资格登记问题";
        var parsed = await new RuleAndDictionaryDiagnosisParser().ParseAsync(text, null, snapshot, CancellationToken.None);
        var paths = new IndexTreeMatcher().SearchAndExpand([], parsed, snapshot, new MatchingLimitsOptions());

        Assert.DoesNotContain(paths, p => p.Nodes.Any(n => n.SourceId == 113));
    }

    private sealed class SyntheticStrategy(string core, string leaf, bool direct = false) : IMatchingStrategy
    {
        public string StrategyCode => "COMMON_ICD";

        public Task<StrategyExecutionResult> ExecuteAsync(DiagnosisParseResult parseResult,
            IcdKnowledgeSnapshot snapshot, MatchOptionsDto options, CancellationToken ct)
        {
            if (parseResult.NormalizedText != core)
                return Task.FromResult(new StrategyExecutionResult(StrategyCode, [], [], [], [], []));

            const string code = "Z59.0";
            const string category = "Z59";
            var node = new PathNodeStep(5, 0, 0, leaf, null, code, IndexNodeType.CodeTerminal, []);
            var semantic = direct ? PathSemanticStatus.Valid : PathSemanticStatus.Conditional;
            var status = direct ? CandidateDecisionStatus.ExactPathMatch : CandidateDecisionStatus.ConditionalCandidate;
            var path = new IndexMatchPath("synthetic-path", "居住", [node], [], [], code, null, false,
                false, category, [], [], false, semantic, direct ? "PrimaryDirect" : "InvertedFallback");
            var group = new SubcategoryCandidateGroup(code, null, false, false, category,
                status, [new(path, semantic, [])],
                [], [], new(RuleValidationStatus.Passed, [], []), new(false, "NONE", null, null),
                [], direct ? 1 : 2, false, 1, 1, 0.5m, 0m);
            return Task.FromResult(new StrategyExecutionResult(StrategyCode, [group], [], [], [], []));
        }
    }

    private static Task<MatchResponseDto> MatchAsync(ICDMatchingOrchestrator engine, string text)
        => engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);

    private static ICDMatchingOrchestrator BuildEngine(string coreCode = "Z56.5", bool withFullTextMatch = false,
        IStrategyRouter? router = null, bool withAdjustmentIndex = false, bool withNativeNoTerm = false)
    {
        var root = MakeNode(1, 0, 0, "职业处境", null);
        var child = MakeNode(2, 1, 1, Core, coreCode);
        var nodes = new Dictionary<int, IndexNodeRuntime> { [1] = root, [2] = child };
        var exact = new Dictionary<string, int>(StringComparer.Ordinal) { [Core] = 2 };
        if (withFullTextMatch)
        {
            nodes[3] = MakeNode(3, 0, 0, ShortWrapper, "Z62.4");
            exact[ShortWrapper] = 3;
        }

        var children = new Dictionary<int, ImmutableArray<IndexNodeRuntime>> { [1] = [child] };
        var roots = new Dictionary<string, ImmutableArray<IndexNodeRuntime>>(StringComparer.Ordinal);
        var invertedNodes = new Dictionary<int, InvertedIndexNodeEntry>();
        var bigrams = new Dictionary<string, List<int>>(StringComparer.Ordinal);
        if (withAdjustmentIndex)
        {
            var issue = MakeNode(10, 0, 0, "问题", null);
            var adjustment = MakeNode(11, 10, 1, "适应", null);
            var homeless = MakeNode(16, 0, 0, "无家可归", "Z59.0");
            var homelessIssue = MakeNode(17, 10, 1, "无家可归", "Z59.0");
            IndexNodeRuntime[] events =
            [
                MakeNode(12, 11, 2, "换工作", "Z56.1"),
                MakeNode(13, 11, 2, "生活周期转换", "Z60.0"),
                MakeNode(14, 11, 2, "退休", "Z60.0"),
                MakeNode(15, 11, 2, "养老者", "Z60.0")
            ];
            nodes.Add(issue.SourceId, issue);
            nodes.Add(adjustment.SourceId, adjustment);
            nodes.Add(homeless.SourceId, homeless);
            nodes.Add(homelessIssue.SourceId, homelessIssue);
            children.Add(issue.SourceId, [adjustment, homelessIssue]);
            children.Add(adjustment.SourceId, [.. events]);
            roots.Add(issue.CleanNameZh, [issue]);
            roots.Add(homeless.CleanNameZh, [homeless]);
            if (withNativeNoTerm)
            {
                var native = MakeNode(18, 10, 1, "无换工作", "Z56.5");
                nodes.Add(native.SourceId, native);
                children[issue.SourceId] = [.. children[issue.SourceId], native];
                invertedNodes.Add(native.SourceId, new(native.SourceId, native.Level, "问题 无换工作",
                    "问题无换工作".Distinct().ToImmutableArray(), issue.CleanNameZh));
                bigrams.Add("无换", [native.SourceId]);
            }
            foreach (var item in events)
            {
                nodes.Add(item.SourceId, item);
                string[] parts = ["问题", "适应", "适应对", item.CleanNameZh];
                invertedNodes.Add(item.SourceId, new(item.SourceId, item.Level, string.Join(" ", parts),
                    parts.SelectMany(s => s).Distinct().ToImmutableArray(), issue.CleanNameZh));
                foreach (var key in parts.SelectMany(s =>
                    Enumerable.Range(0, s.Length - 1).Select(i => s.Substring(i, 2))).Distinct())
                {
                    if (!bigrams.TryGetValue(key, out var postings)) bigrams.Add(key, postings = []);
                    postings.Add(item.SourceId);
                }
            }
        }

        var snapshot = new IcdKnowledgeSnapshot
        {
            CommonIndexVersionId = 1,
            CommonIndexVersionCode = "SYNTHETIC",
            ClinicalV2VersionId = null,
            ClinicalV2VersionCode = "NONE",
            TermDictVersionCode = "NONE",
            RuleSetVersionCode = "NONE",
            LoadedAtUtc = DateTime.UnixEpoch,
            NodesBySourceId = nodes.ToFrozenDictionary(),
            ChildrenByParentId = children.ToFrozenDictionary(),
            RootNodesByTerm = roots.ToFrozenDictionary(StringComparer.Ordinal),
            BigramToCodedNodeIds = bigrams.ToFrozenDictionary(x => x.Key, x => x.Value.ToImmutableArray(), StringComparer.Ordinal),
            CodedNodesForInverted = invertedNodes.ToFrozenDictionary(),
            VerifiedExpressionNodes = exact.ToFrozenDictionary(StringComparer.Ordinal),
            RedirectEdgesBySourceId = FrozenDictionary<int, ImmutableArray<RedirectEdgeRuntime>>.Empty,
            SemanticTagsBySourceId = FrozenDictionary<int, ImmutableArray<NodeSemanticTagRuntime>>.Empty,
            ClinicalBySubcategory = FrozenDictionary<string, ImmutableArray<ClinicalCodeRuntime>>.Empty,
            ClinicalByCategory3 = FrozenDictionary<string, ImmutableArray<ClinicalCodeRuntime>>.Empty,
            ActiveRules = []
        };
        var common = new CommonIcdStrategy(new LeadTermGenerator(), new IndexTreeMatcher(),
            new PathSemanticValidator(), new ClassificationRuleValidator(), new ClinicalCodeDrillDownService(),
            new CandidateRanker(), Options.Create(new MatchingLimitsOptions()));
        return new ICDMatchingOrchestrator(new FixedSnapshotProvider(snapshot),
            new RuleAndDictionaryDiagnosisParser(), router ?? new StrategyRouter(new[] { common }));
    }


    private static (ICDMatchingOrchestrator Engine, IcdKnowledgeSnapshot Snapshot) BuildOtherProblemEngine(bool withVerifiedAlternativeTitle = false)
    {
        var root = MakeNode(100, 0, 0, "问题", null) with
        {
            OriginalNameZh = "问题(有关的)(具有)",
            OriginalNameEn = "Problem (related to) (with)",
            NonEssentialModifiers = ["有关的", "具有"]
        };
        var nodes = new Dictionary<int, IndexNodeRuntime> { [root.SourceId] = root };
        var children = new Dictionary<int, ImmutableArray<IndexNodeRuntime>>();
        var rootChildren = new List<IndexNodeRuntime>();
        var terms = new List<string>();

        IndexNodeRuntime AddTopic(int id, IndexNodeRuntime parent, string name, string standard, string other, string? alias = null)
        {
            var topic = MakeNode(id, parent.SourceId, parent.Level + 1, name, standard) with
            {
                NodeType = IndexNodeType.Modifier,
                IsLeaf = false,
                BracketSynonyms = alias is null ? [] : [alias]
            };
            var nec = MakeNode(id + 1, topic.SourceId, topic.Level + 1, "特指的", other) with
            {
                OriginalNameZh = "特指的 NEC",
                HasNec = true
            };
            nodes.Add(topic.SourceId, topic);
            nodes.Add(nec.SourceId, nec);
            children.Add(topic.SourceId, [nec]);
            if (parent.SourceId == root.SourceId) rootChildren.Add(topic);
            else children.Add(parent.SourceId, [topic]);
            terms.Add(name);
            if (alias is not null) terms.Add(alias);
            return topic;
        }

        AddTopic(101, root, "住房", "Z59.9", "Z59.8");
        AddTopic(103, root, "财政", "Z59.9", "Z59.8", "经济");
        AddTopic(105, root, "外界环境", "Z58.9", "Z58.8");
        AddTopic(107, root, "教育", "Z55.9", "Z55.8");
        var social = MakeNode(110, root.SourceId, 1, "社会", null);
        nodes.Add(social.SourceId, social);
        rootChildren.Add(social);
        terms.Add("社会");
        AddTopic(111, social, "环境", "Z60.9", "Z60.8");

        // Long ordinary topic exposes the real 2-gram fallback despite an unrelated outer phrase.
        var longTopic = AddTopic(113, root, "住房租赁合同租金补贴保障资格登记", "Z59.9", "Z59.8");
        children.Add(root.SourceId, [.. rootChildren]);
        string[] parts = ["问题", longTopic.CleanNameZh];
        var invertedTerms = parts.SelectMany(s => Enumerable.Range(0, s.Length - 1)
            .Select(i => s.Substring(i, 2))).Distinct();
        var pathText = string.Join(" ", parts);
        var pathChars = parts.SelectMany(s => s).Distinct().ToImmutableArray();

        var snapshot = new IcdKnowledgeSnapshot
        {
            CommonIndexVersionId = 1,
            CommonIndexVersionCode = "SYNTHETIC",
            ClinicalV2VersionId = null,
            ClinicalV2VersionCode = "NONE",
            TermDictVersionCode = "NONE",
            RuleSetVersionCode = "NONE",
            LoadedAtUtc = DateTime.UnixEpoch,
            NodesBySourceId = nodes.ToFrozenDictionary(),
            ChildrenByParentId = children.ToFrozenDictionary(),
            RootNodesByTerm = new Dictionary<string, ImmutableArray<IndexNodeRuntime>> { ["问题"] = [root] }.ToFrozenDictionary(),
            SubtreeModifierTermsByRootId = new Dictionary<int, FrozenSet<string>>
                { [root.SourceId] = terms.ToFrozenSet(StringComparer.Ordinal) }.ToFrozenDictionary(),
            BigramToCodedNodeIds = invertedTerms.ToFrozenDictionary(s => s, _ => ImmutableArray.Create(113, 114)),
            CodedNodesForInverted = new Dictionary<int, InvertedIndexNodeEntry>
            {
                [113] = new(113, 1, pathText, pathChars, "问题"),
                [114] = new(114, 2, pathText, pathChars, "问题")
            }.ToFrozenDictionary(),
            VerifiedExpressionNodes = withVerifiedAlternativeTitle
                ? new Dictionary<string, int> { ["其他教育问题或住房问题"] = 108 }.ToFrozenDictionary()
                : FrozenDictionary<string, int>.Empty,
            RedirectEdgesBySourceId = FrozenDictionary<int, ImmutableArray<RedirectEdgeRuntime>>.Empty,
            SemanticTagsBySourceId = FrozenDictionary<int, ImmutableArray<NodeSemanticTagRuntime>>.Empty,
            ClinicalBySubcategory = FrozenDictionary<string, ImmutableArray<ClinicalCodeRuntime>>.Empty,
            ClinicalByCategory3 = FrozenDictionary<string, ImmutableArray<ClinicalCodeRuntime>>.Empty,
            ActiveRules = []
        };
        var common = new CommonIcdStrategy(new LeadTermGenerator(), new IndexTreeMatcher(),
            new PathSemanticValidator(), new ClassificationRuleValidator(), new ClinicalCodeDrillDownService(),
            new CandidateRanker(), Options.Create(new MatchingLimitsOptions()));
        return (new ICDMatchingOrchestrator(new FixedSnapshotProvider(snapshot),
            new RuleAndDictionaryDiagnosisParser(), new StrategyRouter([common])), snapshot);
    }

    private static IndexNodeRuntime MakeNode(int id, int parent, int level, string name, string? code) =>
        new(id, parent, level, name, null, name, null, [], [], code,
            level == 0 ? IndexNodeType.LeadTerm : code is null ? IndexNodeType.Modifier : IndexNodeType.CodeTerminal,
            RedirectType.None, null, false, false, code is not null, "Normal",
            code is null ? [] : [new(1, code, IcdCodeForm.Single, code, null, code[..3], code, false)]);

    private sealed class FixedSnapshotProvider(IcdKnowledgeSnapshot snapshot) : IKnowledgeSnapshotProvider
    {
        public IcdKnowledgeSnapshot Current { get; } = snapshot;
        public bool IsLoaded => true;
        public Task ReloadAsync(CancellationToken ct) => Task.CompletedTask;
    }
}

