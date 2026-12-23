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
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Options;

namespace ICD.Engine.IntegrationTests;

public sealed class VolumeOneTabularReviewTests
{
    private const string Channel = "VolumeOneTabularReview";
    private const string Tail = "，具有潜在健康问题";
    private const string Residence = "与在公共机构居住有关" + Tail;

    [Theory]
    [InlineData("与换工作有关", "Z56.1", 504)]
    [InlineData("与在公共机构居住有关", "Z59.3", 542)]
    [InlineData("与感觉成为不良歧视和迫害的目标有关", "Z60.5", 565)]
    [InlineData("与童年时其他消极生活事件有关", "Z61.8", 586)]
    [InlineData("与就业有关的其他和未特指的问题", "Z56.7", 511)]
    [InlineData("职业性暴露于未特指的危险因素", "Z57.9", 523)]
    public async Task SourceFormalTitleProducesOnlyAnAttributedReview(string title, string code, int row)
    {
        var text = title + Tail;
        var result = await MatchAsync(BuildEngine(), text);

        Assert.Equal("COMMON_ICD", result.StrategyCode);
        Assert.Equal(text, result.Input);
        Assert.Equal(text, result.ParsedDiagnosis.OriginalText);
        Assert.Equal(RequestMatchStatus.NeedReview, result.RequestStatus);
        Assert.True(result.RequiresManualReview);
        var group = Assert.Single(result.CandidateGroups);
        Assert.Equal(code, group.SubcategoryCode);
        Assert.Equal(CandidateDecisionStatus.ConditionalCandidate, group.DecisionStatus);
        Assert.Equal(RuleValidationStatus.ManualReviewRequired, group.RuleValidation.Status);
        Assert.Null(group.SecondaryCode);
        Assert.False(group.IsDaggerStar);
        Assert.Null(group.DaggerStarPair);
        Assert.Empty(group.ClinicalV2Candidates);
        Assert.Equal(0m, group.ConfidenceVector.LeadTermConfidence);
        Assert.Equal(0m, group.ConfidenceVector.PathMatchConfidence);
        Assert.Equal(0m, group.ConfidenceVector.ClinicalDrillDownConfidence);
        Assert.Null(result.InfectionReview);
        var evidence = Assert.Single(group.PathEvidence);
        Assert.Equal(Channel, evidence.PathChannel);
        Assert.Equal(PathSemanticStatus.Conditional, evidence.SemanticStatus);
        Assert.Equal(title, evidence.LeadTerm);
        Assert.Empty(evidence.SourceIds);
        Assert.Empty(evidence.PathNames);
        Assert.Empty(evidence.ConsumedTokens);
        Assert.Empty(evidence.RedirectChain);
        Assert.Contains(result.ManualReviewItems, x => x.Contains($"ZZZ!B{row}") && x.Contains($"A{row}") &&
            x.Contains("e45f8f80260cc6ee58668f6b96d4cf5d845e798c8366f31da7eab0763922caec"));
    }

    [Fact]
    public async Task AsciiCommaIsEquivalentOnlyAtTheFixedWrapperBoundary()
    {
        var result = await MatchAsync(BuildEngine(), "与在公共机构居住有关,具有潜在健康问题");

        var evidence = Assert.Single(Assert.Single(result.CandidateGroups).PathEvidence);
        Assert.Equal(Channel, evidence.PathChannel);
        Assert.Equal("与在公共机构居住有关,具有潜在健康问题", result.Input);
    }

