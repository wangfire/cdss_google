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
        result.Status.Should().Be(Cm3MatchStatus.ExactMatch,
            $"candidates=[{string.Join(", ", result.Candidates.Select(c => $"{c.CodeExpression}({string.Join("->", c.FullIndexPath)})"))}], reasons=[{string.Join("; ", result.ReviewReasons)}]");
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

        result.Status.Should().Be(Cm3MatchStatus.ExactMatch,
            $"candidates=[{string.Join(", ", result.Candidates.Select(c => $"{c.CodeExpression}({string.Join("->", c.FullIndexPath)})"))}], reasons=[{string.Join("; ", result.ReviewReasons)}]");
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

        res.Status.Should().Be(Cm3MatchStatus.ExactMatch,
            $"candidates=[{string.Join(", ", res.Candidates.Select(c => $"{c.CodeExpression}({string.Join("->", c.FullIndexPath)})"))}], reasons=[{string.Join("; ", res.ReviewReasons)}]");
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
        appRes.Status.Should().Be(Cm3MatchStatus.ExactMatch,
            $"candidates=[{string.Join(", ", appRes.Candidates.Select(c => $"{c.CodeExpression}({string.Join("->", c.FullIndexPath)})"))}], reasons=[{string.Join("; ", appRes.ReviewReasons)}]");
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

    [Fact]
    public async Task RealWorkbook_BilateralSubtotalThyroidectomy_ExactMatch0639_AndExcludes062_064_3029()
    {
        var snapshot = RealSnapshot.Value;
        var matcher = new Cm3IndexMatcher(aliasStore: Cm3TerminologyAliasStore.CreateFromEmbeddedV1());

        var fact = new Cm3OperationFact(
            FactId: "op-thyroid-main",
            SessionId: "s-thy-1",
            Action: new("切除术", "Thyroidectomy"),
            Target: new("双侧甲状腺", "Thyroid"),
            AnatomicalSite: "双侧甲状腺",
            Subsite: null,
            Laterality: Cm3Laterality.Bilateral,
            AnatomicalLayer: null,
            Approach: null,
            Extent: "次全",
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["ev-th1", "ev-th2"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.95,
            ReviewFlags: Array.Empty<string>(),
            SourceTitleText: "双侧甲状腺次全切除术");

        var evidences = new[]
        {
            VerifiedEvidence("ev-th1", "op-thyroid-main", "action", "双侧甲状腺次全切除术"),
            VerifiedEvidence("ev-th2", "op-thyroid-main", "extent", "次全")
        };

        var res = await matcher.MatchAsync(new Cm3IndexMatchRequest(fact, evidences, snapshot));
        res.SearchCompleted.Should().BeTrue();
        res.Status.Should().Be(Cm3MatchStatus.ExactMatch,
            $"candidates=[{string.Join(", ", res.Candidates.Select(c => $"{c.CodeExpression}({string.Join("->", c.FullIndexPath)})"))}], reasons=[{string.Join("; ", res.ReviewReasons)}]");
        res.Candidates.Should().ContainSingle(c => c.CodeExpression == "06.39");
        res.Candidates.Select(c => c.CodeExpression).Should().NotContain(["06.2", "06.4", "30.29"]);
        res.Candidates[0].SourceNodeIds.Should().ContainInOrder(5798, 5800);
    }

    [Fact]
    public async Task RealWorkbook_ClosedSetAlignmentGuard_BlocksUnmentionedPrefixAndEponymEntries()
    {
        var snapshot = RealSnapshot.Value;
        var matcher = new Cm3IndexMatcher();

        // 事实仅提及甲状腺，闭集对齐错误返回 环甲状腺切除术(#5192, 30.29)、偏侧甲状腺切除术(#8316, 06.2)、Sistrunk 手术(#12053, 06.7)
        var fact = new Cm3OperationFact(
            FactId: "op-cs-guard",
            SessionId: "s-cs-1",
            Action: new("处理", "Procedure"),
            Target: new("甲状腺", "Thyroid"),
            AnatomicalSite: "甲状腺",
            Subsite: "锥体叶",
            Laterality: Cm3Laterality.NotApplicable,
            AnatomicalLayer: null,
            Approach: null,
            Extent: null,
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["ev-cs1"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.85,
            ReviewFlags: Array.Empty<string>());

        var alignment = new Cm3ClosedSetAlignment(
            FactId: "op-cs-guard",
            AlignedNodeIds: [5192, 8316, 12053],
            AlignedTerms: Array.Empty<string>());

        var res = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            fact,
            [VerifiedEvidence("ev-cs1", "op-cs-guard", "action", "切除甲状腺锥体叶")],
            snapshot,
            ClosedSetAlignment: alignment));

        res.Candidates.Select(c => c.CodeExpression).Should().NotContain(["30.29", "06.2", "06.7"]);
        res.Status.Should().NotBe(Cm3MatchStatus.ExactMatch);
    }

    [Fact]
    public async Task RealWorkbook_SameSessionRoutineStepsGuard_BlocksSubsumedStepsAndKeepsDrainageForReview()
    {
        var snapshot = RealSnapshot.Value;
        var matcher = new Cm3IndexMatcher(aliasStore: Cm3TerminologyAliasStore.CreateFromEmbeddedV1());

        var primaryFact = new Cm3OperationFact(
            FactId: "op-main",
            SessionId: "s-thy-2",
            Action: new("切除术", "Thyroidectomy"),
            Target: new("甲状腺", "Thyroid"),
            AnatomicalSite: "双侧甲状腺",
            Subsite: null,
            Laterality: Cm3Laterality.Bilateral,
            AnatomicalLayer: null,
            Approach: null,
            Extent: "次全",
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["ev-m1"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.95,
            ReviewFlags: Array.Empty<string>(),
            SourceTitleText: "双侧甲状腺次全切除术");

        var coFacts = new[] { primaryFact };

        // 1. 同靶器官血管结扎（AuxiliaryStep）-> 归并主手术，不单独出 06.92
        var vesselLigation = MakeSimpleFact("op-lig", "结扎", target: "甲状腺血管", independence: Cm3Independence.AuxiliaryStep);
        var ligRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            vesselLigation, [VerifiedEvidence("e-lig", "op-lig", "action", "结扎甲状腺血管断端")], snapshot, CoPerformedSessionFacts: coFacts));
        ligRes.Status.Should().Be(Cm3MatchStatus.ReviewRequired);
        ligRes.Candidates.Should().BeEmpty();
        ligRes.ReviewReasons.Should().Contain(r => r.StartsWith("SubsumedRoutineStep:", StringComparison.Ordinal));

        // 2. 同靶器官创面缝合（AuxiliaryStep）-> 归并主手术，不单独出 06.93
        var woundSuture = MakeSimpleFact("op-wsut", "缝合", target: "甲状腺创面", independence: Cm3Independence.AuxiliaryStep);
        var wsutRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            woundSuture, [VerifiedEvidence("e-wsut", "op-wsut", "action", "缝合甲状腺创面")], snapshot, CoPerformedSessionFacts: coFacts));
        wsutRes.Status.Should().Be(Cm3MatchStatus.ReviewRequired);
        wsutRes.Candidates.Should().BeEmpty();

        // 3. 常规皮肤/逐层组织切口缝合（AuxiliaryStep）-> 归并主手术，不单独出 86.59
        var skinSuture = MakeSimpleFact("op-skin", "缝合", target: "颈部皮肤切口", independence: Cm3Independence.AuxiliaryStep);
        var skinRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            skinSuture, [VerifiedEvidence("e-skin", "op-skin", "action", "皮内缝合皮肤")], snapshot, CoPerformedSessionFacts: coFacts));
        skinRes.Status.Should().Be(Cm3MatchStatus.ReviewRequired);
        skinRes.Candidates.Should().BeEmpty();

        // 4. 仅标本送病理检查 -> V1.0 §4.2 红线，不单独出码
        var pathologyFact = MakeSimpleFact("op-path", "送病理检查", target: "切除组织", independence: Cm3Independence.AuxiliaryStep);
        var pathRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            pathologyFact, [VerifiedEvidence("e-path", "op-path", "action", "切除标本送病理检查")], snapshot, CoPerformedSessionFacts: coFacts));
        pathRes.Status.Should().Be(Cm3MatchStatus.ReviewRequired);
        pathRes.Candidates.Should().BeEmpty();
        pathRes.ReviewReasons.Should().Contain(r => r.StartsWith("NonCodableRoutineStep:", StringComparison.Ordinal));

        // 5. 放置乳胶片引流（AuxiliaryStep）-> 绝不拦截，保留为待核实 ReviewRequired 并给出 06.09 候选
        var drainFact = new Cm3OperationFact(
            FactId: "op-drain",
            SessionId: "s-thy-2",
            Action: new("放置引流", "Drainage"),
            Target: new("双侧甲状腺创面", "Thyroid"),
            AnatomicalSite: "双侧甲状腺创面",
            Subsite: null,
            Laterality: Cm3Laterality.Bilateral,
            AnatomicalLayer: null,
            Approach: null,
            Extent: null,
            DeviceOrMaterial: ["乳胶片"],
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.AuxiliaryStep,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["e-drain"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.9,
            ReviewFlags: Array.Empty<string>());

        var drainRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            drainFact, [VerifiedEvidence("e-drain", "op-drain", "action", "双侧甲状腺创面各放置乳胶片引流")], snapshot, CoPerformedSessionFacts: coFacts));
        drainRes.Status.Should().Be(Cm3MatchStatus.ReviewRequired);
        drainRes.Candidates.Select(c => c.CodeExpression).Should().Contain("06.09");
        drainRes.ReviewReasons.Should().Contain(r => r.StartsWith("AuxiliaryStep:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RealWorkbook_IntracerebralHematomaEvacuation_BlocksDecortication0151_Hits0139_0212_0205()
    {
        var snapshot = RealSnapshot.Value;
        var matcher = new Cm3IndexMatcher(aliasStore: Cm3TerminologyAliasStore.CreateFromEmbeddedV1());

        // 1. 左侧颞叶脑内血肿清除术：即使模型错译 actionNormalized="Decortication" 且误把“人工硬脑膜补片”塞进 deviceOrMaterial，
        // 也必须彻底拦截 01.51（去皮质术->脑膜），通过核准词证与按部位转引精准落码 01.39
        var hematomaFact = new Cm3OperationFact(
            FactId: "op-ich-main",
            SessionId: "s-ich-1",
            Action: new("清除术", "Decortication"),
            Target: new("血肿", "Hematoma"),
            AnatomicalSite: "左颞叶脑内",
            Subsite: "左颞上回脑皮质",
            Laterality: Cm3Laterality.Left,
            AnatomicalLayer: null,
            Approach: "开颅",
            Extent: null,
            DeviceOrMaterial: ["吸引器", "人工硬脑膜补片", "微型颅骨接骨板"],
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["ev-ich1"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.95,
            ReviewFlags: Array.Empty<string>(),
            SourceTitleText: "左侧颞叶脑内血肿清除术");

        var ichRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            hematomaFact,
            [VerifiedEvidence("ev-ich1", "op-ich-main", "action", "左侧颞叶脑内血肿清除术")],
            snapshot));

        ichRes.SearchCompleted.Should().BeTrue();
        ichRes.Candidates.Select(c => c.CodeExpression).Should().NotContain("01.51");
        ichRes.Candidates.Select(c => c.CodeExpression).Should().NotContain("01.24");
        ichRes.Status.Should().Be(Cm3MatchStatus.ExactMatch,
            $"candidates=[{string.Join(", ", ichRes.Candidates.Select(c => $"{c.CodeExpression}({string.Join("->", c.FullIndexPath)})"))}], reasons=[{string.Join("; ", ichRes.ReviewReasons)}]");
        ichRes.Candidates.Should().ContainSingle(c => c.CodeExpression == "01.39");

        // 2. 人工硬脑膜补片修补术 -> 精准命中 02.12（修补术->脑膜 #16016 / 移植物,移植->硬脑膜 #17361 折叠同码）
        var duraRepairFact = new Cm3OperationFact(
            FactId: "op-dura-repair",
            SessionId: "s-ich-1",
            Action: new("修补术", "Repair"),
            Target: new("硬脑膜", "Dura"),
            AnatomicalSite: "硬脑膜",
            Subsite: null,
            Laterality: Cm3Laterality.NotApplicable,
            AnatomicalLayer: null,
            Approach: null,
            Extent: null,
            DeviceOrMaterial: ["人工硬脑膜补片"],
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["ev-dura1"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.92,
            ReviewFlags: Array.Empty<string>());

        var duraRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            duraRepairFact,
            [VerifiedEvidence("ev-dura1", "op-dura-repair", "action", "予人工硬脑膜补片修补硬脑膜")],
            snapshot,
            CoPerformedSessionFacts: [hematomaFact]));

        duraRes.Status.Should().Be(Cm3MatchStatus.ExactMatch,
            $"candidates=[{string.Join(", ", duraRes.Candidates.Select(c => $"{c.CodeExpression}({string.Join("->", c.FullIndexPath)})"))}], reasons=[{string.Join("; ", duraRes.ReviewReasons)}]");
        duraRes.Candidates.Should().ContainSingle(c => c.CodeExpression == "02.12");

        // 3. 颅骨骨瓣微型接骨板固定（AuxiliaryStep）-> 命中 02.05（插入 #1091 -> 颅骨 #1457 -> 金属板 #1458）且强制 ReviewRequired 待分类表核实
        var plateFixFact = new Cm3OperationFact(
            FactId: "op-skull-plate",
            SessionId: "s-ich-1",
            Action: new("固定", "Fixation"),
            Target: new("骨瓣", "Skull"),
            AnatomicalSite: "颅骨",
            Subsite: null,
            Laterality: Cm3Laterality.NotApplicable,
            AnatomicalLayer: null,
            Approach: null,
            Extent: null,
            DeviceOrMaterial: ["微型颅骨接骨板"],
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.AuxiliaryStep,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["ev-plate1"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.90,
            ReviewFlags: Array.Empty<string>());

        var plateRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            plateFixFact,
            [VerifiedEvidence("ev-plate1", "op-skull-plate", "action", "使用微型颅骨接骨板将骨瓣固定")],
            snapshot,
            CoPerformedSessionFacts: [hematomaFact]));

        plateRes.Status.Should().Be(Cm3MatchStatus.ReviewRequired,
            $"candidates=[{string.Join(", ", plateRes.Candidates.Select(c => $"{c.CodeExpression}({string.Join("->", c.FullIndexPath)})"))}]");
        plateRes.Candidates.Should().ContainSingle(c => c.CodeExpression == "02.05");
        plateRes.Candidates[0].SourceNodeIds.Should().ContainInOrder(1091, 1457, 1458);

        // 4. 同场常规开颅钻孔铣切骨窗（AuxiliaryStep）-> 不单独追加 01.24
        var craniotomyApproach = MakeSimpleFact("op-cran-app", "铣切", target: "颅骨骨窗", independence: Cm3Independence.AuxiliaryStep);
        var cranRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            craniotomyApproach,
            [VerifiedEvidence("ev-cran1", "op-cran-app", "action", "钻孔铣切颅骨形成骨窗")],
            snapshot,
            CoPerformedSessionFacts: [hematomaFact]));
        cranRes.Candidates.Should().BeEmpty();
        cranRes.ReviewReasons.Should().Contain(r => r.StartsWith("SubsumedRoutineStep:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RealWorkbook_BreastConservingSurgery_Hits8521_AxillaryNode4023And4051_BlocksTitleOnlyNeuroVascularExplore()
    {
        var snapshot = RealSnapshot.Value;
        var matcher = new Cm3IndexMatcher(aliasStore: Cm3TerminologyAliasStore.CreateFromEmbeddedV1());

        // 1. 左乳腺癌保乳局部扩大切除术 -> 经词证库（保乳术->肿块切除术/切除术，乳腺->乳房，癌肿->病损）命中 85.21，
        // 且闭集若误推 #12001 乳腺部分切除术（根治）必须被根治越界防护拦截，绝不落 85.43
        var bcsFact = new Cm3OperationFact(
            FactId: "op-bcs-main",
            SessionId: "s-bcs-1",
            Action: new("扩大切除术", "Excision"),
            Target: new("左乳腺癌肿", "Breast"),
            AnatomicalSite: "左乳腺",
            Subsite: null,
            Laterality: Cm3Laterality.Left,
            AnatomicalLayer: null,
            Approach: null,
            Extent: "局部",
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["ev-bcs1"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.95,
            ReviewFlags: Array.Empty<string>(),
            SourceTitleText: "左乳腺癌保乳术");

        var bcsRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            bcsFact,
            [VerifiedEvidence("ev-bcs1", "op-bcs-main", "action", "左乳腺癌保乳术，癌肿扩大切除")],
            snapshot,
            ClosedSetAlignment: new Cm3ClosedSetAlignment("op-bcs-main", [12001], Array.Empty<string>())));

        bcsRes.SearchCompleted.Should().BeTrue();
        bcsRes.Candidates.Select(c => c.CodeExpression).Should().Contain("85.21");
        bcsRes.Candidates.Select(c => c.CodeExpression).Should().NotContain(["85.43", "85.23"]);

        // 2. 左腋窝淋巴结处理：范围未明（AuxiliaryStep + Uncertain）-> 命中 40.23 并保留 ReviewRequired 待核实；
        // 若明确根治性清扫（Extent="根治"）-> 命中 40.51
        var axillaUncertain = new Cm3OperationFact(
            FactId: "op-axilla-unc",
            SessionId: "s-bcs-1",
            Action: new("解剖", "Excision"),
            Target: new("淋巴结", "Lymph node"),
            AnatomicalSite: "腋窝",
            Subsite: null,
            Laterality: Cm3Laterality.Left,
            AnatomicalLayer: null,
            Approach: null,
            Extent: null,
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Uncertain,
            Independence: Cm3Independence.AuxiliaryStep,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["ev-ax1"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.80,
            ReviewFlags: Array.Empty<string>());

        var axUncRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            axillaUncertain,
            [VerifiedEvidence("ev-ax1", "op-axilla-unc", "action", "解剖腋窝，见肿大淋巴结数枚")],
            snapshot,
            CoPerformedSessionFacts: [bcsFact]));
        axUncRes.Status.Should().Be(Cm3MatchStatus.ReviewRequired,
            $"candidates=[{string.Join(", ", axUncRes.Candidates.Select(c => $"{c.CodeExpression}({string.Join("->", c.FullIndexPath)})"))}]");
        axUncRes.Candidates.Select(c => c.CodeExpression).Should().Contain("40.23");

        var axillaRadical = axillaUncertain with
        {
            FactId = "op-axilla-rad",
            Action = new("清扫术", "Excision"),
            Extent = "根治",
            ExecutionStatus = Cm3ExecutionStatus.Performed,
            Independence = Cm3Independence.Independent
        };
        var axRadRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            axillaRadical,
            [VerifiedEvidence("ev-ax2", "op-axilla-rad", "action", "左腋窝淋巴结根治性清扫术")],
            snapshot,
            CoPerformedSessionFacts: [bcsFact]));
        axRadRes.Status.Should().Be(Cm3MatchStatus.ExactMatch,
            $"candidates=[{string.Join(", ", axRadRes.Candidates.Select(c => $"{c.CodeExpression}({string.Join("->", c.FullIndexPath)})"))}]");
        axRadRes.Candidates.Should().ContainSingle(c => c.CodeExpression == "40.51");

        // 3. 标题提及“左上肢神经血管探查术”，但同场存在主切除术且正文仅见标题/保留神经脉管（无独立神经/血管切开操作）-> 拦截 04.04 与 38.03
        var nvExploreFact = new Cm3OperationFact(
            FactId: "op-nv-exp",
            SessionId: "s-bcs-1",
            Action: new("探查", "Exploration"),
            Target: new("左上肢神经血管", "Left Upper Limb Nerve and Vessel"),
            AnatomicalSite: null,
            Subsite: null,
            Laterality: Cm3Laterality.Left,
            AnatomicalLayer: null,
            Approach: null,
            Extent: null,
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["ev-nv1"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.90,
            ReviewFlags: Array.Empty<string>(),
            SourceTitleText: "左上肢神经血管探查术");

        var nvRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            nvExploreFact,
            [new Cm3OperationEvidence("ev-nv1", "op-nv-exp", "s-bcs-1", "action", "行左乳腺癌保乳术+左上肢神经血管探查术", 0, 19, "Utf16CodeUnit", "手术经过", Cm3EvidenceVerification.Verified, Cm3EvidenceRole.DirectExecution)],
            snapshot,
            CoPerformedSessionFacts: [bcsFact]));

        nvRes.Status.Should().Be(Cm3MatchStatus.ReviewRequired);
        nvRes.Candidates.Should().BeEmpty();
        nvRes.ReviewReasons.Should().Contain(r => r.StartsWith("TitleBodyDiscrepancy:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task RealWorkbook_AbdominalModifiedRadicalHysterectomy_BSO_Enterolysis_Hits6869_6561_5459_And6589Review()
    {
        var snapshot = RealSnapshot.Value;
        var matcher = new Cm3IndexMatcher(aliasStore: Cm3TerminologyAliasStore.CreateFromEmbeddedV1());

        // 1. 腹式次广泛全子宫切除术 -> 精准唯一命中 68.69（子宫切除术 NOS -> 腹的 -> 根治性（改良）（沃特海姆）），排除 68.39 / 68.49
        var hystFact = new Cm3OperationFact(
            FactId: "op-hyst",
            SessionId: "s-gyn-1",
            Action: new("切除术", "Hysterectomy"),
            Target: new("子宫", "Uterus"),
            AnatomicalSite: "子宫",
            Subsite: null,
            Laterality: Cm3Laterality.NotApplicable,
            AnatomicalLayer: null,
            Approach: "腹式",
            Extent: "次广泛",
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["ev-g1"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.95,
            ReviewFlags: Array.Empty<string>(),
            SourceTitleText: "腹式次广泛全子宫切除术");

        var hystRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            hystFact,
            [VerifiedEvidence("ev-g1", "op-hyst", "action", "腹式次广泛全子宫切除术")],
            snapshot));

        hystRes.Status.Should().Be(Cm3MatchStatus.ExactMatch,
            $"candidates=[{string.Join(", ", hystRes.Candidates.Select(c => $"{c.CodeExpression}({string.Join("->", c.FullIndexPath)})"))}]");
        hystRes.Candidates.Should().ContainSingle(c => c.CodeExpression == "68.69");
        hystRes.Candidates.Select(c => c.CodeExpression).Should().NotContain(["68.39", "68.49"]);

        // 2. 双输卵管、卵巢切除术（开腹） -> 精准唯一命中 65.61（输卵管卵巢切除术 -> 双侧（同期手术）），排除单侧 65.39 与腹腔镜 65.63
        var bsoFact = new Cm3OperationFact(
            FactId: "op-bso",
            SessionId: "s-gyn-1",
            Action: new("切除术", "Salpingo-oophorectomy"),
            Target: new("双输卵管、卵巢", "Fallopian tube and ovary"),
            AnatomicalSite: "双输卵管、卵巢",
            Subsite: null,
            Laterality: Cm3Laterality.Bilateral,
            AnatomicalLayer: null,
            Approach: "开腹",
            Extent: null,
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["ev-g2"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.95,
            ReviewFlags: Array.Empty<string>(),
            SourceTitleText: "双输卵管、卵巢切除术");

        var bsoRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            bsoFact,
            [VerifiedEvidence("ev-g2", "op-bso", "action", "双输卵管、卵巢切除术")],
            snapshot,
            CoPerformedSessionFacts: [hystFact]));

        bsoRes.Status.Should().Be(Cm3MatchStatus.ExactMatch,
            $"candidates=[{string.Join(", ", bsoRes.Candidates.Select(c => $"{c.CodeExpression}({string.Join("->", c.FullIndexPath)})"))}]");
        bsoRes.Candidates.Should().ContainSingle(c => c.CodeExpression == "65.61");
        bsoRes.Candidates.Select(c => c.CodeExpression).Should().NotContain(["65.39", "65.63"]);

        // 3. 肠粘连松解术（开腹） -> 精准唯一命中 54.59（排除腹腔镜 54.51）
        var enterolysisFact = new Cm3OperationFact(
            FactId: "op-ent",
            SessionId: "s-gyn-1",
            Action: new("粘连松解术", "Lysis of adhesions"),
            Target: new("肠", "Intestine"),
            AnatomicalSite: "肠管",
            Subsite: null,
            Laterality: Cm3Laterality.NotApplicable,
            AnatomicalLayer: null,
            Approach: "开腹",
            Extent: null,
            DeviceOrMaterial: Array.Empty<string>(),
            ExecutionStatus: Cm3ExecutionStatus.Performed,
            Independence: Cm3Independence.Independent,
            TemporalScope: Cm3TemporalScope.CurrentProcedure,
            EvidenceIds: ["ev-g3"],
            Relations: Array.Empty<Cm3OperationRelation>(),
            ExtractionConfidence: 0.95,
            ReviewFlags: Array.Empty<string>(),
            SourceTitleText: "肠粘连松解术");

        var entRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            enterolysisFact,
            [VerifiedEvidence("ev-g3", "op-ent", "action", "肠粘连松解术")],
            snapshot,
            CoPerformedSessionFacts: [hystFact, bsoFact]));

        entRes.Status.Should().Be(Cm3MatchStatus.ExactMatch,
            $"candidates=[{string.Join(", ", entRes.Candidates.Select(c => $"{c.CodeExpression}({string.Join("->", c.FullIndexPath)})"))}]");
        entRes.Candidates.Should().ContainSingle(c => c.CodeExpression == "54.59");

        // 4. 输卵管、卵巢粘连松解（AuxiliaryStep）-> 命中 65.89 且强制 ReviewRequired 待核实独立性
        var adnexaLysisFact = enterolysisFact with
        {
            FactId = "op-adn-lys",
            Target = new("输卵管、卵巢", "Tubo-ovarian"),
            AnatomicalSite = "双侧输卵管、卵巢",
            Independence = Cm3Independence.AuxiliaryStep,
            SourceTitleText = null,
            EvidenceIds = ["ev-g4"]
        };
        var adnRes = await matcher.MatchAsync(new Cm3IndexMatchRequest(
            adnexaLysisFact,
            [VerifiedEvidence("ev-g4", "op-adn-lys", "action", "松解双侧输卵管、卵巢与侧腹膜粘连")],
            snapshot,
            CoPerformedSessionFacts: [hystFact, bsoFact]));

        adnRes.Status.Should().Be(Cm3MatchStatus.ReviewRequired,
            $"candidates=[{string.Join(", ", adnRes.Candidates.Select(c => $"{c.CodeExpression}({string.Join("->", c.FullIndexPath)})"))}]");
        adnRes.Candidates.Should().ContainSingle(c => c.CodeExpression == "65.89");
    }
}
