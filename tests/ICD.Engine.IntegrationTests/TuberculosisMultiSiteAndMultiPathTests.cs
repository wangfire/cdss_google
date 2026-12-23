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

/// <summary>
/// 专题测试集：「结核病多部位、多主导词、多路径匹配」
/// 覆盖解剖多级上位归类、跨主导词复合命名病交叉验证、See 交叉引用概念核验，以及先天畸形×感染语义冲突防护。
/// </summary>
public sealed class TuberculosisMultiSiteAndMultiPathTests
{
    private static async Task<(ServiceProvider Provider, IICDMatchingOrchestrator Orchestrator)> BuildEngineAsync()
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
        await sp.GetRequiredService<IKnowledgeSnapshotProvider>().ReloadAsync(CancellationToken.None);
        return (sp, sp.GetRequiredService<IICDMatchingOrchestrator>());
    }

    [Fact]
    public async Task TuberculosisMultiSite_JawSpineFemur_ShouldResolveThroughTrueIndexHierarchy()
    {
        var (sp, engine) = await BuildEngineAsync();
        await using var _ = sp;
        var opts = new MatchOptionsDto(EnableClinicalV2DrillDown: true, IncludeAlternativePaths: true, IncludeSuspectPaths: true);

        // 1. 下颌结核 -> 结核 → 颌 [18901] (A18.0† M90.0*) + 国临 A18.004
        var jaw = await engine.MatchAsync(new MatchRequestDto("下颌结核", Options: opts), CancellationToken.None);
        jaw.CandidateGroups.Should().NotBeEmpty();
        var jawTop = jaw.CandidateGroups[0];
        jawTop.BucketRank.Should().Be(1);
        jawTop.SubcategoryCode.Should().Be("A18.0");
        jawTop.SecondaryCode.Should().Be("M90.0");
        jawTop.PathEvidence.Should().Contain(p => p.SourceIds.Contains(18793) && p.SourceIds.Contains(18901));
        jawTop.ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode.StartsWith("A18.004", StringComparison.Ordinal));

        // 2-4. 颈椎/胸椎/腰椎结核 -> 结核 → 骨 → 脊柱或脊(椎) [18887] & 结核 → 脊(柱)(椎) [18925] (A18.0† M49.0*)
        var spineCases = new (string Diag, string ExpectedClinicalCode)[]
        {
            ("颈椎结核", "A18.005"),
            ("胸椎结核", "A18.006"),
            ("腰椎结核", "A18.007"),
        };

        foreach (var (diag, expectedClinCode) in spineCases)
        {
            var expectedSite = diag.Substring(0, 2);
            var resp = await engine.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            resp.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "AnatomicalSite" && e.NormalizedValue == expectedSite);
            resp.CandidateGroups.Should().NotBeEmpty();
            var top = resp.CandidateGroups[0];
            top.BucketRank.Should().Be(1);
            top.SubcategoryCode.Should().Be("A18.0");
            top.SecondaryCode.Should().Be("M49.0");
            top.PathEvidence.Should().Contain(p =>
                p.SourceIds.Contains(18793) && p.SourceIds.Contains(18885) && p.SourceIds.Contains(18887));
            top.PathEvidence.Should().Contain(p =>
                p.SourceIds.Contains(18793) && p.SourceIds.Contains(18925));
            top.ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode.StartsWith(expectedClinCode, StringComparison.Ordinal));
            // 胸椎结核不得拦腰截断成「胸」并误报 A16.004 结核性气胸
            resp.ClinicalCrossCheckAlerts.Should().NotContain(a => a.SuggestedClinicalCode == "A16.004");
        }

        // 5. 股骨结核 -> 结核 → 骨 [18885] (A18.0† M90.0*) + 国临 A18.021，不误落骨折/非结核骨髓炎
        var femur = await engine.MatchAsync(new MatchRequestDto("股骨结核", Options: opts), CancellationToken.None);
        femur.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "AnatomicalSite" && e.NormalizedValue == "股骨");
        femur.CandidateGroups.Should().NotBeEmpty();
        var femurTop = femur.CandidateGroups[0];
        femurTop.BucketRank.Should().Be(1);
        femurTop.SubcategoryCode.Should().Be("A18.0");
        femurTop.SecondaryCode.Should().Be("M90.0");
        femurTop.PathEvidence.Should().Contain(p => p.SourceIds.Contains(18793) && p.SourceIds.Contains(18885));
        femurTop.ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode.StartsWith("A18.021", StringComparison.Ordinal));
    }

    [Fact]
    public async Task TuberculosisMultiLeadAndCrossRef_PottTendonSpinaBifida_AndNegativeGuards()
    {
        var (sp, engine) = await BuildEngineAsync();
        await using var _ = sp;
        var opts = new MatchOptionsDto(EnableClinicalV2DrillDown: true, IncludeAlternativePaths: true, IncludeSuspectPaths: true);

        // 6. 颈椎结核性截瘫 -> 双主导词融合交叉验证：结核→骨→脊柱 + 截瘫→波特，同汇 A18.0† M49.0*
        var pott = await engine.MatchAsync(new MatchRequestDto("颈椎结核性截瘫", Options: opts), CancellationToken.None);
        pott.CandidateGroups.Should().NotBeEmpty();
        var pottTop = pott.CandidateGroups[0];
        pottTop.BucketRank.Should().Be(1);
        pottTop.SubcategoryCode.Should().Be("A18.0");
        pottTop.SecondaryCode.Should().Be("M49.0");
        pottTop.SupportingPathCount.Should().BeGreaterThanOrEqualTo(2);
        pottTop.PathEvidence.Should().Contain(p =>
            p.SourceIds.Contains(18793) && p.SourceIds.Contains(18885) && p.SourceIds.Contains(18887));
        pottTop.PathEvidence.Should().Contain(p =>
            p.SourceIds.Contains(19466) && p.SourceIds.Contains(19467));
        pottTop.ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode.StartsWith("A18.000x066", StringComparison.Ordinal));
        pott.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode)
            .Should().NotContain(new[] { "A16.9", "G82.2" });

        // 7. 肌腱结核 -> 走通 18793 -> 18942(腱) -[See]-> 18944(腱鞘炎) (A18.0† M68.0*)，Bucket 1 + 强制临床核验提醒
        var tendon = await engine.MatchAsync(new MatchRequestDto("肌腱结核", Options: opts), CancellationToken.None);
        tendon.CandidateGroups.Should().NotBeEmpty();
        var tendonTop = tendon.CandidateGroups[0];
        tendonTop.BucketRank.Should().Be(1);
        tendonTop.SubcategoryCode.Should().Be("A18.0");
        tendonTop.SecondaryCode.Should().Be("M68.0");
        tendonTop.PathEvidence.Should().Contain(p =>
            p.SourceIds.Contains(18793) &&
            p.SourceIds.Contains(18942) &&
            p.SourceIds.Contains(18944) &&
            p.RedirectChain.Any(r => r.FromSourceId == 18942 && r.ToSourceId == 18944 && r.RedirectType == RedirectType.See));
        tendon.RequiresManualReview.Should().BeTrue();
        tendon.ManualReviewItems.Should().Contain(m => m.Contains("转引概念核验") && m.Contains("腱鞘炎"));
        tendonTop.ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode.StartsWith("A18.042", StringComparison.Ordinal));

        // 8. 结核性脊柱裂 -> 先天×感染语义冲突拦截：禁止 Bucket 1 输出，强制 NeedReview，Q05.9 标记 SemanticConflict
        var spina = await engine.MatchAsync(new MatchRequestDto("结核性脊柱裂", Options: opts), CancellationToken.None);
        spina.RequestStatus.Should().Be(RequestMatchStatus.NeedReview);
        spina.RequiresManualReview.Should().BeTrue();
        spina.CandidateGroups.Should().NotContain(g => g.BucketRank == 1);
        var qGroup = spina.CandidateGroups.FirstOrDefault(g => g.SubcategoryCode == "Q05.9");
        qGroup.Should().NotBeNull();
        qGroup!.DecisionStatus.Should().Be(CandidateDecisionStatus.SemanticConflict);
        qGroup.ConditionWarnings.Should().Contain(w => w.Contains("CongenitalInfectiousConflict"));
        spina.CandidateGroups.Should().NotContain(g =>
            g.SubcategoryCode.StartsWith("Q05") && !string.IsNullOrEmpty(g.SecondaryCode));

        // 负向防误伤 1：未指定脊柱受累的结核性截瘫 / 脑结核性截瘫，绝不无条件归入「截瘫→波特 [19467]」
        var nonSpineParaplegia = await engine.MatchAsync(new MatchRequestDto("脑结核性截瘫", Options: opts), CancellationToken.None);
        nonSpineParaplegia.CandidateGroups.SelectMany(g => g.PathEvidence)
            .Should().NotContain(p => p.SourceIds.Contains(19467));

        // 负向防误伤 2：股骨骨折正常命中 S72，不被解剖上位回退干扰
        var femurFrac = await engine.MatchAsync(new MatchRequestDto("股骨骨折", Options: opts), CancellationToken.None);
        femurFrac.CandidateGroups.Should().NotBeEmpty();
        femurFrac.CandidateGroups[0].SubcategoryCode.Should().StartWith("S72");

        // 负向防误伤 3：Q61.3 感染性多囊肾不触发 CongenitalInfectiousConflict
        var polyKidney = await engine.MatchAsync(new MatchRequestDto("感染性多囊肾", Options: opts), CancellationToken.None);
        polyKidney.CandidateGroups.Should().NotBeEmpty();
        polyKidney.CandidateGroups[0].SubcategoryCode.Should().Be("Q61.3");
        polyKidney.CandidateGroups[0].BucketRank.Should().Be(1);

        // 负向防误伤 4：先天性梅毒正常走先天梅毒 A50.9，不触发冲突拦截
        var congSyph = await engine.MatchAsync(new MatchRequestDto("先天性梅毒", Options: opts), CancellationToken.None);
        congSyph.CandidateGroups.Should().NotBeEmpty();
        congSyph.CandidateGroups[0].SubcategoryCode.Should().Be("A50.9");
        congSyph.CandidateGroups[0].BucketRank.Should().Be(1);
    }

    [Fact]
    public async Task TuberculosisTrachealAndBronchialStenosis_EtiologyPriorityAndNegativeGuards()
    {
        var (sp, engine) = await BuildEngineAsync();
        await using var _ = sp;
        var opts = new MatchOptionsDto(EnableClinicalV2DrillDown: true, IncludeAlternativePaths: true, IncludeSuspectPaths: true);

        // 1. 结核性气管狭窄 -> Bucket 1 唯一主码 A16.4 (MultiPathSameCode: 18793→19087 + 41468→41645→41646)，J39.8 降级 Bucket 4，绝不串用支气管下 19243(瘘)
        var trachealTb = await engine.MatchAsync(new MatchRequestDto("结核性气管狭窄", Options: opts), CancellationToken.None);
        var trachealB1 = trachealTb.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        trachealB1.Should().ContainSingle();
        trachealB1[0].SubcategoryCode.Should().Be("A16.4");
        trachealB1[0].DecisionStatus.Should().Be(CandidateDecisionStatus.MultiPathSameCode);
        trachealB1[0].PathEvidence.Should().Contain(p => p.SourceIds.Contains(18793) && p.SourceIds.Contains(19087));
        trachealB1[0].PathEvidence.Should().Contain(p => p.SourceIds.Contains(41468) && p.SourceIds.Contains(41645) && p.SourceIds.Contains(41646));
        trachealB1[0].ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "A16.400x010");
        trachealTb.CandidateGroups.SelectMany(g => g.PathEvidence).Should().NotContain(p => p.SourceIds.Contains(19243));
        var trachealJ398 = trachealTb.CandidateGroups.FirstOrDefault(g => g.SubcategoryCode == "J39.8");
        trachealJ398.Should().NotBeNull();
        trachealJ398!.BucketRank.Should().Be(4);
        trachealJ398.DecisionStatus.Should().Be(CandidateDecisionStatus.PartialPathMatch);

        // 2. 结核性支气管狭窄 -> Bucket 1 唯一主码 A16.4 (ExactPathMatch: 18793→19237)，J98.0 降级 Bucket 4
        var bronchialTb = await engine.MatchAsync(new MatchRequestDto("结核性支气管狭窄", Options: opts), CancellationToken.None);
        var bronchialB1 = bronchialTb.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        bronchialB1.Should().ContainSingle();
        bronchialB1[0].SubcategoryCode.Should().Be("A16.4");
        bronchialB1[0].DecisionStatus.Should().Be(CandidateDecisionStatus.ExactPathMatch);
        bronchialB1[0].PathEvidence.Should().Contain(p => p.SourceIds.Contains(18793) && p.SourceIds.Contains(19237));
        bronchialB1[0].ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "A16.400x011");
        var bronchialJ980 = bronchialTb.CandidateGroups.FirstOrDefault(g => g.SubcategoryCode == "J98.0");
        bronchialJ980.Should().NotBeNull();
        bronchialJ980!.BucketRank.Should().Be(4);
        bronchialJ980.DecisionStatus.Should().Be(CandidateDecisionStatus.PartialPathMatch);

        // 3. 证实状态变体 -> Bucket 1 Rank 1 均收口至 A15.5（命中 19088 / 19238），A16.4 与 J39.8/J98.0 降级至 Bucket 4
        var confirmedCases = new (string Diag, int ExpectedConfirmNodeId, string DemotedSymptomCode)[]
        {
            ("结核性气管狭窄(伴细菌学证实)", 19088, "J39.8"),
            ("结核性支气管狭窄(涂阴培阳)", 19238, "J98.0"),
            ("结核性气管狭窄(痰涂片阳性)", 19088, "J39.8"),
        };

        foreach (var (diag, confirmNodeId, demotedSym) in confirmedCases)
        {
            var resp = await engine.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            var b1 = resp.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
            b1.Should().NotBeEmpty(diag);
            b1[0].SubcategoryCode.Should().Be("A15.5", diag);
            b1[0].PathEvidence.Should().Contain(p => p.SourceIds.Contains(confirmNodeId), diag);
            b1.Select(g => g.SubcategoryCode).Should().NotContain(new[] { "A16.4", demotedSym }, diag);
            resp.CandidateGroups.Where(g => g.SubcategoryCode is "A16.4" || g.SubcategoryCode == demotedSym)
                .Should().OnlyContain(g => g.BucketRank == 4, diag);
        }

        // 4. 同族泛化验证：先天性气管/支气管/喉狭窄、梅毒性气管狭窄、结核性气管狭窄伴淋巴结结核
        var congTrachea = await engine.MatchAsync(new MatchRequestDto("先天性气管狭窄", Options: opts), CancellationToken.None);
        congTrachea.CandidateGroups[0].BucketRank.Should().Be(1);
        congTrachea.CandidateGroups[0].SubcategoryCode.Should().Be("Q32.1");

        var congBronchus = await engine.MatchAsync(new MatchRequestDto("先天性支气管狭窄", Options: opts), CancellationToken.None);
        congBronchus.CandidateGroups[0].BucketRank.Should().Be(1);
        congBronchus.CandidateGroups[0].SubcategoryCode.Should().Be("Q32.3");

        var congLarynx = await engine.MatchAsync(new MatchRequestDto("先天性喉狭窄", Options: opts), CancellationToken.None);
        congLarynx.CandidateGroups[0].BucketRank.Should().Be(1);
        congLarynx.CandidateGroups[0].SubcategoryCode.Should().Be("Q31.8");

        var syphTrachea = await engine.MatchAsync(new MatchRequestDto("梅毒性气管狭窄", Options: opts), CancellationToken.None);
        syphTrachea.CandidateGroups[0].BucketRank.Should().Be(1);
        syphTrachea.CandidateGroups[0].SubcategoryCode.Should().Be("A52.7");
        syphTrachea.CandidateGroups[0].SecondaryCode.Should().Be("J99.8");

        var lymphTrachea = await engine.MatchAsync(new MatchRequestDto("结核性气管狭窄伴淋巴结结核", Options: opts), CancellationToken.None);
        lymphTrachea.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode)
            .Should().Contain("A16.3");
        lymphTrachea.CandidateGroups.SelectMany(g => g.PathEvidence).Should().Contain(p => p.SourceIds.Contains(19089));

        // 5. 负向防误伤保护：独立 气管狭窄/支气管狭窄、结核性支气管扩张、并列双诊断 肺结核伴气管狭窄
        var plainTrachea = await engine.MatchAsync(new MatchRequestDto("气管狭窄", Options: opts), CancellationToken.None);
        plainTrachea.CandidateGroups[0].BucketRank.Should().Be(1);
        plainTrachea.CandidateGroups[0].SubcategoryCode.Should().Be("J39.8");

        var plainBronchus = await engine.MatchAsync(new MatchRequestDto("支气管狭窄", Options: opts), CancellationToken.None);
        plainBronchus.CandidateGroups[0].BucketRank.Should().Be(1);
        plainBronchus.CandidateGroups[0].SubcategoryCode.Should().Be("J98.0");

        var tbBronchiectasis = await engine.MatchAsync(new MatchRequestDto("结核性支气管扩张", Options: opts), CancellationToken.None);
        tbBronchiectasis.CandidateGroups[0].BucketRank.Should().Be(1);
        tbBronchiectasis.CandidateGroups[0].SubcategoryCode.Should().Be("A16.2");

        var coordDual = await engine.MatchAsync(new MatchRequestDto("肺结核伴气管狭窄", Options: opts), CancellationToken.None);
        coordDual.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode)
            .Should().Contain(new[] { "A16.2", "J39.8" });
    }

    [Fact]
    public async Task TuberculosisGenitourinaryAndReproductiveSystem_DistinctPathsAndOrganPriority()
    {
        var (sp, engine) = await BuildEngineAsync();
        await using var _ = sp;
        var opts = new MatchOptionsDto(EnableClinicalV2DrillDown: true, IncludeAlternativePaths: true, IncludeSuspectPaths: true);

        // 1. 泌尿生殖系统的结核 / 泌尿生殖系统结核 -> 18793 → 19012(泌尿生殖道) A18.1 + 国临 A18.100（绝不混入 19129/19011/19029）
        foreach (var diag in new[] { "泌尿生殖系统的结核", "泌尿生殖系统结核" })
        {
            var gu = await engine.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            var b1 = gu.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
            b1.Should().ContainSingle(diag);
            b1[0].SubcategoryCode.Should().Be("A18.1", diag);
            b1[0].DecisionStatus.Should().Be(CandidateDecisionStatus.ExactPathMatch, diag);
            b1[0].PathEvidence.Should().Contain(p => p.SourceIds.Contains(18793) && p.SourceIds.Contains(19012), diag);
            b1[0].PathEvidence.Should().NotContain(p =>
                p.SourceIds.Contains(19129) || p.SourceIds.Contains(19011) || p.SourceIds.Contains(19029), diag);
            b1[0].ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "A18.100", diag);
        }

        // 2. 生殖系统结核 -> 18793 → 19129(生殖器官) A18.1 + 国临 A18.102（绝不混入 19012/19011）
        var genital = await engine.MatchAsync(new MatchRequestDto("生殖系统结核", Options: opts), CancellationToken.None);
        var genitalB1 = genital.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        genitalB1.Should().ContainSingle();
        genitalB1[0].SubcategoryCode.Should().Be("A18.1");
        genitalB1[0].DecisionStatus.Should().Be(CandidateDecisionStatus.ExactPathMatch);
        genitalB1[0].PathEvidence.Should().Contain(p => p.SourceIds.Contains(18793) && p.SourceIds.Contains(19129));
        genitalB1[0].PathEvidence.Should().NotContain(p => p.SourceIds.Contains(19012) || p.SourceIds.Contains(19011));
        genitalB1[0].ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "A18.102");

        // 3. 泌尿系统结核 -> 18793 → 19011(泌尿器官或泌尿道) A18.1 + 国临 A18.101（绝不误走 19029 脓肿）
        var urinary = await engine.MatchAsync(new MatchRequestDto("泌尿系统结核", Options: opts), CancellationToken.None);
        var urinaryB1 = urinary.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
        urinaryB1.Should().ContainSingle();
        urinaryB1[0].SubcategoryCode.Should().Be("A18.1");
        urinaryB1[0].DecisionStatus.Should().Be(CandidateDecisionStatus.ExactPathMatch);
        urinaryB1[0].PathEvidence.Should().Contain(p => p.SourceIds.Contains(18793) && p.SourceIds.Contains(19011));
        urinaryB1[0].PathEvidence.Should().NotContain(p => p.SourceIds.Contains(19029));
        urinaryB1[0].ClinicalV2Candidates.Should().Contain(c => c.ClinicalCode == "A18.101");

        // 4. 具体器官独立路径：肾结核 A18.1† N29.1* [19121]、膀胱结核 A18.1† N33.0* [19080]
        var kidney = await engine.MatchAsync(new MatchRequestDto("肾结核", Options: opts), CancellationToken.None);
        kidney.CandidateGroups[0].BucketRank.Should().Be(1);
        kidney.CandidateGroups[0].SubcategoryCode.Should().Be("A18.1");
        kidney.CandidateGroups[0].SecondaryCode.Should().Be("N29.1");
        kidney.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.Contains(19121));

        var bladder = await engine.MatchAsync(new MatchRequestDto("膀胱结核", Options: opts), CancellationToken.None);
        bladder.CandidateGroups[0].BucketRank.Should().Be(1);
        bladder.CandidateGroups[0].SubcategoryCode.Should().Be("A18.1");
        bladder.CandidateGroups[0].SecondaryCode.Should().Be("N33.0");
        bladder.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.Contains(19080));

        // 5. 男性/女性生殖系统结核 -> Bucket 1 主推 A18.1 (18793→19129) + RequiresManualReview=true（系统范围核验）
        foreach (var genderDiag in new[] { "男性生殖系统结核", "女性生殖系统结核" })
        {
            var resp = await engine.MatchAsync(new MatchRequestDto(genderDiag, Options: opts), CancellationToken.None);
            var b1 = resp.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
            b1.Should().ContainSingle(genderDiag);
            b1[0].SubcategoryCode.Should().Be("A18.1", genderDiag);
            b1[0].PathEvidence.Should().Contain(p => p.SourceIds.Contains(18793) && p.SourceIds.Contains(19129), genderDiag);
            resp.RequiresManualReview.Should().BeTrue(genderDiag);
            resp.ManualReviewItems.Should().Contain(m => m.Contains("系统范围核验"), genderDiag);
        }

        // 6. 「系统 + 具体器官」同现时具体器官支配上位系统，严禁 A18.1 与 A18.1† Nxx.x* 并列或重复组合
        var systemOrganCases = new (string Diag, string ExpectedSec, int ExpectedOrganNodeId)[]
        {
            ("泌尿系统肾结核", "N29.1", 19121),
            ("女性生殖系统子宫结核", "N74.1", 19266),
            ("男性生殖系统附睾结核", "N51.1", 18864),
        };

        foreach (var (diag, expectedSec, organNodeId) in systemOrganCases)
        {
            var resp = await engine.MatchAsync(new MatchRequestDto(diag, Options: opts), CancellationToken.None);
            var b1 = resp.CandidateGroups.Where(g => g.BucketRank == 1).ToList();
            b1.Should().ContainSingle(diag);
            b1[0].SubcategoryCode.Should().Be("A18.1", diag);
            b1[0].SecondaryCode.Should().Be(expectedSec, diag);
            b1[0].PathEvidence.Should().Contain(p => p.SourceIds.Contains(organNodeId), diag);
            var sysGroup = resp.CandidateGroups.FirstOrDefault(g => g.SubcategoryCode == "A18.1" && string.IsNullOrEmpty(g.SecondaryCode));
            sysGroup.Should().NotBeNull(diag);
            sysGroup!.BucketRank.Should().Be(4, diag);
            sysGroup.DecisionStatus.Should().Be(CandidateDecisionStatus.PartialPathMatch, diag);
            resp.ManualReviewItems.Should().NotContain(m => m.Contains("系统范围核验"), diag);
        }

        // 7. 非结核泛化与负向保护：泌尿生殖系统滴虫病 A59.0、消化系统结核 A18.3† K93.0*、消化系统的疾病 K92.9
        var trich = await engine.MatchAsync(new MatchRequestDto("泌尿生殖系统滴虫病", Options: opts), CancellationToken.None);
        trich.CandidateGroups[0].BucketRank.Should().Be(1);
        trich.CandidateGroups[0].SubcategoryCode.Should().Be("A59.0");
        trich.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.Contains(7029) && p.SourceIds.Contains(7033));

        var digestiveTb = await engine.MatchAsync(new MatchRequestDto("消化系统结核", Options: opts), CancellationToken.None);
        digestiveTb.CandidateGroups[0].BucketRank.Should().Be(1);
        digestiveTb.CandidateGroups[0].SubcategoryCode.Should().Be("A18.3");
        digestiveTb.CandidateGroups[0].SecondaryCode.Should().Be("K93.0");
        digestiveTb.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.Contains(18793) && p.SourceIds.Contains(19174));

        var digestiveDis = await engine.MatchAsync(new MatchRequestDto("消化系统的疾病", Options: opts), CancellationToken.None);
        digestiveDis.CandidateGroups[0].BucketRank.Should().Be(1);
        digestiveDis.CandidateGroups[0].SubcategoryCode.Should().Be("K92.9");
        digestiveDis.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.Contains(2972) && p.SourceIds.Contains(3737));
    }
}
