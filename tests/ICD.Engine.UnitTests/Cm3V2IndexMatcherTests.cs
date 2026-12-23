using System.Collections.Frozen;
using System.Collections.Immutable;
using FluentAssertions;
using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Application.Cm3.Options;
using ICD.Engine.Domain.Cm3.Models;
using ICD.Engine.Infrastructure.Cm3.Snapshot;
using ICD.Engine.Infrastructure.Cm3.Terminology;
using ICD.Engine.Matching.Cm3;
using ICD.Engine.Matching.Cm3.CodeExpression;
using ICD.Engine.Matching.Cm3.ReferralGraph;
using Microsoft.Extensions.Options;

namespace ICD.Engine.UnitTests;

public sealed class Cm3V2IndexMatcherTests
{
    private static readonly Lazy<Cm3KnowledgeSnapshot> RealSnapshot = new(() =>
        new FileCm3KnowledgeSnapshotProvider(ResolveWorkbookPath()).GetActiveSnapshot());

    private static string ResolveWorkbookPath()
    {
        foreach (var root in new[] { Directory.GetCurrentDirectory(), AppContext.BaseDirectory })
        {
            var dir = new DirectoryInfo(root);
            while (dir is not null)
            {
                var candidate = Path.Combine(dir.FullName, "knowledge", "CM3手术索引表.xlsx");
                if (File.Exists(candidate)) return candidate;
                dir = dir.Parent;
            }
        }
        throw new FileNotFoundException("未找到 knowledge/CM3手术索引表.xlsx");
    }

    [Fact]
    public void RealWorkbook_ReferralGraph_ReconcilesAll19671NodesAnd1828Directives()
    {
        var snapshot = RealSnapshot.Value;
        snapshot.Version.Sha256.Should().Be("2c3e4b68f5fa4674bba0b11f2bc6437b17d32a444e137165393e5d372b1a85d3");
        snapshot.NodesById.Count.Should().Be(19671);
        snapshot.RootIds.Length.Should().Be(2855);
        snapshot.AmbiguousPathNodeIds.Count.Should().Be(6);

        var graph = Cm3ReferralGraphBuilder.Build(snapshot);
        graph.Summary.TotalDirectives.Should().Be(1828);
        graph.Summary.SeeCount.Should().Be(1228);
        graph.Summary.SeeAlsoCount.Should().Be(413);
        graph.Summary.OmitCodeCount.Should().Be(78);
        graph.Summary.SubcategoryCount.Should().Be(109);
        graph.Summary.CodeAlsoCount.Should().Be(0);
        graph.Summary.ResolvedReferralEdges.Should().BeGreaterThan(500);

        // 铁律：所有 Ambiguous 边严禁默认填 TargetNodeId，且必须至少保留 2 个候选目标
        foreach (var edge in graph.EdgesBySourceNode.Values.SelectMany(e => e))
        {
            if (edge.ParseStatus == Cm3DirectiveParseStatus.Ambiguous)
            {
                edge.TargetNodeId.Should().BeNull();
                edge.CandidateTargetNodeIds.Count.Should().BeGreaterThanOrEqualTo(2);
            }
            else if (edge.ParseStatus == Cm3DirectiveParseStatus.Resolved)
            {
                edge.TargetNodeId.Should().NotBeNull();
                snapshot.NodesById.ContainsKey(edge.TargetNodeId!.Value).Should().BeTrue();
                edge.VersionId.Should().Be(snapshot.Version.VersionId);
            }
        }
    }

