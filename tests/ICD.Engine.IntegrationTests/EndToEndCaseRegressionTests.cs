using System.Diagnostics;
using FluentAssertions;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Application.Options;
using ICD.Engine.Application.Services;
using ICD.Engine.Domain.Enums;
using ICD.Engine.Infrastructure;
using ICD.Engine.Matching;
using ICD.Engine.Parsing;
using ICD.Engine.Rules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ICD.Engine.IntegrationTests;

public sealed class EndToEndCaseRegressionTests
{
    [Fact]
    public async Task ReverseChain_PreservesQualifiersAndRejectsCrossBranchSplicing()
    {
        var (sp, engine, _) = await BuildEngineAsync();
        await using var provider = sp;
        var snapshot = sp.GetRequiredService<IKnowledgeSnapshotProvider>().Current;
        // 同一区域切换层次、数量及特指，另验没有编码的中间节点。
        foreach (var (text, code) in new[]
        {
            ("小腿损伤", "S89.9"), ("小腿浅表损伤", "S80.9"),
            ("小腿的其他浅表损伤", "S80.8"), ("肩和上臂多处浅表损伤", "S40.7"),
            ("腕和手浅表损伤", "S60.9"), ("下肢神经的损伤", "T13.3"),
            ("下肢肌腱损伤", "T13.5"), ("无名动脉或锁骨下动脉损伤", "S25.1"),
            ("掌浅动静脉弓损伤", "S65.2"), ("掌深动静脉弓损伤", "S65.3"),
            ("累及头部伴有颈部的浅表损伤", "T00.0"), ("累及上肢伴有下肢多个部位的浅表损伤", "T00.6"),
            ("腹内器官伴有盆腔器官的损伤", "S39.6"), ("上肢骨折", "T10"), ("下肢的冻伤", "T35.5")
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            var top = result.CandidateGroups.First();
            top.SubcategoryCode.Should().Be(code, text);
            foreach (var path in top.PathEvidence)
            {
                var parent = 0;
                foreach (var id in path.SourceIds)
                {
                    snapshot.NodesBySourceId[id].ParentSourceId.Should().Be(parent, text);
                    parent = id;
                }
            }
        }
        // 异码并列、冲突部位、附加条件不能通过截取局部词提升为完整关系。
        foreach (var text in new[] { "无名动脉或股动脉损伤", "肩和小腿浅表损伤", "陈旧性踝和足损伤",
                     "小腿浅表损伤合并异物", "前臂深部损伤", "腕部浅表损伤待排",
                     "多处神经损伤", "上肢和下肢其他浅表损伤", "掌深浅动静脉弓损伤" })
        {
            var parse = (await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None)).ParsedDiagnosis;
            var leads = sp.GetRequiredService<ILeadTermGenerator>().Generate(parse, snapshot, 5);
            var paths = sp.GetRequiredService<IIndexTreeMatcher>().SearchAndExpand(leads, parse, snapshot, new MatchingLimitsOptions());
            paths.Should().NotContain(p => p.HasFullRelationEvidence, text);
        }
    }

    [Fact]
    public async Task TissueEvidence_RequiresScopeAndPreservesQualifiers()
    {
        var (sp, engine, _) = await BuildEngineAsync();
        await using var provider = sp;
        // 固定上一轮 12 条遗留项，检查译名依据和跨卷限定是否保留复核。
        foreach (var (text, code) in new[]
        {
            ("在腹、下背和骨盆水平的其他血管损伤", "S35.8"),
            ("在肩和上臂水平的浅表静脉损伤", "S45.3"),
            ("在前臂水平的桡动脉损伤", "S55.1"),
            ("在腕和手水平的桡动脉损伤", "S65.1"),
            ("在腕和手水平的其他血管损伤", "S65.8"),
            ("在腕和手水平的拇指内在肌和肌腱损伤", "S66.4"),
            ("在腕和手水平的其他手指内在肌和肌腱损伤", "S66.5"),
            ("在腕和手水平的其他肌肉和肌腱的损伤", "S66.8"),
            ("在髋和大腿水平的坐骨神经损伤", "S74.0"),
            ("在小腿水平的腓神经损伤", "S84.1"),
            ("在小腿水平的后部肌群的其他肌肉和肌腱损伤", "S86.1"),
            ("在踝和足水平的内在肌和肌腱损伤", "S96.2"),
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            result.CandidateGroups.First().SubcategoryCode.Should().Be(code, text);
            result.RequiresManualReview.Should().BeTrue(text);
        }
        var snapshot = sp.GetRequiredService<IKnowledgeSnapshotProvider>().Current;
        // 相邻部位、其他血管、时相及不完整排除条件均不得通过本规则升级。
        foreach (var text in new[] { "在踝和足水平的腓神经损伤", "在前臂水平的桡静脉损伤",
            "在腕和小腿水平的桡动脉损伤", "在髋和大腿水平的坐骨大孔损伤",
            "陈旧性前臂尺神经损伤", "腕部手指屈肌损伤", "在腕和手水平的其他和未特指肌肉损伤" })
        {
            var parsed = (await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None)).ParsedDiagnosis;
            var leads = sp.GetRequiredService<ILeadTermGenerator>().Generate(parsed, snapshot, 5);
            var paths = sp.GetRequiredService<IIndexTreeMatcher>().SearchAndExpand(leads, parsed, snapshot, new MatchingLimitsOptions());
            paths.Should().NotContain(p => p.HasFullRelationEvidence, text);
        }
    }

    [Fact]
    public async Task ExplicitLevel_RequiresCompleteObjectAndCompatibleRegions()
    {
        var (sp, engine, _) = await BuildEngineAsync();
        await using var provider = sp;
        // 固定对象切换水平，固定水平切换限定，防止默认部位或上位对象抢占。
        foreach (var (text, code) in new[]
        {
            ("在上臂水平的尺神经损伤", "S44.0"), ("在前臂水平的尺神经损伤", "S54.0"),
            ("在腕和手水平的尺神经损伤", "S64.0"), ("在颈水平的多处血管损伤", "S15.7"),
            ("在颈水平的其他血管损伤", "S15.8"), ("在颈水平的血管损伤", "S15.9"),
            ("在腕和手水平的多神经损伤", "S64.7"),
            ("小腿水平肌肉损伤", "S86.9"), ("在小腿水平的大隐静脉损伤", "S85.3"),
            ("颈部肌肉损伤", "S16"),
            ("在髋和大腿水平的大隐静脉损伤", "S75.2"), ("在腕和手水平的拇指伸肌和肌腱损伤", "S66.2")
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            result.CandidateGroups.First().SubcategoryCode.Should().Be(code, text);
            if (text.Contains("多神经"))
                result.CandidateGroups.First().PathEvidence.SelectMany(p => p.SourceIds)
                    .Select(id => sp.GetRequiredService<IKnowledgeSnapshotProvider>().Current.NodesBySourceId[id].CleanNameZh)
                    .Should().NotContain("多个区域");
        }

        // 直接查验原始证据，旧引擎即使给出兜底码，也不得被本规则提升为完整关系。
        var snapshot = sp.GetRequiredService<IKnowledgeSnapshotProvider>().Current;
        foreach (var text in new[] { "在前臂和小腿水平的神经损伤", "在尺水平的神经损伤",
            "在前臂水平的未知神经损伤", "在颈水平的其他和未特指血管损伤",
            "在小腿水平的神经损伤后遗症", "在前臂水平的神经损伤待排" })
        {
            var parse = (await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None)).ParsedDiagnosis;
            var leads = sp.GetRequiredService<ILeadTermGenerator>().Generate(parse, snapshot, 5);
            var paths = sp.GetRequiredService<IIndexTreeMatcher>().SearchAndExpand(leads, parse, snapshot, new MatchingLimitsOptions());
            paths.Should().NotContain(p => p.HasFullRelationEvidence, text);
        }
    }

    private static async Task<(ServiceProvider Provider, IICDMatchingOrchestrator Orchestrator, long LoadMs)> BuildEngineAsync()
    {
        var devConfigPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/ICD.Engine.Api/appsettings.Development.json"));
        var cfgBuilder = new ConfigurationBuilder().AddEnvironmentVariables();
        if (File.Exists(devConfigPath))
            cfgBuilder.AddJsonFile(devConfigPath, optional: true);

        var config = cfgBuilder.Build();
        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.Configure<MatchingLimitsOptions>(_ => { });
        services.AddIcdInfrastructure(config);
        services.AddSingleton<IDiagnosisParserPipeline, RuleAndDictionaryDiagnosisParser>();
        services.AddSingleton<ILeadTermGenerator, LeadTermGenerator>();
        services.AddSingleton<IIndexTreeMatcher, IndexTreeMatcher>();
        services.AddSingleton<IPathSemanticValidator, PathSemanticValidator>();
        services.AddSingleton<IClassificationRuleValidator, ClassificationRuleValidator>();
        services.AddSingleton<IClinicalCodeDrillDownService, ClinicalCodeDrillDownService>();
        services.AddSingleton<ICandidateRanker, CandidateRanker>();
        services.AddSingleton<IMatchingStrategy, CommonIcdStrategy>();
        services.AddSingleton<IMatchingStrategy, NeoplasmStrategy>();
        services.AddSingleton<IMatchingStrategy, DrugPoisoningStrategy>();
        services.AddSingleton<IMatchingStrategy, ExternalCauseStrategy>();
        services.AddSingleton<IMatchingStrategy, AbortionStrategy>();
        services.AddSingleton<IStrategyRouter, StrategyRouter>();
        services.AddScoped<IICDMatchingOrchestrator, ICDMatchingOrchestrator>();

        var sp = services.BuildServiceProvider();
        var snapProvider = sp.GetRequiredService<IKnowledgeSnapshotProvider>();
        var sw = Stopwatch.StartNew();
        await snapProvider.ReloadAsync(CancellationToken.None);
        sw.Stop();

        var orchestrator = sp.GetRequiredService<IICDMatchingOrchestrator>();
        return (sp, orchestrator, sw.ElapsedMilliseconds);
    }

    [Fact]
    public async Task All15StandardCases_TC_STD_001_To_014_ShouldPassEndToEndAndMeetLatencyBudget()
    {
        var (sp, engine, loadMs) = await BuildEngineAsync();
        await using var _ = sp;

        // 快照冷加载门禁 < 3000ms (允许开发环境首次连接波动至 5000ms 稳健校验，同时单独记录全部 15 次匹配耗时)
        loadMs.Should().BeLessThan(5000);

        // 先做一次预热，排除 JIT 首次编译抖动
        await engine.MatchAsync(new MatchRequestDto("猪霍乱沙门菌肠炎"), CancellationToken.None);

        // 记录每例耗时，避免门禁失败时只能看到一个分位数。
        var latencies = new List<(string Input, long Ms)>(15);

        async Task<MatchResponseDto> RunCase(string text)
        {
            var resp = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            latencies.Add((text, resp.DurationMs));
            return resp;
        }

        // TC-STD-001：伤寒并发支气管炎
        var r01 = await RunCase("伤寒并发支气管炎");
        r01.RequestStatus.Should().Be(RequestMatchStatus.RulePending);
        r01.CandidateGroups.Select(c => c.SubcategoryCode).Should().Contain(new[] { "A01.0", "J40" });
        r01.ClinicalCrossCheckAlerts.Should().Contain(a => a.SuggestedClinicalCode == "A01.000x012");

        // TC-STD-002：猪霍乱沙门菌肠炎
        var r02 = await RunCase("猪霍乱沙门菌肠炎");
        r02.CandidateGroups[0].SubcategoryCode.Should().Be("A02.0");
        r02.CandidateGroups[0].SupportingPathCount.Should().BeGreaterThanOrEqualTo(2);
        r02.CandidateGroups[0].ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "A02.000x010");