    [Theory]
    [InlineData("与在公共机构居住有关")]
    [InlineData("与在公共机构居住有关的问题")]
    [InlineData("在公共机构居住")]
    [InlineData("否认" + Residence)]
    [InlineData("不涉及" + Residence)]
    [InlineData("与未在公共机构居住有关" + Tail)]
    [InlineData("与在公共机构居住无关" + Tail)]
    [InlineData("与在公共机构居住有关，另有发热" + Tail)]
    [InlineData("与在公共机构居住有关，具有潜在健康问题。")]
    [InlineData("与在公共机构居住有关；具有潜在健康问题")]
    [InlineData(" " + Residence)]
    [InlineData(Residence + " ")]
    [InlineData(Residence + "（仅去年）")]
    [InlineData("与在公共机构居住有关，具有潜在健康问题\n另有住房问题")]
    [InlineData("与就业有关的其他的问题" + Tail)]
    [InlineData("与就业有关的问题" + Tail)]
    [InlineData("与童年时的消极生活事件有关" + Tail)]
    [InlineData("接触粉尘" + Tail)]
    [InlineData("住校者" + Tail)]
    [InlineData("职业性暴露于(农业性)固体、液体、气体或蒸气" + Tail)]
    [InlineData("与教育和文化素养有关的其他问题" + Tail)]
    public async Task CloseTitleAndContextVariationsCannotUseTabularSource(string text)
    {
        var result = await MatchAsync(BuildEngine(), text);

        Assert.DoesNotContain(result.CandidateGroups.SelectMany(c => c.PathEvidence), p => p.PathChannel == Channel);
    }