    [Fact]
    public async Task RealWorkbook_LaparoscopicPartialCholecystectomy_ExactMatch5124()
    {
        var snapshot = RealSnapshot.Value;
        var matcher = new Cm3IndexMatcher();
        var fact = new Cm3OperationFact(
            FactId: "op-chole-1",
            SessionId: "s-1",
            Action: new("切除术", "Cholecystectomy"),
            Target: new("胆囊", "Gallbladder"),
            AnatomicalSite: "胆囊",
            Subsite: null,
            Laterality: Cm3Laterality.NotApplicable,
            AnatomicalLayer: null,
            Approach: "腹腔镜",
            Extent: "部分",
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["ev-1", "ev-2", "ev-3"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.95,
            ReviewFlags: Array.Empty<string>(),
            SourceTitleText: "胆囊切除术");

        var evidences = new[]
        {
            VerifiedEvidence("ev-1", "op-chole-1", "action", "胆囊部分切除术"),
            VerifiedEvidence("ev-2", "op-chole-1", "approach", "腹腔镜下"),
            VerifiedEvidence("ev-3", "op-chole-1", "extent", "部分")
        };

        var result = await matcher.MatchAsync(new Cm3IndexMatchRequest(fact, evidences, snapshot));
        result.SearchCompleted.Should().BeTrue();
        result.Status.Should().Be(Cm3MatchStatus.ExactMatch);
        result.Candidates.Should().ContainSingle(c => c.CodeExpression == "51.24");
        result.Candidates[0].FullIndexPath.Should().Contain(s => s.Contains("胆囊切除术"));
        result.Candidates[0].FullIndexPath.Should().Contain(s => s.Contains("部分"));
        result.Candidates[0].FullIndexPath.Should().Contain(s => s.Contains("腹腔镜"));
    }

    [Fact]
    public async Task RealWorkbook_LaparoscopicLiverBiopsy_ExactMatch5014_AndApprovedAliasWorks()
    {
        var snapshot = RealSnapshot.Value;
        var aliasStore = Cm3TerminologyAliasStore.CreateFromEmbeddedV1();
        aliasStore.IsActive.Should().BeTrue();
        var matcher = new Cm3IndexMatcher(aliasStore: aliasStore);

        var fact = new Cm3OperationFact(
            FactId: "op-biopsy-1",
            SessionId: "s-1",
            Action: new("活检", "Biopsy"),
            Target: new("肝", "Liver"),
            AnatomicalSite: "肝",
            Subsite: null,
            Laterality: Cm3Laterality.NotApplicable,
            AnatomicalLayer: null,
            Approach: "腹腔镜",
            Extent: null,
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["ev-b1", "ev-b2"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.93,
            ReviewFlags: Array.Empty<string>());

        var evidences = new[]
        {
            VerifiedEvidence("ev-b1", "op-biopsy-1", "action", "肝活检"),
            VerifiedEvidence("ev-b2", "op-biopsy-1", "approach", "腹腔镜下")
        };

        var result = await matcher.MatchAsync(new Cm3IndexMatchRequest(fact, evidences, snapshot));
        result.SearchCompleted.Should().BeTrue();
        result.Candidates.Should().Contain(c => c.CodeExpression == "50.14");
        result.Candidates.First(c => c.CodeExpression == "50.14").MatchSources.Should().Contain(Cm3MatchSourceKind.ApprovedAlias);
    }

    [Fact]
    public async Task E013_AmbiguousSeeReferral_NeverSelectsFirstTarget_AndCycleIsPreventedPerPath()
    {
        // 构造含多目标歧义 See 与环路 See 的微型快照
        var nodes = new Dictionary<int, Cm3KnowledgeNode>
        {
            [1] = MakeNode(1, 2, 0, 0, "旧术名―见 重名目标", "", "旧术名", "",
                directives: [new(1, Cm3DirectiveType.See, "B", "旧术名―见 重名目标")]),
            [2] = MakeNode(2, 3, 0, 0, "重名目标", "Target A", "重名目标", "11.11"),
            [3] = MakeNode(3, 4, 0, 0, "重名目标", "Target B", "重名目标", "22.22"),
            [10] = MakeNode(10, 5, 0, 0, "甲术―见 乙术", "", "甲术", "",
                directives: [new(1, Cm3DirectiveType.See, "B", "甲术―见 乙术")]),
            [11] = MakeNode(11, 6, 0, 0, "乙术―见 甲术", "", "乙术", "",
                directives: [new(1, Cm3DirectiveType.See, "B", "乙术―见 甲术")]),
            [12] = MakeNode(12, 7, 11, 1, "明确子类", "", "明确子类", "33.33")
        };

        var snapshot = BuildSyntheticSnapshot(nodes);
        var graph = Cm3ReferralGraphBuilder.Build(snapshot);

        // E013: 多目标歧义绝不选首项
        var ambEdge = graph.GetEdges(1).Should().ContainSingle().Subject;
        ambEdge.ParseStatus.Should().Be(Cm3DirectiveParseStatus.Ambiguous);
        ambEdge.TargetNodeId.Should().BeNull();
        ambEdge.CandidateTargetNodeIds.Should().BeEquivalentTo([2, 3]);

        var matcher = new Cm3IndexMatcher();
        var ambFact = MakeSimpleFact("f-amb", "旧术名");
        var ambResult = await matcher.MatchAsync(new Cm3IndexMatchRequest(ambFact, [VerifiedEvidence("e1", "f-amb", "action", "旧术名")], snapshot));
        ambResult.Status.Should().NotBe(Cm3MatchStatus.ExactMatch);
        ambResult.Candidates.Should().BeEmpty();
        ambResult.UnresolvedReferrals.Should().ContainSingle(r => r.ParseStatus == Cm3DirectiveParseStatus.Ambiguous);

        // 环路甲→乙→甲不会死循环，且能走到乙下的带码子类 33.33
        var cycleFact = MakeSimpleFact("f-cyc", "甲术", target: "明确子类");
        var cycleResult = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            cycleFact,
            [VerifiedEvidence("e2", "f-cyc", "action", "甲术"), VerifiedEvidence("e3", "f-cyc", "target", "明确子类")],
            snapshot));
        cycleResult.SearchCompleted.Should().BeTrue();
        cycleResult.Candidates.Should().ContainSingle(c => c.CodeExpression == "33.33");
    }