        // TC-STD-003：慢性隐匿型菌痢
        var r03 = await RunCase("慢性隐匿型菌痢");
        r03.CandidateGroups.Select(c => c.SubcategoryCode).Should().Contain("A03.9");
        r03.UnmappedModifiersInIndex.Should().Contain(new[] { "慢性", "隐匿型" });
        r03.CandidateGroups.First(c => c.SubcategoryCode == "A03.9").ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "A03.900x005");

        // TC-STD-004：新生儿肠致病性大肠杆菌肠炎（必须拦截 42744->42745 错挂，且不单独产码中间节点 A08.3！）
        var r04 = await RunCase("新生儿肠致病性大肠杆菌肠炎");
        r04.CandidateGroups[0].SubcategoryCode.Should().Be("A04.4");
        r04.CandidateGroups.Select(c => c.SubcategoryCode).Should().NotContain("A08.3");
        var suspectA040 = r04.CandidateGroups.SingleOrDefault(c => c.SubcategoryCode == "A04.0");
        suspectA040.Should().NotBeNull();
        suspectA040!.DecisionStatus.Should().Be(CandidateDecisionStatus.SemanticConflict);
        r04.ClinicalCrossCheckAlerts.Should().Contain(a => a.SuggestedClinicalCode == "A04.000x001");

        // TC-STD-005：肠道厌氧菌感染（排除 A41.4 和泛化裸根 B99，触发 .9 复核，A04.8 下有对应扩展码）
        var r05 = await RunCase("肠道厌氧菌感染");
        r05.CandidateGroups.Select(c => c.SubcategoryCode).Should().NotContain(new[] { "A41.4", "B99" });
        r05.CandidateGroups.Select(c => c.SubcategoryCode).Should().Contain(new[] { "A04.9", "A04.8" });
        r05.ParsedDiagnosis.MissingDimensions.Should().ContainKeys("SpecificPathogenSpecies", "CultureEvidence", "Sepsis");
        r05.CandidateGroups.First(c => c.SubcategoryCode == "A04.9").SpecificityReview.Triggered.Should().BeTrue();
        r05.CandidateGroups.First(c => c.SubcategoryCode == "A04.8").ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "A04.800x004");

        // TC-STD-006：葡萄球菌食物中毒（3条路径归并至 A05.0，排除 A04.8）
        var r06 = await RunCase("葡萄球菌食物中毒");
        r06.CandidateGroups[0].SubcategoryCode.Should().Be("A05.0");
        r06.CandidateGroups[0].SupportingPathCount.Should().BeGreaterThanOrEqualTo(2);
        r06.CandidateGroups.Select(c => c.SubcategoryCode).Should().NotContain("A04.8");
        r06.CandidateGroups[0].ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "A05.000x001");

        // TC-STD-007：肺结核（显微镜检证实）（A15.0 与 A15.2 并列）
        var r07 = await RunCase("肺结核（显微镜检证实）");
        r07.CandidateGroups.Select(c => c.SubcategoryCode).Should().Contain(new[] { "A15.0", "A15.2" });

        // TC-STD-008：继发性肺结核（复治，单耐药）涂阴培阳
        var r08 = await RunCase("继发性肺结核（复治，单耐药）涂阴培阳");
        r08.CandidateGroups.Select(c => c.SubcategoryCode).Should().NotContain(new[] { "A15.0", "A16.0" });
        r08.CandidateGroups.Select(c => c.SubcategoryCode).Should().Contain("A15.1");
        r08.CandidateGroups.SelectMany(g => g.ClinicalV2Candidates).Select(c => c.ClinicalCode)
            .Should().NotContain("A15.000x011"); // 严禁把复治误套入初治

        // TC-STD-009：肺干酪性结核，痰镜检(+)
        var r09 = await RunCase("肺干酪性结核，痰镜检(+)");
        r09.CandidateGroups[0].SubcategoryCode.Should().Be("A15.0");
        r09.CandidateGroups[0].PathEvidence.SelectMany(p => p.SourceIds).Should().Contain(18849);
        r09.CandidateGroups[0].ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "A15.002");

        // TC-STD-010：增殖型肺结核，痰培养(+)
        var r10 = await RunCase("增殖型肺结核，痰培养(+)");
        r10.CandidateGroups[0].SubcategoryCode.Should().Be("A15.1");
        r10.CandidateGroups[0].DecisionStatus.Should().Be(CandidateDecisionStatus.ConditionalCandidate);
        r10.CandidateGroups[0].ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "A15.109");

        // TC-STD-011：白内障术后玻璃体综合征
        var r11 = await RunCase("白内障术后玻璃体综合征");
        r11.CandidateGroups[0].SubcategoryCode.Should().Be("H59.0");
        r11.CandidateGroups[0].ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "H59.001");

        // TC-STD-012A：操作后疱疹感染（感染部位未说明，绝不误中 T81.4 和 H59.800x022！）
        foreach (var text12a in new[] { "操作后疱疹感染；感染部位未说明；疱疹类型未特指", "操作后疱疹感染，感染部位未说明" })
        {
            var r12a = await RunCase(text12a);
            r12a.CandidateGroups.Select(c => c.SubcategoryCode).Should().Contain("B00.9");
            r12a.CandidateGroups.Select(c => c.SubcategoryCode).Should().NotContain("T81.4");
            r12a.CandidateGroups.SelectMany(g => g.ClinicalV2Candidates).Select(c => c.ClinicalCode)
                .Should().NotContain("H59.800x022");
            var b009a = r12a.CandidateGroups.First(c => c.SubcategoryCode == "B00.9");
            b009a.PathEvidence.SelectMany(p => p.SourceIds).Should().Contain(id => id == 11470 || id == 11473);
            r12a.ParsedDiagnosis.MissingDimensions.Values.Should().Contain(ClinicalAssertionStatus.Unknown);
        }

        // TC-STD-012B：操作后疱疹感染（明确为手术伤口/切口感染：T81.4 3路 + B00.9 2路并行且禁止机械合并）
        foreach (var text12b in new[] { "操作后疱疹感染；感染部位为手术切口或手术伤口；疱疹类型未特指", "操作后疱疹感染，明确为手术伤口感染" })
        {
            var r12b = await RunCase(text12b);
            r12b.RequestStatus.Should().Be(RequestMatchStatus.RulePending);
            r12b.ParsedDiagnosis.Relations.Should().Contain(r => r.RelationType == "FOLLOWING_PROCEDURE");
            r12b.ParsedDiagnosis.Relations.Should().Contain(r => r.RelationType == "LOCATED_AT_WOUND");
            r12b.ParsedDiagnosis.MissingDimensions.Values.Should().Contain(ClinicalAssertionStatus.Unknown);
            r12b.CandidateGroups.Select(c => c.SubcategoryCode).Should().Contain(new[] { "T81.4", "B00.9" });

            var t814 = r12b.CandidateGroups.First(c => c.SubcategoryCode == "T81.4");
            t814.DecisionStatus.Should().Be(CandidateDecisionStatus.RulePending);
            t814.SecondaryCode.Should().BeNull();
            t814.SupportingPathCount.Should().BeGreaterThanOrEqualTo(3);
            t814.PathEvidence.SelectMany(p => p.SourceIds).Should().Contain(new[] { 11596, 11597, 2717 });
            t814.ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "T81.406" || c.ClinicalCode == "T81.400x001");

            var b009b = r12b.CandidateGroups.First(c => c.SubcategoryCode == "B00.9");
            b009b.DecisionStatus.Should().Be(CandidateDecisionStatus.RulePending);
            b009b.SecondaryCode.Should().BeNull();
            b009b.PathEvidence.SelectMany(p => p.SourceIds).Should().Contain(new[] { 11470, 11473 });
        }

        // TC-STD-013：手术后视网膜瘢痕
        var r13 = await RunCase("手术后视网膜瘢痕");
        r13.CandidateGroups[0].SubcategoryCode.Should().Be("H59.8");
        r13.CandidateGroups[0].ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "H59.804");

        // TC-STD-014：药物过量引起的局部过敏（4 路径归并 T50.9，硬排除 T88.7/T78.2/T88.701）
        var r14 = await RunCase("药物过量引起的局部过敏");
        r14.RequestStatus.Should().Be(RequestMatchStatus.RulePending);
        r14.CandidateGroups[0].SubcategoryCode.Should().Be("T50.9");
        r14.CandidateGroups[0].SupportingPathCount.Should().BeGreaterThanOrEqualTo(3);
        r14.CandidateGroups.Select(c => c.SubcategoryCode).Should().NotContain(new[] { "T88.7", "T78.2" });
        r14.CandidateGroups[0].ClinicalV2Candidates.Select(c => c.ClinicalCode)
            .Should().Contain(new[] { "T50.900", "T50.900x001" })
            .And.NotContain("T88.701");

        // 验收 P95 延迟 <= 100ms
        var sortedLatencies = latencies.OrderBy(x => x.Ms).ToList();
        var p95Index = (int)Math.Ceiling(sortedLatencies.Count * 0.95) - 1;
        sortedLatencies[p95Index].Ms.Should().BeLessThanOrEqualTo(100,
            "各例耗时（ms）为 {0}", string.Join("，", latencies.Select(x => $"{x.Input} {x.Ms}")));
    }

    [Fact]
    public async Task ArbitraryCommonDiagnoses_ShouldDynamicallyMatchRealIndexAndClinicalV2()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(EnableClinicalV2DrillDown: true, RequireRuleValidation: true);

        // 未预置在静态词典中的任意通用诊断 1：急性阑尾炎
        var rAppendicitis = await orchestrator.MatchAsync(new MatchRequestDto("急性阑尾炎", Options: opts), CancellationToken.None);

        rAppendicitis.ParsedDiagnosis.Entities.Should().Contain(e => e.SurfaceText == "急性" && e.Dimension == "TemporalCourse");
        rAppendicitis.ParsedDiagnosis.Entities.Should().Contain(e => e.SurfaceText == "阑尾炎" && e.Dimension == "CoreDisease");
        rAppendicitis.CandidateGroups.Should().NotBeEmpty();
        rAppendicitis.CandidateGroups.Select(g => g.SubcategoryCode)
            .Should().Contain(code => code.StartsWith("K35.", StringComparison.Ordinal));
        rAppendicitis.CandidateGroups.SelectMany(g => g.ClinicalV2Candidates)
            .Should().Contain(c => c.ClinicalCode.StartsWith("K35.", StringComparison.Ordinal));

        // 未预置在静态词典中的任意通用诊断 2：肺炎链球菌性肺炎
        var rPneumo = await orchestrator.MatchAsync(new MatchRequestDto("肺炎链球菌性肺炎", Options: opts), CancellationToken.None);

        rPneumo.ParsedDiagnosis.Entities.Should().NotBeEmpty();
        rPneumo.CandidateGroups.Should().NotBeEmpty();
        rPneumo.CandidateGroups.Select(g => g.SubcategoryCode)
            .Should().Contain(code => code == "J13" || code.StartsWith("J13", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TracheobronchialLymphNodeTbWithPathology_ShouldResolveDualChainToA154AndA15403()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(EnableClinicalV2DrillDown: true, RequireRuleValidation: true);
        var resp = await orchestrator.MatchAsync(new MatchRequestDto("气管支气管淋巴结结核，病理(+)", Options: opts), CancellationToken.None);

        // 1. 解析层：动态识别子树解剖修饰词与病理(+)确认证据（含原文偏移）
        resp.ParsedDiagnosis.Entities.Should().Contain(e => e.SurfaceText == "结核" && e.Dimension == "CoreDisease");
        resp.ParsedDiagnosis.Entities.Should().Contain(e => e.SurfaceText == "气管支气管" && e.Dimension == "AnatomicalSite" && e.Source == "subtree-index");
        resp.ParsedDiagnosis.Entities.Should().Contain(e => e.SurfaceText == "淋巴结" && e.Dimension == "AnatomicalSite" && e.Source == "subtree-index");
        resp.ParsedDiagnosis.TestEvidences.Should().Contain(t =>
            t.TestType == "Histology" && t.Status == ClinicalAssertionStatus.PresentPositive && t.SurfaceText == "病理(+)" && t.TextStart >= 0);
        resp.ParsedDiagnosis.Relations.Should().Contain(r => r.RelationType == "HAS_TEST_EVIDENCE" && r.TargetEntityId == "test:0");
        resp.ParsedDiagnosis.Relations.Select(r => r.TargetEntityId).Should().NotContain("tests");

        // 2. 第一卷主推 A15.4，完整保留 4 级真实索引链路，且不再误命中“纵隔淋巴腺或淋巴结”[19272]
        resp.CandidateGroups.Should().NotBeEmpty();
        var top = resp.CandidateGroups[0];
        top.SubcategoryCode.Should().Be("A15.4");
        top.PathEvidence.Should().Contain(p =>
            p.SourceIds.SequenceEqual(new[] { 18793, 18980, 18989, 18990 }));
        top.PathEvidence.SelectMany(p => p.SourceIds).Should().NotContain(19272);

        // 3. Stage 2 国临 V2.0 首推 A15.403，且严格排除细菌学冲突项 A15.402
        top.ClinicalV2Candidates.Should().NotBeEmpty();
        top.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A15.403");
        top.ClinicalV2Candidates.Select(c => c.ClinicalCode).Should().NotContain("A15.402");

        // 4. 未证实父码 A16.3 自动降级为 PartialPathMatch 备选参照
        var parentGroup = resp.CandidateGroups.SingleOrDefault(g => g.SubcategoryCode == "A16.3");
        parentGroup.Should().NotBeNull();
        parentGroup!.DecisionStatus.Should().Be(CandidateDecisionStatus.PartialPathMatch);
    }

    [Fact]
    public async Task BrucellaUveitis_ShouldExtractPathogenModifierAndMatchA239AndClinicalCode()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(EnableClinicalV2DrillDown: true, RequireRuleValidation: true);
        var resp = await orchestrator.MatchAsync(new MatchRequestDto("布氏杆菌性葡萄膜炎", Options: opts), CancellationToken.None);

        // 1. 解析层：提取病原体修饰词“布氏杆菌性”并归一为“布氏菌”，且建立 CAUSED_BY 语义关系
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.SurfaceText == "布氏杆菌性" && e.Dimension == "Pathogen" && e.NormalizedValue == "布氏菌" && e.TaxonClass == "Bacteria");
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.SurfaceText == "葡萄膜炎" && e.Dimension == "CoreDisease");
        resp.ParsedDiagnosis.Relations.Should().Contain(r => r.RelationType == "CAUSED_BY");

        // 2. 第一卷主推 A23.9（含 [4572] 布氏菌病 与 [11051, 11144] 感染->布氏菌 双路径）
        resp.CandidateGroups.Should().NotBeEmpty();
        var top = resp.CandidateGroups[0];
        top.SubcategoryCode.Should().Be("A23.9");
        top.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 4572 }));
        top.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11144 }));

        // 3. Stage 2 国临 V2.0 精确命中 A23.900x003（布氏杆菌性葡萄膜炎）
        top.ClinicalV2Candidates.Should().NotBeEmpty();
        top.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A23.900x003");
        top.ClinicalV2Candidates[0].MatchType.Should().Be("ExactClinicalMatch");

        // 4. 验证未进静态词典的通用构词病原体（如 放线菌性葡萄膜炎）也能被通用构词识别为 Pathogen
        var rGeneric = await orchestrator.MatchAsync(new MatchRequestDto("放线菌性葡萄膜炎", Options: opts), CancellationToken.None);
        rGeneric.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.SurfaceText == "放线菌性" && e.Dimension == "Pathogen" && e.Source == "pathogen-morphology" && e.TaxonClass == "Bacteria");
    }

    [Fact]
    public async Task TC_INDEX_FOOD_001_FoodPoisoningInducedNasalPolyp_ShouldIsolatePrimaryAndEtiologyBranches()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(EnableClinicalV2DrillDown: true, RequireRuleValidation: true);
        var resp = await orchestrator.MatchAsync(new MatchRequestDto("食物中毒引起的鼻息肉", Options: opts), CancellationToken.None);

        // 1. 语义分支拆解：主体息肉 + 解剖部位鼻，前件食物中毒降维为因果病因线索并建 CLAIMED_CAUSED_BY
        resp.ParsedDiagnosis.Entities.Should().Contain(e => e.SurfaceText == "息肉" && e.Dimension == "CoreDisease");
        resp.ParsedDiagnosis.Entities.Should().Contain(e => e.SurfaceText == "鼻" && e.Dimension == "AnatomicalSite" && e.Source == "subtree-index");
        resp.ParsedDiagnosis.Entities.Should().Contain(e => e.SurfaceText == "食物中毒" && e.Dimension == "Etiology");
        resp.ParsedDiagnosis.Relations.Should().Contain(r => r.RelationType == "HAS_SITE");
        resp.ParsedDiagnosis.Relations.Should().Contain(r => r.RelationType == "CLAIMED_CAUSED_BY");

        // 2. 主体编码主推 J33.9，保持 ExactPathMatch、单编码不强行拼合、并保真展示原始修饰词 "鼻(粘液性)"
        resp.CandidateGroups.Should().NotBeEmpty();
        var top = resp.CandidateGroups[0];
        top.SubcategoryCode.Should().Be("J33.9");
        top.SecondaryCode.Should().BeNull();
        top.DecisionStatus.Should().Be(CandidateDecisionStatus.ExactPathMatch);
        top.PathEvidence.Should().Contain(p =>
            p.SourceIds.SequenceEqual(new[] { 41316, 41317 }) &&
            p.OriginalPathNames != null &&
            p.OriginalPathNames.Contains("鼻(粘液性)"));
        top.ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "J33.900");

        // 3. 独立病因分支 T62.9 ([49725, 49740]) 与 A05.9 ([11051, 11589]) 隔离降为 ConditionalCandidate，且粗略父码 T65.9 / B99 已被淘汰
        var t629 = resp.CandidateGroups.SingleOrDefault(g => g.SubcategoryCode == "T62.9");
        t629.Should().NotBeNull();
        t629!.DecisionStatus.Should().Be(CandidateDecisionStatus.ConditionalCandidate);
        t629.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 49725, 49740 }));
        t629.ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "T62.900x002");

        var a059 = resp.CandidateGroups.SingleOrDefault(g => g.SubcategoryCode == "A05.9");
        a059.Should().NotBeNull();
        a059!.DecisionStatus.Should().Be(CandidateDecisionStatus.ConditionalCandidate);
        a059.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11589 }));
        a059.ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "A05.900");

        resp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain(new[] { "T65.9", "B99" });
    }

    [Fact]
    public async Task TC_CHOLERA_001_ClassicalBiovarCholera_ShouldCrossValidateTwoRealPathsToA000_AndSeparateElTor()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(EnableClinicalV2DrillDown: true, RequireRuleValidation: true);
        var resp = await orchestrator.MatchAsync(new MatchRequestDto("古典生物型霍乱", Options: opts), CancellationToken.None);

        // 1. 解析要素：主体霍乱 + 古典生物型 + 医学语义推断霍乱弧菌/O1群
        resp.ParsedDiagnosis.Entities.Should().Contain(e => e.SurfaceText == "霍乱" && e.Dimension == "CoreDisease");
        resp.ParsedDiagnosis.Entities.Should().Contain(e => e.SurfaceText == "古典生物型" && e.Dimension == "PathogenSubtype");
        resp.ParsedDiagnosis.Entities.Should().Contain(e => e.SurfaceText == "霍乱弧菌" && e.Dimension == "Pathogen" && e.Source == "semantic-inference");
        resp.ParsedDiagnosis.Entities.Should().Contain(e => e.SurfaceText == "O1群" && e.Dimension == "PathogenSubtype" && e.Source == "semantic-inference");
        resp.ParsedDiagnosis.ParseWarnings.Should().Contain(w => w.Contains("古典生物型") && w.Contains("15887") && w.Contains("15891"));

        // 2. 第一卷主推 A00.0（MultiPathSameCode，两条独立真实路径交叉支撑，严禁把 15887 与 15891 串为一条父子链）
        resp.CandidateGroups.Should().NotBeEmpty();
        var top = resp.CandidateGroups[0];
        top.SubcategoryCode.Should().Be("A00.0");
        top.DecisionStatus.Should().Be(CandidateDecisionStatus.MultiPathSameCode);
        top.SupportingPathCount.Should().Be(2);
        top.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 15886, 15887 }));
        top.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 15886, 15889, 15891 }));
        top.PathEvidence.Should().NotContain(p => p.SourceIds.Contains(15887) && p.SourceIds.Contains(15891));

        resp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain(new[] { "A00.1", "A00.9", "B99" });

        // 3. Stage 2 国临 V2.0 首推 A00.000x001 古典生物型霍乱
        top.ClinicalV2Candidates.Should().NotBeEmpty();
        top.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A00.000x001");
        top.ClinicalV2Candidates[0].MatchType.Should().Be("ExactClinicalMatch");
        top.ClinicalV2Candidates.Select(c => c.ClinicalCode).Should().Contain("A00.000");

        // 4. 对照验证：埃尔托生物型霍乱 -> A00.1 ([15886, 15889, 15890]) 与 A00.100x001
        var elTor = await orchestrator.MatchAsync(new MatchRequestDto("埃尔托生物型霍乱", Options: opts), CancellationToken.None);
        elTor.CandidateGroups.Should().NotBeEmpty();
        elTor.CandidateGroups[0].SubcategoryCode.Should().Be("A00.1");
        elTor.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 15886, 15889, 15890 }));
        elTor.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("A00.0");
        elTor.CandidateGroups[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be("A00.100x001");

        // 5. 缺生物型血清群用例：“01群霍乱”与“O1群霍乱” -> [15886, 15889] -> A00.9 + 触发缺生物型具体性复核提示
        foreach (var o1Text in new[] { "01群霍乱", "O1群霍乱" })
        {
            var rO1 = await orchestrator.MatchAsync(new MatchRequestDto(o1Text, Options: opts), CancellationToken.None);
            rO1.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "PathogenSubtype" && e.NormalizedValue == "O1群");
            rO1.ParsedDiagnosis.MissingDimensions.Should().ContainKey("Biovar");
            rO1.CandidateGroups.Should().NotBeEmpty();
            rO1.CandidateGroups[0].SubcategoryCode.Should().Be("A00.9");
            rO1.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 15886, 15889 }));
            rO1.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain(new[] { "A00.0", "A00.1" });
            rO1.CandidateGroups[0].SpecificityReview.Triggered.Should().BeTrue();
            rO1.CandidateGroups[0].SpecificityReview.SuggestedMoreSpecificCode.Should().Be("A00.0 / A00.1");
        }
    }

    [Fact]
    public async Task PhaseA_NoiseElimination_And_ClinicalDrillDownPrecision_ShouldPass()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(EnableClinicalV2DrillDown: true, EnableClinicalCrossCheckAlert: true, RequireRuleValidation: true);

        // 1. TC-STD-005: 消除逗号复合误命中 A04.5 (弯曲菌，肠道) 与上位非细菌 A08.5
        var r05 = await orchestrator.MatchAsync(new MatchRequestDto("肠道厌氧菌感染", Options: opts), CancellationToken.None);
        r05.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain(new[] { "A04.5", "A08.5" });
        r05.CandidateGroups.Select(g => g.SubcategoryCode).Should().Contain(new[] { "A04.9", "A04.8" });

        // 2. TC-STD-006: 消除倒装根节点误注册 R11 (不保留，食物) 与泛化 A05.8，唯一 Bucket 1 为 A05.0（A05.9/T62.9/A49.0 均降级为 PartialPathMatch）
        var r06 = await orchestrator.MatchAsync(new MatchRequestDto("葡萄球菌食物中毒", Options: opts), CancellationToken.None);
        r06.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain(new[] { "R11", "A05.8" });
        r06.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().Equal("A05.0");

        // 3. TC-STD-011: 消除异质系统假阳性 K91.1 / H43.3 / N99.9
        var r11 = await orchestrator.MatchAsync(new MatchRequestDto("白内障术后玻璃体综合征", Options: opts), CancellationToken.None);
        r11.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain(new[] { "K91.1", "H43.3", "N99.9" });
        r11.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().Equal("H59.0");

        // 4. TC-STD-012B: 消除产科手术伤口 O86.0 与 N99.9，并补全 B00.900 基线下钻
        var r12b = await orchestrator.MatchAsync(new MatchRequestDto("操作后疱疹感染，明确为手术伤口感染", Options: opts), CancellationToken.None);
        r12b.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain(new[] { "O86.0", "N99.9" });
        r12b.CandidateGroups.First(g => g.SubcategoryCode == "B00.9").ClinicalV2Candidates
            .Select(c => c.ClinicalCode).Should().Contain("B00.900");

        // 5. TC-STD-008: U89.8 基线下钻包含 U89.800
        var r08 = await orchestrator.MatchAsync(new MatchRequestDto("继发性肺结核（复治，单耐药）涂阴培阳", Options: opts), CancellationToken.None);
        r08.CandidateGroups.First(g => g.SubcategoryCode == "U89.8").ClinicalV2Candidates
            .Select(c => c.ClinicalCode).Should().Contain("U89.800");

        // 6. TC-STD-009: 无多余交叉印证告警，请求收敛为 Success，干酪性从未映射中动态扣除，无互斥形态噪音
        var r09 = await orchestrator.MatchAsync(new MatchRequestDto("肺干酪性结核，痰镜检(+)", Options: opts), CancellationToken.None);
        r09.RequestStatus.Should().Be(RequestMatchStatus.Success);
        r09.ClinicalCrossCheckAlerts.Should().BeEmpty();
        r09.UnmappedModifiersInIndex.Should().NotContain("干酪性");
        r09.CandidateGroups[0].ClinicalV2Candidates.Select(c => c.DiseaseName)
            .Should().NotContain(d => d.Contains("空洞型") || d.Contains("浸润型") || d.Contains("增殖型"));

        // 7. TC-STD-007: 不带出未提及的 初治/单耐药/涂阴培阳 词条 A15.000x011
        var r07 = await orchestrator.MatchAsync(new MatchRequestDto("肺结核（显微镜检证实）", Options: opts), CancellationToken.None);
        r07.CandidateGroups.First(g => g.SubcategoryCode == "A15.0").ClinicalV2Candidates
            .Select(c => c.ClinicalCode).Should().NotContain("A15.000x011");

        // 8. TC-STD-004: 感染性病原体诊断排除非感染性新生儿腹泻 P78.3
        var r04 = await orchestrator.MatchAsync(new MatchRequestDto("新生儿肠致病性大肠杆菌肠炎", Options: opts), CancellationToken.None);
        r04.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("P78.3");
    }

    [Fact]
    public async Task PhaseB_StructuredProfile_FiveChannelRetrieval_And_BridgePenetration_ShouldPass()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(EnableClinicalV2DrillDown: true, EnableClinicalCrossCheckAlert: true, RequireRuleValidation: true);

        // 1. TC-STD-001: 8 大类模型 + 主疾病/并发症角色分离 + 5路检索汇聚 + 通用组合规则(非硬编码 A01.0+J40)
        var r01 = await orchestrator.MatchAsync(new MatchRequestDto("伤寒并发支气管炎", Options: opts), CancellationToken.None);
        r01.ParsedDiagnosis.StructuredProfile.Should().NotBeNull();
        r01.ParsedDiagnosis.StructuredProfile!.DiseaseAttributes.IsInfectious.Should().BeTrue();
        r01.ParsedDiagnosis.StructuredProfile.Components.Should().Contain(c => c.SurfaceText == "伤寒" && c.Role == DiagnosisComponentRole.PrimaryDisease);
        r01.ParsedDiagnosis.StructuredProfile.Components.Should().Contain(c => c.SurfaceText == "支气管炎" && c.Role == DiagnosisComponentRole.Complication);
        r01.CandidateGroups[0].SubcategoryCode.Should().Be("A01.0");
        r01.CandidateGroups[0].ComponentRole.Should().Be("PrimaryDisease");
        r01.CandidateGroups[0].SupportingPathCount.Should().BeGreaterThanOrEqualTo(3);
        r01.CandidateGroups[0].RuleValidation.MatchedRuleCodes.Should().NotContain("RULE-COMB-PENDING-001");
        r01.CandidateGroups.First(g => g.SubcategoryCode == "J40").ComponentRole.Should().Be("Complication");
        r01.CandidateGroups.First(g => g.SubcategoryCode == "J40").ConditionWarnings.Should().Contain(w => w.Contains("15岁及以上"));

        // 2. TC-STD-002: 穿透空编码 [11538 伴有 -> 11541 胃肠炎 A02.0]，且 A02.9 与 A04.9 不在 Bucket 1
        var r02 = await orchestrator.MatchAsync(new MatchRequestDto("猪霍乱沙门菌肠炎", Options: opts), CancellationToken.None);
        r02.CandidateGroups[0].SubcategoryCode.Should().Be("A02.0");
        r02.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 42714, 42794 }));
        r02.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11537, 11538, 11541 }));
        r02.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().Equal("A02.0");

        // 3. TC-STD-003: 菌痢 -> [21647, 21675] 与 [11051, 11837] 多路径汇聚 + TemporalCourse/ClinicalSubtype 分离 + 不误入 A06.1
        var r03 = await orchestrator.MatchAsync(new MatchRequestDto("慢性隐匿型菌痢", Options: opts), CancellationToken.None);
        r03.ParsedDiagnosis.Entities.Should().Contain(e => e.SurfaceText == "慢性" && e.Dimension == "TemporalCourse");
        r03.ParsedDiagnosis.Entities.Should().Contain(e => e.SurfaceText == "隐匿型" && e.Dimension == "ClinicalSubtype");
        var a039 = r03.CandidateGroups.First(g => g.SubcategoryCode == "A03.9");
        a039.SupportingPathCount.Should().BeGreaterThanOrEqualTo(2);
        a039.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 21647, 21675 }));
        a039.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11837 }));
        r03.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("A06.1");
        r03.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().Equal("A03.9");
        r03.UnmappedModifiersInIndex.Should().Contain(new[] { "慢性", "隐匿型" });

        // 4. TC-STD-004: HAS_SUBTYPE 正确挂在大肠杆菌下 + [11051, 11172, 11173] 肠道路径打通 + P39.9/P39.8/P78.3 隔离
        var r04 = await orchestrator.MatchAsync(new MatchRequestDto("新生儿肠致病性大肠杆菌肠炎", Options: opts), CancellationToken.None);
        var ecoliId = r04.ParsedDiagnosis.Entities.First(e => e.NormalizedValue == "大肠杆菌").EntityId;
        var epecId = r04.ParsedDiagnosis.Entities.First(e => e.NormalizedValue == "肠致病性").EntityId;
        r04.ParsedDiagnosis.Relations.Should().Contain(r => r.RelationType == "HAS_SUBTYPE" && r.SourceEntityId == ecoliId && r.TargetEntityId == epecId);
        r04.CandidateGroups[0].SubcategoryCode.Should().Be("A04.4");
        r04.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11172, 11173 }));
        r04.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain(new[] { "P39.9", "P39.8", "P78.3" });

        // 5. TC-STD-007 / TC-STD-008 / TC-STD-014 领域化缺失维度与未映射清理
        var r07 = await orchestrator.MatchAsync(new MatchRequestDto("肺结核（显微镜检证实）", Options: opts), CancellationToken.None);
        r07.ManualReviewItems.Should().Contain(m => m.Contains("显微镜检证实") && m.Contains("标本来源"));

        var r08 = await orchestrator.MatchAsync(new MatchRequestDto("继发性肺结核（复治，单耐药）涂阴培阳", Options: opts), CancellationToken.None);
        r08.ParsedDiagnosis.Entities.Should().Contain(e => e.SurfaceText == "继发性" && e.Dimension == "CourseSubtype");
        r08.UnmappedModifiersInIndex.Should().Contain(new[] { "继发性", "复治" });
        r08.UnmappedModifiersInIndex.Should().NotContain("单耐药");

        var r14 = await orchestrator.MatchAsync(new MatchRequestDto("药物过量引起的局部过敏", Options: opts), CancellationToken.None);
        r14.ParsedDiagnosis.MissingDimensions.Should().NotContainKey("Sepsis");
        r14.ParsedDiagnosis.MissingDimensions.Should().NotContainKey("WoundSite");
    }

    [Fact]
    public async Task TC_STD_009_SalmonellaSepsis_MultiLeadTermCrossValidation_ShouldMatchA021()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var snapshot = sp.GetRequiredService<IKnowledgeSnapshotProvider>().Current;
        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto("沙门菌脓毒血症", Options: opts), CancellationToken.None);

        // 1. 病原体识别、疾病识别与病原体-疾病关系验证（不误推肠炎/食物中毒/伤寒）
        var salmonella = resp.ParsedDiagnosis.Entities.FirstOrDefault(e =>
            e.Dimension == "Pathogen" && e.CanonicalConceptId == "PATH_SALMONELLA");
        salmonella.Should().NotBeNull();
        salmonella!.TaxonClass.Should().Be("Bacteria");

        var sepsis = resp.ParsedDiagnosis.Entities.FirstOrDefault(e =>
            e.Dimension == "CoreDisease" && e.SurfaceText == "脓毒血症");
        sepsis.Should().NotBeNull();
        sepsis!.NormalizedValue.Should().Be("败血症");
        sepsis.CanonicalConceptId.Should().Be("DIS_SEPSIS");

        resp.ParsedDiagnosis.Relations.Should().Contain(r =>
            r.RelationType == "CAUSED_BY" &&
            r.SourceEntityId == sepsis.EntityId &&
            r.TargetEntityId == salmonella.EntityId);
        resp.ParsedDiagnosis.Entities.Select(e => e.NormalizedValue)
            .Should().NotContain(new[] { "肠炎", "食物中毒", "伤寒" });
        resp.ParsedDiagnosis.StructuredProfile.Should().NotBeNull();
        resp.ParsedDiagnosis.StructuredProfile!.DiseaseAttributes.IsInfectious.Should().BeTrue();

        // 2. 多主导词竞争 + 空编码穿透 + 多路径融合收敛至 A02.1
        resp.RequestStatus.Should().Be(RequestMatchStatus.Success);
        resp.CandidateGroups.Should().NotBeEmpty();
        var top1 = resp.CandidateGroups[0];
        top1.SubcategoryCode.Should().Be("A02.1");
        top1.BucketRank.Should().Be(1);
        top1.DecisionStatus.Should().Be(CandidateDecisionStatus.MultiPathSameCode);
        top1.SupportingPathCount.Should().BeGreaterThanOrEqualTo(2);

        // 路径一：败血症(902) -> 沙门菌性(946)
        top1.PathEvidence.Should().Contain(p =>
            p.LeadTerm == "败血症" &&
            p.SourceIds.SequenceEqual(new[] { 902, 946 }) &&
            p.OriginalPathNames != null &&
            p.OriginalPathNames.Any(n => n.Contains("败血症(性)(全身性)(化脓性)", StringComparison.Ordinal)) &&
            p.OriginalPathNames.Any(n => n.Contains("沙门菌性", StringComparison.Ordinal)));

        // 路径二：感染(11051) -> 沙门菌(11537) -> 伴有(11538 空编码穿透) -> 败血症(11539)
        top1.PathEvidence.Should().Contain(p =>
            p.LeadTerm == "感染" &&
            p.SourceIds.SequenceEqual(new[] { 11051, 11537, 11538, 11539 }));

        // 校验真实数据库快照父子谱系与编码证据
        snapshot.NodesBySourceId[902].ParentSourceId.Should().Be(0);
        snapshot.NodesBySourceId[946].ParentSourceId.Should().Be(902);
        snapshot.NodesBySourceId[946].RawCode.Should().Contain("A02.1");
        snapshot.NodesBySourceId[11537].ParentSourceId.Should().Be(11051);
        snapshot.NodesBySourceId[11538].ParentSourceId.Should().Be(11537);
        snapshot.NodesBySourceId[11538].RawCode.Should().BeNullOrWhiteSpace();
        snapshot.NodesBySourceId[11539].ParentSourceId.Should().Be(11538);
        snapshot.NodesBySourceId[11539].RawCode.Should().Contain("A02.1");

        // 3. 抑制默认码与无关路径（A41.9 / A02.9 / A02.0 / A02.2 / 食物中毒 49810）
        resp.CandidateGroups.Select(g => g.SubcategoryCode)
            .Should().NotContain(new[] { "A41.9", "A02.9", "A02.0", "A02.2" });
        resp.CandidateGroups.SelectMany(g => g.PathEvidence)
            .SelectMany(p => p.SourceIds)
            .Should().NotContain(49810);

        // 4. 国临 V2.0 二段式落码精确命中 A02.100x004
        top1.ClinicalV2Candidates.Should().NotBeEmpty();
        top1.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A02.100x004");
        top1.ClinicalV2Candidates[0].DiseaseName.Should().Be("沙门菌脓毒血症");
        top1.ClinicalV2Candidates[0].MatchType.Should().Be("ExactClinicalMatch");
    }

    [Fact]
    public async Task TC_STD_010_ParatyphoidSubtypes_CrossLeadTermMultiPath_ShouldMatchA011ToA014()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var snapshot = sp.GetRequiredService<IKnowledgeSnapshotProvider>().Current;
        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        // 1. 有具体分型：副伤寒甲 -> A01.1, 副伤寒乙 -> A01.2, 副伤寒丙 -> A01.3
        var typedCases = new[]
        {
            (Diagnosis: "副伤寒甲", Subtype: "甲", ExpectedCode: "A01.1", ExpectedClin: "A01.100", InfLeaf: 11543, FeverLeaf: 32337),
            (Diagnosis: "副伤寒乙", Subtype: "乙", ExpectedCode: "A01.2", ExpectedClin: "A01.200", InfLeaf: 11544, FeverLeaf: 32338),
            (Diagnosis: "副伤寒丙", Subtype: "丙", ExpectedCode: "A01.3", ExpectedClin: "A01.300", InfLeaf: 11545, FeverLeaf: 32339)
        };

        foreach (var tc in typedCases)
        {
            var resp = await orchestrator.MatchAsync(new MatchRequestDto(tc.Diagnosis, Options: opts), CancellationToken.None);

            // 分型继承与病理/病原学结构化识别
            resp.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "CoreDisease" && e.NormalizedValue == "副伤寒");
            resp.ParsedDiagnosis.Entities.Should().Contain(e => e.SurfaceText == tc.Subtype);
            resp.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "Pathogen" && e.NormalizedValue == "沙门菌");
            resp.ParsedDiagnosis.MissingDimensions.Should().NotContainKey("ParatyphoidType");

            // 多主导词竞争 + 多路径融合收敛至具体分型码
            resp.RequestStatus.Should().Be(RequestMatchStatus.Success);
            resp.CandidateGroups.Should().NotBeEmpty();
            var top1 = resp.CandidateGroups[0];
            top1.SubcategoryCode.Should().Be(tc.ExpectedCode);
            top1.BucketRank.Should().Be(1);
            top1.DecisionStatus.Should().Be(CandidateDecisionStatus.MultiPathSameCode);
            top1.SupportingPathCount.Should().BeGreaterThanOrEqualTo(3);

            // 感染路径 (11051 -> 11537 -> 11542 -> 11543/4/5)
            top1.PathEvidence.Should().Contain(p =>
                p.LeadTerm == "感染" &&
                p.SourceIds.SequenceEqual(new[] { 11051, 11537, 11542, tc.InfLeaf }));

            // 热，发热路径 (32216 -> 32336 -> 32337/8/9)
            top1.PathEvidence.Should().Contain(p =>
                p.SourceIds.SequenceEqual(new[] { 32216, 32336, tc.FeverLeaf }));

            // 转引路径 (10550 副伤寒 -见 热，副伤寒 -> 32216 -> 32336 -> 32337/8/9)
            top1.PathEvidence.Should().Contain(p =>
                p.SourceIds.SequenceEqual(new[] { 10550, 32216, 32336, tc.FeverLeaf }) &&
                p.RedirectChain.Any(r => r.FromSourceId == 10550 && r.ToSourceId == 32336 && r.RedirectType == RedirectType.See));

            // 抑制泛化编码，禁止无肠炎语义误选小肠炎路径 [42714 / 42764]
            resp.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode)
                .Should().Equal(tc.ExpectedCode);
            resp.CandidateGroups.SelectMany(g => g.PathEvidence).SelectMany(p => p.SourceIds)
                .Should().NotContain(new[] { 42714, 42764 });

            // 国临 V2.0 精确落码
            top1.ClinicalV2Candidates.Should().NotBeEmpty();
            top1.ClinicalV2Candidates[0].ClinicalCode.Should().Be(tc.ExpectedClin);
            top1.ClinicalV2Candidates[0].DiseaseName.Should().Be(tc.Diagnosis);
        }

        // 2. 未特指分型：副伤寒 -> A01.4（不得擅自推断甲/乙/丙，不得误入小肠炎）
        var rUnspec = await orchestrator.MatchAsync(new MatchRequestDto("副伤寒", Options: opts), CancellationToken.None);
        rUnspec.ParsedDiagnosis.MissingDimensions.Should().ContainKey("ParatyphoidType");
        rUnspec.ParsedDiagnosis.MissingDimensions["ParatyphoidType"].Should().Be(ClinicalAssertionStatus.NotMentioned);

        rUnspec.CandidateGroups.Should().NotBeEmpty();
        var topUnspec = rUnspec.CandidateGroups[0];
        topUnspec.SubcategoryCode.Should().Be("A01.4");
        topUnspec.BucketRank.Should().Be(1);
        topUnspec.DecisionStatus.Should().Be(CandidateDecisionStatus.MultiPathSameCode);
        topUnspec.SupportingPathCount.Should().BeGreaterThanOrEqualTo(3);

        topUnspec.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11537, 11542 }));
        topUnspec.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 32216, 32336 }));
        topUnspec.PathEvidence.Should().Contain(p =>
            p.SourceIds.SequenceEqual(new[] { 10550, 32216, 32336 }) &&
            p.RedirectChain.Any(r => r.FromSourceId == 10550 && r.ToSourceId == 32336 && r.RedirectType == RedirectType.See));

        rUnspec.CandidateGroups.Select(g => g.SubcategoryCode)
            .Should().NotContain(new[] { "A01.1", "A01.2", "A01.3", "A02.9", "R50.9", "B99" });
        rUnspec.CandidateGroups.SelectMany(g => g.PathEvidence).SelectMany(p => p.SourceIds)
            .Should().NotContain(new[] { 42714, 42764 });

        topUnspec.ClinicalV2Candidates.Should().NotBeEmpty();
        topUnspec.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A01.400");
        topUnspec.ClinicalV2Candidates[0].DiseaseName.Should().Be("副伤寒");

        // 真实节点层级校验
        snapshot.NodesBySourceId[11542].ParentSourceId.Should().Be(11537);
        snapshot.NodesBySourceId[32336].ParentSourceId.Should().Be(32216);
    }

    [Fact]
    public async Task TC_STD_011_LocalizedSalmonellaInfection_ShouldMatchA022_AndIsolateFoodPoisoningContext()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var snapshot = sp.GetRequiredService<IKnowledgeSnapshotProvider>().Current;
        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto("局限性沙门菌感染", Options: opts), CancellationToken.None);

        // 1. 解析验证：CoreDisease=感染, Pathogen=沙门菌, ClinicalSubtype=局限性, CAUSED_BY
        var infection = resp.ParsedDiagnosis.Entities.FirstOrDefault(e => e.Dimension == "CoreDisease" && e.NormalizedValue == "感染");
        var salmonella = resp.ParsedDiagnosis.Entities.FirstOrDefault(e => e.Dimension == "Pathogen" && e.CanonicalConceptId == "PATH_SALMONELLA");
        infection.Should().NotBeNull();
        salmonella.Should().NotBeNull();
        salmonella!.TaxonClass.Should().Be("Bacteria");
        resp.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "ClinicalSubtype" && e.SurfaceText == "局限性");
        resp.ParsedDiagnosis.Relations.Should().Contain(r =>
            r.RelationType == "CAUSED_BY" &&
            r.SourceEntityId == infection!.EntityId &&
            r.TargetEntityId == salmonella.EntityId);
        resp.ParsedDiagnosis.StructuredProfile.Should().NotBeNull();
        resp.ParsedDiagnosis.StructuredProfile!.DiseaseAttributes.IsInfectious.Should().BeTrue();

        // 2. 深层路径与同义对应：11051 -> 11537 -> 11547 (局部性 NEC -> A02.2)
        resp.RequestStatus.Should().Be(RequestMatchStatus.Success);
        resp.CandidateGroups.Should().NotBeEmpty();
        var top1 = resp.CandidateGroups[0];
        top1.SubcategoryCode.Should().Be("A02.2");
        top1.BucketRank.Should().Be(1);
        top1.DecisionStatus.Should().Be(CandidateDecisionStatus.ExactPathMatch);
        top1.PathEvidence.Should().Contain(p =>
            p.LeadTerm == "感染" &&
            p.SourceIds.SequenceEqual(new[] { 11051, 11537, 11547 }) &&
            p.OriginalPathNames != null &&
            p.OriginalPathNames.Any(n => n.Contains("局部性 NEC", StringComparison.Ordinal)));

        snapshot.NodesBySourceId[11537].ParentSourceId.Should().Be(11051);
        snapshot.NodesBySourceId[11547].ParentSourceId.Should().Be(11537);
        snapshot.NodesBySourceId[11547].RawCode.Should().Contain("A02.2");

        // 3. 修饰词消费与默认码抑制
        resp.UnmappedModifiersInIndex.Should().NotContain("局限性");
        resp.CandidateGroups.Select(g => g.SubcategoryCode)
            .Should().NotContain(new[] { "A02.9", "A02.0", "A02.1", "A02.8" });

        // 4. 食物中毒语境隔离（不包含 49767 / 49800 / 49811）
        resp.CandidateGroups.SelectMany(g => g.PathEvidence)
            .SelectMany(p => p.SourceIds)
            .Should().NotContain(new[] { 49767, 49800, 49811 });

        // 5. 国临 V2.0 精确落码 A02.200
        top1.ClinicalV2Candidates.Should().NotBeEmpty();
        top1.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A02.200");
        top1.ClinicalV2Candidates[0].DiseaseName.Should().Be("局限性沙门菌感染");
        top1.ClinicalV2Candidates[0].MatchType.Should().Be("ExactClinicalMatch");
    }

    [Fact]
    public async Task TC_STD_012_SalmonellaTubuloInterstitialDisease_ShouldResolveDaggerStarPair_A022_N160()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var snapshot = sp.GetRequiredService<IKnowledgeSnapshotProvider>().Current;
        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto("沙门菌性肾小管间质病", Options: opts), CancellationToken.None);

        // 1. 诊断要素结构化解析：CoreDisease=肾小管间质病, Pathogen=沙门菌, 受累器官 肾小管间质/肾, CAUSED_BY
        var disease = resp.ParsedDiagnosis.Entities.FirstOrDefault(e => e.Dimension == "CoreDisease" && e.NormalizedValue == "肾小管间质病");
        var salmonella = resp.ParsedDiagnosis.Entities.FirstOrDefault(e => e.Dimension == "Pathogen" && e.CanonicalConceptId == "PATH_SALMONELLA");
        disease.Should().NotBeNull();
        salmonella.Should().NotBeNull();
        resp.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "AnatomicalSite" && e.NormalizedValue == "肾小管间质");
        resp.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "AnatomicalSite" && e.NormalizedValue == "肾");
        resp.ParsedDiagnosis.Relations.Should().Contain(r =>
            r.RelationType == "CAUSED_BY" &&
            r.SourceEntityId == disease!.EntityId &&
            r.TargetEntityId == salmonella!.EntityId);

        // 2. 双重编码决策类型、剑号星号配对顺序及双路径融合
        resp.RequestStatus.Should().Be(RequestMatchStatus.Success);
        resp.CandidateGroups.Should().NotBeEmpty();
        var top1 = resp.CandidateGroups[0];
        top1.SubcategoryCode.Should().Be("A02.2");
        top1.SecondaryCode.Should().Be("N16.0");
        top1.IsDaggerStar.Should().BeTrue();
        top1.CodeMatchKind.Should().Be("DaggerStarPair");
        top1.DaggerStarPair.Should().NotBeNull();
        top1.DaggerStarPair!.EtiologyCode.Should().Be("A02.2†");
        top1.DaggerStarPair.ManifestationCode.Should().Be("N16.0*");
        top1.DaggerStarPair.FormattedCombinedCode.Should().Be("A02.2† N16.0*");

        top1.BucketRank.Should().Be(1);
        top1.DecisionStatus.Should().Be(CandidateDecisionStatus.MultiPathSameCode);
        top1.SupportingPathCount.Should().BeGreaterThanOrEqualTo(2);

        // 路径一：疾患 [16842] -> 肾小管间质 [17112] -> 沙门菌感染 [17124]
        top1.PathEvidence.Should().Contain(p =>
            p.LeadTerm == "疾患" &&
            p.SourceIds.SequenceEqual(new[] { 16842, 17112, 17124 }));

        // 路径二：肾盂肾炎 [35324] -> 见于(由于) [35342] -> 沙门菌感染 [35353]（交叉验证路径，不改写诊断性质）
        top1.PathEvidence.Should().Contain(p =>
            p.LeadTerm == "肾盂肾炎" &&
            p.SourceIds.SequenceEqual(new[] { 35324, 35342, 35353 }) &&
            p.PathChannel == "CrossValidationLead");

        snapshot.NodesBySourceId[17124].ParentSourceId.Should().Be(17112);
        snapshot.NodesBySourceId[17124].RawCode.Should().Contain("A02.2† N16.0*");
        snapshot.NodesBySourceId[35353].ParentSourceId.Should().Be(35342);
        snapshot.NodesBySourceId[35353].RawCode.Should().Contain("A02.2† N16.0*");

        // 3. 禁止退化或误出单码（Bucket 1 不得包含无星号单码 A02.2、A02.9、A02.0、N12）
        resp.CandidateGroups.Where(g => g.BucketRank == 1)
            .Should().ContainSingle(g => g.SubcategoryCode == "A02.2" && g.SecondaryCode == "N16.0");
        resp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain(new[] { "N12", "A02.0" });

        // 4. 国临 V2.0 双重编码精确锁定 N16.0*
        top1.ClinicalV2Candidates.Should().NotBeEmpty();
        top1.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A02.200x004+N16.0*");
        top1.ClinicalV2Candidates[0].DiseaseName.Should().Be("沙门菌性肾小管间质病");
        top1.ClinicalV2Candidates[0].MatchType.Should().Be("ExactClinicalMatch");
        top1.ClinicalV2Candidates.Select(c => c.ClinicalCode)
            .Should().NotContain(c => c.Contains("J17.0") || c.Contains("G01") || c.Contains("M01.3") || c == "A02.200");
    }

    [Fact]
    public async Task TC_STD_013_OtherSpecifiedSalmonellaInfection_ShouldPenetrateWithNode_AndMatchA028()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var snapshot = sp.GetRequiredService<IKnowledgeSnapshotProvider>().Current;
        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto("沙门菌感染，其他特指的", Options: opts), CancellationToken.None);

        // 1. 解析验证：Pathogen=沙门菌, CoreDisease=感染, ClinicalSubtype=MOD_OTHER_SPECIFIED, MissingDimensions[SpecificManifestation]
        resp.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "Pathogen" && e.CanonicalConceptId == "PATH_SALMONELLA");
        resp.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "CoreDisease" && e.NormalizedValue == "感染");
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "ClinicalSubtype" &&
            e.CanonicalConceptId == "MOD_OTHER_SPECIFIED" &&
            e.SurfaceText == "其他特指的" &&
            e.NormalizedValue == "其他特指");
        resp.ParsedDiagnosis.MissingDimensions.Should().ContainKey("SpecificManifestation");
        resp.ParsedDiagnosis.MissingDimensions["SpecificManifestation"].Should().Be(ClinicalAssertionStatus.NotMentioned);

        // 2. 空编码穿透 + 四层路径：11051 -> 11537 -> 11538(伴有) -> 11540(特指的临床表现 NEC -> A02.8)
        resp.RequestStatus.Should().Be(RequestMatchStatus.Success);
        resp.CandidateGroups.Should().NotBeEmpty();
        var top1 = resp.CandidateGroups[0];
        top1.SubcategoryCode.Should().Be("A02.8");
        top1.BucketRank.Should().Be(1);
        top1.DecisionStatus.Should().Be(CandidateDecisionStatus.ExactPathMatch);
        top1.PathEvidence.Should().Contain(p =>
            p.LeadTerm == "感染" &&
            p.SourceIds.SequenceEqual(new[] { 11051, 11537, 11538, 11540 }) &&
            p.OriginalPathNames != null &&
            p.OriginalPathNames.Any(n => n.Contains("伴有", StringComparison.Ordinal)) &&
            p.OriginalPathNames.Any(n => n.Contains("特指的临床表现 NEC", StringComparison.Ordinal)));

        // 数据库谱系核验
        snapshot.NodesBySourceId[11537].ParentSourceId.Should().Be(11051);
        snapshot.NodesBySourceId[11538].ParentSourceId.Should().Be(11537);
        snapshot.NodesBySourceId[11538].RawCode.Should().BeNullOrWhiteSpace();
        snapshot.NodesBySourceId[11540].ParentSourceId.Should().Be(11538);
        snapshot.NodesBySourceId[11540].RawCode.Should().Contain("A02.8");

        // 3. 抑制与区分：不包含 A02.9 / A02.2 / A02.0 / A02.1，无 A02.200 交叉印证误报
        resp.UnmappedModifiersInIndex.Should().NotContain("其他特指");
        resp.CandidateGroups.Select(g => g.SubcategoryCode)
            .Should().NotContain(new[] { "A02.9", "A02.2", "A02.0", "A02.1" });
        resp.ClinicalCrossCheckAlerts.Should().NotContain(a => a.SuggestedClinicalCode == "A02.200");

        // 4. 国临 V2.0 精确落码 A02.800
        top1.ClinicalV2Candidates.Should().NotBeEmpty();
        top1.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A02.800");
        top1.ClinicalV2Candidates[0].DiseaseName.Should().Be("沙门菌感染，其他特指的");
        top1.ClinicalV2Candidates[0].MatchType.Should().Be("ExactClinicalMatch");
    }

    [Fact]
    public async Task TC_STD_014_SalmonellaTyphimuriumInfection_ShouldMatchBracketModifierA029_AndDrillDownWhenManifestationPresent()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var snapshot = sp.GetRequiredService<IKnowledgeSnapshotProvider>().Current;
        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        // 1. 主案例：鼠伤寒沙门菌感染 -> 识别括号限定词 鼠伤寒，绝不误切 伤寒(A01.0)
        var resp = await orchestrator.MatchAsync(new MatchRequestDto("鼠伤寒沙门菌感染", Options: opts), CancellationToken.None);

        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "Pathogen" &&
            e.NormalizedValue == "沙门菌" &&
            e.CanonicalConceptId == "PATH_SALMONELLA_TYPHIMURIUM");
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "PathogenSubtype" &&
            e.NormalizedValue == "鼠伤寒" &&
            e.CanonicalConceptId == "SUB_TYPHIMURIUM");
        resp.ParsedDiagnosis.Entities.Should().NotContain(e => e.NormalizedValue == "伤寒");

        resp.CandidateGroups.Should().NotBeEmpty();
        var bucket1 = resp.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        bucket1.Should().ContainSingle(g => g.SubcategoryCode == "A02.9");

        var top1 = bucket1[0];
        top1.PathEvidence.Should().Contain(p =>
            p.LeadTerm == "感染" &&
            p.SourceIds.SequenceEqual(new[] { 11051, 11537 }) &&
            p.ConsumedTokens.Contains("沙门菌") &&
            p.ConsumedTokens.Contains("鼠伤寒") &&
            p.OriginalPathNames != null &&
            p.OriginalPathNames.Any(n => n.Contains("鼠伤寒", StringComparison.Ordinal)));

        // 数据库核验：11537 节点括号包含鼠伤寒/typhimurium，且无名为 鼠伤寒 的独立子节点
        var node11537 = snapshot.NodesBySourceId[11537];
        node11537.ParentSourceId.Should().Be(11051);
        node11537.NonEssentialModifiers.Should().Contain("鼠伤寒");
        (node11537.OriginalNameEn ?? string.Empty).Should().Contain("typhimurium");
        snapshot.GetChildren(11537).Should().NotContain(ch => ch.CleanNameZh == "鼠伤寒");

        // 绝不出现伤寒 A01.0，也绝不误推 A02.0 / A02.1 / A02.2 / A02.8
        resp.CandidateGroups.Select(g => g.SubcategoryCode)
            .Should().NotContain(new[] { "A01.0", "A02.0", "A02.1", "A02.2", "A02.8" });

        // 国临 V2.0 精确落码 A02.900x002
        top1.ClinicalV2Candidates.Should().NotBeEmpty();
        top1.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A02.900x002");
        top1.ClinicalV2Candidates[0].DiseaseName.Should().Be("鼠伤寒沙门菌感染");
        top1.ClinicalV2Candidates[0].MatchType.Should().Be("ExactClinicalMatch");

        // 2. 拉丁学名与中英混写：Salmonella Typhimurium / Typhimurium -> 鼠伤寒
        foreach (var latinText in new[] { "Salmonella Typhimurium感染", "鼠伤寒沙门菌(Salmonella Typhimurium)感染" })
        {
            var latinResp = await orchestrator.MatchAsync(new MatchRequestDto(latinText, Options: opts), CancellationToken.None);
            latinResp.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "Pathogen" && e.NormalizedValue == "沙门菌");
            latinResp.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "PathogenSubtype" && e.NormalizedValue == "鼠伤寒" && e.CanonicalConceptId == "SUB_TYPHIMURIUM");
            latinResp.ParsedDiagnosis.Entities.Should().NotContain(e => e.NormalizedValue == "伤寒");

            var latinBucket1 = latinResp.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
            latinBucket1.Should().ContainSingle(g => g.SubcategoryCode == "A02.9");
            latinBucket1[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11537 }));
            latinResp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("A01.0");
        }

        // 3. 补充具体临床表现时继续深入 11538 / 11547 分支，且绝不误报 A01.0
        var sepsisResp = await orchestrator.MatchAsync(new MatchRequestDto("鼠伤寒沙门菌败血症", Options: opts), CancellationToken.None);
        sepsisResp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("A01.0");
        sepsisResp.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A02.1");
        sepsisResp.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11537, 11538, 11539 }));
        sepsisResp.CandidateGroups[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be("A02.100x002");

        var enteritisResp = await orchestrator.MatchAsync(new MatchRequestDto("鼠伤寒沙门菌肠炎", Options: opts), CancellationToken.None);
        enteritisResp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("A01.0");
        enteritisResp.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A02.0");
        enteritisResp.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11537, 11538, 11541 }));
        enteritisResp.CandidateGroups[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be("A02.004");

        var localResp = await orchestrator.MatchAsync(new MatchRequestDto("局限性鼠伤寒沙门菌感染", Options: opts), CancellationToken.None);
        localResp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("A01.0");
        localResp.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A02.2");
        localResp.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11537, 11547 }));
    }

    [Fact]
    public async Task TC_STD_015_ArizonaInfection_ShouldMatchBracketModifierA029_AndEnforceParentDiseaseConstraint()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var snapshot = sp.GetRequiredService<IKnowledgeSnapshotProvider>().Current;
        var validator = sp.GetRequiredService<IPathSemanticValidator>();
        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        // 1. 主案例：亚利桑那菌感染 -> 识别括号词 亚利桑那，命中 11051 -> 11537 (A02.9)，绝不因小肠炎分支而误选 A02.0
        var resp = await orchestrator.MatchAsync(new MatchRequestDto("亚利桑那菌感染", Options: opts), CancellationToken.None);

        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "Pathogen" &&
            e.NormalizedValue == "沙门菌" &&
            e.CanonicalConceptId == "PATH_SALMONELLA_ARIZONAE");
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "PathogenSubtype" &&
            e.NormalizedValue == "亚利桑那" &&
            e.CanonicalConceptId == "SUB_ARIZONAE");
        resp.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "CoreDisease" && e.NormalizedValue == "感染");

        resp.RequestStatus.Should().Be(RequestMatchStatus.Success);
        var bucket1 = resp.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        bucket1.Should().ContainSingle(g => g.SubcategoryCode == "A02.9");

        var top1 = bucket1[0];
        top1.PathEvidence.Should().Contain(p =>
            p.LeadTerm == "感染" &&
            p.SourceIds.SequenceEqual(new[] { 11051, 11537 }) &&
            p.ConsumedTokens.Contains("沙门菌") &&
            p.ConsumedTokens.Contains("亚利桑那") &&
            p.OriginalPathNames != null &&
            p.OriginalPathNames.Any(n => n.Contains("亚利桑那", StringComparison.Ordinal)));

        // 数据库节点谱系核验：11537 括号包含亚利桑那/arizonae且无独立子节点；42761 挂在 42714 -> 42736 -> 42738(空编码) 下
        snapshot.NodesBySourceId[11537].NonEssentialModifiers.Should().Contain("亚利桑那");
        (snapshot.NodesBySourceId[11537].OriginalNameEn ?? string.Empty).Should().Contain("arizonae");
        snapshot.GetChildren(11537).Should().NotContain(ch => ch.CleanNameZh == "亚利桑那");
        snapshot.NodesBySourceId[42738].ParentSourceId.Should().Be(42736);
        snapshot.NodesBySourceId[42738].RawCode.Should().BeNullOrWhiteSpace();
        snapshot.NodesBySourceId[42761].ParentSourceId.Should().Be(42738);
        snapshot.NodesBySourceId[42761].RawCode.Should().Contain("A02.0");

        // 禁止误选肠炎 A02.0 或默认 B99
        resp.CandidateGroups.Select(g => g.SubcategoryCode)
            .Should().NotContain(new[] { "A02.0", "A02.1", "A02.2", "A02.8", "B99" });

        // 国临 V2.0 精确落码 A02.900x004
        top1.ClinicalV2Candidates.Should().NotBeEmpty();
        top1.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A02.900x004");
        top1.ClinicalV2Candidates[0].DiseaseName.Should().Be("亚利桑那菌感染");
        top1.ClinicalV2Candidates[0].MatchType.Should().Be("ExactClinicalMatch");

        // 2. 英文/拉丁学名对应：Salmonella arizonae / Arizonae -> 沙门菌 + 亚利桑那 -> A02.9
        foreach (var latinText in new[] { "Salmonella arizonae感染", "亚利桑那菌(Arizonae)感染" })
        {
            var latinResp = await orchestrator.MatchAsync(new MatchRequestDto(latinText, Options: opts), CancellationToken.None);
            latinResp.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "Pathogen" && e.NormalizedValue == "沙门菌");
            latinResp.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "PathogenSubtype" && e.NormalizedValue == "亚利桑那" && e.CanonicalConceptId == "SUB_ARIZONAE");
            latinResp.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A02.9");
            latinResp.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11537 }));
            latinResp.CandidateGroups[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be("A02.900x004");
            latinResp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("A02.0");
        }

        // 3. 明确包含“肠炎”时才允许进入小肠炎路径 42714 -> 42736 -> 42738(由于) -> 42761 (A02.0)
        var enteritisResp = await orchestrator.MatchAsync(new MatchRequestDto("亚利桑那菌肠炎", Options: opts), CancellationToken.None);
        var enteritisBucket1 = enteritisResp.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        enteritisBucket1.Should().ContainSingle(g => g.SubcategoryCode == "A02.0");
        enteritisBucket1[0].PathEvidence.Should().Contain(p =>
            p.LeadTerm == "小肠炎" &&
            p.SourceIds.SequenceEqual(new[] { 42714, 42736, 42738, 42761 }));
        enteritisBucket1.Select(g => g.SubcategoryCode)
            .Should().NotContain(new[] { "A02.9", "A04.9", "A04.8", "A09.0", "B99" });

        // 4. 其余临床表现分支正确区分
        var sepsisResp = await orchestrator.MatchAsync(new MatchRequestDto("亚利桑那菌败血症", Options: opts), CancellationToken.None);
        sepsisResp.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A02.1");
        sepsisResp.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11537, 11538, 11539 }));

        var localResp = await orchestrator.MatchAsync(new MatchRequestDto("局限性亚利桑那菌感染", Options: opts), CancellationToken.None);
        localResp.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A02.2");
        localResp.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11537, 11547 }));

        // 5. 引擎规则直验：若小肠炎病原体分支 42714 -> 42736 -> 42738 -> 42761 (A02.0) 落在“亚利桑那菌感染”，必须因 ParentDiseaseTypeMismatch 被拒
        var syntheticEnteritisPath = new IndexMatchPath(
            "P-SYNTH-42761",
            "小肠炎",
            new List<PathNodeStep>
            {
                new(42714, 0, 0, "小肠炎", "Enteritis", "A09.9", snapshot.NodesBySourceId[42714].NodeType, new[] { "小肠炎" }),
                new(42736, 42714, 1, "传染性", "infectious NEC", "A09.0", snapshot.NodesBySourceId[42736].NodeType, Array.Empty<string>()),
                new(42738, 42736, 2, "由于", "due to", null, snapshot.NodesBySourceId[42738].NodeType, Array.Empty<string>()),
                new(42761, 42738, 3, "亚利桑那", "Arizona (bacillus) A02.0", "A02.0", snapshot.NodesBySourceId[42761].NodeType, new[] { "亚利桑那" })
            },
            Array.Empty<RedirectStepDto>(),
            Array.Empty<string>(),
            "A02.0",
            null,
            false,
            false,
            "A02",
            new[] { "亚利桑那", "亚利桑那菌" },
            Array.Empty<string>(),
            true,
            PathSemanticStatus.Valid);

        var validations = validator.ValidateAll(new[] { syntheticEnteritisPath }, resp.ParsedDiagnosis, snapshot);
        validations.Should().ContainSingle();
        validations[0].SemanticStatus.Should().Be(PathSemanticStatus.Invalid);
        validations[0].Messages.Should().Contain(m => m.Contains("ParentDiseaseTypeMismatch", StringComparison.Ordinal));
    }

    /// <summary>
    /// TC-STD-016：志贺菌性痢疾——病原体分类与具体菌种深层匹配。
    /// 覆盖「泛指志贺菌 → A03.9」与「明确痢疾志贺菌(Shigella dysenteriae) → A03.0」两个层次的区分，
    /// 并验证两套术语体系（第一卷「痢疾杆菌」/ 国临 V2.0「痢疾志贺菌」）之间的桥接。
    /// </summary>
    [Fact]
    public async Task TC_STD_016_ShigellaDysentery_ShouldDistinguishGenericA039FromDysenteriaeA030()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        // 1. 明确为痢疾志贺菌（国临 V2.0 原文病名）→ 必须沿完整父子路径落到 A03.0，而非停留在 A03.9
        var specific = await orchestrator.MatchAsync(new MatchRequestDto("痢疾志贺菌痢疾", Options: opts), CancellationToken.None);

        // 1a. 解析层：还原出亚型「痢疾杆菌」(SUB_DYSENTERIAE)、属名「志贺菌」与「细菌性」修饰
        specific.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "PathogenSubtype" &&
            e.NormalizedValue == "痢疾杆菌" &&
            e.CanonicalConceptId == "SUB_DYSENTERIAE");
        specific.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "Pathogen" && e.NormalizedValue == "志贺菌" && e.TaxonClass == "Bacteria");
        specific.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "PathogenModifier" && e.NormalizedValue == "细菌性");

        // 1b. 第一卷主推 A03.0，且两条真实索引链路同时命中（痢疾主导词树 + 感染主导词树）
        specific.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A03.0");
        var a030 = specific.CandidateGroups.First(g => g.SubcategoryCode == "A03.0");
        a030.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 21647, 21675, 21683, 21690 }));
        a030.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11837, 11840 }));
        a030.SupportingPathCount.Should().BeGreaterThanOrEqualTo(2);

        // 1c. 泛化 A03.9 不得再占据 Bucket 1（.9 仅可作为降级参照）
        specific.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().NotContain("A03.9");

        // 1d. Stage 2 国临 V2.0 精确命中 A03.000x001 痢疾志贺菌痢疾
        a030.ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "A03.000x001" && c.DiseaseName == "痢疾志贺菌痢疾");
        a030.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A03.000x001");

        // 2. 泛指志贺菌性痢疾 → 仍为 A03.9，且不得擅自升格到 A03.0
        var generic = await orchestrator.MatchAsync(new MatchRequestDto("志贺菌痢疾", Options: opts), CancellationToken.None);
        generic.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A03.9");
        generic.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("A03.0");
        generic.ParsedDiagnosis.Entities.Should().NotContain(e => e.CanonicalConceptId == "SUB_DYSENTERIAE");

        // 3. 泛指细菌性痢疾 → A03.9，缺血清群时保留 ShigellaGroup=NotMentioned（不得擅自选菌种）
        var bacillary = await orchestrator.MatchAsync(new MatchRequestDto("细菌性痢疾", Options: opts), CancellationToken.None);
        bacillary.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A03.9");
        bacillary.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("A03.0");
        bacillary.ParsedDiagnosis.MissingDimensions.Should().ContainKey("ShigellaGroup");
        bacillary.ParsedDiagnosis.MissingDimensions["ShigellaGroup"].Should().Be(ClinicalAssertionStatus.NotMentioned);

        // 4. 第一卷原始索引词「痢疾杆菌」与国临 V2.0 病名「痢疾志贺菌」必须归一到同一亚型
        var byIndexTerm = await orchestrator.MatchAsync(new MatchRequestDto("痢疾杆菌痢疾", Options: opts), CancellationToken.None);
        byIndexTerm.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A03.0");
        byIndexTerm.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 21647, 21675, 21683, 21690 }));
    }

    /// <summary>
    /// TC-STD-017：弗氏志贺菌痢疾——同义词归一化、病原体分型与多路径融合。
    /// 「弗氏志贺菌引起的细菌性痢疾」与「福氏志贺菌痢疾」表述不同但同指 Shigella flexneri，
    /// 编码均为 A03.1；两者须归一到同一标准亚型实体「弗氏」(SUB_FLEXNERI)，但各自实际命中的索引路径必须完整保留。
    /// </summary>
    [Fact]
    public async Task TC_STD_017_FlexnerDysentery_ShouldNormalizeSynonymsAndFuseMultipleIndexPaths()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        // 1. 诊断一「弗氏志贺菌引起的细菌性痢疾」：深层路径 21647→21675→21683→21689 与感染路径 11051→11837→11839 同时命中
        var d1 = await orchestrator.MatchAsync(new MatchRequestDto("弗氏志贺菌引起的细菌性痢疾", Options: opts), CancellationToken.None);

        // 1a. 解析层：亚型归一为「弗氏」，并还原属名与「细菌性」
        d1.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "PathogenSubtype" &&
            e.NormalizedValue == "弗氏" &&
            e.CanonicalConceptId == "SUB_FLEXNERI");
        d1.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "Pathogen" && e.NormalizedValue == "志贺菌" && e.TaxonClass == "Bacteria");
        d1.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "PathogenModifier" && e.NormalizedValue == "细菌性");
        // 不得因「细菌性痢疾」与复合词双重补出而产生重复「细菌性」实体
        d1.ParsedDiagnosis.Entities.Count(e => e.Dimension == "PathogenModifier" && e.NormalizedValue == "细菌性")
            .Should().Be(1);

        // 1b. 第一卷主推 A03.1，保留浅层 + 深层 + 感染三类真实路径
        d1.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A03.1");
        var a031 = d1.CandidateGroups.First(g => g.SubcategoryCode == "A03.1");
        a031.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 21647, 21675, 21683, 21689 }));
        a031.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 21647, 21675, 21677 }));
        a031.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 21647, 21655 }));
        a031.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11837, 11839 }));
        a031.SupportingPathCount.Should().BeGreaterThanOrEqualTo(4);

        // 1c. 泛化 A03.9 不得占据 Bucket 1（.9 仅作降级参照）
        d1.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().NotContain("A03.9");

        // 1d. Stage 2 国临 V2.0 精确命中 A03.100
        a031.ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "A03.100" && c.DiseaseName == "弗氏志贺菌引起的细菌性痢疾");

        // 2. 诊断二「福氏志贺菌痢疾」：同义表达归一到同一亚型实体，但保留自身路径与精确临床码
        var d2 = await orchestrator.MatchAsync(new MatchRequestDto("福氏志贺菌痢疾", Options: opts), CancellationToken.None);

        // 2a. 「福氏」归一为标准亚型「弗氏」
        d2.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "PathogenSubtype" &&
            e.SurfaceText == "福氏志贺菌" &&
            e.NormalizedValue == "弗氏" &&
            e.CanonicalConceptId == "SUB_FLEXNERI");

        // 2b. 编码同为 A03.1，且独立主导词「弗氏痢疾」[10216] 亦被命中
        d2.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A03.1");
        var a031b = d2.CandidateGroups.First(g => g.SubcategoryCode == "A03.1");
        a031b.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 10216 }));
        a031b.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 21647, 21655 }));
        a031b.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 21647, 21675, 21677 }));
        a031b.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 21647, 21675, 21683, 21689 }));
        a031b.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11837, 11839 }));

        // 2c. Stage 2 精确命中国临原文病名 A03.100x001「福氏志贺菌痢疾」
        a031b.ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "A03.100x001" && c.DiseaseName == "福氏志贺菌痢疾");

        // 3. 两种表述归一到同一标准亚型实体，但保留各自实际命中的路径集合（不得互相覆盖丢失）
        var sub1 = d1.ParsedDiagnosis.Entities.First(e => e.CanonicalConceptId == "SUB_FLEXNERI");
        var sub2 = d2.ParsedDiagnosis.Entities.First(e => e.CanonicalConceptId == "SUB_FLEXNERI");
        sub1.NormalizedValue.Should().Be(sub2.NormalizedValue);
        sub1.CanonicalConceptId.Should().Be(sub2.CanonicalConceptId);
        // 归一后仍保留各自的原文表层（弗氏志贺菌 / 福氏志贺菌），说明未强行改写输入
        sub1.SurfaceText.Should().Be("弗氏志贺菌");
        sub2.SurfaceText.Should().Be("福氏志贺菌");
        // 两者实际命中的路径集合不同：诊断一的 A03.9 含 49347 细菌性痢疾入口且禁止同树回环，诊断二含独立主导词 10216
        var paths1 = d1.CandidateGroups.First(g => g.SubcategoryCode == "A03.1").PathEvidence
            .Select(p => string.Join(">", p.SourceIds)).ToHashSet();
        var paths2 = d2.CandidateGroups.First(g => g.SubcategoryCode == "A03.1").PathEvidence
            .Select(p => string.Join(">", p.SourceIds)).ToHashSet();
        paths1.Should().Contain("21647>21675>21683>21689");
        paths2.Should().Contain("21647>21675>21683>21689");
        paths2.Should().Contain("10216");
        paths2.Except(paths1).Should().NotBeEmpty("独立主导词 10216 仅在「福氏志贺菌痢疾」路径集合中保留");
        d1.CandidateGroups.SelectMany(g => g.PathEvidence).Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 49347 }));
        d2.CandidateGroups.SelectMany(g => g.PathEvidence).Should().NotContain(p => p.SourceIds.SequenceEqual(new[] { 49347 }));
        d1.CandidateGroups.SelectMany(g => g.PathEvidence).Should().NotContain(p => p.SourceIds.Distinct().Count() != p.SourceIds.Count, "不得存在同树回环路径");
        d1.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("A48.8");

        // 4. 拉丁学名 Shigella flexneri 同样归一
        var latin = await orchestrator.MatchAsync(new MatchRequestDto("Shigella flexneri痢疾", Options: opts), CancellationToken.None);
        latin.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "PathogenSubtype" &&
            e.NormalizedValue == "弗氏" &&
            e.CanonicalConceptId == "SUB_FLEXNERI");
        latin.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A03.1");

        // 5. 泛指志贺菌痢疾仍为 A03.9，不得误升 A03.1
        var generic = await orchestrator.MatchAsync(new MatchRequestDto("志贺菌痢疾", Options: opts), CancellationToken.None);
        generic.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A03.9");
        generic.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("A03.1");
        generic.ParsedDiagnosis.Entities.Should().NotContain(e => e.CanonicalConceptId == "SUB_FLEXNERI");
    }

    /// <summary>
    /// TC-STD-018：志贺菌其余血清型——波氏/鲍氏/宋内的术语桥与深层路径匹配。
    /// 「鲍氏」(国临 V2.0) 与「波氏」(第一卷索引) 同指 Shigella boydii，必须归一到同一亚型；
    /// 「宋内志贺菌引起的细菌性痢疾」在索引中无对应复合词条，须由词典还原属名+细菌性才能下钻至 A03.3。
    /// </summary>
    [Fact]
    public async Task TC_STD_018_BoydiiAndSonnei_ShouldNormalizeAndMatchA032A033()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        // 1. 波氏志贺菌引起的细菌性痢疾 → A03.2，深层路径 21647→21675→21683→21688 与感染路径 11051→11837→11838
        var boydii = await orchestrator.MatchAsync(new MatchRequestDto("波氏志贺菌引起的细菌性痢疾", Options: opts), CancellationToken.None);
        boydii.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "PathogenSubtype" && e.NormalizedValue == "波氏" && e.CanonicalConceptId == "SUB_BOYDII");
        boydii.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A03.2");
        var a032 = boydii.CandidateGroups.First(g => g.SubcategoryCode == "A03.2");
        a032.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 21647, 21675, 21683, 21688 }));
        a032.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 21647, 21675, 21676 }));
        a032.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11837, 11838 }));
        a032.ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "A03.200" && c.DiseaseName == "波氏志贺菌引起的细菌性痢疾");

        // 2. 鲍氏志贺菌痢疾 → 归一为「波氏」后命中 A03.2，且精确命中国临原文病名 A03.200x001
        var boydiiAlt = await orchestrator.MatchAsync(new MatchRequestDto("鲍氏志贺菌痢疾", Options: opts), CancellationToken.None);
        boydiiAlt.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "PathogenSubtype" &&
            e.SurfaceText == "鲍氏志贺菌" &&
            e.NormalizedValue == "波氏" &&
            e.CanonicalConceptId == "SUB_BOYDII");
        boydiiAlt.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A03.2");
        boydiiAlt.CandidateGroups[0].ClinicalV2Candidates.Should().Contain(c =>
            c.ClinicalCode == "A03.200x001" && c.DiseaseName == "鲍氏志贺菌痢疾");

        // 3. 宋内志贺菌引起的细菌性痢疾 → A03.300（索引中无该复合词条，靠还原属名+细菌性下钻）
        var sonnei = await orchestrator.MatchAsync(new MatchRequestDto("宋内志贺菌引起的细菌性痢疾", Options: opts), CancellationToken.None);
        sonnei.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "PathogenSubtype" && e.NormalizedValue == "宋内" && e.CanonicalConceptId == "SUB_SONNEI");
        sonnei.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A03.3");
        var a033 = sonnei.CandidateGroups.First(g => g.SubcategoryCode == "A03.3");
        a033.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 21647, 21675, 21683, 21691 }));
        a033.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11837, 11842 }));
        a033.ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "A03.300" && c.DiseaseName == "宋内志贺菌引起的细菌性痢疾");

        // 4. 宋内志贺菌痢疾 → A03.300x001 精确命中，且独立主导词「宋内痢疾」[37057] 可达
        var sonneiAlt = await orchestrator.MatchAsync(new MatchRequestDto("宋内志贺菌痢疾", Options: opts), CancellationToken.None);
        sonneiAlt.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A03.3");
        sonneiAlt.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 37057 }));
        sonneiAlt.CandidateGroups[0].ClinicalV2Candidates.Should().Contain(c =>
            c.ClinicalCode == "A03.300x001" && c.DiseaseName == "宋内志贺菌痢疾");

        // 5. 全部 A03 分型统一回归：每个分型都必须落到自身亚目，且泛化 A03.9 不得占据 Bucket 1
        var expected = new Dictionary<string, string>
        {
            ["痢疾志贺菌痢疾"] = "A03.0",
            ["弗氏志贺菌引起的细菌性痢疾"] = "A03.1",
            ["福氏志贺菌痢疾"] = "A03.1",
            ["波氏志贺菌引起的细菌性痢疾"] = "A03.2",
            ["鲍氏志贺菌痢疾"] = "A03.2",
            ["宋内志贺菌引起的细菌性痢疾"] = "A03.3",
            ["宋内志贺菌痢疾"] = "A03.3",
        };

        foreach (var (text, code) in expected)
        {
            var resp = await orchestrator.MatchAsync(new MatchRequestDto(text, Options: opts), CancellationToken.None);
            resp.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().Equal(code);
            resp.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().NotContain("A03.9");
        }

        // 6. 泛指志贺菌痢疾仍为 A03.9，不得误升任何具体分型
        var generic = await orchestrator.MatchAsync(new MatchRequestDto("志贺菌痢疾", Options: opts), CancellationToken.None);
        generic.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A03.9");
        generic.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain(new[] { "A03.0", "A03.1", "A03.2", "A03.3" });
        generic.ParsedDiagnosis.Entities.Should().NotContain(e =>
            e.CanonicalConceptId == "SUB_DYSENTERIAE" || e.CanonicalConceptId == "SUB_FLEXNERI" ||
            e.CanonicalConceptId == "SUB_BOYDII" || e.CanonicalConceptId == "SUB_SONNEI");
    }

    /// <summary>
    /// TC-STD-020：新生儿肠致病性大肠杆菌肠炎——新生儿属性与先天性感染的分离、病原体与致病类型组合解析。
    /// 验证「新生儿」不得自动进入先天性感染路径（P39.8/P36.4），也不得进入非传染性腹泻 P78.3；
    /// 主推必须是语义自洽的普通大肠杆菌肠炎 A04.4。
    /// </summary>
    [Fact]
    public async Task TC_STD_020_NeonatalEnteropathogenicEcoliEnteritis_ShouldSeparateNeonatalFromCongenital()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto("新生儿肠致病性大肠杆菌肠炎", Options: opts), CancellationToken.None);

        // 1. 解析层：新生儿上下文 + 大肠杆菌 + 肠致病性致病类型，三者均被正确识别
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "NeonatalContext" && e.NormalizedValue == "新生儿");
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "Pathogen" && e.NormalizedValue == "大肠杆菌" && e.TaxonClass == "Bacteria");
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "PathogenSubtype" && e.NormalizedValue == "肠致病性");

        // 2. 主推 A04.4：真实且语义自洽的普通大肠杆菌肠炎路径
        resp.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A04.4");
        var a044 = resp.CandidateGroups.First(g => g.SubcategoryCode == "A04.4");
        a044.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 42714, 42736, 42738, 42751 }));
        a044.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11172, 11173 }));
        a044.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 10665, 10711, 10720 }));

        // 3. 新生儿属性不得自动进入先天性感染路径
        resp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain(new[] { "P39.8", "P39.9", "P36.4", "P36.8" });

        // 4. 感染性腹泻不得落入非传染性新生儿腹泻 P78.3
        resp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("P78.3");

        // 5. A04.0 因索引树错挂（父节点为肠病毒/产气荚膜梭状芽胞杆菌）必须降级为 SemanticConflict，不得抢占 Bucket 1，且桥接父节点 A08.3 不得单独产码
        resp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("A08.3");
        resp.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().NotContain("A04.0");
        var a040 = resp.CandidateGroups.FirstOrDefault(g => g.SubcategoryCode == "A04.0");
        a040.Should().NotBeNull();
        a040!.DecisionStatus.Should().Be(CandidateDecisionStatus.SemanticConflict);
        a040.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 42714, 42736, 42738, 42744, 42745 }));
        a040.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 10665, 10711, 10713, 10714 }));

        // 6. A04.0 必须作为待核验候选暴露给人工（交叉印证告警）
        resp.ClinicalCrossCheckAlerts.Should().Contain(a => a.SuggestedClinicalCode == "A04.000x001");
    }

    /// <summary>
    /// TC-STD-021：肠致病性大肠杆菌肠炎——A04.0 异常父子关系识别、路径语义冲突检测与候选编码降级。
    /// 索引表中两条 A04.0「肠病原性」节点分别挂在肠病毒(42744)与产气荚膜梭状芽胞杆菌(10713)之下，
    /// 均无法证明「大肠杆菌 → 肠致病性」语义，故 A04.0 只能作为待核验候选，禁止提升为真实路径匹配。
    /// </summary>
    [Fact]
    public async Task TC_STD_021_EnteropathogenicEcoliEnteritis_ShouldDetectMisattachedA040PathsAndDowngrade()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto("肠致病性大肠杆菌肠炎", Options: opts), CancellationToken.None);

        // 1. 解析层：病原体与致病类型均被识别
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "Pathogen" && e.NormalizedValue == "大肠杆菌");
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "PathogenSubtype" && e.NormalizedValue == "肠致病性");

        // 2. 主推必须是语义自洽的 A04.4（真实索引路径），而非错挂的 A04.0
        resp.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A04.4");
        resp.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().NotContain("A04.0");

        // 3. A04.0 异常路径被识别为语义冲突
        // 注意：本例无「腹泻/新生儿」，主导词「腹泻(婴儿)」[10665] 不应被拉起，
        // 故仅「小肠炎→传染性→由于→肠病毒→肠病原性」[42745] 这条路径可达；
        // 另一条梭菌父路径 [10665>10711>10713>10714] 属于 TC-STD-020 的可达范围。
        var a040 = resp.CandidateGroups.FirstOrDefault(g => g.SubcategoryCode == "A04.0");
        a040.Should().NotBeNull();
        a040!.DecisionStatus.Should().Be(CandidateDecisionStatus.SemanticConflict);
        a040.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 42714, 42736, 42738, 42744, 42745 }));

        // 3b. 无腹泻/新生儿语境时，不得进入「腹泻(婴儿)」主导词子树
        resp.CandidateGroups.SelectMany(g => g.PathEvidence)
            .SelectMany(p => p.SourceIds)
            .Should().NotContain(10665);

        // 4. 冲突路径必须给出可读的跨属冲突说明
        a040.ConditionWarnings.Should().NotBeEmpty();

        // 5. 其它大肠杆菌分型的错挂路径同样必须降级（肠毒性 A04.1 / 肠出血性 A04.3）
        foreach (var (text, code) in new[] { ("肠毒性大肠杆菌肠炎", "A04.1"), ("肠出血性大肠杆菌肠炎", "A04.3") })
        {
            var r = await orchestrator.MatchAsync(new MatchRequestDto(text, Options: opts), CancellationToken.None);
            r.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A04.4");
            var conflict = r.CandidateGroups.FirstOrDefault(g => g.SubcategoryCode == code);
            conflict.Should().NotBeNull();
            conflict!.DecisionStatus.Should().Be(CandidateDecisionStatus.SemanticConflict);
        }

        // 6. 未提及致病类型时不得臆造 A04.0/A04.1 等分型候选
        var plain = await orchestrator.MatchAsync(new MatchRequestDto("大肠杆菌肠炎", Options: opts), CancellationToken.None);
        plain.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A04.4");
        plain.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain(new[] { "A04.0", "A04.1", "A04.2", "A04.3" });

        // 7. 肠道病原性大肠杆菌感染：必须识别 EPEC，唯一主推 A04.4（A04.9 让位）且保留 EcoliSerotypeOfficialTerm 告警
        var epecInf = await orchestrator.MatchAsync(new MatchRequestDto("肠道病原性大肠杆菌感染", Options: opts), CancellationToken.None);
        epecInf.ParsedDiagnosis.Entities.Should().Contain(e => e.CanonicalConceptId == "SUB_ENTEROPATHOGENIC");
        epecInf.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A04.4");
        epecInf.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("A04.9");
        epecInf.ClinicalCrossCheckAlerts.Should().Contain(a => a.AlertType == "EcoliSerotypeOfficialTerm" && a.SuggestedClinicalCode == "A04.000");

        // 8. 非新生儿大肠杆菌肠炎下钻不得带出新生儿或异分型词条
        resp.CandidateGroups.First(g => g.SubcategoryCode == "A04.4").ClinicalV2Candidates
            .Select(c => c.DiseaseName)
            .Should().NotContain(n => n.Contains("新生儿", StringComparison.Ordinal) || n.Contains("肠粘附性", StringComparison.Ordinal));
    }

    /// <summary>
    /// TC-STD-022：肠毒性大肠杆菌感染（ETEC）——致病类型解析、组合识别与 A04.1 待核验候选暴露。
    /// A04.1 的编码含义已由外部权威分类资料独立核实（Enterotoxigenic Escherichia coli infection），
    /// 但第一卷索引中两条「肠毒性」节点分别挂在产气荚膜梭状芽胞杆菌(10713)与肠病毒(42744)之下，
    /// 完整父子路径未经验证，故 A04.1 只能作为待核验候选暴露，不得直接提升为真实路径匹配结果。
    /// </summary>
    [Fact]
    public async Task TC_STD_022_EnterotoxigenicEcoliInfection_ShouldParseSerotypeAndExposeA041AsPendingReview()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto("肠毒性大肠杆菌感染", Options: opts), CancellationToken.None);

        // 1. 解析层：「肠毒性」必须解析为病原体致病类型（不是普通疾病修饰词），且与属名绑定
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "PathogenSubtype" &&
            e.NormalizedValue == "肠毒性" &&
            e.CanonicalConceptId == "SUB_ENTEROTOXIGENIC");
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "Pathogen" && e.NormalizedValue == "大肠杆菌" && e.TaxonClass == "Bacteria");

        // 2. 「肠毒性」不得与 EPEC 的「肠致病性」混淆
        resp.ParsedDiagnosis.Entities.Should().NotContain(e => e.NormalizedValue == "肠致病性");
        resp.ParsedDiagnosis.Entities.Should().NotContain(e => e.CanonicalConceptId == "SUB_ENTEROPATHOGENIC");

        // 3. 不得因错误父节点而丢弃 A04.1：必须以待核验候选 + 交叉印证告警形式暴露
        resp.ClinicalCrossCheckAlerts.Should().Contain(a =>
            a.SuggestedClinicalCode == "A04.100" && a.SuggestedDiseaseName == "肠毒性大肠杆菌感染");
        var alert = resp.ClinicalCrossCheckAlerts.First(a => a.SuggestedClinicalCode == "A04.100");
        alert.AlertType.Should().Be("EcoliSerotypeOfficialTerm");
        alert.Reason.Should().Contain("路径未经验证");

        // 4. 语义自洽主推落至肠道大肠杆菌感染 A04.4（A49.8 已被压制），且 Bucket 1 绝不拉起 42714/10665
        resp.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A04.4");
        resp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("A49.8");
        resp.CandidateGroups.Where(g => g.BucketRank == 1).SelectMany(g => g.PathEvidence)
            .SelectMany(p => p.SourceIds)
            .Should().NotContain(new[] { 42714, 10665 });

        // 5. 肠毒性大肠杆菌肠炎：A04.1 两条错挂路径均须降级为 SemanticConflict
        var enteritis = await orchestrator.MatchAsync(new MatchRequestDto("肠毒性大肠杆菌肠炎", Options: opts), CancellationToken.None);
        var a041 = enteritis.CandidateGroups.FirstOrDefault(g => g.SubcategoryCode == "A04.1");
        a041.Should().NotBeNull();
        a041!.DecisionStatus.Should().Be(CandidateDecisionStatus.SemanticConflict);
        a041.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 42714, 42736, 42738, 42744, 42747 }));

        // 6. 统一回归：5 个大肠杆菌致病类型均须解析为 PathogenSubtype 且映射到正确亚目码
        var expected = new Dictionary<string, (string Subtype, string Code)>
        {
            ["肠致病性大肠杆菌感染"] = ("肠致病性", "A04.0"),
            ["肠毒性大肠杆菌感染"] = ("肠毒性", "A04.1"),
            ["肠侵袭性大肠杆菌感染"] = ("肠侵袭性", "A04.2"),
            ["肠出血性大肠杆菌感染"] = ("肠出血性", "A04.3"),
        };

        foreach (var (text, (subtype, code)) in expected)
        {
            var r = await orchestrator.MatchAsync(new MatchRequestDto(text, Options: opts), CancellationToken.None);
            r.ParsedDiagnosis.Entities.Should().Contain(e =>
                e.Dimension == "PathogenSubtype" && e.NormalizedValue == subtype);
            r.ClinicalCrossCheckAlerts.Should().Contain(a => a.SuggestedSubcategory == code);
        }

        // 7. 未提及致病类型时不得臆造分型候选
        var plain = await orchestrator.MatchAsync(new MatchRequestDto("大肠杆菌感染", Options: opts), CancellationToken.None);
        plain.ParsedDiagnosis.Entities.Should().NotContain(e =>
            e.Dimension == "PathogenSubtype" &&
            (e.NormalizedValue == "肠致病性" || e.NormalizedValue == "肠毒性" ||
             e.NormalizedValue == "肠侵袭性" || e.NormalizedValue == "肠出血性"));
        plain.ClinicalCrossCheckAlerts.Should().NotContain(a => a.AlertType == "EcoliSerotypeOfficialTerm");
    }

    /// <summary>
    /// TC-STD-023：小肠结肠耶尔森菌性小肠炎——病原体全称识别、多主导词路径搜索、
    /// 空编码中间节点继续向下匹配、多条路径同编码归并。
    /// 真实路径：42714→42803→42806、42714→42736→42738→42760、11051→11743→11746 均指向 A04.6。
    /// </summary>
    [Fact]
    public async Task TC_STD_023_YersiniaEnterocoliticaEnteritis_ShouldResolveSpeciesAndFusePaths()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto("小肠结肠耶尔森菌性小肠炎", Options: opts), CancellationToken.None);

        // 1. 解析层：病原体全称识别为种级亚型，且核心疾病为小肠炎
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "PathogenSubtype" &&
            e.NormalizedValue == "小肠结肠炎耶尔森菌" &&
            e.CanonicalConceptId == "SUB_YERSINIA_ENTEROCOLITICA");
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "CoreDisease" && e.NormalizedValue == "小肠炎");

        // 2. 主推 A04.6，且国临 V2.0 精确命中 A04.600
        resp.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A04.6");
        var a046 = resp.CandidateGroups.First(g => g.SubcategoryCode == "A04.6");
        a046.ClinicalV2Candidates.Should().Contain(c =>
            c.ClinicalCode == "A04.600" && c.DiseaseName == "小肠结肠耶尔森菌性小肠炎");

        // 3. 空编码中间节点必须继续向下匹配，不得停在 A09.9 / B99，且 B99 裸根噪声已被清除
        a046.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 42714, 42803, 42806 }));
        a046.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 42714, 42736, 42738, 42760 }));
        a046.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11743, 11746 }));
        resp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("B99");
        resp.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().NotContain("A09.9");

        // 4. 多主导词路径应汇聚为同一编码（三条真实索引树路径）
        a046.SupportingPathCount.Should().BeGreaterThanOrEqualTo(3);
    }

    /// <summary>
    /// TC-STD-024：耶尔森菌肠炎——属级病原体与种级病原体区分。
    /// 编码与 TC-STD-023 相同（A04.6），但诊断要素与证据链必须不同：
    /// 不得因命中 A04.6 就把「耶尔森菌」补全为「小肠结肠炎耶尔森菌」。
    /// </summary>
    [Fact]
    public async Task TC_STD_024_YersiniaEnteritis_ShouldKeepGenusLevelAndNotInferSpecies()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto("耶尔森菌肠炎", Options: opts), CancellationToken.None);

        // 1. 解析层：识别为属级病原体（Pathogen），绝不能是种级亚型（PathogenSubtype）
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "Pathogen" && e.NormalizedValue == "耶尔森菌");
        resp.ParsedDiagnosis.Entities.Should().NotContain(e =>
            e.CanonicalConceptId == "SUB_YERSINIA_ENTEROCOLITICA");
        resp.ParsedDiagnosis.Entities.Should().NotContain(e =>
            e.Dimension == "PathogenSubtype" && e.NormalizedValue.Contains("小肠结肠炎", StringComparison.Ordinal));

        // 2. 编码仍为 A04.6，但国临命中的是「耶尔森菌肠炎」而非「小肠结肠耶尔森菌性小肠炎」
        resp.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A04.6");
        var a046 = resp.CandidateGroups.First(g => g.SubcategoryCode == "A04.6");
        a046.ClinicalV2Candidates.Should().Contain(c =>
            c.ClinicalCode == "A04.600x001" && c.DiseaseName == "耶尔森菌肠炎");

        // 3. 真实索引路径：「感染 → 耶尔森菌 → 小肠结肠炎(肠道)」及独立主导词「耶尔森菌病 → 肠的」
        a046.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11743, 11746 }));
        a046.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 45358, 45359 }));

        // 4. 与 TC-STD-023 的对照：编码相同，但解析要素与证据链不同
        var species = await orchestrator.MatchAsync(new MatchRequestDto("小肠结肠耶尔森菌性小肠炎", Options: opts), CancellationToken.None);
        species.CandidateGroups.First(g => g.SubcategoryCode == "A04.6").SubcategoryCode
            .Should().Be(resp.CandidateGroups.First(g => g.SubcategoryCode == "A04.6").SubcategoryCode);
        species.ParsedDiagnosis.Entities.Should().Contain(e => e.CanonicalConceptId == "SUB_YERSINIA_ENTEROCOLITICA");
        resp.ParsedDiagnosis.Entities.Should().NotContain(e => e.CanonicalConceptId == "SUB_YERSINIA_ENTEROCOLITICA");

        // 5. 无年龄信息时不得进入「腹泻(婴儿)」主导词子树
        resp.CandidateGroups.SelectMany(g => g.PathEvidence)
            .SelectMany(p => p.SourceIds)
            .Should().NotContain(10665);
    }

    /// <summary>
    /// TC-STD-025：艰难梭状芽孢杆菌性小肠结肠炎——病原体识别、疾病主导词路径与病原体路径融合，
    /// 且「坏死性」限定不得被忽略（11615「坏死性小肠结肠炎」A04.7 需坏死性属性才成立）。
    /// 首选真实索引路径：42701「小肠结肠炎」→ 42711「由于艰难梭状芽胞杆菌引起的」A04.7。
    /// </summary>
    [Fact]
    public async Task TC_STD_025_ClostridiumDifficileEnterocolitis_ShouldMatchA047ViaDiseaseLeadPath()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto("艰难梭状芽孢杆菌性小肠结肠炎", Options: opts), CancellationToken.None);

        // 1. 解析层：病原体全称识别为艰难梭状芽孢杆菌，核心疾病为小肠结肠炎
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "PathogenSubtype" &&
            e.NormalizedValue == "艰难梭状芽孢杆菌" &&
            e.CanonicalConceptId == "SUB_CLOSTRIDIUM_DIFFICILE");
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "CoreDisease" && e.NormalizedValue == "小肠结肠炎");

        // 2. 主推 A04.7，命中「小肠结肠炎 → 由于艰难梭状芽胞杆菌引起的」真实路径，且状态保持 Success（不被通用细菌占位拉低）
        resp.RequestStatus.Should().Be(RequestMatchStatus.Success);
        resp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("A04.8");
        resp.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A04.7");
        var a047 = resp.CandidateGroups.First(g => g.SubcategoryCode == "A04.7");
        a047.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 42701, 42711 }));
        a047.ClinicalV2Candidates.Should().Contain(c =>
            c.ClinicalCode == "A04.700" && c.DiseaseName == "艰难梭状芽孢杆菌性小肠结肠炎");

        // 3. 「坏死性」限定不得被忽略：诊断未提坏死性，不得把 11615「坏死性小肠结肠炎」当作无条件路径
        resp.ParsedDiagnosis.Entities.Should().NotContain(e => e.NormalizedValue == "坏死性");
        a047.PathEvidence.Should().NotContain(p => p.SourceIds.Contains(11615));
    }

    /// <summary>
    /// TC-STD-026：假膜性肠炎［难辨梭状芽孢杆菌肠炎］——括号中的病原体信息提取、
    /// 「假膜性」表现路径与病原体路径交叉验证、同编码多证据归并。
    /// 首选路径：18742「结肠炎」→ 18751「假膜性」A04.7；交叉验证路径：42701→42711。
    /// </summary>
    [Fact]
    public async Task TC_STD_026_PseudomembranousColitis_ShouldExtractBracketPathogenAndFuseA047Evidence()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        foreach (var text in new[] { "假膜性肠炎［难辨梭状芽孢杆菌肠炎］", "假膜性肠炎[难辨梭状芽孢杆菌肠炎]" })
        {
            var resp = await orchestrator.MatchAsync(new MatchRequestDto(text, Options: opts), CancellationToken.None);

            // 1. 括号中的病原体信息必须被提取（「难辨梭状芽孢杆菌」归一为艰难梭状芽孢杆菌）
            resp.ParsedDiagnosis.Entities.Should().Contain(e =>
                e.Dimension == "PathogenSubtype" &&
                e.NormalizedValue == "艰难梭状芽孢杆菌" &&
                e.CanonicalConceptId == "SUB_CLOSTRIDIUM_DIFFICILE");

            // 2. 「假膜性」必须识别为临床表现修饰词，且方括号别名内重复「肠炎」已去重
            resp.ParsedDiagnosis.Entities.Should().Contain(e =>
                e.Dimension == "ClinicalSubtype" && e.NormalizedValue == "假膜性");
            resp.ParsedDiagnosis.Entities.Count(e => e.Dimension == "CoreDisease" && e.NormalizedValue == "肠炎").Should().Be(1);

            // 3. 主推 A04.7，「假膜性」表现路径与病原体路径同时保留（多证据同编码归并），状态保持 Success
            resp.RequestStatus.Should().Be(RequestMatchStatus.Success);
            resp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("A04.8");
            resp.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A04.7");
            var a047 = resp.CandidateGroups.First(g => g.SubcategoryCode == "A04.7");
            a047.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 18742, 18751 }));
            a047.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 42701, 42711 }));

            // 4. 国临 V2.0 精确命中同名官方词条（ExactClinicalMatch）
            a047.ClinicalV2Candidates.Should().Contain(c =>
                c.ClinicalCode == "A04.700x001" &&
                c.MatchType == "ExactClinicalMatch" &&
                c.DiseaseName.Contains("假膜性肠炎", StringComparison.Ordinal));
        }
    }

    /// <summary>
    /// TC-STD-027：抗生素相关性肠炎——药物诱因与感染病因的区分。
    /// 「抗生素相关」不等于「艰难梭菌感染」：索引中无对应节点，
    /// 仅「结肠炎 → 非传染性 K52.9」与「结肠炎 → 中毒性 K52.1」两条条件路径，
    /// 必须保留为条件候选，不得强行给出唯一编码，更不得落到 A04.7。
    /// </summary>
    [Fact]
    public async Task TC_STD_027_AntibioticAssociatedColitis_ShouldKeepConditionalCandidatesWithoutA047()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto("抗生素相关性肠炎", Options: opts), CancellationToken.None);

        // 1. 解析层：抗生素相关性被识别为药物诱因（Etiology），而非病原体
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "Etiology" &&
            e.CanonicalConceptId == "ETI_ANTIBIOTIC_ASSOCIATED");
        resp.ParsedDiagnosis.Entities.Should().NotContain(e =>
            e.Dimension == "Pathogen" || e.Dimension == "PathogenSubtype");

        // 2. 不得因「抗生素相关」而自动认定艰难梭菌感染
        resp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("A04.7");
        resp.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().NotContain("A04.7");

        // 3. 保留两条条件候选：非传染性 K52.9 与 中毒性 K52.1
        var k529 = resp.CandidateGroups.FirstOrDefault(g => g.SubcategoryCode == "K52.9");
        k529.Should().NotBeNull();
        k529!.DecisionStatus.Should().Be(CandidateDecisionStatus.ConditionalCandidate);
        k529.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 18742, 18748 }));

        var k521 = resp.CandidateGroups.FirstOrDefault(g => g.SubcategoryCode == "K52.1");
        k521.Should().NotBeNull();
        k521!.DecisionStatus.Should().Be(CandidateDecisionStatus.ConditionalCandidate);
        k521.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 18742, 18777 }));

        // 4. 条件候选不得占据 Bucket 1（信息不足，不强行给出唯一编码），但只读交叉印证应提示国临 V2.0 收录的 A04.700x002
        resp.CandidateGroups.Where(g => g.BucketRank == 1)
            .Select(g => g.SubcategoryCode)
            .Should().NotContain(new[] { "K52.9", "K52.1" });
        resp.ClinicalCrossCheckAlerts.Should().Contain(a =>
            a.AlertType == "CrossCategoryExactClinicalTerm" &&
            a.SuggestedClinicalCode == "A04.700x002");
    }

    /// <summary>
    /// TC-STD-028：细菌性肠道感染，其他特指的 —— 真实索引路径 [42714 小肠炎 → 42799 细菌性 → 42801 特指的 NEC A04.8]。
    /// A48.8（其他细菌性疾病）为泛化类目，不得抢占 Bucket 1。
    /// </summary>
    [Fact]
    public async Task TC_STD_028_OtherSpecifiedBacterialIntestinalInfection_ShouldMatchA048ViaEnteritisPath()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto("细菌性肠道感染，其他特指的", Options: opts), CancellationToken.None);

        // 1. 首选真实索引路径为小肠炎树下的「细菌性 → 特指的 NEC」A04.8
        resp.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A04.8");
        var a048 = resp.CandidateGroups.First(g => g.SubcategoryCode == "A04.8");
        a048.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 42714, 42799, 42801 }));
        a048.ClinicalV2Candidates.Should().Contain(c =>
            c.ClinicalCode == "A04.800" && c.DiseaseName == "细菌性肠道感染，其他特指的");

        // 2. A48.8（其他细菌性疾病）为泛化类目，不得与 A04.8 并列抢占 Bucket 1
        resp.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().NotContain("A48.8");
    }

    /// <summary>
    /// TC-STD-029 / TC-STD-030：产气杆菌肠炎、产气肠杆菌肠炎 —— 专属病原体节点命中。
    /// 索引 [42741 产气肠杆菌 A04.8]（Enterobacter aerogenes）与 [42743 产气气杆菌 A04.8]（Aerobacter aerogenes）
    /// 均为肠炎树内专属节点，两种写法须归一到同一病原体且都走专属路径。
    /// </summary>
    [Theory]
    [InlineData("产气杆菌肠炎")]
    [InlineData("产气肠杆菌肠炎")]
    public async Task TC_STD_029_030_EnterobacterAerogenesEnteritis_ShouldMatchSpecificA048Path(string text)
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto(text, Options: opts), CancellationToken.None);

        // 1. 病原体归一为产气肠杆菌（Enterobacter aerogenes）
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "Pathogen" &&
            e.NormalizedValue == "产气肠杆菌" &&
            e.CanonicalConceptId == "PATH_ENTEROBACTER_AEROGENES");

        // 2. 专属病原体路径命中，A04.8 为主推候选，剥离通用占位路径且无 SeeAlso 套壳路径膨胀
        resp.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A04.8");
        var a048 = resp.CandidateGroups.First(g => g.SubcategoryCode == "A04.8");
        a048.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 42714, 42736, 42738, 42741 }));
        a048.PathEvidence.Should().NotContain(p => p.SourceIds.Contains(42758));
        a048.PathEvidence.Should().NotContain(p => p.SourceIds.Contains(40549));
        a048.SupportingPathCount.Should().BeLessThanOrEqualTo(4);
        a048.ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "A04.800x003");
        a048.ClinicalV2Candidates.Select(c => c.DiseaseName)
            .Should().NotContain(n => n.Contains("变形杆菌") || n.Contains("铜绿") || n.Contains("厌氧菌") || n.Contains("吡邻单胞菌"));

        // 3. 泛化上位码不得抢占 Bucket 1
        resp.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().NotContain("A09.0");
    }

    /// <summary>
    /// TC-STD-031：金黄色葡萄球菌肠炎 —— 肠炎树内有葡萄球菌专属节点 [42789 葡萄球菌性 A04.8] /
    /// [42752 葡萄球菌 A04.8]；但肠道路径未区分金黄色（[28340 金黄色 B95.6] 仅为「作为分类于他处疾病的原因」）。
    /// </summary>
    [Fact]
    public async Task TC_STD_031_StaphylococcusAureusEnteritis_ShouldMatchSpecificA048Path()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto("金黄色葡萄球菌肠炎", Options: opts), CancellationToken.None);

        // 1. 种级金黄色葡萄球菌与属级葡萄球菌双层识别（肠道路径不区分金黄色）
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "PathogenSubtype" &&
            e.NormalizedValue == "金黄色葡萄球菌" &&
            e.CanonicalConceptId == "SUB_STAPHYLOCOCCUS_AUREUS");
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "Pathogen" &&
            e.NormalizedValue == "葡萄球菌" &&
            e.CanonicalConceptId == "PATH_STAPHYLOCOCCUS");

        // 2. 两条专属路径同时命中（42714→42789 与 42714→42736→42738→42752），下钻不串入异种病原体
        resp.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A04.8");
        var a048 = resp.CandidateGroups.First(g => g.SubcategoryCode == "A04.8");
        a048.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 42714, 42789 }));
        a048.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 42714, 42736, 42738, 42752 }));
        a048.ClinicalV2Candidates.Select(c => c.DiseaseName)
            .Should().NotContain(n => n.Contains("变形杆菌") || n.Contains("铜绿") || n.Contains("厌氧菌") || n.Contains("吡邻单胞菌"));

        // 3. 不得落到 B95.6（作为分类于他处疾病的原因），那不是肠炎的直接编码
        resp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("B95.6");
    }

    /// <summary>
    /// TC-STD-032 ~ TC-STD-034：吡邻单胞菌肠炎、嗜水气单胞菌肠炎、变形杆菌肠炎 —— 只有通用分类路径。
    /// 索引中无这些病原体的肠炎专属节点，只能落到 [42757 细菌 NEC → 42758 特指的 NEC A04.8] 通用路径，
    /// 必须标记为通用路径（条件候选），不得伪装成病原体专属命中。
    /// </summary>
    [Theory]
    [InlineData("吡邻单胞菌肠炎", "PATH_PLESIOMONAS", "吡邻单胞菌")]
    [InlineData("嗜水气单胞菌肠炎", "PATH_AEROMONAS", "嗜水气单胞菌")]
    [InlineData("变形杆菌肠炎", "PATH_PROTEUS", "变形杆菌")]
    public async Task TC_STD_032_034_EntericPathogenWithoutSpecificNode_ShouldUseGenericPathAsConditional(
        string text, string conceptId, string pathogenName)
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto(text, Options: opts), CancellationToken.None);

        // 1. 病原体被识别
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            (e.Dimension == "Pathogen" || e.Dimension == "PathogenSubtype") &&
            e.NormalizedValue == pathogenName &&
            e.CanonicalConceptId == conceptId);

        // 2. A04.8 只能走通用路径，且必须是条件候选（不得声称病原体专属命中）
        var a048 = resp.CandidateGroups.FirstOrDefault(g => g.SubcategoryCode == "A04.8");
        a048.Should().NotBeNull();
        a048!.DecisionStatus.Should().Be(CandidateDecisionStatus.ConditionalCandidate);
        a048.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 42714, 42736, 42738, 42757, 42758 }));

        // 3. 通用路径不得抢占 Bucket 1
        resp.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().NotContain("A04.8");
    }

    /// <summary>
    /// TC-STD-035 / TC-STD-036：绿脓杆菌肠炎、铜绿假单胞菌肠炎 —— 跨类别路径风险。
    /// 绿脓杆菌 = 铜绿假单胞菌（Pseudomonas aeruginosa），两者归一到同一病原体；
    /// 索引中只有一般感染路径 [11311 假单胞菌 NEC A49.8] 与病因路径 [11314 B96.5] / [17866 铜绿 B96.8]，
    /// 无肠炎专属节点，故不可直接认定 A49.8 或 B96.x 为肠炎编码。
    /// </summary>
    [Theory]
    [InlineData("绿脓杆菌肠炎")]
    [InlineData("铜绿假单胞菌肠炎")]
    public async Task TC_STD_035_036_PseudomonasAeruginosaEnteritis_ShouldNotClaimEnteritisSpecificCode(string text)
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto(text, Options: opts), CancellationToken.None);

        // 1. 两种写法归一到同一标准病原体
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "Pathogen" &&
            e.NormalizedValue == "铜绿假单胞菌" &&
            e.CanonicalConceptId == "PATH_PSEUDOMONAS_AERUGINOSA");

        // 2. A04.8 仅为通用路径条件候选，不得作为已确认的肠炎编码
        var a048 = resp.CandidateGroups.FirstOrDefault(g => g.SubcategoryCode == "A04.8");
        a048.Should().NotBeNull();
        a048!.DecisionStatus.Should().Be(CandidateDecisionStatus.ConditionalCandidate);

        // 3. 不得把一般感染码 A49.8 或病因码 B96.5 / B96.8 当作肠炎最终编码
        resp.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode)
            .Should().NotContain(new[] { "A49.8", "B96.5", "B96.8" });
    }

    /// <summary>
    /// TC-STD-037：副溶血弧菌肠炎 —— 存在食物中毒专属路径 [49805 副溶血性弧菌 A05.3]，
    /// 但那是「副溶血弧菌食物中毒」，不是肠炎专属路径，必须做疾病类型隔离。
    /// </summary>
    [Fact]
    public async Task TC_STD_037_VibrioParahaemolyticusEnteritis_ShouldIsolateFoodborneIntoxicationPath()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto("副溶血弧菌肠炎", Options: opts), CancellationToken.None);

        // 1. 病原体被识别
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "Pathogen" &&
            e.NormalizedValue == "副溶血弧菌" &&
            e.CanonicalConceptId == "PATH_VIBRIO_PARAHEMOLYTICUS");

        // 2. 诊断未写食物中毒，故不得落到 A05.3（副溶血弧菌食物中毒）
        resp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("A05.3");

        // 3. A04.8 仅为通用路径条件候选
        var a048 = resp.CandidateGroups.FirstOrDefault(g => g.SubcategoryCode == "A04.8");
        a048.Should().NotBeNull();
        a048!.DecisionStatus.Should().Be(CandidateDecisionStatus.ConditionalCandidate);
    }

    /// <summary>
    /// TC-STD-038：细菌性腹泻 —— 区分「明确转引路径（10665→10703→21647→21675 A03.9）」与
    /// 「一般细菌性腹泻路径（10665→10711→10727 / 42714→42799 A04.9）」及「特指条件路径（A04.8）」。
    /// 转引路径必须被识别并保留，但因一般细菌性腹泻与细菌性痢疾临床语义不完全等价，
    /// 不得无条件输出 A03.9 为最终编码；需保留 A04.9 与结构化转引语义冲突供核验。
    /// </summary>
    [Fact]
    public async Task TC_STD_038_BacterialDiarrhea_ShouldPreserveRedirectAndGeneralPathsWithSemanticReview()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto("细菌性腹泻", Options: opts), CancellationToken.None);

        // 1. 整体状态必须为 NeedReview，需要人工结合诊断语义核验
        resp.RequestStatus.Should().Be(RequestMatchStatus.NeedReview);
        resp.RequiresManualReview.Should().BeTrue();

        // 2. Bucket 1：一般细菌性腹泻路径 A04.9（10665→10711→10727 与 42714→42799），国临精确命中 A04.902 细菌性腹泻
        resp.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A04.9");
        var a049 = resp.CandidateGroups.First(g => g.SubcategoryCode == "A04.9");
        a049.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 10665, 10711, 10727 }));
        a049.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 42714, 42799 }));
        a049.ClinicalV2Candidates.Should().Contain(c =>
            c.ClinicalCode == "A04.902" &&
            c.DiseaseName == "细菌性腹泻" &&
            c.MatchType == "ExactClinicalMatch");

        // 3. Bucket 3：保留明确转引路径 A03.9（10665→10703→21647→21675），不得无条件放进 Bucket 1
        var a039 = resp.CandidateGroups.FirstOrDefault(g => g.SubcategoryCode == "A03.9");
        a039.Should().NotBeNull();
        a039!.BucketRank.Should().Be(3);
        a039.DecisionStatus.Should().Be(CandidateDecisionStatus.ConditionalCandidate);
        a039.PathEvidence.Should().Contain(p =>
            p.SourceIds.SequenceEqual(new[] { 10665, 10703, 21647, 21675 }) &&
            p.RedirectChain.Any(r => r.FromSourceId == 10703 && r.ToSourceId == 21675 && r.RedirectType == RedirectType.See));

        // 4. Bucket 3：保留特指细菌占位路径 A04.8（10665→10699→10701 / 10665→10711→10727→10728 / 42714→42799→42801）
        var a048 = resp.CandidateGroups.FirstOrDefault(g => g.SubcategoryCode == "A04.8");
        a048.Should().NotBeNull();
        a048!.BucketRank.Should().Be(3);
        a048.DecisionStatus.Should().Be(CandidateDecisionStatus.ConditionalCandidate);
        a048.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 10665, 10699, 10701 }));
        a048.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 10665, 10711, 10727, 10728 }));
        a048.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 42714, 42799, 42801 }));

        // 5. 结构化转引语义冲突审计字段校验
        resp.RedirectSemanticConflicts.Should().NotBeNullOrEmpty();
        var conflict = resp.RedirectSemanticConflicts!.First();
        conflict.RedirectSource.Should().Be("10665 → 10703");
        conflict.RedirectTarget.Should().Be(21647);
        conflict.RedirectTargetPath.Should().Be("21647 → 21675");
        conflict.RedirectCode.Should().Be("A03.9");
        conflict.AlternativeCode.Should().Be("A04.9");
        conflict.AlternativePaths.Should().Contain("10665 → 10711 → 10727");
        conflict.SemanticConflict.Should().Contain("语义不完全等价");

        // 6. 对照校验：「细菌性痢疾」本身仍归入 A03.9 且不触发转引语义冲突
        var dysentery = await orchestrator.MatchAsync(new MatchRequestDto("细菌性痢疾", Options: opts), CancellationToken.None);
        dysentery.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A03.9");
        (dysentery.RedirectSemanticConflicts ?? Array.Empty<RedirectSemanticConflictDto>()).Should().BeEmpty();
    }

    /// <summary>
    /// Phase 1 泛化机制集成验收：数据库词典加载（TERM-DICT-V1.0）、SeeAlso 子树修饰词穿透、
    /// 右向核心疾病防泛词抢跑、显式否定前缀/否定复合节点命中、特指部位通用承接与临床别名映射。
    /// </summary>
    [Fact]
    public async Task Phase1_Generalization_ShouldLoadDbTermDictAndResolveGeneralizedPaths()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        // 1. SeeAlso 子树回查：「头皮擦伤」沿 擦伤(另见 损伤，浅表) -> 头皮 命中 S00.0
        var abrasion = await orchestrator.MatchAsync(new MatchRequestDto("头皮擦伤", Options: opts), CancellationToken.None);
        abrasion.Versions.TermDict.Should().Be("TERM-DICT-V1.0");
        abrasion.CandidateGroups.Where(g => g.BucketRank == 1).Should().Contain(g => g.SubcategoryCode == "S00.0");

        // 2. 显式部位承接「特指部位」：「眼阿米巴病」由 107(特指部位 A06.8) 承接「眼」
        var eyeAmoeba = await orchestrator.MatchAsync(new MatchRequestDto("眼阿米巴病", Options: opts), CancellationToken.None);
        eyeAmoeba.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A06.8");

        // 3. 右向核心词防「普通」抢跑：「普通型流行性脑脊髓膜炎」命中 A39.0
        var meningitis = await orchestrator.MatchAsync(new MatchRequestDto("普通型流行性脑脊髓膜炎", Options: opts), CancellationToken.None);
        meningitis.ParsedDiagnosis.Entities.Should().NotContain(e => e.Dimension == "CoreDisease" && e.NormalizedValue == "普通");
        meningitis.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A39.0");

        // 4. 通用否定前缀与显式否定复合节点：「阿米巴非痢疾性结肠炎」精准命中 A06.2（不误入 A06.0）
        var nonDysentery = await orchestrator.MatchAsync(new MatchRequestDto("阿米巴非痢疾性结肠炎", Options: opts), CancellationToken.None);
        nonDysentery.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.NormalizedValue == "痢疾" && e.Status == ClinicalAssertionStatus.PresentNegative);
        nonDysentery.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A06.2");

        // 5. 数据库词典别名：「兔热病」映射至「土拉菌病」A21.9
        var tularemia = await orchestrator.MatchAsync(new MatchRequestDto("兔热病", Options: opts), CancellationToken.None);
        tularemia.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A21.9");
    }

    /// <summary>
    /// Phase 1.5 通用召回增强验收：括号可选字拼合、非必要修饰词软消费、或并列切分、
    /// 方位部位拆解、防单字部位/菌病根斩断、关系前缀剥离与全库 2-gram 倒排兜底。
    /// </summary>
    [Fact]
    public async Task Phase1_5_RecallBoost_ShouldResolveGeneralizedClinicalPaths()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var expectations = new (string Diag, string ExpectedCode, int ExpectedBucket)[]
        {
            ("二尖瓣狭窄", "I05.0", 1),
            ("急性上呼吸道感染", "J06.9", 1),
            ("眼睑挫伤", "S00.1", 1),
            ("急性痉挛性喉炎", "J04.0", 1),
            ("急性风湿性全心炎", "I01.8", 1),
            ("腹放线菌病", "A42.1", 1),
            ("先天性甲状腺功能减退症伴有弥漫性甲状腺肿", "E03.0", 1),
            ("沃-弗综合征", "A39.1", 3),
            ("卡波西水疱样疹", "B00.0", 1)
        };

        foreach (var (diag, code, bucket) in expectations)
        {
            var resp = await orchestrator.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            resp.CandidateGroups.Where(g => g.BucketRank == bucket)
                .Should().Contain(g => g.SubcategoryCode == code, $"诊断[{diag}]应在Bucket {bucket}命中{code}");
            if (diag == "卡波西水疱样疹")
            {
                resp.CandidateGroups.Where(g => g.BucketRank == 1)
                    .Should().NotContain(g => g.SubcategoryCode == "R23.8", "残缺单要素裸根R23.8不得霸占Bucket 1");
                resp.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 20384, 20394 }));
                resp.CandidateGroups[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be("B00.001");
            }
        }
    }

    /// <summary>
    /// Phase 2 多策略路由与专业知识表端到端回归测试（肿瘤/形态学、药物毒物、损伤外因、流产 + 防误路由边界）。
    /// </summary>
    [Fact]
    public async Task Phase2_SpecializedStrategies_ShouldMatchNeoplasmDrugExternalCauseAbortionAndGuardBoundaries()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var expectations = new (string Diag, string ExpectedStrategy, string ExpectedSubcat)[]
        {
            // 1. 肿瘤（C00-D48 + 形态学参考码）
            ("盆腔腹膜恶性肿瘤", "NEOPLASM", "C48.1"),
            ("舌背面恶性肿瘤", "NEOPLASM", "C02.0"),
            ("髋皮肤良性肿瘤", "NEOPLASM", "D23.7"),
            ("乳突恶性肿瘤", "NEOPLASM", "C30.1"),
            ("头颈部周围神经肿瘤", "NEOPLASM", "D48.2"),
            // 特殊组织学保护（优先 COMMON_ICD）
            ("面部血管瘤", "COMMON_ICD", "D18.0"),
            // 非肿瘤词汇保护
            ("肺结核瘤", "COMMON_ICD", "A16.2"),

            // 2. 药物与化学制剂（T36-T65 / Y40-Y59）
            ("吡啶斯明中毒", "DRUG_POISONING", "T44.0"),
            ("三氯乙烯的毒性效应", "DRUG_POISONING", "T53.2"),
            ("周围血管扩张剂的有害效应", "DRUG_POISONING", "Y52.7"),
            ("镇静剂、催眠药和抗焦虑药的有害效应", "DRUG_POISONING", "Y47.9"),
            // 药物过量防退化 + 酸中毒防误路由 + 普通索引自带非T编码的L0「中毒」主导词保护
            ("药物过量", "COMMON_ICD", "T50.9"),
            ("糖尿病酮症酸中毒", "COMMON_ICD", "E14.1"),
            ("肉毒中毒", "COMMON_ICD", "A05.1"),
            ("婴儿肉毒中毒", "COMMON_ICD", "A05.1"),
            ("酒精中毒", "COMMON_ICD", "F10.2"),
            ("铍中毒", "COMMON_ICD", "J63.2"),

            // 3. 损伤外部原因（V01-Y98）
            ("暴露于电离辐射下", "EXTERNAL_CAUSE", "W88"),
            ("接触热的取暖器具、散热器和管", "EXTERNAL_CAUSE", "X16"),
            ("被虐待", "EXTERNAL_CAUSE", "Y07.9"),
            ("放射学操作和放射治疗作为病人异常反应或以后并发症的原因", "EXTERNAL_CAUSE", "Y84.2"),
            // 临床损伤防误入外因
            ("眼睑挫伤", "COMMON_ICD", "S00.1"),

            // 4. 流产（O03-O08）
            ("完全性自然流产并发出血", "ABORTION", "O03.6"),
            ("不完全性药物流产", "ABORTION", "O04.4"),
            ("不完全性流产，其他的,并发栓塞", "ABORTION", "O05.2"),
            ("流产后感染性休克", "ABORTION", "O08.0"),
            ("异位妊娠后出血", "ABORTION", "O08.1"),
            // 稽留流产排除保护
            ("稽留流产", "COMMON_ICD", "O02.1")
        };

        foreach (var (diag, expectedStrat, expectedSubcat) in expectations)
        {
            var resp = await orchestrator.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            resp.StrategyCode.Should().Be(expectedStrat, $"诊断[{diag}]应路由至策略[{expectedStrat}]");
            resp.CandidateGroups.Where(g => g.BucketRank <= 2)
                .Should().Contain(g => g.SubcategoryCode.Replace(".-", "", StringComparison.Ordinal) == expectedSubcat,
                    $"诊断[{diag}]在Bucket 1~2应命中亚目[{expectedSubcat}]，实际=[{string.Join(",", resp.CandidateGroups.Select(g => $"{g.SubcategoryCode}(B{g.BucketRank})"))}]");
        }
    }

    /// <summary>
    /// 结核性大咯血（症状主导词与基础疾病主导词双入口转引汇聚验证）：
    /// 1. 结核入口 (18793→18960 见 结核，肺→18843) 与 咯血入口 (20440→20441 见 结核，肺→18843) 双路汇聚到 A16.2；
    /// 2. 转引链与父子层级严格分离（18960/20441 为转引节点，目标链 18793→18843）；
    /// 3. 抑制单要素裸根 A16.9 与症状主编码 R04.2，且未提及细菌学/组织学时不擅自进入 A15.0/A15.1/A15.2；
    /// 4. 构词后缀「性」吸附至「结核性」，严重程度修饰词「大」保留在 Severity 实体与 UnmappedModifiersInIndex 中（绝不伪造索引节点）。
    /// </summary>
    [Fact]
    public async Task TC_STD_039_TuberculousMassiveHemoptysis_ShouldConvergeDualRedirectsToA162_RetainSeverityAndSuppressR042()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto("结核性大咯血", Options: opts), CancellationToken.None);

        resp.StrategyCode.Should().Be("COMMON_ICD");
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "CoreDisease" && e.NormalizedValue == "结核" && e.SurfaceText == "结核性");
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "CoreDisease" && e.NormalizedValue == "咯血");
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "Severity" && e.SurfaceText == "大");
        resp.ParsedDiagnosis.Entities.Should().NotContain(e => e.SurfaceText == "性大");

        resp.ParsedDiagnosis.MissingDimensions.Should().ContainKey("Bacteriology")
            .WhoseValue.Should().Be(ClinicalAssertionStatus.NotMentioned);
        resp.ParsedDiagnosis.MissingDimensions.Should().ContainKey("Histology")
            .WhoseValue.Should().Be(ClinicalAssertionStatus.NotMentioned);

        resp.UnmappedModifiersInIndex.Should().Contain("大");

        var bucket1 = resp.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        bucket1.Should().ContainSingle(g => g.SubcategoryCode == "A16.2");
        var top = bucket1[0];
        top.DecisionStatus.Should().Be(CandidateDecisionStatus.MultiPathSameCode);

        top.PathEvidence.Should().Contain(p =>
            p.SourceIds.SequenceEqual(new[] { 18793, 18960, 18793, 18843 }) &&
            p.RedirectChain.Any(r => r.FromSourceId == 18960 && r.RedirectType == RedirectType.See && r.ToSourceId == 18843));
        top.PathEvidence.Should().Contain(p =>
            p.SourceIds.SequenceEqual(new[] { 20440, 20441, 18793, 18843 }) &&
            p.RedirectChain.Any(r => r.FromSourceId == 20441 && r.RedirectType == RedirectType.See && r.ToSourceId == 18843));

        bucket1.Select(g => g.SubcategoryCode).Should().NotContain(new[] { "A16.9", "R04.2", "A15.0", "A15.1", "A15.2" });
        resp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain(new[] { "A15.0", "A15.1", "A15.2" });

        top.ClinicalV2Candidates.Should().NotBeEmpty();
        top.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A16.200x014");
        top.ClinicalV2Candidates[0].DiseaseName.Should().Be("结核性大咯血");
        (resp.RedirectSemanticConflicts ?? Array.Empty<RedirectSemanticConflictDto>()).Should().BeEmpty();
    }

    /// <summary>
    /// TC-SEP-001 ~ TC-SEP-005：链球菌（A/B/D族、肺炎链球菌）与金黄色葡萄球菌性败血症回归基准。
    /// 验证：空编码「族」中介节点穿透、多入口同码融合保留、肺炎链球菌属种展开不误拆肺炎、种加词精细化下钻。
    /// </summary>
    [Fact]
    public async Task TC_SEP_001_To_005_SepticemiaPathogenSubtypes_ShouldMatchExactChainsAndMultiPaths()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        // TC-SEP-001: A族链球菌性败血症 -> A40.0 (902 -> 924 -> 930 -> 931)
        var rA = await orchestrator.MatchAsync(new MatchRequestDto("A族链球菌性败血症", Options: opts), CancellationToken.None);
        var b1A = rA.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        b1A.Should().ContainSingle(g => g.SubcategoryCode == "A40.0");
        b1A[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 902, 924, 930, 931 }));

        // TC-SEP-002: B族链球菌性败血症 -> A40.1 (MultiPathSameCode: 902->924->930->932 & 902->924->928)
        var rB = await orchestrator.MatchAsync(new MatchRequestDto("B族链球菌性败血症", Options: opts), CancellationToken.None);
        var b1B = rB.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        b1B.Should().ContainSingle(g => g.SubcategoryCode == "A40.1");
        b1B[0].DecisionStatus.Should().Be(CandidateDecisionStatus.MultiPathSameCode);
        b1B[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 902, 924, 930, 932 }));
        b1B[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 902, 924, 928 }));

        // TC-SEP-003: D族链球菌性败血症 -> A40.2 (902 -> 924 -> 930 -> 933)
        var rD = await orchestrator.MatchAsync(new MatchRequestDto("D族链球菌性败血症", Options: opts), CancellationToken.None);
        var b1D = rD.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        b1D.Should().ContainSingle(g => g.SubcategoryCode == "A40.2");
        b1D[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 902, 924, 930, 933 }));

        // TC-SEP-004: 肺炎链球菌性败血症 -> A40.3 (MultiPathSameCode: 902->913 & 902->924->925)，且不得拆出 CoreDisease=肺炎
        var rP = await orchestrator.MatchAsync(new MatchRequestDto("肺炎链球菌性败血症", Options: opts), CancellationToken.None);
        rP.ParsedDiagnosis.Entities.Should().NotContain(e => e.Dimension == "CoreDisease" && e.NormalizedValue == "肺炎");
        var b1P = rP.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        b1P.Should().ContainSingle(g => g.SubcategoryCode == "A40.3");
        b1P[0].DecisionStatus.Should().Be(CandidateDecisionStatus.MultiPathSameCode);
        b1P[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 902, 913 }));
        b1P[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 902, 924, 925 }));

        // TC-SEP-005: 金黄色葡萄球菌性败血症 -> A41.0 (902 -> 942 -> 943)，且 A49.0/A41.1/A41.2 不在 Bucket 1
        var rS = await orchestrator.MatchAsync(new MatchRequestDto("金黄色葡萄球菌性败血症", Options: opts), CancellationToken.None);
        var b1S = rS.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        b1S.Should().ContainSingle(g => g.SubcategoryCode == "A41.0");
        b1S[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 902, 942, 943 }));
        b1S.Select(g => g.SubcategoryCode).Should().NotContain(new[] { "A49.0", "A41.1", "A41.2" });
    }

    /// <summary>
    /// 阿米巴肠炎：主导词「阿米巴」转引到「阿米巴病(98)」后需经「肠道→肠」下钻到「103 －肠 A06.0」，
    /// 且泛化码 A06.9 不得通过 SeeAlso 覆盖规则反杀已命中的 A06.0。
    /// </summary>
    [Fact]
    public async Task AmoebicEnteritis_ShouldDrillDownToIntestineA060AndNotBeOverriddenByA069()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto("阿米巴肠炎", Options: opts), CancellationToken.None);

        var bucket1 = resp.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        bucket1.Should().ContainSingle(g => g.SubcategoryCode == "A06.0");
        bucket1.Select(g => g.SubcategoryCode).Should().NotContain("A06.9");

        var a060 = bucket1[0];
        a060.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 97, 98, 103 }));
        a060.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 42714, 42720 }));

        a060.ClinicalV2Candidates.Should().NotBeEmpty();
        a060.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A06.000x001");
        a060.ClinicalV2Candidates[0].DiseaseName.Should().Be("阿米巴肠炎");
        a060.ClinicalV2Candidates[0].MatchType.Should().Be("ExactClinicalMatch");

        // 边界对照：阿米巴病仍落 A06.9；阿米巴肝脓肿不得误落 A06.0
        var amoebiasis = await orchestrator.MatchAsync(new MatchRequestDto("阿米巴病", Options: opts), CancellationToken.None);
        amoebiasis.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().Contain("A06.9");

        var liverAbscess = await orchestrator.MatchAsync(new MatchRequestDto("阿米巴肝脓肿", Options: opts), CancellationToken.None);
        liverAbscess.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().NotContain("A06.0");
    }

    /// <summary>
    /// 阿米巴肠溃疡：主导词「溃疡(20794)」下已有明确链路（20800 与 20816→20817）并全部覆盖诊断要素，
    /// 不得再经「另见 阿米巴病(98)」下钻至 103 肠(A06.0) 并反杀 A06.1。
    /// </summary>
    [Fact]
    public async Task AmoebicIntestinalUlcer_ShouldStayInUlcerTreeA061WithoutRedundantSeeAlso()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto("阿米巴肠溃疡", Options: opts), CancellationToken.None);

        var bucket1 = resp.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        bucket1.Should().ContainSingle(g => g.SubcategoryCode == "A06.1");
        bucket1.Select(g => g.SubcategoryCode).Should().NotContain(new[] { "A06.0", "A06.9" });

        var a061 = bucket1[0];
        a061.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 20794, 20800 }));
        a061.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 20794, 20816, 20817 }));

        resp.CandidateGroups.SelectMany(g => g.PathEvidence)
            .Should().NotContain(p => p.SourceIds.SequenceEqual(new[] { 20794, 20800, 98, 103 }));

        a061.ClinicalV2Candidates.Should().NotBeEmpty();
        a061.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A06.100x002");
        a061.ClinicalV2Candidates[0].DiseaseName.Should().Be("阿米巴肠溃疡");
        a061.ClinicalV2Candidates[0].MatchType.Should().Be("ExactClinicalMatch");
    }

    /// <summary>
    /// 阿米巴感染，其他部位的：
    /// 1. 主导词归一化：「阿米巴感染」进入主导词「阿米巴病(98)」；
    /// 2. 部位修饰词语义分型：「其他部位的」映射为 MOD_OTHER_SITE（不混同于通用「其他」或「未特指部位」）；
    /// 3. 父子路径约束：沿 [98 阿米巴病 → 107 特指部位 NEC] 命中 A06.8（ExactPathMatch），并与 A06.9（未特指部位）严格隔离。
    /// </summary>
    [Fact]
    public async Task AmoebicInfectionOtherSites_ShouldMatchSpecifiedSiteNecAndIsolateSiteQualifiers()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        // 1. 目标案例：阿米巴感染，其他部位的 -> 98 阿米巴病 -> 107 特指部位 NEC -> A06.8
        var targetResp = await orchestrator.MatchAsync(new MatchRequestDto("阿米巴感染，其他部位的", Options: opts), CancellationToken.None);
        targetResp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "CoreDisease" && e.NormalizedValue == "阿米巴病" && e.CanonicalConceptId == "DIS_AMEBIASIS");
        targetResp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "SiteQualifier" && e.CanonicalConceptId == "MOD_OTHER_SITE");
        targetResp.ParsedDiagnosis.Entities.Should().NotContain(e =>
            e.CanonicalConceptId == "MOD_OTHER_SPECIFIED");

        var targetB1 = targetResp.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        targetB1.Should().ContainSingle(g => g.SubcategoryCode == "A06.8");
        targetB1.Select(g => g.SubcategoryCode).Should().NotContain("A06.9");

        var a068 = targetB1[0];
        a068.DecisionStatus.Should().Be(CandidateDecisionStatus.ExactPathMatch);
        a068.PathEvidence.Should().Contain(p =>
            p.SourceIds.SequenceEqual(new[] { 98, 107 }) &&
            p.PathNames.SequenceEqual(new[] { "阿米巴病", "特指部位" }) &&
            p.SemanticStatus == PathSemanticStatus.Valid);
        a068.ClinicalV2Candidates.Should().NotBeEmpty();
        a068.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A06.800");
        a068.ClinicalV2Candidates[0].DiseaseName.Should().Be("阿米巴感染，其他部位的");
        a068.ClinicalV2Candidates[0].MatchType.Should().Be("ExactClinicalMatch");
        targetResp.UnmappedModifiersInIndex.Should().BeEmpty();
        targetResp.UnmappedModifiersFinal.Should().BeEmpty();

        // 2. 边界防混淆对照：A06.8 vs A06.9 严格隔离
        var amoebicInf = await orchestrator.MatchAsync(new MatchRequestDto("阿米巴感染", Options: opts), CancellationToken.None);
        var amoebicInfB1 = amoebicInf.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        amoebicInfB1.Should().ContainSingle(g => g.SubcategoryCode == "A06.9");
        amoebicInfB1[0].DecisionStatus.Should().Be(CandidateDecisionStatus.ExactPathMatch);
        amoebicInfB1[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be("A06.900x002");

        var amoebiasis = await orchestrator.MatchAsync(new MatchRequestDto("阿米巴病", Options: opts), CancellationToken.None);
        amoebiasis.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().Contain("A06.9");
        amoebiasis.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().NotContain("A06.8");

        var unspecSite = await orchestrator.MatchAsync(new MatchRequestDto("阿米巴感染，未特指部位", Options: opts), CancellationToken.None);
        unspecSite.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "SiteQualifier" && e.CanonicalConceptId == "MOD_UNSPECIFIED_SITE");
        unspecSite.ParsedDiagnosis.Entities.Should().NotContain(e =>
            e.CanonicalConceptId == "MOD_OTHER_SITE");
        var unspecB1 = unspecSite.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        unspecB1.Should().ContainSingle(g => g.SubcategoryCode == "A06.9");
        unspecSite.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("A06.8");

        var eyeAmoeba = await orchestrator.MatchAsync(new MatchRequestDto("眼阿米巴病", Options: opts), CancellationToken.None);
        eyeAmoeba.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "A06.8");

        // 3. 同类泛化对照
        var trichomoniasis = await orchestrator.MatchAsync(new MatchRequestDto("滴虫病，其他部位的", Options: opts), CancellationToken.None);
        var trichB1 = trichomoniasis.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        trichB1.Should().ContainSingle(g => g.SubcategoryCode == "A59.8");
        trichB1[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 7029, 7037 }));
        trichB1[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be("A59.800");

        var candidiasis = await orchestrator.MatchAsync(new MatchRequestDto("念珠菌病，其他部位的", Options: opts), CancellationToken.None);
        var candB1 = candidiasis.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        candB1.Should().ContainSingle(g => g.SubcategoryCode == "B37.8");
        candB1[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 25732, 25749 }));
        candB1[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be("B37.800");

        var cellulitis = await orchestrator.MatchAsync(new MatchRequestDto("蜂窝织炎，其他部位的", Options: opts), CancellationToken.None);
        var cellB1 = cellulitis.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        cellB1.Should().NotBeEmpty();
        cellB1[0].SubcategoryCode.Should().Be("L03.8");
        cellB1[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 10092, 10150 }));
        cellB1[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be("L03.800");

        // 4. 防退化边界对照：专属部位兄弟优先（M65.0）+ 二级具体部位分支下「特指的 NEC」（S72.8 / Q41.8）
        var tenosynovitis = await orchestrator.MatchAsync(new MatchRequestDto("特指部位腱鞘脓肿", Options: opts), CancellationToken.None);
        var tenoB1 = tenosynovitis.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        tenoB1.Should().NotBeEmpty();
        tenoB1[0].SubcategoryCode.Should().Be("M65.0");

        var femurFracture = await orchestrator.MatchAsync(new MatchRequestDto("开放性股骨特指部位骨折", Options: opts), CancellationToken.None);
        femurFracture.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().Contain("S72.8");

        var smallIntestine = await orchestrator.MatchAsync(new MatchRequestDto("小肠其他特指部位的先天性缺如、闭锁和狭窄", Options: opts), CancellationToken.None);
        smallIntestine.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().Contain("Q41.8");
    }

    /// <summary>
    /// 肠道厌氧菌感染：
    /// 1. 补齐 [42714 小肠炎 → 42799 细菌性 → 42801 特指的 NEC A04.8] 与 [11051 感染 → 11163 肠 A09.0]；
    /// 2. 区分跨主导词推导(CrossLeadInferred)与直接命中(PrimaryDirect)：A04.8 为 Bucket 3 首选条件候选，A04.9 为 Bucket 3 次选（保留 .9 复核），A09.0 降级为 Bucket 4 部位参照；
    /// 3. 严格排除 A41.4（无败血症）、B99、A04.5、A08.5。
    /// </summary>
    [Fact]
    public async Task IntestinalAnaerobicInfection_ShouldDistinguishCrossLeadInferenceAndExposeAllPaths()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var resp = await orchestrator.MatchAsync(new MatchRequestDto("肠道厌氧菌感染", Options: opts), CancellationToken.None);
        resp.CandidateGroups.Select(g => g.SubcategoryCode)
            .Should().NotContain(new[] { "A41.4", "B99", "A04.5", "A08.5" });

        resp.CandidateGroups.Should().NotBeEmpty();
        var top1 = resp.CandidateGroups[0];
        top1.SubcategoryCode.Should().Be("A04.8");
        top1.BucketRank.Should().Be(3);
        top1.DecisionStatus.Should().Be(CandidateDecisionStatus.ConditionalCandidate);
        top1.PathEvidence.Should().Contain(p =>
            p.SourceIds.SequenceEqual(new[] { 42714, 42799, 42801 }) &&
            p.PathChannel == "CrossLeadInferred" &&
            p.SemanticStatus == PathSemanticStatus.Conditional);
        top1.ClinicalV2Candidates.Should().NotBeEmpty();
        top1.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A04.800x004");
        top1.ClinicalV2Candidates[0].MatchType.Should().Be("ExactClinicalMatch");

        var a049 = resp.CandidateGroups.Single(g => g.SubcategoryCode == "A04.9");
        a049.BucketRank.Should().Be(3);
        a049.DecisionStatus.Should().Be(CandidateDecisionStatus.ConditionalCandidate);
        a049.PathEvidence.Should().NotContain(p => p.PathChannel == "PrimaryDirect");
        a049.SpecificityReview.Triggered.Should().BeTrue();

        var a090 = resp.CandidateGroups.Single(g => g.SubcategoryCode == "A09.0");
        a090.BucketRank.Should().Be(4);
        a090.DecisionStatus.Should().Be(CandidateDecisionStatus.PartialPathMatch);
        a090.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 11051, 11163 }));

        // 边界对照
        var otherSpecEnteric = await orchestrator.MatchAsync(new MatchRequestDto("细菌性肠道感染，其他特指的", Options: opts), CancellationToken.None);
        otherSpecEnteric.CandidateGroups.Where(g => g.BucketRank == 1)
            .Should().ContainSingle(g => g.SubcategoryCode == "A04.8");

        var bacterialDiarrhea = await orchestrator.MatchAsync(new MatchRequestDto("细菌性腹泻", Options: opts), CancellationToken.None);
        var diarB1 = bacterialDiarrhea.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        diarB1.Should().ContainSingle(g => g.SubcategoryCode == "A04.9");
        diarB1[0].PathEvidence.Should().Contain(p => p.PathChannel == "PrimaryDirect");

        var anaerobicSepsis = await orchestrator.MatchAsync(new MatchRequestDto("厌氧性败血症", Options: opts), CancellationToken.None);
        anaerobicSepsis.CandidateGroups.Where(g => g.BucketRank == 1)
            .Select(g => g.SubcategoryCode).Should().Contain("A41.4");

        var groupCSalmonella = await orchestrator.MatchAsync(new MatchRequestDto("C群沙门菌肠炎", Options: opts), CancellationToken.None);
        groupCSalmonella.CandidateGroups.Where(g => g.BucketRank == 1)
            .Should().ContainSingle(g => g.SubcategoryCode == "A02.0");
    }

    /// <summary>
    /// 明确具体病原体归类「特指的 NEC」跨章节共性泛化测试（双选项 A）：
    /// 1. 索引树无该具体病原体专属节点时，按同生物大类（细菌/病毒/真菌/原虫）进入「特指的 NEC / 特指的病原体 NEC」，
    ///    上位未特指父码（.9 / A08.4 / A86）自动降级至 Bucket 4 让位，使 .8（或 A08.3）成为 Rank 1（Bucket 3 ConditionalCandidate）；
    /// 2. 抑制跨章节单节点裸根 B99 与粗略中间 NEC 父码（如 J18.8）；
    /// 3. 严守三条防误伤红线：纯泛称大类保持 .9 / A08.4 / A86（Bucket 1）、祖先已专属命中不入 .8、同层专属兄弟优先。
    /// </summary>
    [Fact]
    public async Task UnlistedSpecificPathogen_ShouldGeneralizeToSpecifiedNecAcrossChaptersAndGuardRedLines()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        // 1. 正向共性归类（Rank 1 为对应特指 NEC，BucketRank == 3，ConditionalCandidate）
        var necCases = new (string Diag, string ExpectedSubcat, string? ExpectedClinicalCode, string[] ExcludedTop1OrNoisy)[]
        {
            ("厌氧菌肠炎", "A04.8", "A04.803", new[] { "B99" }),
            ("厌氧菌肺炎", "J15.8", null, new[] { "B99", "J18.8" }),
            ("鲍曼不动杆菌肺炎", "J15.8", null, new[] { "B99", "J18.8" }),
            ("产气杆菌性肺炎", "J15.8", "J15.800", new[] { "B99", "J18.8" }),
            ("革兰阳性细菌性肺炎", "J15.8", "J15.800x001", new[] { "B99", "J18.8" }),
            ("厌氧菌脑膜炎", "G00.8", null, new[] { "B99" }),
            ("鲍曼不动杆菌性脑膜炎", "G00.8", null, new[] { "B99" }),
            ("变形杆菌性脑膜炎", "G00.8", null, new[] { "B99" }),
            ("枯草杆菌败血症", "A41.8", null, new[] { "B99" }),
            ("革兰阳性菌败血症", "A41.8", null, new[] { "B99" }),
            ("人苍白杆菌菌血症", "A49.8", null, new[] { "B99" }),
            ("不动杆菌感染性菌血症", "A49.8", null, new[] { "B99" }),
            ("新生儿不动杆菌败血症", "P36.8", null, new[] { "B99" }),
            ("新生儿阴沟肠杆菌败血症", "P36.8", null, new[] { "B99" }),
            ("EB病毒性肠炎", "A08.3", null, new[] { "B99" })
        };

        foreach (var (diag, expectedSub, expectedClin, excluded) in necCases)
        {
            var resp = await orchestrator.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            resp.CandidateGroups.Should().NotBeEmpty($"诊断[{diag}]应产出候选组");
            var top1 = resp.CandidateGroups[0];
            top1.SubcategoryCode.Should().Be(expectedSub, $"诊断[{diag}] Rank 1 应为 {expectedSub}");
            top1.BucketRank.Should().Be(3, $"诊断[{diag}] 应保持 Bucket 3 ConditionalCandidate");
            top1.DecisionStatus.Should().Be(CandidateDecisionStatus.ConditionalCandidate, $"诊断[{diag}] 应保持 ConditionalCandidate");
            if (expectedClin is not null)
            {
                top1.ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == expectedClin,
                    $"诊断[{diag}] 应下钻命中临床编码 {expectedClin}");
            }
            resp.CandidateGroups.Select(g => g.SubcategoryCode)
                .Should().NotContain(excluded, $"诊断[{diag}] 不应输出噪声编码");
        }

        // 2. 红线 1：纯泛称大类（Tier 0）绝不误推 .8，必须稳居 Bucket 1
        var genericCases = new (string Diag, string ExpectedBucket1Code)[]
        {
            ("细菌性肠炎", "A04.9"),
            ("病毒性肠炎", "A08.4"),
            ("细菌性肺炎", "J15.9"),
            ("病毒性脑炎", "A86"),
            ("肠道原虫感染", "A07.9")
        };

        foreach (var (diag, expectedB1) in genericCases)
        {
            var resp = await orchestrator.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            resp.CandidateGroups.Where(g => g.BucketRank == 1)
                .Should().Contain(g => g.SubcategoryCode == expectedB1, $"纯泛称诊断[{diag}]必须保留 {expectedB1} 在 Bucket 1");
        }

        // 3. 红线 2：祖先节点已专属命中病原体时，绝不触发 .8
        var ancestorSpecificCases = new (string Diag, string ExpectedBucket1Code)[]
        {
            ("鼠伤寒沙门菌感染", "A02.9"),
            ("布氏杆菌性葡萄膜炎", "A23.9"),
            ("热带白色念珠菌感染", "B37.9")
        };

        foreach (var (diag, expectedB1) in ancestorSpecificCases)
        {
            var resp = await orchestrator.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            resp.CandidateGroups.Where(g => g.BucketRank == 1)
                .Should().ContainSingle(g => g.SubcategoryCode == expectedB1, $"专属祖先诊断[{diag}]应保持 {expectedB1} 在 Bucket 1");
        }

        // 4. 红线 3：存在专属病原体兄弟节点时走专属路径（Bucket 1 ExactPathMatch）
        var siblingSpecificCases = new (string Diag, string ExpectedBucket1Code)[]
        {
            ("产气杆菌肠炎", "A04.8"),
            ("金黄色葡萄球菌肠炎", "A04.8"),
            ("柯萨奇病毒性肠炎", "A08.3")
        };

        foreach (var (diag, expectedB1) in siblingSpecificCases)
        {
            var resp = await orchestrator.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            resp.CandidateGroups.Where(g => g.BucketRank == 1)
                .Should().ContainSingle(g => g.SubcategoryCode == expectedB1, $"存在专属兄弟的诊断[{diag}]应走专属路径命中 {expectedB1} 在 Bucket 1");
        }
    }

    [Fact]
    public async Task InfectiousAndNonInfectiousGastroenteritis_ShouldRankA090AndK529First()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        // 1. 感染性胃肠炎/结肠炎/腹泻及同源肠道诊断：正向直接命中「传染性」子节点（A09.0 Bucket 1 Rank 1），不应退到倒排兜底或被 A09.9 抢占第一
        var infectiousEntericCases = new (string Diag, string? ExpectedClinicalCode)[]
        {
            ("感染性胃肠炎", "A09.001"),
            ("感染性结肠炎", "A09.002"),
            ("感染性腹泻", "A09.004"),
            ("感染性肠炎", null),
            ("感染性小肠炎", null),
            ("感染性小肠结肠炎", null),
            ("急性感染性胃肠炎", null),
            ("急性感染性腹泻", null),
            ("急性感染性肠炎", null)
        };

        foreach (var (diag, expectedClinical) in infectiousEntericCases)
        {
            var resp = await orchestrator.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            resp.CandidateGroups.Should().NotBeEmpty(diag);
            var top1 = resp.CandidateGroups[0];
            top1.SubcategoryCode.Should().Be("A09.0", $"[{diag}] Rank 1 应正向命中传染性(A09.0)");
            top1.BucketRank.Should().Be(1, $"[{diag}] A09.0 应位于 Bucket 1");
            top1.PathEvidence.Should().Contain(p => p.PathChannel != "InvertedFallback", $"[{diag}] 应由正向索引树直接命中，而非倒排兜底");

            if (!string.IsNullOrEmpty(expectedClinical))
            {
                top1.ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == expectedClinical,
                    $"[{diag}] 应能下钻到临床码 {expectedClinical}");
            }
        }

        // 2. 跨章节「感染性 -> 传染性」同义衔接验证
        var crossChapterInfectiousCases = new (string Diag, string ExpectedCode)[]
        {
            ("感染性脊柱炎", "M46.5"),
            ("感染性紫癜", "D69.0")
        };

        foreach (var (diag, expectedCode) in crossChapterInfectiousCases)
        {
            var resp = await orchestrator.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            var top1 = resp.CandidateGroups[0];
            top1.SubcategoryCode.Should().Be(expectedCode, $"[{diag}] 应正向命中 {expectedCode}");
            top1.BucketRank.Should().Be(1, $"[{diag}] 应位于 Bucket 1");
        }

        // 3. 阴性对照：非感染性/非传染性胃肠炎、结肠炎、腹泻应正向命中「非传染性」K52.9（Bucket 1 Rank 1），绝不误命中 A09.0 或停留 A09.9
        foreach (var diag in new[] { "非感染性胃肠炎", "非感染性结肠炎", "非感染性腹泻", "非传染性胃肠炎" })
        {
            var resp = await orchestrator.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            resp.CandidateGroups.Should().NotBeEmpty(diag);
            var top1 = resp.CandidateGroups[0];
            top1.SubcategoryCode.Should().Be("K52.9", $"[{diag}] 应正向命中非传染性 K52.9");
            top1.BucketRank.Should().Be(1, $"[{diag}] K52.9 应位于 Bucket 1");
            resp.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode)
                .Should().NotContain(new[] { "A09.0", "A09.9" }, $"[{diag}] 不得误入传染性 A09.0 或泛化裸根 A09.9");
        }

        // 4. 不误伤对照：纯未特指炎症与常规感染树专病保持原有编码
        var guardCases = new (string Diag, string ExpectedCode)[]
        {
            ("胃肠炎", "A09.9"),
            ("腹泻", "A09.9"),
            ("感染性休克", "A41.9"),
            ("感染性心内膜炎", "I33.0"),
            ("感染性关节炎", "M00.9")
        };

        foreach (var (diag, expectedCode) in guardCases)
        {
            var resp = await orchestrator.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            resp.CandidateGroups[0].SubcategoryCode.Should().Be(expectedCode, $"对照诊断[{diag}]应保持 {expectedCode}");
        }
    }

    /// <summary>
    /// 肺结核不同病理表现＋病原学分层编码回归测试：
    /// 1. 五条「痰培养(+)」肺结核相关诊断（肺纤维变性、肺炎、气胸、支气管扩张、浸润型）全部汇聚至 A15.1（Rank 1），
    ///    交叉引用（气胸/支气管扩张/肺炎/肺纤维变性）递归合并至 结核→肺→确定的→仅被培养，并抑制 A16.2/A16.9/J84.1/J82 抢占 Bucket 1；
    /// 2. 严格区分痰涂片镜检阳性(A15.0)、仅痰培养阳性(A15.1)、组织学证实(A15.2)、未特指细菌学方法(A15.3)、阴性(A16.0)与未证实默认(A16.2)；
    /// 3. 保护非结核对照组（肺浸润 J82、肺炎 J18.9、气胸 J93.9、支气管扩张 J47、结节性红斑）不被误伤。
    /// </summary>
    [Fact]
    public async Task PulmonaryTbMorphologyAndPathogenStratification_ShouldConvergeCrossRefsToA151AndStratifyCorrectly()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        // 1. 肺结核肺纤维变性，痰培养(+)
        var rFibrosis = await orchestrator.MatchAsync(new MatchRequestDto("结核性肺纤维变性，痰培养(+)", Options: opts), CancellationToken.None);
        rFibrosis.CandidateGroups.Should().NotBeEmpty();
        var topFib = rFibrosis.CandidateGroups[0];
        topFib.SubcategoryCode.Should().Be("A15.1");
        topFib.DecisionStatus.Should().Be(CandidateDecisionStatus.ConditionalCandidate);
        topFib.SupportingPathCount.Should().BeGreaterThanOrEqualTo(2);
        topFib.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 18793, 18843, 18847, 18851 }));
        topFib.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 41975, 41979, 41999, 18793, 18843, 18847, 18851 }));
        topFib.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A15.103");
        rFibrosis.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().NotContain("J84.1");

        // 2. 结核性肺炎，痰培养(+)
        var rPneumonia = await orchestrator.MatchAsync(new MatchRequestDto("结核性肺炎，痰培养(+)", Options: opts), CancellationToken.None);
        rPneumonia.CandidateGroups.Should().NotBeEmpty();
        var topPneu = rPneumonia.CandidateGroups[0];
        topPneu.SubcategoryCode.Should().Be("A15.1");
        topPneu.DecisionStatus.Should().Be(CandidateDecisionStatus.ConditionalCandidate);
        topPneu.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 9132, 9269, 18793, 18843, 18847, 18851 }));
        topPneu.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A15.104");
        rPneumonia.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode)
            .Should().NotContain(new[] { "A16.2", "A16.9" });
        rPneumonia.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("J18.9");

        // 3. 结核性气胸，痰培养(+)
        var rPneumothorax = await orchestrator.MatchAsync(new MatchRequestDto("结核性气胸，痰培养(+)", Options: opts), CancellationToken.None);
        rPneumothorax.CandidateGroups.Should().NotBeEmpty();
        var topPtx = rPneumothorax.CandidateGroups[0];
        topPtx.SubcategoryCode.Should().Be("A15.1");
        topPtx.DecisionStatus.Should().Be(CandidateDecisionStatus.ConditionalCandidate);
        topPtx.SupportingPathCount.Should().BeGreaterThanOrEqualTo(2);
        topPtx.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 30388, 30393, 18793, 18843, 18847, 18851 }));
        topPtx.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 18793, 19099, 18793, 18843, 18847, 18851 }));
        topPtx.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A15.105");
        rPneumothorax.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode)
            .Should().NotContain(new[] { "A16.2", "A16.9" });
        rPneumothorax.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("J93.9");

        // 4. 结核性支气管扩张，痰培养(+)
        var rBronchiectasis = await orchestrator.MatchAsync(new MatchRequestDto("结核性支气管扩张，痰培养(+)", Options: opts), CancellationToken.None);
        rBronchiectasis.CandidateGroups.Should().NotBeEmpty();
        var topBro = rBronchiectasis.CandidateGroups[0];
        topBro.SubcategoryCode.Should().Be("A15.1");
        topBro.DecisionStatus.Should().Be(CandidateDecisionStatus.ConditionalCandidate);
        topBro.SupportingPathCount.Should().BeGreaterThanOrEqualTo(2);
        topBro.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 49052, 49053, 18793, 18843, 18847, 18851 }));
        topBro.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 18793, 19250, 18793, 18843, 18847, 18851 }));
        topBro.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A15.106");
        rBronchiectasis.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode)
            .Should().NotContain(new[] { "A16.2", "A16.9" });
        rBronchiectasis.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("J47");

        // 5. 浸润型肺结核，痰培养(+)
        var rInfiltrative = await orchestrator.MatchAsync(new MatchRequestDto("浸润型肺结核，痰培养(+)", Options: opts), CancellationToken.None);
        rInfiltrative.ParsedDiagnosis.Entities.Should().Contain(e => e.SurfaceText == "浸润型" && e.Dimension == "Morphology");
        rInfiltrative.ParsedDiagnosis.Entities.Should().NotContain(e => e.SurfaceText == "浸润" && e.Dimension == "CoreDisease");
        rInfiltrative.CandidateGroups.Should().NotBeEmpty();
        var topInf = rInfiltrative.CandidateGroups[0];
        topInf.SubcategoryCode.Should().Be("A15.1");
        topInf.DecisionStatus.Should().Be(CandidateDecisionStatus.ConditionalCandidate);
        topInf.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 18793, 18843, 18847, 18851 }));
        topInf.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A15.108");
        rInfiltrative.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("J82");

        // 附加形态变体：浸润性 / 空洞型 / 结节型
        foreach (var variant in new[] { "浸润性肺结核，痰培养(+)", "空洞型肺结核，痰培养(+)", "结节型肺结核，痰培养(+)" })
        {
            var rVar = await orchestrator.MatchAsync(new MatchRequestDto(variant, Options: opts), CancellationToken.None);
            rVar.CandidateGroups.Should().NotBeEmpty(variant);
            rVar.CandidateGroups[0].SubcategoryCode.Should().Be("A15.1", variant);
            rVar.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("J82", variant);
        }

        // 6. 病原学分层对照验证
        foreach (var smearPos in new[]
        {
            "结核性肺纤维变性，痰涂片(+)",
            "结核性肺炎，痰涂片(+)",
            "结核性气胸，痰涂片(+)",
            "结核性支气管扩张，痰涂片(+)",
            "浸润型肺结核，痰涂片(+)"
        })
        {
            var rSmear = await orchestrator.MatchAsync(new MatchRequestDto(smearPos, Options: opts), CancellationToken.None);
            rSmear.CandidateGroups[0].SubcategoryCode.Should().Be("A15.0", smearPos);
            rSmear.CandidateGroups[0].BucketRank.Should().Be(1, smearPos);
            rSmear.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode)
                .Should().NotContain(new[] { "A16.2", "J82", "J84.1" }, smearPos);
        }

        // 涂阳培阳：同时阳性唯一归入 A15.0，禁止与「仅被培养」A15.1 并列
        foreach (var bothPos in new[] { "结核性肺炎，痰涂片(+)，痰培养(+)", "结核性气胸，涂阳培阳" })
        {
            var rBoth = await orchestrator.MatchAsync(new MatchRequestDto(bothPos, Options: opts), CancellationToken.None);
            rBoth.CandidateGroups[0].SubcategoryCode.Should().Be("A15.0", bothPos);
            rBoth.CandidateGroups[0].BucketRank.Should().Be(1, bothPos);
            rBoth.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("A15.1", bothPos);
        }

        // 涂阴培阳：明确非涂阳，A15.1 跃升 Bucket 1
        foreach (var smearNegCulturePos in new[] { "结核性气胸，涂阴培阳", "结核性肺炎，痰涂片(-)，痰培养(+)" })
        {
            var rSncp = await orchestrator.MatchAsync(new MatchRequestDto(smearNegCulturePos, Options: opts), CancellationToken.None);
            rSncp.CandidateGroups[0].SubcategoryCode.Should().Be("A15.1", smearNegCulturePos);
            rSncp.CandidateGroups[0].BucketRank.Should().Be(1, smearNegCulturePos);
        }

        // 病理(+)：A15.2 Bucket 1
        foreach (var histPos in new[] { "结核性气胸，病理(+)", "浸润型肺结核，病理(+)" })
        {
            var rHist = await orchestrator.MatchAsync(new MatchRequestDto(histPos, Options: opts), CancellationToken.None);
            rHist.CandidateGroups[0].SubcategoryCode.Should().Be("A15.2", histPos);
            rHist.CandidateGroups[0].BucketRank.Should().Be(1, histPos);
            rHist.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("J82", histPos);
        }

        // 细菌学(+)（未特指方法）：18848 A15.3 Bucket 1
        foreach (var bactPos in new[] { "肺结核，细菌学(+)", "结核性气胸，细菌学(+)" })
        {
            var rBact = await orchestrator.MatchAsync(new MatchRequestDto(bactPos, Options: opts), CancellationToken.None);
            rBact.CandidateGroups[0].SubcategoryCode.Should().Be("A15.3", bactPos);
            rBact.CandidateGroups[0].BucketRank.Should().Be(1, bactPos);
            rBact.CandidateGroups[0].PathEvidence.SelectMany(p => p.SourceIds).Should().Contain(18848, bactPos);
        }

        // 阴性对照：A16.0 Bucket 1
        var rNeg = await orchestrator.MatchAsync(new MatchRequestDto("结核性气胸，痰涂片(-)，痰培养(-)", Options: opts), CancellationToken.None);
        rNeg.CandidateGroups[0].SubcategoryCode.Should().Be("A16.0");
        rNeg.CandidateGroups[0].BucketRank.Should().Be(1);

        // 无病原学确认对照：A16.2 Bucket 1
        foreach (var noTest in new[] { "结核性气胸", "结核性肺炎", "结核性支气管扩张" })
        {
            var rNoTest = await orchestrator.MatchAsync(new MatchRequestDto(noTest, Options: opts), CancellationToken.None);
            rNoTest.CandidateGroups[0].SubcategoryCode.Should().Be("A16.2", noTest);
            rNoTest.CandidateGroups[0].BucketRank.Should().Be(1, noTest);
        }

        // 7. 非结核防误伤对照
        var nonTbGuards = new (string Diag, string ExpectedCode)[]
        {
            ("肺浸润", "J82"),
            ("社区获得性肺炎", "J18.9"),
            ("气胸", "J93.9"),
            ("支气管扩张", "J47")
        };
        foreach (var (diag, expected) in nonTbGuards)
        {
            var rGuard = await orchestrator.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            rGuard.CandidateGroups[0].SubcategoryCode.Should().Be(expected, diag);
        }

        var rErythema = await orchestrator.MatchAsync(new MatchRequestDto("结节性红斑", Options: opts), CancellationToken.None);
        rErythema.CandidateGroups.Should().NotBeEmpty();
        rErythema.CandidateGroups[0].SubcategoryCode.Should().Be("L52");
        rErythema.CandidateGroups[0].DecisionStatus.Should().Be(CandidateDecisionStatus.ExactPathMatch);
    }

    /// <summary>
    /// 继发性肺结核耐药与涂阴培阳/涂阳培阳分层下钻回归测试（方案 A）：
    /// 1. 涂阴培阳：严守 WHO 第三卷索引主推 A15.1，Stage 2 首推基线码 A15.100（绝不误推 A15.104 结核性肺炎），
    ///    同时在 ClinicalCrossCheckAlerts 精准提示国临 V2.0 跨亚目同名码（A15.000x011/013/017/021）；
    /// 2. 涂阳培阳：主推 A15.0，Stage 2 ExactClinicalMatch 精确命中各自耐药/药物敏感扩展码（杜绝部分匹配得分反超导致误推药物敏感 A15.000x018/028）。
    /// </summary>
    [Fact]
    public async Task SecondaryPulmonaryTbDrugResistanceAndSmearCulture_ShouldDrillDownAccurately()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        // 1. 涂阴培阳组：A15.1 + 下钻基线码 A15.100 + 精准跨亚目国临 V2.0 告警
        var smearNegCulturePosCases = new (string Diag, string ExpectedCrossCheckCode)[]
        {
            ("继发性肺结核(初治,单耐药)涂阴培阳", "A15.000x011"),
            ("继发性肺结核(初治,多耐药)涂阴培阳", "A15.000x013"),
            ("继发性肺结核(初治,耐多药)涂阴培阳", "A15.000x017"),
            ("继发性肺结核(复治,单耐药)涂阴培阳", "A15.000x021")
        };

        foreach (var (diag, expectedAlertCode) in smearNegCulturePosCases)
        {
            var resp = await orchestrator.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            resp.CandidateGroups.Should().NotBeEmpty(diag);
            var top1 = resp.CandidateGroups[0];
            top1.SubcategoryCode.Should().Be("A15.1", diag);
            top1.ClinicalV2Candidates.Should().NotBeEmpty(diag);
            top1.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A15.100", diag);
            top1.ClinicalV2Candidates[0].ClinicalCode.Should().NotBe("A15.104", diag);
            resp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain(new[] { "A15.0", "A16.0" }, diag);
            resp.ClinicalCrossCheckAlerts.Should().Contain(a => a.SuggestedClinicalCode == expectedAlertCode, diag);
            if (expectedAlertCode == "A15.000x021")
            {
                resp.ClinicalCrossCheckAlerts.Select(a => a.SuggestedClinicalCode)
                    .Should().NotContain("A15.000x011", diag);
            }
        }

        // 2. 涂阳培阳组（10 条初治/复治 × 耐药/敏感）：A15.0 + ExactClinicalMatch 精确命中各自临床码
        var smearPosCulturePosCases = new (string Diag, string ExpectedClinCode)[]
        {
            ("继发性肺结核(初治,单耐药)涂阳培阳", "A15.000x010"),
            ("继发性肺结核(初治,多耐药)涂阳培阳", "A15.000x012"),
            ("继发性肺结核(初治,广泛耐药)涂阳培阳", "A15.000x014"),
            ("继发性肺结核(初治,耐多药)涂阳培阳", "A15.000x016"),
            ("继发性肺结核(初治,药物敏感)涂阳培阳", "A15.000x018"),
            ("继发性肺结核(复治,单耐药)涂阳培阳", "A15.000x020"),
            ("继发性肺结核(复治,多耐药)涂阳培阳", "A15.000x022"),
            ("继发性肺结核(复治,广泛耐药)涂阳培阳", "A15.000x024"),
            ("继发性肺结核(复治,耐多药)涂阳培阳", "A15.000x026"),
            ("继发性肺结核(复治,药物敏感)涂阳培阳", "A15.000x028")
        };

        foreach (var (diag, expectedClin) in smearPosCulturePosCases)
        {
            var resp = await orchestrator.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            resp.CandidateGroups.Should().NotBeEmpty(diag);
            var top1 = resp.CandidateGroups[0];
            top1.SubcategoryCode.Should().Be("A15.0", diag);
            top1.ClinicalV2Candidates.Should().NotBeEmpty(diag);
            top1.ClinicalV2Candidates[0].ClinicalCode.Should().Be(expectedClin, diag);
            top1.ClinicalV2Candidates[0].MatchType.Should().Be("ExactClinicalMatch", diag);
            resp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("A15.1", diag);
        }

        // 3. 确认状态双链（[确认状态链] + 汇合说明）与「药物敏感」不误出 T88.7 回归验证
        foreach (var (diag, expectedAlertCode) in new (string, string)[]
        {
            ("继发性肺结核(复治,药物敏感)涂阴培阳", "A15.000x029"),
            ("继发性肺结核(复治,耐多药)涂阴培阳", "A15.000x027")
        })
        {
            var resp = await orchestrator.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            resp.CandidateGroups.Should().NotBeEmpty(diag);
            var top1 = resp.CandidateGroups[0];
            top1.SubcategoryCode.Should().Be("A15.1", diag);
            top1.PathEvidence.Should().Contain(p =>
                p.SourceIds.SequenceEqual(new[] { 18793, 18843, 18847, 18851 }) &&
                p.ConsumedTokens.Contains("[确认状态链]涂阴") &&
                p.ConsumedTokens.Contains("[确认状态链]培阳") &&
                p.ValidationMessages.Any(m => m.StartsWith("确认状态链路[", StringComparison.Ordinal)), diag);
            resp.ClinicalCrossCheckAlerts.Should().Contain(a =>
                a.AlertType == "CrossCategoryExactClinicalTerm" &&
                a.SuggestedClinicalCode == expectedAlertCode, diag);
            resp.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("T88.7", diag);
        }

        var rBronchusSens = await orchestrator.MatchAsync(new MatchRequestDto("支气管结核(复治,药物敏感)涂阴培阳", Options: opts), CancellationToken.None);
        rBronchusSens.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "DrugSusceptibility" && e.NormalizedValue == "药物敏感");
        rBronchusSens.CandidateGroups[0].SubcategoryCode.Should().Be("A15.5");
        rBronchusSens.CandidateGroups[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be("A15.500x029");
        rBronchusSens.CandidateGroups[0].PathEvidence.Should().Contain(p =>
            p.ConsumedTokens.Contains("[确认状态链]培阳") &&
            p.ValidationMessages.Any(m => m.StartsWith("确认状态链路[", StringComparison.Ordinal)));
        rBronchusSens.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("T88.7");
    }

    /// <summary>
    /// 结核病病原学证实状态、检查方法识别、肺部形态修饰词及肺门/胸腔内淋巴结分流（14 条回归用例 + 否定/未提及防误伤对照）：
    /// 1. 明确方法分流：仅经痰培养→A15.1(A15.100)；组织学→A15.2(A15.200)；
    /// 2. 方法未特指「经证实(+) / 经证实的」：统一入 A15.3（严禁误入 A15.0/A15.1/A15.2/A15.4）；
    ///    - 「肺结核瘤经证实(+)」保留两跳转引 19279 → 19280 → 18793 → 18843 → 18847 → 18848；
    ///    - 「结核性气胸/支气管扩张经证实(+)」保留交叉引用标记；
    ///    - 「增殖型肺结核经证实(+)」保留未映射修饰词「增殖型」人工核验标记；
    /// 3. 淋巴结部位分流：胸腔内/肺门淋巴结结核（细菌学和组织学证实）→ A15.4(A15.400 / A15.400x001)，且不误切 Pathogen:细菌；
    /// 4. 否定/未提及/未做防误伤：阴性→A16.0、未做→A16.1、未提及→A16.2/A16.3。
    /// </summary>
    [Fact]
    public async Task TbConfirmationStateMethodAndLymphNodeStratification_14Cases_ShouldMatchAndGuardNegatives()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var cases14 = new (string Diag, string ExpectedSubcat, string ExpectedClinCode)[]
        {
            ("肺结核，仅经痰培养所证实", "A15.1", "A15.100"),
            ("肺结核，经组织学所证实", "A15.2", "A15.200"),
            ("肺结核，经证实的", "A15.3", "A15.300"),
            ("肺结核瘤经证实(+)", "A15.3", "A15.301"),
            ("肺干酪性结核经证实(+)", "A15.3", "A15.302"),
            ("结核性肺纤维变性经证实(+)", "A15.3", "A15.303"),
            ("结核性肺炎经证实(+)", "A15.3", "A15.304"),
            ("结核性气胸经证实(+)", "A15.3", "A15.305"),
            ("结核性支气管扩张经证实(+)", "A15.3", "A15.306"),
            ("空洞型肺结核经证实(+)", "A15.3", "A15.307"),
            ("浸润型肺结核经证实(+)", "A15.3", "A15.308"),
            ("增殖型肺结核经证实(+)", "A15.3", "A15.309"),
            ("胸腔内淋巴结结核，经细菌学和组织学所证实", "A15.4", "A15.400"),
            ("肺门淋巴结结核(细菌学和组织学证实)", "A15.4", "A15.400x001")
        };

        var results = new Dictionary<string, MatchResponseDto>(StringComparer.Ordinal);
        foreach (var (diag, expectedSubcat, expectedClin) in cases14)
        {
            var resp = await orchestrator.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            results[diag] = resp;

            resp.CandidateGroups.Should().NotBeEmpty(diag);
            var top1 = resp.CandidateGroups[0];
            top1.SubcategoryCode.Should().Be(expectedSubcat, diag);
            top1.BucketRank.Should().Be(1, diag);
            top1.ClinicalV2Candidates.Should().NotBeEmpty(diag);
            top1.ClinicalV2Candidates[0].ClinicalCode.Should().Be(expectedClin, diag);
        }

        // #1 仅经痰培养：明确排除涂阳，不应降级为 ConditionalCandidate，命中 18793->18843->18847->18851
        var r1 = results["肺结核，仅经痰培养所证实"];
        r1.CandidateGroups[0].DecisionStatus.Should().NotBe(CandidateDecisionStatus.ConditionalCandidate);
        r1.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 18793, 18843, 18847, 18851 }));

        // #2 经组织学所证实：命中 18793->18843->18847->18850
        var r2 = results["肺结核，经组织学所证实"];
        r2.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 18793, 18843, 18847, 18850 }));

        // #3 肺结核，经证实的：命中 18793->18843->18847->18848，且绝不入 A15.0/A15.1/A15.2
        var r3 = results["肺结核，经证实的"];
        r3.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 18793, 18843, 18847, 18848 }));
        r3.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode)
            .Should().NotContain(new[] { "A15.0", "A15.1", "A15.2" });

        // #4 肺结核瘤经证实(+)：保留两跳转引 19279 -> 19280 -> 18793 -> 18843 -> 18847 -> 18848
        var r4 = results["肺结核瘤经证实(+)"];
        r4.CandidateGroups[0].PathEvidence.Should().Contain(p =>
            p.RedirectChain.Count >= 2 &&
            p.SourceIds.SequenceEqual(new[] { 19279, 19280, 18793, 18843, 18847, 18848 }));

        // #8 / #9 气胸与支气管扩张：保留交叉引用路径
        results["结核性气胸经证实(+)"].CandidateGroups[0].PathEvidence.Should().Contain(p => p.RedirectChain.Count >= 1);
        results["结核性支气管扩张经证实(+)"].CandidateGroups[0].PathEvidence.Should().Contain(p => p.RedirectChain.Count >= 1);

        // #12 增殖型肺结核经证实(+)：保留未映射修饰词「增殖型」，严禁擅自映射到浸润性/结节性
        var r12 = results["增殖型肺结核经证实(+)"];
        r12.ParsedDiagnosis.UnmappedModifiers.Should().Contain("增殖型");
        r12.ParsedDiagnosis.Entities.Select(e => e.NormalizedValue).Should().NotContain(new[] { "浸润性", "结节性" });

        // #13 胸腔内淋巴结结核：命中 18793->18980->18993->18994 且严禁误切 Pathogen:细菌
        var r13 = results["胸腔内淋巴结结核，经细菌学和组织学所证实"];
        r13.ParsedDiagnosis.Entities.Should().NotContain(e => e.Dimension == "Pathogen" && e.SurfaceText == "细菌");
        r13.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 18793, 18980, 18993, 18994 }));

        // #14 肺门淋巴结结核：命中 18793->18857->18858 且严禁误切 Pathogen:细菌
        var r14 = results["肺门淋巴结结核(细菌学和组织学证实)"];
        r14.ParsedDiagnosis.Entities.Should().NotContain(e => e.Dimension == "Pathogen" && e.SurfaceText == "细菌");
        r14.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 18793, 18857, 18858 }));

        // 防误伤对照：阴性 / 未做 / 未提及 严禁误判为「已证实」入 A15
        var negativeGuards = new (string Diag, string ExpectedSubcat)[]
        {
            ("肺结核，细菌学和组织学检查阴性", "A16.0"),
            ("肺结核，未做细菌学和组织学检查", "A16.1"),
            ("肺结核，未提及细菌学或组织学的证实", "A16.2"),
            ("胸腔内淋巴结结核，未提及细菌学或组织学的证实", "A16.3")
        };

        foreach (var (diag, expectedSubcat) in negativeGuards)
        {
            var rNeg = await orchestrator.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            rNeg.CandidateGroups.Should().NotBeEmpty(diag);
            rNeg.CandidateGroups[0].SubcategoryCode.Should().Be(expectedSubcat, diag);
            rNeg.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode)
                .Should().NotContain(s => s.StartsWith("A15", StringComparison.Ordinal), diag);
        }
    }

    /// <summary>
    /// 国临 V2.0 A16.030–A16.038「细胞学（组织学）（-）」与泛化检验画像回归测试：
    /// 1. 9 条完整诊断（兼顾全/半角括号）全部入 A16.0 并精确下钻 A16.030–A16.038（ExactClinicalMatch）；
    /// 2. 整体识别为单条 Cytology:PresentNegative (Alias=Histology)，绝不伪造 Bacteriology:PresentNegative，保留 Bacteriology = NotMentioned；
    /// 3. 泛化语法「结核性肺炎，细胞学(-)」自动归入 A16.0 → A16.031；同家族 痰镜检(-)/痰培养(-)/病理(-) 互不串码；
    /// 4. 自由文本防误伤：「结核性肺炎，检查阴性」不套用 A16.0（停留 A16.2 / A16.202）。
    /// </summary>
    [Fact]
    public async Task PulmonaryTbCytologyHistologyNegative_9Cases_AndGeneralizationGuards_ShouldMatchA160AndIsolateGenericNegative()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        var cases9 = new (string FullWidthDiag, string HalfWidthDiag, string ExpectedClinCode)[]
        {
            ("肺结核瘤，细胞学（组织学）（-）", "肺结核瘤，细胞学(组织学)(-)", "A16.030"),
            ("结核性肺炎，细胞学（组织学）（-）", "结核性肺炎，细胞学(组织学)(-)", "A16.031"),
            ("结核性肺纤维变性，细胞学（组织学）（-）", "结核性肺纤维变性，细胞学(组织学)(-)", "A16.032"),
            ("结核性气胸，细胞学（组织学）（-）", "结核性气胸，细胞学(组织学)(-)", "A16.033"),
            ("结核性支气管扩张，细胞学（组织学）（-）", "结核性支气管扩张，细胞学(组织学)(-)", "A16.034"),
            ("肺干酪性结核，细胞学（组织学）（-）", "肺干酪性结核，细胞学(组织学)(-)", "A16.035"),
            ("空洞型肺结核，细胞学（组织学）（-）", "空洞型肺结核，细胞学(组织学)(-)", "A16.036"),
            ("浸润型肺结核，细胞学（组织学）（-）", "浸润型肺结核，细胞学(组织学)(-)", "A16.037"),
            ("增殖型肺结核，细胞学（组织学）（-）", "增殖型肺结核，细胞学(组织学)(-)", "A16.038")
        };

        foreach (var (fwDiag, hwDiag, expectedClin) in cases9)
        {
            foreach (var diag in new[] { fwDiag, hwDiag })
            {
                var resp = await orchestrator.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);

                resp.ParsedDiagnosis.TestEvidences.Should().ContainSingle(t =>
                    t.TestType == "Cytology" &&
                    t.Status == ClinicalAssertionStatus.PresentNegative &&
                    t.AliasTestType == "Histology", diag);
                resp.ParsedDiagnosis.TestEvidences.Should().NotContain(t => t.TestType == "Bacteriology", diag);
                resp.ParsedDiagnosis.MissingDimensions.Should().ContainKey("Bacteriology")
                    .WhoseValue.Should().Be(ClinicalAssertionStatus.NotMentioned, diag);

                resp.CandidateGroups.Should().NotBeEmpty(diag);
                var top1 = resp.CandidateGroups[0];
                top1.SubcategoryCode.Should().Be("A16.0", diag);
                top1.BucketRank.Should().Be(1, diag);
                top1.ClinicalV2Candidates.Should().NotBeEmpty(diag);
                top1.ClinicalV2Candidates[0].ClinicalCode.Should().Be(expectedClin, diag);
                top1.ClinicalV2Candidates[0].MatchType.Should().Be("ExactClinicalMatch", diag);
            }
        }

        // 泛化表达自动收敛至 A16.0 -> A16.031
        var rCytoOnly = await orchestrator.MatchAsync(new MatchRequestDto("结核性肺炎，细胞学(-)", Options: opts), CancellationToken.None);
        rCytoOnly.CandidateGroups[0].SubcategoryCode.Should().Be("A16.0");
        rCytoOnly.CandidateGroups[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be("A16.031");

        // 同家族不同检查方法零串码
        foreach (var (diag, expectedClin) in new[]
        {
            ("结核性肺炎，痰镜检（-）", "A16.002"),
            ("结核性肺炎，痰培养（-）", "A16.012"),
            ("结核性肺炎，病理（-）", "A16.022")
        })
        {
            var rSib = await orchestrator.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            rSib.CandidateGroups[0].SubcategoryCode.Should().Be("A16.0", diag);
            rSib.CandidateGroups[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be(expectedClin, diag);
        }

        // 自由文本泛化描述「检查阴性」严禁误套用 A16.0
        var rGenericNeg = await orchestrator.MatchAsync(new MatchRequestDto("结核性肺炎，检查阴性", Options: opts), CancellationToken.None);
        rGenericNeg.ParsedDiagnosis.TestEvidences.Should().BeEmpty();
        rGenericNeg.CandidateGroups.Should().NotBeEmpty();
        rGenericNeg.CandidateGroups[0].SubcategoryCode.Should().Be("A16.2");
        rGenericNeg.CandidateGroups[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be("A16.202");
        rGenericNeg.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode)
            .Should().NotContain("A16.0");
    }

    /// <summary>
    /// 呼吸道结核 WHO 一级索引 (A15.9: 18793->18909->18910) 与国家临床版 V2.0 二级扩展编码 (A15.900 / A15.901) 映射回归测试：
    /// 1. 禁止 2 字短 L0 根词「呼吸」劈裂 18793 子树下 3 字真实节点「呼吸道[18909]」；
    /// 2. 呼吸道结核，经细菌学和组织学所证实的 → A15.9 / A15.900（双证实条件）；
    /// 3. 呼吸道结核，病理(+) → A15.9 / A15.901（仅 Histology:PresentPositive，Bacteriology 保持 NotMentioned）；
    /// 4. 呼吸道结核，细菌学(+) → A15.9（隔离 A15.901）；
    /// 5. 关联对照：呼吸道结核 → A16.9 / A16.900，原发性呼吸道结核，经细菌学和组织学所证实 → A15.7 / A15.700。
    /// </summary>
    [Fact]
    public async Task RespiratoryTbTwoStageMapping_A15900AndA15901_ShouldPreserveWhoIndexAndClinicalExtensions()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        // 1. 呼吸道结核，经细菌学和组织学所证实的 -> A15.9 / A15.900
        var r1 = await orchestrator.MatchAsync(new MatchRequestDto("呼吸道结核，经细菌学和组织学所证实的", Options: opts), CancellationToken.None);
        r1.ParsedDiagnosis.Entities.Should().Contain(e => e.SurfaceText == "呼吸道" && e.Source == "subtree-index");
        r1.ParsedDiagnosis.Entities.Should().NotContain(e => e.Dimension == "CoreDisease" && e.SurfaceText == "呼吸");
        r1.ParsedDiagnosis.TestEvidences.Should().Contain(t => t.TestType == "Bacteriology" && t.Status == ClinicalAssertionStatus.PresentPositive);
        r1.ParsedDiagnosis.TestEvidences.Should().Contain(t => t.TestType == "Histology" && t.Status == ClinicalAssertionStatus.PresentPositive);
        r1.CandidateGroups.Should().NotBeEmpty();
        var top1 = r1.CandidateGroups[0];
        top1.SubcategoryCode.Should().Be("A15.9");
        top1.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 18793, 18909, 18910 }));
        top1.ClinicalV2Candidates.Should().NotBeEmpty();
        top1.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A15.900");
        top1.ClinicalV2Candidates[0].MatchType.Should().Be("ExactClinicalMatch");

        // 2. 呼吸道结核，病理(+) -> A15.9 / A15.901（严禁反推细菌学阳性）
        var r2 = await orchestrator.MatchAsync(new MatchRequestDto("呼吸道结核，病理(+)", Options: opts), CancellationToken.None);
        r2.ParsedDiagnosis.Entities.Should().Contain(e => e.SurfaceText == "呼吸道" && e.Source == "subtree-index");
        r2.ParsedDiagnosis.TestEvidences.Should().ContainSingle(t => t.TestType == "Histology" && t.Status == ClinicalAssertionStatus.PresentPositive);
        r2.ParsedDiagnosis.TestEvidences.Should().NotContain(t => t.TestType == "Bacteriology");
        r2.ParsedDiagnosis.MissingDimensions.Should().ContainKey("Bacteriology")
            .WhoseValue.Should().Be(ClinicalAssertionStatus.NotMentioned);
        r2.CandidateGroups.Should().NotBeEmpty();
        var top2 = r2.CandidateGroups[0];
        top2.SubcategoryCode.Should().Be("A15.9");
        top2.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 18793, 18909, 18910 }));
        top2.ClinicalV2Candidates.Should().NotBeEmpty();
        top2.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A15.901");
        top2.ClinicalV2Candidates[0].MatchType.Should().Be("ExactClinicalMatch");

        // 3. 呼吸道结核，细菌学(+) -> A15.9 且隔离 A15.901
        var r3 = await orchestrator.MatchAsync(new MatchRequestDto("呼吸道结核，细菌学(+)", Options: opts), CancellationToken.None);
        r3.CandidateGroups.Should().NotBeEmpty();
        r3.CandidateGroups[0].SubcategoryCode.Should().Be("A15.9");
        r3.CandidateGroups[0].ClinicalV2Candidates.Should().NotBeEmpty();
        r3.CandidateGroups[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be("A15.900");
        r3.CandidateGroups[0].ClinicalV2Candidates.Select(c => c.ClinicalCode).Should().NotContain("A15.901");

        // 4. 关联对照：呼吸道结核 -> A16.9 / A16.900；原发性呼吸道结核 -> A15.7 / A15.700
        var rPlain = await orchestrator.MatchAsync(new MatchRequestDto("呼吸道结核", Options: opts), CancellationToken.None);
        rPlain.CandidateGroups[0].SubcategoryCode.Should().Be("A16.9");
        rPlain.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 18793, 18909 }));
        rPlain.CandidateGroups[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be("A16.900");

        var rPrimary = await orchestrator.MatchAsync(new MatchRequestDto("原发性呼吸道结核，经细菌学和组织学所证实", Options: opts), CancellationToken.None);
        rPrimary.CandidateGroups[0].SubcategoryCode.Should().Be("A15.7");
        rPrimary.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 18793, 18909, 18913, 18914 }));
        rPrimary.CandidateGroups[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be("A15.700");
    }

    /// <summary>
    /// 声带结核上位解剖回退与国临 V2.0 三向分流回归测试（Exact-First, Parent-Fallback-Only）：
    /// 1. WHO 第三卷无「声带」独立结核节点，受控回退至「声门[19130]/喉[18907]」落码 A15.5（无证实词落 A16.4）；
    /// 2. 国家临床版 2.0 精确分流：细菌学(+)→A15.504、病理(+)→A15.505、细菌学和组织学证实→A15.500x004、无证实→A16.403；
    /// 3. 精确部位防误伤对照：声带息肉(J38.102)、声带麻痹(J38.002)、声带恶性肿瘤(C32.001)、假声带恶性肿瘤(C32.103)绝不受上位回退干扰。
    /// </summary>
    [Fact]
    public async Task VocalCordTbHierarchyFallbackAndClinicalStratification_ShouldResolveA155SubtypesAndGuardJ38C32()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        // 1. 声带结核，细菌学(+) -> A15.5 / A15.504（不反推组织学）
        var r1 = await orchestrator.MatchAsync(new MatchRequestDto("声带结核，细菌学(+)", Options: opts), CancellationToken.None);
        r1.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "AnatomicalSite" && e.SurfaceText == "声带");
        r1.ParsedDiagnosis.TestEvidences.Should().ContainSingle(t => t.TestType == "Bacteriology" && t.Status == ClinicalAssertionStatus.PresentPositive);
        r1.ParsedDiagnosis.MissingDimensions.Should().ContainKey("Histology")
            .WhoseValue.Should().Be(ClinicalAssertionStatus.NotMentioned);
        r1.CandidateGroups[0].SubcategoryCode.Should().Be("A15.5");
        r1.CandidateGroups[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be("A15.504");
        r1.CandidateGroups[0].ClinicalV2Candidates[0].MatchType.Should().Be("ExactClinicalMatch");
        r1.CandidateGroups[0].ClinicalV2Candidates.Select(c => c.ClinicalCode).Should().NotContain("A15.505");

        // 2. 声带结核，病理(+) -> A15.5 / A15.505（不反推细菌学）
        var r2 = await orchestrator.MatchAsync(new MatchRequestDto("声带结核，病理(+)", Options: opts), CancellationToken.None);
        r2.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "AnatomicalSite" && e.SurfaceText == "声带");
        r2.ParsedDiagnosis.TestEvidences.Should().ContainSingle(t => t.TestType == "Histology" && t.Status == ClinicalAssertionStatus.PresentPositive);
        r2.ParsedDiagnosis.MissingDimensions.Should().ContainKey("Bacteriology")
            .WhoseValue.Should().Be(ClinicalAssertionStatus.NotMentioned);
        r2.CandidateGroups[0].SubcategoryCode.Should().Be("A15.5");
        r2.CandidateGroups[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be("A15.505");
        r2.CandidateGroups[0].ClinicalV2Candidates[0].MatchType.Should().Be("ExactClinicalMatch");
        r2.CandidateGroups[0].ClinicalV2Candidates.Select(c => c.ClinicalCode).Should().NotContain("A15.504");

        // 3. 声带结核(细菌学和组织学证实) -> A15.5 / A15.500x004
        var r3 = await orchestrator.MatchAsync(new MatchRequestDto("声带结核(细菌学和组织学证实)", Options: opts), CancellationToken.None);
        r3.ParsedDiagnosis.TestEvidences.Should().Contain(t => t.TestType == "Bacteriology" && t.Status == ClinicalAssertionStatus.PresentPositive);
        r3.ParsedDiagnosis.TestEvidences.Should().Contain(t => t.TestType == "Histology" && t.Status == ClinicalAssertionStatus.PresentPositive);
        r3.CandidateGroups[0].SubcategoryCode.Should().Be("A15.5");
        r3.CandidateGroups[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be("A15.500x004");
        r3.CandidateGroups[0].ClinicalV2Candidates[0].MatchType.Should().Be("ExactClinicalMatch");

        // 4. 泛化文本变体与无证实基线对照
        var rOrg = await orchestrator.MatchAsync(new MatchRequestDto("声带结核，组织学(+)", Options: opts), CancellationToken.None);
        rOrg.CandidateGroups[0].SubcategoryCode.Should().Be("A15.5");
        rOrg.CandidateGroups[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be("A15.505");

        var rPlain = await orchestrator.MatchAsync(new MatchRequestDto("声带结核", Options: opts), CancellationToken.None);
        rPlain.CandidateGroups[0].SubcategoryCode.Should().Be("A16.4");
        rPlain.CandidateGroups[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be("A16.403");

        // 5. 精确子部位防误伤对照（J38 / C32 绝不受上位回退干扰）
        foreach (var (diag, expectedSubcat, expectedClin) in new[]
        {
            ("声带息肉", "J38.1", "J38.102"),
            ("声带麻痹", "J38.0", "J38.002"),
            ("声带恶性肿瘤", "C32.0", "C32.001"),
            ("假声带恶性肿瘤", "C32.1", "C32.103")
        })
        {
            var rGuard = await orchestrator.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            rGuard.CandidateGroups.Should().NotBeEmpty(diag);
            rGuard.CandidateGroups[0].SubcategoryCode.Should().Be(expectedSubcat, diag);
            rGuard.CandidateGroups[0].ClinicalV2Candidates[0].ClinicalCode.Should().Be(expectedClin, diag);
        }
    }

    [Fact]
    public async Task TuberculosisBronchialLymphFistula_ShouldIncludeSingleCharLeadTermFistulaPath()
    {
        var (sp, orchestrator, _) = await BuildEngineAsync();
        await using var _ = sp;

        var opts = new MatchOptionsDto(
            EnableClinicalV2DrillDown: true,
            EnableClinicalCrossCheckAlert: true,
            RequireRuleValidation: true);

        // 1. 主目标案例：结核性支气管淋巴瘘
        var resp = await orchestrator.MatchAsync(new MatchRequestDto("结核性支气管淋巴瘘", Options: opts), CancellationToken.None);

        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "CoreDisease" && e.NormalizedValue == "结核");
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "AnatomicalSite" && e.NormalizedValue == "支气管");
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "AnatomicalSite" && e.NormalizedValue == "淋巴");
        resp.ParsedDiagnosis.Entities.Should().Contain(e =>
            e.Dimension == "CoreDisease" && e.NormalizedValue == "瘘");

        resp.CandidateGroups.Should().NotBeEmpty();
        var topGroup = resp.CandidateGroups[0];
        topGroup.SubcategoryCode.Should().Be("A16.3");
        topGroup.DecisionStatus.Should().Be(CandidateDecisionStatus.MultiPathSameCode);
        topGroup.SupportingPathCount.Should().BeGreaterThanOrEqualTo(3);
        topGroup.ClinicalV2Candidates.Should().NotBeEmpty();
        topGroup.ClinicalV2Candidates[0].ClinicalCode.Should().Be("A16.300x002");
        topGroup.ClinicalV2Candidates[0].MatchType.Should().Be("ExactClinicalMatch");

        topGroup.PathEvidence.Should().Contain(p =>
            p.LeadTerm == "结核性" &&
            p.SourceIds.Contains(18793) &&
            p.SourceIds.Contains(19237) &&
            p.SourceIds.Contains(19239));

        topGroup.PathEvidence.Should().Contain(p =>
            p.SourceIds.Contains(18793) &&
            p.SourceIds.Contains(18976) &&
            p.SourceIds.Contains(18980) &&
            p.SourceIds.Contains(18997) &&
            p.RedirectChain.Any(r => r.FromSourceId == 18976 && r.ToSourceId == 18980 && r.RedirectType == RedirectType.See));

        topGroup.PathEvidence.Should().Contain(p =>
            p.LeadTerm == "瘘" &&
            p.SourceIds.Contains(22727) &&
            p.SourceIds.Contains(22841) &&
            p.SourceIds.Contains(18793) &&
            p.SourceIds.Contains(19237) &&
            p.SourceIds.Contains(19239) &&
            p.RedirectChain.Any(r => r.FromSourceId == 22841 && r.ToSourceId == 18793 && r.RedirectType == RedirectType.See));

        resp.CandidateGroups.Should().Contain(g =>
            g.SubcategoryCode == "A16.4" &&
            g.DecisionStatus == CandidateDecisionStatus.PartialPathMatch &&
            g.PathEvidence.Any(p => p.SourceIds.Contains(18793) && p.SourceIds.Contains(19237) && p.SourceIds.Contains(19243)));

        resp.CandidateGroups.Should().Contain(g =>
            g.SubcategoryCode == "I89.8" &&
            g.DecisionStatus == CandidateDecisionStatus.PartialPathMatch &&
            g.PathEvidence.Any(p => p.LeadTerm == "瘘" && p.SourceIds.Contains(22727) && p.SourceIds.Contains(22854)));

        resp.CandidateGroups.Should().NotContain(g =>
            g.SubcategoryCode == "A18.1" && g.SecondaryCode == "N51.1");
        resp.CandidateGroups.Should().NotContain(g =>
            g.SubcategoryCode == "A18.0" && g.SecondaryCode == "M49.0");

        // 防回归校验：嗜淋巴病毒携带与非感染性淋巴疾病不得被误拉入淋巴结炎症路径
        var rHtlv = await orchestrator.MatchAsync(new MatchRequestDto("人T-亲淋巴1型病毒[HTLV-1]感染的病原携带者", Options: opts), CancellationToken.None);
        rHtlv.CandidateGroups[0].SubcategoryCode.Should().Be("Z22.6");

        var rLymphProlif = await orchestrator.MatchAsync(new MatchRequestDto("淋巴细胞增殖性疾病", Options: opts), CancellationToken.None);
        rLymphProlif.CandidateGroups[0].SubcategoryCode.Should().Be("I89.9");

        // 2. 同家族结核性瘘对照验证（均须保留单主导词「瘘」路径且无生殖器/腰椎错挂）
        var rBronchus = await orchestrator.MatchAsync(new MatchRequestDto("结核性支气管瘘", Options: opts), CancellationToken.None);
        rBronchus.CandidateGroups[0].SubcategoryCode.Should().Be("A16.4");
        rBronchus.CandidateGroups[0].PathEvidence.Should().Contain(p => p.LeadTerm == "瘘" && p.SourceIds.Contains(22727));
        rBronchus.CandidateGroups.Should().NotContain(g => g.SubcategoryCode == "A18.1" && g.SecondaryCode == "N51.1");
        rBronchus.CandidateGroups.Should().NotContain(g => g.SubcategoryCode == "A18.0" && g.SecondaryCode == "M49.0");

        var rLung = await orchestrator.MatchAsync(new MatchRequestDto("结核性肺瘘", Options: opts), CancellationToken.None);
        rLung.CandidateGroups[0].SubcategoryCode.Should().Be("A16.2");
        rLung.CandidateGroups[0].PathEvidence.Should().Contain(p => p.LeadTerm == "瘘" && p.SourceIds.Contains(22727));
        rLung.CandidateGroups.Should().NotContain(g => g.SubcategoryCode == "A18.1" && g.SecondaryCode == "N51.1");

        var rAnus = await orchestrator.MatchAsync(new MatchRequestDto("结核性肛瘘", Options: opts), CancellationToken.None);
        rAnus.CandidateGroups[0].PathEvidence.Should().Contain(p =>
            p.LeadTerm == "瘘" && p.SourceIds.Contains(22727) && p.SourceIds.Contains(22841));
        rAnus.CandidateGroups.Should().NotContain(g => g.SubcategoryCode == "A18.0" && g.SecondaryCode == "M49.0");
        rAnus.CandidateGroups.Should().NotContain(g => g.SubcategoryCode == "A18.1" && g.SecondaryCode == "N51.1");

        var rPleural = await orchestrator.MatchAsync(new MatchRequestDto("结核性支气管胸膜瘘", Options: opts), CancellationToken.None);
        rPleural.CandidateGroups[0].SubcategoryCode.Should().Be("A16.4");
        rPleural.CandidateGroups.Should().NotContain(g => g.SubcategoryCode == "A18.1" && g.SecondaryCode == "N51.1");
    }
    [Fact]
    public async Task PelvicChain()
    {
        var (sp, engine, _) = await BuildEngineAsync();
        await using var provider = sp;
        var result = await engine.MatchAsync(new MatchRequestDto("衣原体性女性盆腔炎性疾病"), CancellationToken.None);
        result.ParsedDiagnosis.Entities.Should().Contain(e => e.SurfaceText == "盆腔炎性疾病" && e.NormalizedValue == "盆腔炎性病");
        result.CandidateGroups.Should().Contain(g => g.BucketRank == 1 && g.SubcategoryCode == "A56.1" &&
            g.SecondaryCode == "N74.4" && g.PathEvidence.Any(p => p.SourceIds.SequenceEqual(new[] { 45401, 45408, 45410 })));

        // 不从部位推断性别，也不将一般感染改写为炎症。
        foreach (var name in new[] { "衣原体盆腔腹膜感染", "衣原体男性盆腔腹膜感染", "衣原体盆腔感染", "盆腔腹膜感染" })
        {
            var other = await engine.MatchAsync(new MatchRequestDto(name), CancellationToken.None);
            if (name == "衣原体盆腔腹膜感染")
            {
                other.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "AnatomicalSite" && e.NormalizedValue == "盆腔腹膜");
                other.ParsedDiagnosis.Entities.Should().Contain(e => e.NormalizedValue == "感染");
                other.RequestStatus.Should().Be(RequestMatchStatus.NeedReview);
                var top = other.CandidateGroups.First();
                top.SubcategoryCode.Should().Be("A56.1");
                top.BucketRank.Should().Be(1);
                top.SecondaryCode.Should().BeNull();
                top.IsDaggerStar.Should().BeFalse();
                top.PathEvidence.Should().Contain(p => p.PathChannel == "VolumeOneExact" && p.SourceIds.Count == 0);
                other.InfectionReview!.PrimaryCode.Should().Be("A56.1");
                other.InfectionReview.SourceIds.Should().Equal(45401, 45408, 45409);
                other.InfectionReview.ConditionalSecondaryCode.Should().Be("N74.4");
                other.InfectionReview.MissingConditions.Should().Equal("女性", "盆腔腹膜炎");
            }
            else
            {
                other.InfectionReview.Should().BeNull();
            }
            other.CandidateGroups.SelectMany(g => g.PathEvidence).Should().NotContain(p => p.SourceIds.Contains(45408));
        }
        // 关闭国临版后，患者性别只能消除性别疑问，不能补充炎症诊断。
        var options = new MatchOptionsDto(EnableClinicalV2DrillDown: false, EnableClinicalCrossCheckAlert: false);
        var female = await engine.MatchAsync(new MatchRequestDto("衣原体盆腔腹膜感染", new(Sex: "F"), options), CancellationToken.None);
        female.CandidateGroups.First().SubcategoryCode.Should().Be("A56.1");
        female.InfectionReview!.MissingConditions.Should().Equal("盆腔腹膜炎");
        var male = await engine.MatchAsync(new MatchRequestDto("衣原体盆腔腹膜感染", new(Sex: "M"), options), CancellationToken.None);
        male.InfectionReview.Should().BeNull();
        male.CandidateGroups.First().SubcategoryCode.Should().Be("A56.1");
        male.CandidateGroups.First().SecondaryCode.Should().BeNull();

        // 没有性别信息、关闭国临版，第一卷仍提供独立主码。
        var single = await engine.MatchAsync(new MatchRequestDto("衣原体盆腔腹膜感染", Options: options), CancellationToken.None);
        single.CandidateGroups.First().SubcategoryCode.Should().Be("A56.1");
        single.CandidateGroups.First().DaggerStarPair.Should().BeNull();
        single.InfectionReview!.MissingConditions.Should().Equal("女性", "盆腔腹膜炎");

        // 诊断明确时保留原有完整索引链，额外限定不能被第一卷匹配丢弃。
        var confirmed = await engine.MatchAsync(new MatchRequestDto("衣原体性女性盆腔腹膜炎", Options: options), CancellationToken.None);
        confirmed.InfectionReview.Should().BeNull();
        confirmed.CandidateGroups.Should().Contain(g => g.BucketRank == 1 && g.SecondaryCode == "N74.4" &&
            g.PathEvidence.Any(p => p.SourceIds.SequenceEqual(new[] { 45401, 45408, 45409 })));
        foreach (var input in new[] { "疑似衣原体盆腔腹膜感染", "衣原体腹膜感染", "产后衣原体盆腔腹膜感染" })
        {
            var limited = await engine.MatchAsync(new MatchRequestDto(input, Options: options), CancellationToken.None);
            limited.CandidateGroups.SelectMany(g => g.PathEvidence).Should().NotContain(p => p.PathChannel == "VolumeOneExact");
        }
    }
    [Fact]
    public async Task CompoundFever()
    {
        var (sp, engine, _) = await BuildEngineAsync();
        await using var provider = sp;
        // 单字母和中文前缀都必须在真实父子链中分别消费，不能借用其他同名叶节点。
        var options = new MatchOptionsDto(EnableClinicalV2DrillDown: false, EnableClinicalCrossCheckAlert: false);
        foreach (var (name, prefix, code, child) in new[] { ("Q热", "Q", "A78", 32217), ("回归热", "回归", "A68.9", 32351) })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(name, Options: options), CancellationToken.None);
            var top = result.CandidateGroups.First();
            top.SubcategoryCode.Should().Be(code);
            top.BucketRank.Should().Be(1);
            var path = top.PathEvidence.Single(p => p.SourceIds.SequenceEqual(new[] { 32216, child }));
            path.ConsumedTokens.Should().BeEquivalentTo(new[] { "热", prefix });
            result.UnmappedModifiersInIndex.Should().NotContain(prefix);
            top.PathEvidence.Should().NotContain(p => p.SourceIds.Contains(641));
        }

        // 泛称、疑似、否定不能凭局部文字触发整词匹配；原有更具体的传播方式优先。
        foreach (var name in new[] { "发热", "疑似Q热", "无Q热" })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(name, Options: options), CancellationToken.None);
            result.CandidateGroups.Should().NotContain(g => g.SubcategoryCode == "A78" || g.SubcategoryCode == "A68.9");
        }
        var specific = await engine.MatchAsync(new MatchRequestDto("虱传回归热", Options: options), CancellationToken.None);
        specific.CandidateGroups.First().SubcategoryCode.Should().Be("A68.0");
    }
    [Fact]
    public async Task RelationChains_RequireEvidenceForStatusSubjectAndComplications()
    {
        var (sp, engine, _) = await BuildEngineAsync();
        await using var provider = sp;
        var options = new MatchOptionsDto(EnableClinicalV2DrillDown: false, EnableClinicalCrossCheckAlert: false);
        // 原有默认链、同码转引和错误的记录对象都不能替代直接父链。
        foreach (var (text, code, ids, conflict) in new[]
        {
            ("其他已证实流感病毒伴肺炎", "J10.0", new[] { 9132, 9135, 9138, 9140 }, "J11.0"),
            ("眼球撕裂伴眼内组织脱出", "S05.2", new[] { 34133, 34325, 34333, 34334 }, "S05.3"),
            ("脐带压迫伴脐带脱垂影响胎儿", "P02.4", new[] { 44587, 44638, 44643, 44644 }, "O69.0"),
            ("唇裂伴腭裂", "Q37.9", new[] { 21764, 21767, 21768 }, "Q35.9"),
            ("上下肢多发性骨折", "T02.6", new[] { 13263, 13306, 13349, 13350, 13351, 13353 }, "T02.9"),
            ("肾性高血压伴高血压性心脏病、心力衰竭及肾衰竭", "I13.2", new[] { 12021, 12068, 12069, 12070, 12071, 12072 }, "I13.1")
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text, Options: options), CancellationToken.None);
            var first = result.CandidateGroups.First();
            first.SubcategoryCode.Should().Be(code, "输入为 {0}", text);
            first.BucketRank.Should().Be(1);
            first.PathEvidence.Should().Contain(p => p.SemanticStatus == PathSemanticStatus.Valid && p.SourceIds.SequenceEqual(ids));
            result.CandidateGroups.Should().NotContain(g => g.SubcategoryCode == conflict && g.BucketRank == 1);
        }

        // 未知的排除条件不能推定成立，也不能反向推定存在相关基础病。
        var pending = await engine.MatchAsync(new MatchRequestDto("胎粪性便秘所致肠梗阻", Options: options), CancellationToken.None);
        pending.RequiresManualReview.Should().BeTrue();
        pending.CandidateGroups.Should().NotContain(g => g.BucketRank == 1);
        pending.CandidateGroups.First().SubcategoryCode.Should().Be("P76.0");
        pending.CandidateGroups.First().PathEvidence.Should().Contain(p => p.SemanticStatus == PathSemanticStatus.Conditional &&
            p.SourceIds.SequenceEqual(new[] { 4967, 4974, 4975 }));

        foreach (var (text, forbidden) in new[]
        {
            ("其他流感病毒伴肺炎", "J10.0"), ("未证实流感病毒伴肺炎", "J10.0"),
            ("眼球撕裂不伴有眼内组织脱出", "S05.2"), ("眼球撕裂", "S05.2"),
            ("脐带压迫伴脐带脱垂影响母体", "P02.4"), ("脐带压迫伴脐带脱垂", "P02.4"),
            ("胎粪性便秘所致肠梗阻伴囊性纤维化", "P76.0")
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text, Options: options), CancellationToken.None);
            result.CandidateGroups.Should().NotContain(g => g.SubcategoryCode == forbidden && g.BucketRank == 1, "输入为 {0}", text);
        }
    }

    [Fact]
    public async Task OverlappingTerms_RequireIndependentClinicalEvidence()
    {
        var (sp, engine, _) = await BuildEngineAsync();
        await using var provider = sp;
        var options = new MatchOptionsDto(EnableClinicalV2DrillDown: false, EnableClinicalCrossCheckAlert: false);

        // 逐层核对部位、病原、并列、伴随、继发及分期，不接受同码异链替代。
        foreach (var (name, code, ids) in new[]
        {
            ("类胸膜肺炎菌性支气管肺炎", "J15.7", new[] { 9132, 9378, 9389 }),
            ("Ⅰ期褥疮", "L89.0", new[] { 33513, 33515, 33516 }),
            ("视网膜断裂伴视网膜脱离", "H33.0", new[] { 7752, 7753 }),
            ("视网膜脱离伴视网膜断裂", "H33.0", new[] { 39690, 39700, 39701 }),
            ("继发于关节假体取出的关节不稳定性", "M96.8", new[] { 4473, 4474, 4476 }),
            ("男性表型性染色体异常", "Q98.9", new[] { 45772, 46033, 46038, 46041 }),
            ("中毒性肝病伴肝坏死", "K71.1", new[] { 2972, 3177, 3193, 3194, 3196 }),
            ("上肢和下肢多发性脱位", "T03.4", new[] { 39727, 39756, 39772, 39773, 39774, 39775 })
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(name, Options: options), CancellationToken.None);
            var first = result.CandidateGroups.First();
            first.SubcategoryCode.Should().Be(code, "输入为 {0}", name);
            first.BucketRank.Should().Be(1);
            first.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(ids));
        }

        // 不能将排除对象、裸病原、否定分句及独立的操作或症状当成确诊依据。
        foreach (var (name, code) in new[]
        {
            ("排除回归热", "A68.9"), ("已排除Q热", "A78"), ("类胸膜肺炎菌", "J15.7"),
            ("类胸膜肺炎菌", "J18.9"), ("继发于关节假体取出", "M96.8"), ("牙髓出血", "K03.7"),
            ("中毒性肝病伴肝肉芽肿", "T50.8"), ("肝紫癜伴中毒性肝病", "T44.3"), ("鲭鱼肉中毒", "T61.0"),
            ("血压读数升高，无高血压诊断", "I10"), ("读数，无高血压诊断", "R03.0"),
            ("早发产程未分娩", "O60.1"), ("多发性鼻窦炎，非全鼻窦炎", "J32.4")
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(name, Options: options), CancellationToken.None);
            result.CandidateGroups.Should().NotContain(g => g.BucketRank == 1 && g.SubcategoryCode == code,
                "输入 {0} 缺少阳性证据", name);
        }
    }

    [Fact]
    public async Task PathogenDiseasePrefix_RequiresIndependentInfectionAndCompanionEvidence()
    {
        var (sp, engine, _) = await BuildEngineAsync();
        await using var provider = sp;
        var options = new MatchOptionsDto(EnableClinicalV2DrillDown: false, EnableClinicalCrossCheckAlert: false);
        Task<MatchResponseDto> Match(string text) =>
            engine.MatchAsync(new MatchRequestDto(text, Options: options), CancellationToken.None);

        // 分别验证两棵独立索引树，不能把同码误作转引证明。
        foreach (var (name, code, species, infection) in new[]
        {
            ("猪布氏菌感染", "A23.2", 4580, 11150), ("猪布氏杆菌感染", "A23.2", 4580, 11150),
            ("牛布氏菌感染", "A23.1", 4577, 11146), ("流产布氏菌感染", "A23.1", 4577, 11146),
            ("犬布氏菌感染", "A23.3", 4579, 11148), ("狗布氏菌病", "A23.3", 4579, 11148)
        })
        {
            var r = await Match(name);
            var top = r.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(name).Which;
            top.SubcategoryCode.Should().Be(code);
            foreach (var ids in new[] { new[] { 4572, species }, new[] { 11051, 11144, infection } })
                top.PathEvidence.Should().Contain(p => p.PathChannel == "PrimaryDirect" &&
                    p.SemanticStatus == PathSemanticStatus.Valid && p.SourceIds.SequenceEqual(ids), name);
            r.CandidateGroups.Should().NotContain(g => g.SubcategoryCode.StartsWith("O"), name);
        }
        // 开启国临交叉检查，不能因共用病名而推荐其他种。
        var dog = await engine.MatchAsync(new MatchRequestDto("狗布氏菌病"), CancellationToken.None);
        dog.ClinicalCrossCheckAlerts.Should().NotContain(a => a.SuggestedSubcategory != "A23.3");
        dog.ManualReviewItems.Should().Contain(m => m.Contains("犬种"));
        dog.CandidateGroups.SelectMany(g => g.PathEvidence).Should().Contain(p =>
            p.PathChannel == "RedirectExpanded" && p.SourceIds.SequenceEqual(new[] { 4556, 4572, 4579 }));

        // 右侧病名没有独立病因限定，禁止借用主病的病原体下钻。
        foreach (var name in new[] { "猪布氏菌病伴肺炎", "猪布氏菌病伴有肺炎", "猪布氏菌感染伴肺炎" })
        {
            var r = await Match(name);
            var other = r.ParsedDiagnosis.Entities.Single(e => e.Dimension == "CoreDisease" && e.SurfaceText == "肺炎");
            r.ParsedDiagnosis.Relations.Should().Contain(x => x.RelationType == "ACCOMPANIED_BY" &&
                x.TargetEntityId == other.EntityId);
            r.ParsedDiagnosis.Relations.Should().NotContain(x => x.RelationType == "CAUSED_BY" && x.SourceEntityId == other.EntityId);
            r.CandidateGroups.First().SubcategoryCode.Should().Be("A23.2", name);
            r.CandidateGroups.First().PathEvidence.Should().Contain(p => p.SemanticStatus == PathSemanticStatus.Valid &&
                p.SourceIds.SequenceEqual(new[] { 4572, 4580 }));
            r.CandidateGroups.Should().Contain(g => g.SubcategoryCode == "J18.9" && g.PathEvidence.Any(p =>
                p.SourceIds.SequenceEqual(new[] { 9132 })));
            r.CandidateGroups.Should().NotContain(g => g.SubcategoryCode.StartsWith("J15"));
            r.RequiresManualReview.Should().BeTrue();
        }
        foreach (var name in new[] { "非狗布氏菌病", "狗咬伤后布氏菌病", "狗接触史伴布氏菌感染",
            "疑似狗布氏菌病", "非猪布氏菌感染", "排除猪布氏菌感染", "猪接触史伴布氏菌感染", "布氏菌感染" })
        {
            var r = await Match(name);
            r.CandidateGroups.Should().NotContain(g => g.SubcategoryCode == "A23.3" || g.SubcategoryCode == "A23.2", name);
        }
    }

    [Fact]
    public async Task PathogenDiseasePrefix_PreservesDirectRootAndScopedSpecies()
    {
        var (sp, engine, _) = await BuildEngineAsync();
        await using var provider = sp;
        var options = new MatchOptionsDto(EnableClinicalV2DrillDown: false, EnableClinicalCrossCheckAlert: false);

        // 核对原始分型、规范节点和直接父链，不能靠同码的感染树或倒排通过。
        foreach (var (prefix, modifier, code, leaf) in new[]
        {
            ("流产", "流产", "A23.1", 4577), ("牛", "流产", "A23.1", 4577),
            ("羊", "马耳他", "A23.0", 4578), ("马耳他", "马耳他", "A23.0", 4578),
            ("猪", "猪", "A23.2", 4580), ("犬", "犬", "A23.3", 4579)
        })
        foreach (var disease in new[] { "布氏菌病", "布氏杆菌病", "布鲁氏菌病" })
        {
            var name = prefix + disease;
            var r = await engine.MatchAsync(new MatchRequestDto(name, Options: options), CancellationToken.None);
            r.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "CoreDisease" && e.NormalizedValue == "布氏菌病", name);
            r.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "IndexModifier" &&
                e.SurfaceText == prefix && e.NormalizedValue == modifier, name);
            r.CandidateGroups.Should().NotContain(g => g.SubcategoryCode.StartsWith("O"), name);
            var first = r.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(name).Which;
            first.SubcategoryCode.Should().Be(code);
            first.PathEvidence.Should().Contain(p => p.PathChannel == "PrimaryDirect" &&
                p.SemanticStatus == PathSemanticStatus.Valid && p.SourceIds.SequenceEqual(new[] { 4572, leaf }), name);
        }

        // 产科事件、接触史和被否定的种名均不构成完整分型。
        foreach (var (name, code) in new[] { ("自然流产", "O03.9"), ("流产", "O06.9"),
            ("流产后布氏菌病", "O08.9"), ("布氏菌病伴流产", "O06.8"),
            ("非猪布氏菌病", "A23.9"), ("牛接触史伴布氏菌病", "A23.9"), ("布氏菌病", "A23.9") })
        {
            var r = await engine.MatchAsync(new MatchRequestDto(name, Options: options), CancellationToken.None);
            r.CandidateGroups.Should().Contain(g => g.SubcategoryCode == code && g.BucketRank == 1, name);
            r.ParsedDiagnosis.Entities.Should().NotContain(e => e.Source == "index-pathogen-subtype", name);
        }
    }

    [Fact]
    public async Task CompoundPathogen_ProtectsNamesAndScopesNegation()
    {
        var (sp, engine, _) = await BuildEngineAsync();
        await using var provider = sp;
        var options = new MatchOptionsDto(EnableClinicalV2DrillDown: false, EnableClinicalCrossCheckAlert: false);

        // 两个种名共用编码，必须核对完整节点序列、原词范围和常规匹配渠道。
        foreach (var (stem, disease, code, ids) in new[]
        {
            ("支气管败血性博德特杆菌", "百日咳", "A37.8", new[] { 895, 897, 900 }),
            ("副百日咳博德特杆菌", "百日咳", "A37.1", new[] { 895, 897, 899 }),
            ("卡斯泰拉尼分支孢子菌", "感染", "B36.1", new[] { 11051, 11218, 11220 }),
            ("韦尔希分支孢子菌", "感染", "B36.1", new[] { 11051, 11218, 11223 })
        })
        {
            var name = stem + "性" + disease;
            var result = await engine.MatchAsync(new MatchRequestDto(name, Options: options), CancellationToken.None);
            result.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "Pathogen" &&
                e.NormalizedValue == stem && e.SurfaceText == stem + "性" && e.TextStart == 0 && e.TextLength == stem.Length + 1);
            result.CandidateGroups.Should().Contain(g => g.BucketRank == 1 && g.SubcategoryCode == code &&
                g.PathEvidence.Any(p => p.PathChannel == "PrimaryDirect" && p.SemanticStatus == PathSemanticStatus.Valid &&
                    p.SourceIds.SequenceEqual(ids)), name);
        }

        // 否定病因时保留主病，否定整句时不输出编码。不能从倒排重新召回被否定的编码。
        foreach (var (name, code) in new[]
        {
            ("立氏立克次体性斑疹热", "A77.0"), ("澳洲立克次体性斑疹热", "A77.3"),
            ("韦尔希分支孢子菌性感染", "B36.1"), ("支气管败血性博德特杆菌性百日咳", "A37.8"),
            ("鼠疫耶尔森菌性感染", "A20.9"), ("艰难梭状芽胞杆菌性食物中毒", "A04.7")
        })
        {
            var scoped = await engine.MatchAsync(new MatchRequestDto("非" + name, Options: options), CancellationToken.None);
            scoped.ParsedDiagnosis.Entities.Should().Contain(e => e.Status == ClinicalAssertionStatus.PresentNegative);
            scoped.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "CoreDisease");
            scoped.CandidateGroups.Should().NotContain(g => g.SubcategoryCode == code, name);
            var absent = await engine.MatchAsync(new MatchRequestDto("无" + name, Options: options), CancellationToken.None);
            absent.CandidateGroups.Should().BeEmpty(name);
        }
        var other = await engine.MatchAsync(new MatchRequestDto("无立氏立克次体性斑疹热，肺炎", Options: options), CancellationToken.None);
        other.CandidateGroups.Should().Contain(g => g.SubcategoryCode == "J18.9");
        var positive = await engine.MatchAsync(new MatchRequestDto("无乳链球菌性败血症", Options: options), CancellationToken.None);
        positive.CandidateGroups.Should().Contain(g => g.SubcategoryCode == "A40.1" && g.BucketRank == 1);
    }

    [Fact]
    public async Task CompoundPathogen_RequiresExactParentAndSpecies()
    {
        var (sp, engine, _) = await BuildEngineAsync();
        await using var provider = sp;
        var options = new MatchOptionsDto(EnableClinicalV2DrillDown: false, EnableClinicalCrossCheckAlert: false);

        // 同时核验转引和直接路径，防止同码异链或倒排候选冒充逐级命中。
        foreach (var (name, code, ids) in new[]
        {
            ("立氏立克次体性斑疹热", "A77.0", new[] { 997, 32216, 32230, 32235, 32238 }),
            ("康诺尔立克次体性斑疹热", "A77.1", new[] { 997, 32216, 32230, 32235, 32237 }),
            ("西伯利亚立克次体性斑疹热", "A77.2", new[] { 997, 32216, 32230, 32235, 32240 }),
            ("澳洲立克次体性斑疹热", "A77.3", new[] { 997, 32216, 32230, 32235, 32236 }),
            ("立氏立克次体引起的斑疹热", "A77.0", new[] { 997, 32216, 32230, 32235, 32238 }),
            ("百日咳博德特杆菌性百日咳", "A37.0", new[] { 895, 897, 898 }),
            ("卡氏分支孢子菌性感染", "B43.0", new[] { 11051, 11218, 11219 }),
            ("杜克雷嗜血杆菌性感染", "A57", new[] { 11051, 11590, 11592 })
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(name, Options: options), CancellationToken.None);
            var first = result.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(name).Which;
            first.SubcategoryCode.Should().Be(code);
            first.PathEvidence.Should().Contain(p => p.SemanticStatus == PathSemanticStatus.Valid &&
                p.PathChannel != "InvertedFallback" && p.SourceIds.SequenceEqual(ids), name);
        }

        // 缺主病、缺种名、单独地名、排除和不确定表达均不能触发特异链。
        foreach (var name in new[] { "斑疹热", "立克次体性斑疹热", "澳洲斑疹热", "西伯利亚旅游后斑疹热",
            "立氏斑疹热", "立氏立克次体感染", "排除立氏立克次体性斑疹热", "疑似立氏立克次体性斑疹热",
            "立氏立克次体、澳洲立克次体性斑疹热", "斑疹热伴立氏立克次体感染", "立氏立克次体性肺炎" })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(name, Options: options), CancellationToken.None);
            result.CandidateGroups.Where(g => g.BucketRank == 1).SelectMany(g => g.PathEvidence)
                .Should().NotContain(p => p.SourceIds.Contains(32235), name);
        }
    }

    [Fact]
    public async Task OverlappingTerms_PreserveEveryAncestor()
    {
        var (sp, engine, _) = await BuildEngineAsync();
        await using var provider = sp;
        var options = new MatchOptionsDto(EnableClinicalV2DrillDown: false, EnableClinicalCrossCheckAlert: false);

        // 词首、词中、祖孙共用、多层部位及独立中间限定均须展示真实父链。
        foreach (var (name, code, ids) in new[]
        {
            ("脆发症", "L67.8", new[] { 6191, 6192 }),
            ("骨脆症", "Q78.0", new[] { 6191, 6193 }),
            ("潜伏性梅毒的随诊", "A53.0", new[] { 23790, 24035, 24038 }),
            ("胸内器官损伤", "S27.9", new[] { 37342, 38230, 38238 }),
            ("足底内侧神经损伤", "S94.1", new[] { 37342, 37959, 38147, 38152 }),
            ("蜱媒介回归热", "A68.1", new[] { 32216, 32351, 32358 })
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(name, Options: options), CancellationToken.None);
            result.CandidateGroups.Should().Contain(g => g.SubcategoryCode == code && g.BucketRank == 1 &&
                g.PathEvidence.Any(p => p.SourceIds.SequenceEqual(ids)), "诊断 {0} 应完整命中父链", name);
        }

        // 不能靠字面包含补入疾病、缺失的中间限定或被否定的诊断。
        foreach (var (name, leaf) in new[]
        {
            ("肺炎链球菌", 9181), ("副百日咳博德特杆菌", 899),
            ("梅毒的随诊", 24038), ("足底内侧损伤", 38152), ("无骨脆症", 6193)
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(name, Options: options), CancellationToken.None);
            result.CandidateGroups.SelectMany(g => g.PathEvidence).Should()
                .NotContain(p => p.SourceIds.Contains(leaf), "诊断 {0} 缺少必要限定", name);
        }
    }
}