    [Theory]
    [InlineData("与无家可归有关" + Tail, "Z59.0", 2)]
    [InlineData("为住在公共机构者提供健康服务", "Z59.3", 5)]
    [InlineData("为公共机构居住者提供医疗咨询", "Z59.3", 8)]
    public async Task ActualIndexEvidenceKeepsItsPathsAndCertainty(string text, string code, int leaf)
    {
        var result = await MatchAsync(BuildEngine(), text);

        Assert.Equal(RequestMatchStatus.Success, result.RequestStatus);
        var group = Assert.Single(result.CandidateGroups);
        Assert.Equal(code, group.SubcategoryCode);
        Assert.Contains(group.PathEvidence, p => p.SourceIds.Contains(leaf) && p.SemanticStatus == PathSemanticStatus.Valid);
        Assert.DoesNotContain(group.PathEvidence, p => p.PathChannel == Channel);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OrdinaryCandidatesOfAnotherCodeHavePriorityWhetherOriginalOrCore(bool onlyOnCore)
    {
        var engine = BuildEngine(new TestStrategy(onlyOnCore, CandidateDecisionStatus.ExactPathMatch));
        var result = await MatchAsync(engine, Residence);

        var group = Assert.Single(result.CandidateGroups);
        Assert.Equal("Z59.9", group.SubcategoryCode);
        Assert.Contains(group.PathEvidence, p => p.PathChannel == "PrimaryDirect");
        Assert.DoesNotContain(group.PathEvidence, p => p.PathChannel == Channel);
    }

    [Theory]
    [InlineData(false, CandidateDecisionStatus.RejectedByRule)]
    [InlineData(true, CandidateDecisionStatus.RejectedByRule)]
    [InlineData(false, CandidateDecisionStatus.SemanticConflict)]
    [InlineData(true, CandidateDecisionStatus.SemanticConflict)]
    public async Task ExistingReviewConflictsDoNotGetATabularAlternative(bool onlyOnCore, CandidateDecisionStatus status)
    {
        var result = await MatchAsync(BuildEngine(new TestStrategy(onlyOnCore, status)), Residence);
        Assert.DoesNotContain(result.CandidateGroups.SelectMany(c => c.PathEvidence), p => p.PathChannel == Channel);
    }


    [Fact]
    public async Task DiscardedOutOfBandWeakInvertedRetryIsNotUsedAsEvidence()
    {
        var strategy = new TestStrategy(true, CandidateDecisionStatus.ConditionalCandidate,
            code: "Z10.1", inverted: true);
        var result = await MatchAsync(BuildEngine(strategy), Residence);

        var group = Assert.Single(result.CandidateGroups);
        Assert.Equal("Z59.3", group.SubcategoryCode);
        Assert.Equal(Channel, Assert.Single(group.PathEvidence).PathChannel);
    }

    [Fact]
    public async Task DiscardedOutOfBandSpecificIndexedRetryBlocksTabularFallback()
    {
        var strategy = new TestStrategy(true, CandidateDecisionStatus.ExactPathMatch, code: "Z10.1");
        var result = await MatchAsync(BuildEngine(strategy), Residence);

        Assert.Equal(RequestMatchStatus.NoMatch, result.RequestStatus);
        Assert.Empty(result.CandidateGroups);
    }

    [Fact]
    public async Task HiddenClassificationRejectionIsNotBypassedByAFirstVolumeTitle()
    {
        var engine = BuildEngine(withRejectedFullTextPath: true);
        var includeRejected = new MatchOptionsDto(IncludeRejected: true);
        var visible = await engine.MatchAsync(new MatchRequestDto(Residence, Options: includeRejected),
            CancellationToken.None);
        var result = await MatchAsync(engine, Residence);

        Assert.Equal(CandidateDecisionStatus.RejectedByRule, Assert.Single(visible.CandidateGroups).DecisionStatus);
        Assert.Equal(RequestMatchStatus.NoMatch, result.RequestStatus);
        Assert.Empty(result.CandidateGroups);
    }


    [Fact]
    public void MissingResourceDoesNotEnableThePilot()
    {
        Assert.Equal(0, ReadHeadingCount(null));
    }

    [Theory]
    [InlineData("wrong-version")]
    [InlineData("truncated")]
    [InlineData("duplicate-title")]
    [InlineData("multiple-codes")]
    public void InvalidTitleCatalogIsRejectedAsAWhole(string damage)
    {
        using var source = typeof(VolumeOneTabularReview).Assembly.GetManifestResourceStream("VolumeOneTabularTitles.tsv");
        Assert.NotNull(source);
        using var reader = new StreamReader(source);
        var content = reader.ReadToEnd();
        Assert.Equal(65, ReadHeadingCount(content));
        var lines = content.Split('\n');
        var fields = lines[6].Split('\t');
        Assert.Equal(3, fields.Length);
        switch (damage)
        {
            case "wrong-version":
                lines[2] = "SHA256\t" + new string('0', 64);
                break;
            case "truncated":
                lines[^2] = "";
                break;
            case "duplicate-title":
                fields[2] = lines[5].Split('\t')[2];
                lines[6] = string.Join('\t', fields);
                break;
            case "multiple-codes":
                fields[1] += "+Z10.1";
                lines[6] = string.Join('\t', fields);
                break;
        }

        Assert.Equal(0, ReadHeadingCount(string.Join('\n', lines)));
    }

    private static int ReadHeadingCount(string? content)
    {
        using var reader = content == null ? null : new StringReader(content);
        var read = typeof(VolumeOneTabularReview).GetMethod("ReadHeadings",
            System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(read);
        var rows = Assert.IsAssignableFrom<System.Collections.IEnumerable>(read.Invoke(null, [reader]));
        return rows.Cast<object>().Count();
    }


    [Theory]
    [InlineData(true, """{"rejectCode":"Z59.3"}""")]
    [InlineData(false, """{"rejectCode":"Z59.3"}""")]
    [InlineData(true, """{"setRuleStatus":"RulePending"}""")]
    [InlineData(true, "[")]
    [InlineData(true, "[]")]
    public async Task ActiveRuleVetoesTheTabularCodeEvenWhenOrdinaryMatchingHasNoCandidate(bool requireRules, string ruleAction)
    {
        var engine = BuildEngine(tabularRuleAction: ruleAction);
        var result = await engine.MatchAsync(new MatchRequestDto(Residence,
            Options: new MatchOptionsDto(RequireRuleValidation: requireRules)), CancellationToken.None);

        Assert.Equal(RequestMatchStatus.NoMatch, result.RequestStatus);
        Assert.Empty(result.CandidateGroups);
        Assert.Empty(result.ManualReviewItems);
    }

    [Fact]
    public async Task RuleAboutAnotherCodeDoesNotUpgradeOrBlockTheTitleReview()
    {
        var engine = BuildEngine(tabularRuleAction: """{"rejectCode":"Z59.3"}""");
        var result = await MatchAsync(engine, "与换工作有关" + Tail);

        var candidate = Assert.Single(result.CandidateGroups);
        Assert.Equal("Z56.1", candidate.SubcategoryCode);
        Assert.Equal(CandidateDecisionStatus.ConditionalCandidate, candidate.DecisionStatus);
        Assert.Equal(RuleValidationStatus.ManualReviewRequired, candidate.RuleValidation.Status);
    }

    [Fact]
    public async Task MissingRuleServiceDisablesOnlyTheTitlePilot()
    {
        var engine = BuildEngine(withRuleService: false);
        var textMatch = await MatchAsync(engine, Residence);
        var pathMatch = await MatchAsync(engine, "为住在公共机构者提供健康服务");

        Assert.Equal(RequestMatchStatus.NoMatch, textMatch.RequestStatus);
        Assert.Empty(textMatch.CandidateGroups);
        Assert.Equal(RequestMatchStatus.Success, pathMatch.RequestStatus);
        Assert.Contains(Assert.Single(pathMatch.CandidateGroups).PathEvidence, p => p.SourceIds.Contains(5));
    }

    private static Task<MatchResponseDto> MatchAsync(ICDMatchingOrchestrator engine, string text) =>
        engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);

    private static ICDMatchingOrchestrator BuildEngine(IMatchingStrategy? strategy = null,
        bool withRejectedFullTextPath = false, string? tabularRuleAction = null, bool withRuleService = true)
    {
        IndexNodeRuntime[] nodes =
        [
            Node(1, 0, 0, "问题", optional: ["有关", "具有"]),
            Node(2, 1, 1, "无家可归", "Z59.0"),
            Node(3, 0, 0, "健康"),
            Node(4, 3, 1, "服务"),
            Node(5, 4, 2, "住在公共机构者", "Z59.3"),
            Node(6, 0, 0, "咨询", "Z71.9"),
            Node(7, 6, 1, "医疗", "Z71.9"),
            Node(8, 7, 2, "公共机构居住者", "Z59.3")
        ];
        var snapshot = new IcdKnowledgeSnapshot
        {
            CommonIndexVersionId = 1, CommonIndexVersionCode = "SYNTHETIC",
            ClinicalV2VersionId = null, ClinicalV2VersionCode = "NONE", 
            TermDictVersionCode = "NONE", RuleSetVersionCode = "NONE", LoadedAtUtc = DateTime.UnixEpoch,
            NodesBySourceId = nodes.ToFrozenDictionary(n => n.SourceId),
            ChildrenByParentId = nodes.Where(n => n.Level > 0).GroupBy(n => n.ParentSourceId)
                .ToFrozenDictionary(g => g.Key, g => g.ToImmutableArray()),
            RootNodesByTerm = nodes.Where(n => n.Level == 0)
                .ToFrozenDictionary(n => n.CleanNameZh, n => ImmutableArray.Create(n)),
            SubtreeModifierTermsByRootId = new Dictionary<int, FrozenSet<string>>
            {
                [1] = new[] { "无家可归", "有关" }.ToFrozenSet(StringComparer.Ordinal),
                [3] = new[] { "服务", "住在公共机构者" }.ToFrozenSet(StringComparer.Ordinal),
                [6] = new[] { "医疗", "公共机构居住者" }.ToFrozenSet(StringComparer.Ordinal)
            }.ToFrozenDictionary(),
            RedirectEdgesBySourceId = FrozenDictionary<int, ImmutableArray<RedirectEdgeRuntime>>.Empty,
            SemanticTagsBySourceId = FrozenDictionary<int, ImmutableArray<NodeSemanticTagRuntime>>.Empty,
            ClinicalBySubcategory = FrozenDictionary<string, ImmutableArray<ClinicalCodeRuntime>>.Empty,
            ClinicalByCategory3 = FrozenDictionary<string, ImmutableArray<ClinicalCodeRuntime>>.Empty,
            VerifiedExpressionNodes = withRejectedFullTextPath
                ? new Dictionary<string, int> { [Residence.Replace('，', ',')] = 5 }.ToFrozenDictionary()
                : FrozenDictionary<string, int>.Empty,
            ActiveRules = withRejectedFullTextPath ?
                [new("SYNTH-REJECT-INDEX", "测试拒绝优先", "Excludes1", "Z59.3",
                    """{"hasCode":"Z59.3"}""", """{"rejectCode":"Z59.3"}""", 1, "synthetic")] :
                tabularRuleAction != null ?
                [new("SYNTH-TABULAR-VETO", "只核验首卷候选及原文", "Excludes1", "Z59.3",
                    """{"all":[{"hasCode":"Z59.3"},{"hasEntity":{"dimension":"CoreDisease","valueIn":["问题"]}}]}""",
                    tabularRuleAction, 1, "synthetic")] : []
        };
        var validator = new ClassificationRuleValidator();
        var common = strategy ?? new CommonIcdStrategy(new LeadTermGenerator(), new IndexTreeMatcher(),
            new PathSemanticValidator(), validator, new ClinicalCodeDrillDownService(),
            new CandidateRanker(), Options.Create(new MatchingLimitsOptions()));
        var services = new ServiceCollection()
            .AddSingleton<IKnowledgeSnapshotProvider>(new SnapshotProvider(snapshot))
            .AddSingleton<IDiagnosisParserPipeline, RuleAndDictionaryDiagnosisParser>()
            .AddSingleton<IStrategyRouter>(new StrategyRouter([common]))
            .AddSingleton<IMatchAuditRepository, NoAudit>()
            .AddSingleton<ICDMatchingOrchestrator>();
        if (withRuleService)
            services.AddSingleton<IClassificationRuleValidator>(validator);
        using var provider = services.BuildServiceProvider();
        return provider.GetRequiredService<ICDMatchingOrchestrator>();
    }

    private static IndexNodeRuntime Node(int id, int parent, int level, string name,
        string? code = null, ImmutableArray<string> optional = default) =>
        new(id, parent, level, name, null, name, null, optional.IsDefault ? [] : optional, [], code,
            level == 0 ? IndexNodeType.LeadTerm : code is null ? IndexNodeType.Modifier : IndexNodeType.CodeTerminal,
            RedirectType.None, null, false, false, code is not null, "Normal",
            code is null ? [] : [new(1, code, IcdCodeForm.Single, code, null, code[..3], code, false)]);

    private sealed class TestStrategy(bool onlyOnCore, CandidateDecisionStatus status, string code = "Z59.9", bool inverted = false) : IMatchingStrategy
    {
        public string StrategyCode => "COMMON_ICD";

        public Task<StrategyExecutionResult> ExecuteAsync(DiagnosisParseResult parse, IcdKnowledgeSnapshot snapshot,
            MatchOptionsDto options, CancellationToken ct)
        {
            var isTarget = parse.NormalizedText == (onlyOnCore ? "在公共机构居住" : "与在公共机构居住有关,具有潜在健康问题");
            if (!isTarget) return Task.FromResult(new StrategyExecutionResult(StrategyCode, [], [], [], [], []));


            var category = code[..3];
            var semantic = inverted ? PathSemanticStatus.Conditional : PathSemanticStatus.Valid;
            string[] terms = inverted ? [] : ["住房"];
            var leaf = new PathNodeStep(2, 1, 1, inverted ? "无家可归" : "住房", null, code,
                IndexNodeType.CodeTerminal, terms);
            var path = new IndexMatchPath("ordinary-strategy-result", "住房", [leaf], [], [], code, null,
                false, false, category, terms, [], false, semantic, inverted ? "InvertedFallback" : "PrimaryDirect");
            var group = new SubcategoryCandidateGroup(code, null, false, false, category, status,
                [new(path, semantic, [])], [], [], new(RuleValidationStatus.Passed, [], []),
                new(false, "NONE", null, null), [], inverted ? 3 : 1, false, terms.Length, 1, 1m, 0m);
            return Task.FromResult(new StrategyExecutionResult(StrategyCode, [group], [], [], [], []));
        }
    }

    private sealed class NoAudit : IMatchAuditRepository
    {
        public Task SaveAuditAsync(MatchResponseDto response, CancellationToken ct) => Task.CompletedTask;
        public Task<MatchResponseDto?> GetAuditByIdAsync(Guid matchId, CancellationToken ct) =>
            Task.FromResult<MatchResponseDto?>(null);
    }

    private sealed class SnapshotProvider(IcdKnowledgeSnapshot snapshot) : IKnowledgeSnapshotProvider
    {
        public IcdKnowledgeSnapshot Current => snapshot;
        public bool IsLoaded => true;
        public Task ReloadAsync(CancellationToken ct) => Task.CompletedTask;
    }
}