    [Fact]
    public async Task E014_OmitCode_ChecksCodedDescendantExceptionBeforeOmitting()
    {
        var nodes = new Dictionary<int, Cm3KnowledgeNode>
        {
            [1] = MakeNode(1, 2, 0, 0, "切开术", "Incision", "切开术", ""),
            [2] = MakeNode(2, 3, 1, 1, "―作为手术入路―省略编码", "as operative approach - omit code", "作为手术入路", "",
                directives: [new(1, Cm3DirectiveType.OmitCode, "B", "―作为手术入路―省略编码")]),
            [3] = MakeNode(3, 4, 2, 2, "――同时伴置换", "with replacement", "同时伴置换", "81.54")
        };
        var snapshot = BuildSyntheticSnapshot(nodes);
        var matcher = new Cm3IndexMatcher();

        // 情况 A：单纯作为手术入路，无下级例外 -> OmittedByIndexRule（绝不判 Unmatched）
        var pureApproachFact = MakeSimpleFact("f-omit", "切开术", target: "作为手术入路", independence: Cm3Independence.AuxiliaryStep);
        var omitResult = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            pureApproachFact,
            [VerifiedEvidence("e1", "f-omit", "action", "切开术"), VerifiedEvidence("e2", "f-omit", "target", "作为手术入路")],
            snapshot));
        omitResult.Status.Should().Be(Cm3MatchStatus.OmittedByIndexRule);
        omitResult.Candidates.Should().BeEmpty();
        omitResult.PartialPaths.Should().NotBeEmpty();

        // 情况 B：同时伴置换 -> 命中 OmitCode 下级带码例外 81.54，不剪枝、不省略
        var withReplacementFact = MakeSimpleFact("f-exc", "切开术", target: "作为手术入路", extent: "同时伴置换");
        var excResult = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            withReplacementFact,
            [
                VerifiedEvidence("e3", "f-exc", "action", "切开术"),
                VerifiedEvidence("e4", "f-exc", "target", "作为手术入路"),
                VerifiedEvidence("e5", "f-exc", "extent", "同时伴置换")
            ],
            snapshot));
        excResult.Status.Should().Be(Cm3MatchStatus.ExactMatch);
        excResult.Candidates.Should().ContainSingle(c => c.CodeExpression == "81.54");
    }

    [Fact]
    public async Task E015_And_E016_SearchTruncated_NeverReturnsExactMatchOrUnmatched()
    {
        var nodes = new Dictionary<int, Cm3KnowledgeNode>
        {
            [1] = MakeNode(1, 2, 0, 0, "切除术", "Excision", "切除术", "99.01"),
            [2] = MakeNode(2, 3, 1, 1, "―肝", "liver", "肝", "50.22"),
            [3] = MakeNode(3, 4, 2, 2, "――部分", "partial", "部分", "50.23")
        };
        var snapshot = BuildSyntheticSnapshot(nodes);

        // E015: 仅允许访问 1 个节点，虽在根节点命中 1 个候选，但子树尚未检索 -> 必须 SearchIncomplete，严禁 ExactMatch
        var tightOptions = Options.Create(new Cm3Options { MaxSearchNodes = 1, MaxBranchesPerFact = 10 });
        var matcher = new Cm3IndexMatcher(options: tightOptions);
        var fact = MakeSimpleFact("f-trunc1", "切除术", target: "肝", extent: "部分");
        var res1 = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            fact,
            [VerifiedEvidence("e1", "f-trunc1", "action", "切除术"), VerifiedEvidence("e2", "f-trunc1", "target", "肝")],
            snapshot));
        res1.SearchCompleted.Should().BeFalse();
        res1.Status.Should().Be(Cm3MatchStatus.SearchIncomplete);
        res1.Status.Should().NotBe(Cm3MatchStatus.ExactMatch);

        // E016: 根节点无码且截断 -> 0 候选也严禁判 Unmatched，必须 SearchIncomplete
        var nodesZero = new Dictionary<int, Cm3KnowledgeNode>
        {
            [1] = MakeNode(1, 2, 0, 0, "切除术", "Excision", "切除术", ""),
            [2] = MakeNode(2, 3, 1, 1, "―肝", "liver", "肝", "50.22")
        };
        var res2 = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            fact,
            [VerifiedEvidence("e1", "f-trunc1", "action", "切除术"), VerifiedEvidence("e2", "f-trunc1", "target", "肝")],
            BuildSyntheticSnapshot(nodesZero)));
        res2.SearchCompleted.Should().BeFalse();
        res2.Candidates.Should().BeEmpty();
        res2.Status.Should().Be(Cm3MatchStatus.SearchIncomplete);
        res2.Status.Should().NotBe(Cm3MatchStatus.Unmatched);
    }

    [Fact]
    public void E017_And_E018_RealWorkbook_SpecialExpressions_AreProtectedAndNeverExactMatchApproved()
    {
        var snapshot = RealSnapshot.Value;
        var graph = Cm3ReferralGraphBuilder.Build(snapshot);

        // E017: 第 19421 行组合码 43.7[45.51][45.91] -> 保留原子完整表达式，不拆成互斥候选
        var comboNode = snapshot.NodesById.Values.Single(n => n.ExcelRow == 19421);
        var comboEval = Cm3CodeExpressionEvaluator.Evaluate(comboNode, snapshot, graph);
        comboEval.HasCodeExpression.Should().BeTrue();
        comboEval.ExpressionType.Should().Be(Cm3CodeExpressionType.Combination);
        comboEval.CodeExpression.Should().Contain("43.7").And.Contain("45.51").And.Contain("45.91");
        comboEval.IsApprovedForExactMatch.Should().BeFalse();

        // E018a: 第 2550 行范围码 -> 保留范围表达式且禁止 ExactMatch
        var rangeNode = snapshot.NodesById.Values.Single(n => n.ExcelRow == 2550);
        var rangeEval = Cm3CodeExpressionEvaluator.Evaluate(rangeNode, snapshot, graph);
        rangeEval.HasCodeExpression.Should().BeTrue();
        rangeEval.ExpressionType.Should().Be(Cm3CodeExpressionType.Range);
        rangeEval.IsApprovedForExactMatch.Should().BeFalse();

        // E018b: 第 14967 行原文与码列冲突（36.17 vs 37.17）-> 禁止 ExactMatch
        var conflictNode = snapshot.NodesById.Values.Single(n => n.ExcelRow == 14967);
        var conflictEval = Cm3CodeExpressionEvaluator.Evaluate(conflictNode, snapshot, graph);
        conflictEval.ExpressionType.Should().Be(Cm3CodeExpressionType.Conflict);
        conflictEval.IsApprovedForExactMatch.Should().BeFalse();

        // E018c: 第 15826 & 15827 行同中文路径不同编码（82.56 / 82.79）-> 均标 AmbiguousPathCodes，禁止单独 ExactMatch
        var dup1 = snapshot.NodesById.Values.Single(n => n.ExcelRow == 15826);
        var dup2 = snapshot.NodesById.Values.Single(n => n.ExcelRow == 15827);
        Cm3CodeExpressionEvaluator.Evaluate(dup1, snapshot, graph).IsApprovedForExactMatch.Should().BeFalse();
        Cm3CodeExpressionEvaluator.Evaluate(dup2, snapshot, graph).IsApprovedForExactMatch.Should().BeFalse();
    }

    [Fact]
    public async Task SameCodeMultiplePaths_CollapsedToOneCandidate_RetainingAllPaths()
    {
        var nodes = new Dictionary<int, Cm3KnowledgeNode>
        {
            [1] = MakeNode(1, 2, 0, 0, "切除术", "Excision", "切除术", ""),
            [2] = MakeNode(2, 3, 1, 1, "―肝", "liver", "肝", "50.22"),
            [10] = MakeNode(10, 4, 0, 0, "肝切除术", "Hepatectomy", "肝切除术", "50.22")
        };
        var snapshot = BuildSyntheticSnapshot(nodes);
        var matcher = new Cm3IndexMatcher();
        var fact = MakeSimpleFact("f-multi-path", "切除术", target: "肝");
        var result = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            fact,
            [VerifiedEvidence("e1", "f-multi-path", "action", "切除术"), VerifiedEvidence("e2", "f-multi-path", "target", "肝")],
            snapshot));

        result.Status.Should().Be(Cm3MatchStatus.ExactMatch);
        result.Candidates.Should().ContainSingle(c => c.CodeExpression == "50.22");
        result.Candidates[0].Paths.Count.Should().Be(2);
    }

    [Fact]
    public async Task HallucinatedClosedSetNodeId_IsRejected_AndNonPerformedFactIsExcluded()
    {
        var snapshot = RealSnapshot.Value;
        var matcher = new Cm3IndexMatcher();

        // 1. 幻觉节点 ID=9999999 不存在于快照 -> 必须被丢弃，产出 Unmatched
        var fact = MakeSimpleFact("f-hal", "不存在的虚拟动作");
        var badAlignment = new Cm3ClosedSetAlignment("f-hal", [9999999], ["不存在词"]);
        var halResult = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            fact, [VerifiedEvidence("e1", "f-hal", "action", "不存在的虚拟动作")], snapshot, badAlignment));
        halResult.Candidates.Should().BeEmpty();
        halResult.Status.Should().Be(Cm3MatchStatus.Unmatched);

        // 2. 非已实施操作（取消/拟行/既往）-> 排除出已实施编码清单
        var plannedFact = MakeSimpleFact("f-plan", "胆囊切除术", executionStatus: Cm3ExecutionStatus.Planned);
        var planResult = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            plannedFact, [VerifiedEvidence("e2", "f-plan", "action", "胆囊切除术")], snapshot));
        planResult.Candidates.Should().BeEmpty();
        planResult.Status.Should().Be(Cm3MatchStatus.ReviewRequired);
        planResult.ReviewReasons.Should().Contain(r => r.Contains("NonPerformedFact"));
    }

    [Fact]
    public void MultiEntryTerminologyAliasStore_SupportsMultipleApprovedEntries()
    {
        var store = new Cm3TerminologyAliasStore("2.0.0",
        [
            new("T-1", 1, "活检", "活组织检查", "Biopsy", "ActionAlias", "LOINC", "LP20669-5", "2.80"),
            new("T-2", 1, "微创切胆", "胆囊切除术", "Cholecystectomy", "ProcedureAlias", "InternalReviewed", "REV-002", "1.0")
        ]);

        store.IsActive.Should().BeTrue();
        store.Entries.Count.Should().Be(2);
        store.FindByAlias("活检").Should().ContainSingle(e => e.Canonical == "活组织检查");
        store.FindByAlias("微创切胆").Should().ContainSingle(e => e.Canonical == "胆囊切除术");
    }

    [Fact]
    public async Task RealWorkbook_SamePathDifferentCodes_15826And15827_ReturnsMultiCandidate()
    {
        var snapshot = RealSnapshot.Value;
        var matcher = new Cm3IndexMatcher();
        var fact = new Cm3OperationFact(
            FactId: "op-tendon-1",
            SessionId: "s-1",
            Action: new("修补术", "Repair"),
            Target: new("腱", "Tendon"),
            AnatomicalSite: "手",
            Subsite: null,
            Laterality: Cm3Laterality.Unspecified,
            AnatomicalLayer: null,
            Approach: null,
            Extent: null,
            DeviceOrMaterial: ["移植或植入"],
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["ev-t1", "ev-t2", "ev-t3", "ev-t4"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.9,
            ReviewFlags: Array.Empty<string>());

        var evidences = new[]
        {
            VerifiedEvidence("ev-t1", "op-tendon-1", "action", "修补术"),
            VerifiedEvidence("ev-t2", "op-tendon-1", "target", "腱"),
            VerifiedEvidence("ev-t3", "op-tendon-1", "anatomicalSite", "手"),
            VerifiedEvidence("ev-t4", "op-tendon-1", "deviceOrMaterial", "移植或植入")
        };

        var result = await matcher.MatchAsync(new Cm3IndexMatchRequest(fact, evidences, snapshot));
        result.SearchCompleted.Should().BeTrue();
        result.Status.Should().Be(Cm3MatchStatus.MultiCandidate);
        result.Candidates.Select(c => c.CodeExpression).Should().Contain(["82.56", "82.79"]);
    }

    [Fact]
    public async Task EqualEvidenceMutuallyExclusiveCodes_AreNeverSuppressed()
    {
        var nodes = new Dictionary<int, Cm3KnowledgeNode>
        {
            [1] = MakeNode(1, 2, 0, 0, "修补术", "Repair", "修补术", ""),
            [2] = MakeNode(2, 3, 1, 1, "―瓣膜", "valve A", "瓣膜", "35.11"),
            [3] = MakeNode(3, 4, 1, 1, "―瓣膜", "valve B", "瓣膜", "35.12")
        };
        var snapshot = BuildSyntheticSnapshot(nodes);
        var matcher = new Cm3IndexMatcher();
        var fact = MakeSimpleFact("f-eq", "修补术", target: "瓣膜");
        var result = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            fact,
            [VerifiedEvidence("e1", "f-eq", "action", "修补术"), VerifiedEvidence("e2", "f-eq", "target", "瓣膜")],
            snapshot));

        result.SearchCompleted.Should().BeTrue();
        result.Status.Should().Be(Cm3MatchStatus.MultiCandidate);
        result.Candidates.Select(c => c.CodeExpression).Should().BeEquivalentTo(["35.11", "35.12"]);
    }

    [Fact]
    public async Task ActionVerb_NeverMatchesUnrelatedCompoundChildByReverseSubstring()
    {
        // 防回归：动作词"切除"绝不能通过反向子串包含误命中"伴增殖腺切除术"/"骨软骨炎切除"等无关子节点
        var nodes = new Dictionary<int, Cm3KnowledgeNode>
        {
            [1] = MakeNode(1, 2, 0, 0, "切除术", "Excision", "切除术", ""),
            [2] = MakeNode(2, 3, 1, 1, "―伴增殖腺切除术", "with adenoidectomy", "伴增殖腺切除术", "28.3"),
            [3] = MakeNode(3, 4, 1, 1, "―骨软骨炎切除", "osteochondritis", "骨软骨炎切除", "80.80"),
            [4] = MakeNode(4, 5, 0, 0, "胆囊切除术（全部）", "Cholecystectomy", "胆囊切除术（全部）", "51.22"),
            [5] = MakeNode(5, 6, 4, 1, "―部分", "partial", "部分", "51.21"),
            [6] = MakeNode(6, 7, 5, 2, "――腹腔镜的", "laparoscopic", "腹腔镜的", "51.24")
        };

        var snapshot = BuildSyntheticSnapshot(nodes);
        var matcher = new Cm3IndexMatcher();
        var fact = new Cm3OperationFact(
            FactId: "f-no-rev",
            SessionId: "s-1",
            Action: new("切除术", "Excision"),
            Target: new("胆囊", "Gallbladder"),
            AnatomicalSite: "胆囊",
            Subsite: null,
            Laterality: Cm3Laterality.NotApplicable,
            AnatomicalLayer: null,
            Approach: "腹腔镜",
            Extent: "部分",
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["e1"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.95,
            ReviewFlags: Array.Empty<string>());

        var res = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            fact, [VerifiedEvidence("e1", "f-no-rev", "action", "腹腔镜下胆囊部分切除术")], snapshot));

        res.Status.Should().Be(Cm3MatchStatus.ExactMatch);
        res.Candidates.Should().ContainSingle(c => c.CodeExpression == "51.24");
        res.Candidates.Select(c => c.CodeExpression).Should().NotContain(["28.3", "80.80"]);
    }

    private static Cm3OperationEvidence VerifiedEvidence(string id, string factId, string field, string quote) =>
        new(id, factId, "s-1", field, quote, 0, quote.Length, "Utf16CodeUnit", "手术经过",
            Cm3EvidenceVerification.Verified, Cm3EvidenceRole.DirectExecution);

    private static Cm3OperationFact MakeSimpleFact(
        string factId,
        string action,
        string? target = null,
        string? extent = null,
        Cm3ExecutionStatus executionStatus = Cm3ExecutionStatus.Performed,
        Cm3Independence independence = Cm3Independence.Independent) =>
        new(
            FactId: factId,
            SessionId: "s-1",
            Action: new(action),
            Target: target is null ? null : new(target),
            AnatomicalSite: target,
            Subsite: null,
            Laterality: Cm3Laterality.Unspecified,
            AnatomicalLayer: null,
            Approach: null,
            Extent: extent,
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: executionStatus,
            Independence: independence,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["e1"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.9,
            ReviewFlags: Array.Empty<string>());

    private static Cm3KnowledgeNode MakeNode(
        int id,
        int row,
        int parentId,
        int level,
        string rawZh,
        string rawEn,
        string segment,
        string codeText,
        ImmutableArray<Cm3KnowledgeDirective>? directives = null)
    {
        var hasCode = !string.IsNullOrWhiteSpace(codeText);
        var codeExpr = new Cm3KnowledgeCodeExpression(
            ExpressionType: hasCode ? Cm3CodeExpressionType.SingleCode : Cm3CodeExpressionType.Empty,
            RawCodeColumn: codeText,
            ChineseExpression: codeText,
            EnglishExpression: codeText,
            CodeTokens: hasCode ? [codeText] : [],
            IsApproved: hasCode,
            HasColumnConflict: false,
            IsColumnIncomplete: false);

        return new Cm3KnowledgeNode(
            NodeId: id,
            ExcelRow: row,
            ParentId: parentId,
            Level: level,
            RawChinese: rawZh,
            RawEnglish: rawEn,
            IndexName: segment,
            PathSegment: segment,
            OriginalPath: segment,
            CodeText: codeText,
            LeadTermStatus: level == 0 ? "1" : "0",
            CodeExpression: codeExpr,
            Directives: directives ?? [],
            QualityFlags: []);
    }

    private static Cm3KnowledgeSnapshot BuildSyntheticSnapshot(Dictionary<int, Cm3KnowledgeNode> nodes)
    {
        var roots = nodes.Values.Where(n => n.ParentId == 0 && n.Level == 0).Select(n => n.NodeId).ToImmutableArray();
        var children = nodes.Values.Where(n => n.ParentId != 0).GroupBy(n => n.ParentId)
            .ToFrozenDictionary(g => g.Key, g => g.Select(n => n.NodeId).ToImmutableArray());

        var paths = new Dictionary<int, ImmutableArray<int>>();
        foreach (var id in nodes.Keys)
        {
            var stack = new Stack<int>();
            var cur = id;
            while (cur != 0 && nodes.TryGetValue(cur, out var n))
            {
                stack.Push(cur);
                cur = n.ParentId;
            }
            paths[id] = stack.ToImmutableArray();
        }

        var terms = nodes.Values
            .GroupBy(n => n.PathSegment, StringComparer.Ordinal)
            .ToFrozenDictionary(
                g => g.Key,
                g => g.Select(n => new Cm3KnowledgeTermHit(n.NodeId, paths[n.NodeId][0], paths[n.NodeId])).ToImmutableArray(),
                StringComparer.Ordinal);

        return new Cm3KnowledgeSnapshot(
            new Cm3KnowledgeVersion("CM3_INDEX:synthetic:test", "CM3_INDEX", "synthetic.xlsx", "0000", 1, "索引中英对照"),
            nodes.ToFrozenDictionary(),
            roots,
            children,
            paths.ToFrozenDictionary(),
            terms,
            FrozenSet<int>.Empty);
    }

    [Fact]
    public async Task RealWorkbook_AppendectomyAdhesiolysis_MergesInto4701_WhenCoPerformedInSameSession()
    {
        var snapshot = RealSnapshot.Value;
        var matcher = new Cm3IndexMatcher(aliasStore: Cm3TerminologyAliasStore.CreateFromEmbeddedV1());

        var appendectomyFact = new Cm3OperationFact(
            FactId: "op-app",
            SessionId: "s-1",
            Action: new("切除术", "Appendectomy"),
            Target: new("阑尾", "Appendix"),
            AnatomicalSite: "阑尾",
            Subsite: null,
            Laterality: Cm3Laterality.NotApplicable,
            AnatomicalLayer: null,
            Approach: "腹腔镜",
            Extent: null,
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["ev-app"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.95,
            ReviewFlags: Array.Empty<string>(),
            SourceTitleText: "腹腔镜阑尾切除术");

        var adhesiolysisFact = new Cm3OperationFact(
            FactId: "op-adh",
            SessionId: "s-1",
            Action: new("粘连松解术", "Lysis of adhesions"),
            Target: new("阑尾", "Appendix"),
            AnatomicalSite: "阑尾",
            Subsite: null,
            Laterality: Cm3Laterality.NotApplicable,
            AnatomicalLayer: null,
            Approach: "腹腔镜",
            Extent: null,
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["ev-adh"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.9,
            ReviewFlags: Array.Empty<string>());

        var appRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            appendectomyFact,
            [new Cm3OperationEvidence("ev-app", "op-app", "s-1", "action", "腹腔镜阑尾切除术", 0, 8, "Utf16CodeUnit", "手术经过", Cm3EvidenceVerification.Verified, Cm3EvidenceRole.DirectExecution)],
            snapshot));
        appRes.Status.Should().Be(Cm3MatchStatus.ExactMatch);
        appRes.Candidates.Should().ContainSingle(c => c.CodeExpression == "47.01");

        // 同场次伴随阑尾切除术 -> 沿 阑尾粘连松解术(#7228) -> 伴阑尾切除术(#7229) -> 腹腔镜(#7230) 归并到 47.01，绝不输出 54.51
        var adhMergedRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            adhesiolysisFact,
            [new Cm3OperationEvidence("ev-adh", "op-adh", "s-1", "action", "腹腔镜下阑尾粘连松解", 0, 10, "Utf16CodeUnit", "手术经过", Cm3EvidenceVerification.Verified, Cm3EvidenceRole.DirectExecution)],
            snapshot,
            CoPerformedSessionFacts: [appendectomyFact]));

        adhMergedRes.Status.Should().Be(Cm3MatchStatus.ExactMatch);
        adhMergedRes.Candidates.Should().ContainSingle(c => c.CodeExpression == "47.01");
        adhMergedRes.Candidates[0].SourceNodeIds.Should().ContainInOrder(7228, 7229, 7230);
    }

    [Fact]
    public async Task RealWorkbook_CompoundRoots_NeverMisclassifyIrrigationAs9644_OrSutureAs593()
    {
        var snapshot = RealSnapshot.Value;
        var matcher = new Cm3IndexMatcher(aliasStore: Cm3TerminologyAliasStore.CreateFromEmbeddedV1());

        // 1. 局部创面冲洗（无阴道、无腹腔/腹膜词）-> 严禁命中 96.44（冲洗,阴道）
        var woundIrrFact = new Cm3OperationFact(
            FactId: "op-irr-wound",
            SessionId: "s-1",
            Action: new("冲洗", "Irrigation"),
            Target: new("创面", "Wound"),
            AnatomicalSite: "创面周围",
            Subsite: null,
            Laterality: Cm3Laterality.NotApplicable,
            AnatomicalLayer: null,
            Approach: "腹腔镜",
            Extent: null,
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.AuxiliaryStep,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["ev-irr1"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.85,
            ReviewFlags: Array.Empty<string>());

        var woundIrrRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            woundIrrFact,
            [new Cm3OperationEvidence("ev-irr1", "op-irr-wound", "s-1", "action", "冲洗创面周围", 0, 6, "Utf16CodeUnit", "手术经过", Cm3EvidenceVerification.Verified, Cm3EvidenceRole.DirectExecution)],
            snapshot));
        woundIrrRes.Candidates.Select(c => c.CodeExpression).Should().NotContain("96.44");
        woundIrrRes.Status.Should().NotBe(Cm3MatchStatus.ExactMatch);

        // 2. 腹腔冲洗（AuxiliaryStep）-> 命中 54.25（冲洗 -> 腹膜的），但因辅助边界操作强制 ReviewRequired，且绝不出 96.44
        var peritonealIrrFact = woundIrrFact with
        {
            FactId = "op-irr-abdomen",
            Target = new("腹腔", "Peritoneal cavity"),
            AnatomicalSite = "腹腔",
            EvidenceIds = ["ev-irr2"]
        };
        var peritonealIrrRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            peritonealIrrFact,
            [new Cm3OperationEvidence("ev-irr2", "op-irr-abdomen", "s-1", "action", "腹腔冲洗", 0, 4, "Utf16CodeUnit", "手术经过", Cm3EvidenceVerification.Verified, Cm3EvidenceRole.DirectExecution)],
            snapshot));
        peritonealIrrRes.Candidates.Select(c => c.CodeExpression).Should().Contain("54.25");
        peritonealIrrRes.Candidates.Select(c => c.CodeExpression).Should().NotContain("96.44");
        peritonealIrrRes.Status.Should().Be(Cm3MatchStatus.ReviewRequired);
        peritonealIrrRes.ReviewReasons.Should().Contain(r => r.StartsWith("AuxiliaryStep:", StringComparison.Ordinal));

        // 3. 腹壁手术切口缝合（即使以 Independent 传入）-> 严禁命中 59.3（缝合,凯利-斯托克尔 尿道）
        var sutureFact = new Cm3OperationFact(
            FactId: "op-suture",
            SessionId: "s-1",
            Action: new("缝合", "Suture"),
            Target: new("腹壁切口", "Abdominal incision"),
            AnatomicalSite: "腹壁切口",
            Subsite: null,
            Laterality: Cm3Laterality.NotApplicable,
            AnatomicalLayer: null,
            Approach: "腹腔镜",
            Extent: null,
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["ev-sut"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.85,
            ReviewFlags: Array.Empty<string>());

        var sutureRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            sutureFact,
            [new Cm3OperationEvidence("ev-sut", "op-suture", "s-1", "action", "缝合腹壁手术切口", 0, 8, "Utf16CodeUnit", "手术经过", Cm3EvidenceVerification.Verified, Cm3EvidenceRole.DirectExecution)],
            snapshot));
        sutureRes.Candidates.Select(c => c.CodeExpression).Should().NotContain("59.3");
    }

    [Fact]
    public async Task RealWorkbook_LaparoscopicExploration_BlocksOpen5411_Hits5421WhenIndependent_AndBlocksComponentStep()
    {
        var snapshot = RealSnapshot.Value;
        var matcher = new Cm3IndexMatcher(aliasStore: Cm3TerminologyAliasStore.CreateFromEmbeddedV1());

        var indepExploreFact = new Cm3OperationFact(
            FactId: "op-lap-exp",
            SessionId: "s-1",
            Action: new("探查", "Exploration"),
            Target: new("腹腔", "Abdomen"),
            AnatomicalSite: "腹腔",
            Subsite: null,
            Laterality: Cm3Laterality.NotApplicable,
            AnatomicalLayer: null,
            Approach: "腹腔镜",
            Extent: null,
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["ev-exp"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.9,
            ReviewFlags: Array.Empty<string>());

        var indepRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            indepExploreFact,
            [new Cm3OperationEvidence("ev-exp", "op-lap-exp", "s-1", "action", "腹腔镜腹腔探查", 0, 7, "Utf16CodeUnit", "手术经过", Cm3EvidenceVerification.Verified, Cm3EvidenceRole.DirectExecution)],
            snapshot));

        indepRes.Candidates.Select(c => c.CodeExpression).Should().NotContain("54.11");
        indepRes.Candidates.Select(c => c.CodeExpression).Should().Contain("54.21");

        // 作为主手术常规组成步骤（ComponentStep）-> 不单独编码，Candidates 为空
        var componentStepFact = indepExploreFact with { FactId = "op-comp-exp", Independence = Cm3Independence.ComponentStep };
        var compRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            componentStepFact,
            [new Cm3OperationEvidence("ev-exp", "op-comp-exp", "s-1", "action", "腹腔镜腹腔探查", 0, 7, "Utf16CodeUnit", "手术经过", Cm3EvidenceVerification.Verified, Cm3EvidenceRole.DirectExecution)],
            snapshot));

        compRes.Status.Should().Be(Cm3MatchStatus.ReviewRequired);
        compRes.Candidates.Should().BeEmpty();
        compRes.ReviewReasons.Should().Contain(r => r.StartsWith("ComponentStep:", StringComparison.Ordinal));

        // 腹腔镜创面检查（局部创面核查，非诊断性腹腔镜检查）-> 严禁误召回 54.21
        var woundInspectFact = indepExploreFact with
        {
            FactId = "op-wound-inspect",
            Action = new("检查", "Inspection"),
            Target = new("创面", "Wound"),
            AnatomicalSite = "创面",
            Independence = Cm3Independence.AuxiliaryStep
        };
        var woundRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            woundInspectFact,
            [new Cm3OperationEvidence("ev-wi", "op-wound-inspect", "s-1", "action", "检查创面无活动性出血", 0, 9, "Utf16CodeUnit", "手术经过", Cm3EvidenceVerification.Verified, Cm3EvidenceRole.DirectExecution)],
            snapshot));
        woundRes.Candidates.Select(c => c.CodeExpression).Should().NotContain("54.21");
    }
}
