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
/// 2026-12-17 专项回归测试集：
/// 覆盖后遗症与陈旧病变、强性质限定收口、复合叶根左词界防劈断、术后/妊娠及生殖道感染下钻。
/// </summary>
public sealed class SequelaePostopObstetricAndBoundaryTests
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
    public async Task VerifiedTerms_ShouldKeepEvidenceAndRejectAmbiguity()
    {
        var (sp, engine) = await BuildEngineAsync();
        await using var provider = sp;
        // 双语术语必须沿真实父链召回，保留条件候选及人工核验。
        foreach (var (term, code) in new[] { ("酮症","E88.8"), ("龋病","K02.9"), ("干槽症","K10.3"),
                     ("纹身","L81.8"), ("冻结肩","M75.0"), ("多趾","Q69.9"),
                     ("恋童症","F65.4"), ("脑桥中央髓鞘溶解症","G37.2"), ("肠鸣音消失","R19.1"),
                     ("儿童良性癫痫伴中央颞区棘波","G40.0"), ("诞生牙","K00.6"), ("双阑尾","Q43.4"), ("手汗症","R61.0"),
                     ("高眼压症","H40.0"), ("牙酸蚀病","K03.2"), ("咬合不正","K07.4"), ("沟纹舌","K14.5"),
                     ("颈部副耳","Q18.2"), ("空晕病[晕机病]","T75.3"), ("表皮增厚，其他特指的","L85.8"),
                     ("对半甲","L60.8"), ("黑甲和褐甲","L60.8"), ("绿色条纹甲","L60.8"), ("特里甲","L60.8"),
                     ("天蓝甲半月","L60.8"), ("红色甲半月","L60.8"), ("米斯线","L60.8"),
                     ("良性家族性新生儿癫痫","G40.3"), ("先天性卷曲耳","Q17.3"),
                     ("先天性杯状耳","Q17.3"), ("杯状耳","Q17.3"),
                     ("子宫纵隔","Q51.2"), ("阴道纵隔","Q52.1"), ("阴道横膈","Q52.1"), ("先天性仰趾足","Q66.8"),
                     ("钩甲","L60.2"), ("佩伦涅病","N48.6"),
                     ("牛牙症","K00.2"), ("腹胀","R14"), ("低眼压症","H44.4"), ("残根","K08.3"),
                     ("中央轴空病","G71.2"), ("多微小轴空病","G71.2"),
                     ("恒牙早萌","K00.6"), ("乳牙晚出","K00.6"),
                     ("口蹄疫","B08.8"), ("先天性叉状肋","Q76.6"),
                     ("出血性情况，其他特指的","D69.8"), ("先天性皮肤赘片","Q82.8"),
                     ("一般精神科检查，不可归类在他处者","Z00.4"), ("先天性颊部副耳","Q17.0"),
                     ("包茎","N47"), ("忧虑","R45.2"), ("巨乳症","N62"), ("角膜斑翳","H17.8"), ("始基子宫","Q51.8"),
                     ("面受压[扁脸]","Q67.1"), (@"面受压\[扁脸\]","Q67.1"),
                     ("脑神经的产伤，其他的","P11.4"), ("一般性检查，其他的","Z00.8"),
                     ("乏力","R53"), ("巴藤病","E75.4"),
                     ("重于胎龄的婴儿，其他的","P08.1"), ("儿童期慢性进行性部分连续性癫痫","G40.5"),
                     ("胶样婴儿","Q80.2"), ("先天性胸椎腰化","Q76.4"), ("宫缩乏力，其他的","O62.2") })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(term), CancellationToken.None);
            var first = result.CandidateGroups[0];
            first.SubcategoryCode.Should().Be(code, term);
            first.DecisionStatus.Should().Be(CandidateDecisionStatus.ConditionalCandidate);
            first.PathEvidence.Should().Contain(p => p.SourceIds.Count > 0);
            // 提示只能随原词展示，且不替代原来的人工审核条件。
            if (term == "重于胎龄的婴儿，其他的")
                first.ConditionWarnings.Should().Contain(w => w.Contains("4500") && w.Contains("妊娠糖尿病"));
            else
                first.ConditionWarnings.Should().NotContain(w => w.Contains("4500克"));
            if (term == "儿童期慢性进行性部分连续性癫痫")
                first.ConditionWarnings.Should().Contain(w => w.Contains("上位概念") && w.Contains("慢性进行性病程"));
            if (term == "胶样婴儿")
                first.ConditionWarnings.Should().Contain(w => w.Contains("Collodion baby") && w.Contains("表型"));
            if (term == "先天性胸椎腰化")
                first.ConditionWarnings.Should().Contain(w => w.Contains("上位概念") && w.Contains("原文限定胸椎"));
            // 只走母体产程路径，产后出血不由其他项承接。
            if (term == "宫缩乏力，其他的")
            {
                first.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 41103, 41108 }));
                first.ConditionWarnings.Should().Contain(w => w.Contains("产程期间") && w.Contains("产后出血"));
            }
            // 上位路径必须披露原始分型，不能隐去方向。
            if (sp.GetRequiredService<IKnowledgeSnapshotProvider>().Current.BroaderExpressionNodes.ContainsKey(term))
                first.ConditionWarnings.Should().Contain(w => w.Contains(term) && w.Contains("上位概念"));
            // 同一亚目下仍须区分不同英文节点。
            if (term is "中央轴空病" or "多微小轴空病")
            {
                var label = term == "中央轴空病" ? "central core" : "multicore";
                first.ConditionWarnings.Should().Contain(w => w.Contains(label));
            }
            // 并列项不得向输入补入中文译名中的附加限定。
            if (term == "包茎")
                first.ConditionWarnings.Should().Contain(w => w.Contains("仅按原诊断「包茎」") && w.Contains("Phimosis"));
            // 多义主词须保留角膜部位。
            if (term == "角膜斑翳")
                first.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 676, 677 }));
            // 先天层不可跳过，也不得替换为歧义的缺如转引。
            if (term == "始基子宫")
                first.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 40478, 40485, 40493 }));
            // 四级路径保留面神经排除项，一般检查不得替换成人口普查。
            if (term == "脑神经的产伤，其他的")
            {
                first.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 5363, 5380, 5417, 5420 }));
                first.ConditionWarnings.Should().Contain(w => w.Contains("except facial"));
            }
            if (term == "一般性检查，其他的")
                first.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 18046, 18126, 18152 }));
            // 三级路径必须保留中间限定。
            if (term == "儿童良性癫痫伴中央颞区棘波")
                first.PathEvidence.Should().Contain(p => p.SourceIds.SequenceEqual(new[] { 7105, 7135, 7137 }));
            result.RequiresManualReview.Should().BeTrue();
        }
        // 上位概念不参与同义合并，未知括注和未满足的分型不得降级。
        var snapshot = sp.GetRequiredService<IKnowledgeSnapshotProvider>().Current;
        // 同码存在多个病种，必须落在核准的英文主词。
        snapshot.VerifiedExpressionNodes["巨乳症"].Should().Be(33387);
        // 独立入口不能回落到同形子项或视网膜双码。
        snapshot.VerifiedExpressionNodes["乏力"].Should().Be(33600);
        snapshot.VerifiedExpressionNodes["巴藤病"].Should().Be(671);
        snapshot.VerifiedExpressionNodes["重于胎龄的婴儿,其他的"].Should().Be(49856);
        snapshot.VerifiedExpressionNodes["胶样婴儿"].Should().Be(15878);
        snapshot.VerifiedExpressionNodes.Should().NotContainKey("宫缩乏力").And.NotContainKey("产后宫缩乏力");
        snapshot.BroaderExpressionNodes["先天性胸椎腰化"].Should().Be(45308);
        snapshot.BroaderExpressionNodes.Should().NotContainKey("胸椎腰化").And.NotContainKey("先天性骶椎腰化");
        snapshot.VerifiedExpressionNodes.Should().NotContainKey("先天性胸椎腰化");
        snapshot.BroaderExpressionNodes["儿童期慢性进行性部分连续性癫痫"].Should().Be(7119);
        snapshot.VerifiedExpressionNodes.Should().NotContainKey("儿童期慢性进行性部分连续性癫痫")
            .And.NotContainKey("重于胎龄的婴儿");
        snapshot.BroaderExpressionNodes.Should().NotContainKey("儿童期部分连续性癫痫").And.NotContainKey("慢性进行性部分连续性癫痫");
        snapshot.VerifiedExpressionNodes.Should().NotContainKey("新生儿乏力").And.NotContainKey("巴藤病[视网膜病]");
        // 不接受半转义、独立括注或缺失“其他”的表述。
        snapshot.VerifiedExpressionNodes.Should().NotContainKey(@"面受压\[扁脸]").And.NotContainKey(@"面受压[扁脸\]")
            .And.NotContainKey("扁脸").And.NotContainKey("脑神经的产伤").And.NotContainKey("一般性检查");
        snapshot.VerifiedExpressionNodes["忧虑"].Should().Be(8612);
        snapshot.VerifiedExpressionNodes["包茎"].Should().Be(30593);
        snapshot.VerifiedExpressionNodes.Should().NotContainKey("包茎[嵌顿包茎]").And.NotContainKey("重度忧虑");
        // 保护近名病种边界、上位方向和不可删减的限定。
        snapshot.VerifiedExpressionNodes["口蹄疫"].Should().Be(4009);
        snapshot.BroaderExpressionNodes["先天性颊部副耳"].Should().Be(10445);
        snapshot.VerifiedExpressionNodes.Should().ContainKey("出血性情况,其他特指的")
            .And.NotContainKey("出血性情况").And.NotContainKey("一般精神科检查").And.NotContainKey("皮肤赘片");
        // 整词核准不能经通用词表删减限定后再次命中。
        snapshot.VerifiedExpressionNodes.Should().ContainKey("牛牙症").And.NotContainKey("急性牛牙症");
        snapshot.NormalizedExpressionNodes.Should().NotContainKey("牛牙症");
        snapshot.BroaderExpressionNodes.Should().ContainKey("对半甲");
        // 同码不同方向仍要核对节点，禁止将晚出、滞留、早萌混用。
        snapshot.BroaderExpressionNodes["恒牙早萌"].Should().Be(5892);
        snapshot.BroaderExpressionNodes["乳牙晚出"].Should().Be(5894);
        snapshot.BroaderExpressionNodes.Should().NotContainKey("乳牙早萌").And.NotContainKey("恒牙晚出");
        snapshot.NormalizedExpressionNodes.Should().NotContainKey("对半甲")
            .And.NotContainKey("对半甲[特里甲]").And.NotContainKey("空晕病[高眼压症]");
        // 同形异码与新增分型限定均不得使用裸词替代。
        foreach (var term in new[] { "鸡胸", "急性龋", "鼾症", "新生儿癫痫", "先天性隐耳", "毛舌", "子宫横隔", "子宫斜隔", "阴道斜隔", "急性牛牙症", "重度牛牙症", "牛牙症[残根]" })
            (await engine.MatchAsync(new MatchRequestDto(term), CancellationToken.None)).CandidateGroups.Should().BeEmpty(term);
    }

    [Fact]
    public async Task RangeAndSubtype_ShouldPreserveOriginalEvidence()
    {
        var (sp, engine) = await BuildEngineAsync();
        await using var provider = sp;
        // 核查历史快照，不能把剑号本身当成表现码。
        var snapshot = sp.GetRequiredService<IKnowledgeSnapshotProvider>().Current;
        snapshot.NodesBySourceId.Values.SelectMany(node => node.Codes).Should()
            .NotContain(c => c.SecondaryCode == "+");
        var match = await engine.MatchAsync(new MatchRequestDto("甲状旁腺功能减退症性白内障"), CancellationToken.None);
        var first = match.CandidateGroups[0];
        first.SubcategoryCode.Should().Be("E20.-");
        first.IsIncomplete.Should().BeTrue();
        first.SecondaryCode.Should().Be("H28.1");
        first.SuggestedRangeSubcategory.Should().Be("E20.9");
        match.RequiresManualReview.Should().BeTrue();
        // 临床全名没有同一表现码时不能反填范围。
        var conflict = await engine.MatchAsync(new MatchRequestDto("碘性甲状腺功能减退"), CancellationToken.None);
        conflict.CandidateGroups[0].SuggestedRangeSubcategory.Should().BeNull();
        foreach (var (text, code) in new[]
        {
            ("爪甲病","L60.9"), ("白睫毛","L67.1"), ("先天性无(耳)郭","Q16.0"),
            ("副耳郭","Q17.0"), ("先天性耳赘","Q17.0"), ("遗传性掌跖角化症","Q82.8"),
            ("预防措施，其他特指的","Z29.8")
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            result.CandidateGroups[0].SubcategoryCode.Should().Be(code, text);
            result.RequiresManualReview.Should().BeTrue();
        }
        foreach (var (text, cue) in new[]
        {
            ("青年期白内障","年龄"), ("青光眼性白内障","因果方向"), ("混合性白内障","前置分型"),
            ("白内障，其他特指的","其他特指"), ("糖尿病性白内障","仅为表现码")
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            result.ManualReviewItems.Should().Contain(item => item.Contains(cue), text);
        }
    }

    [Fact]
    public async Task DiseaseMention_ShouldKeepModifierAndCauseAsSecondaryEvidence()
    {
        var (sp, engine) = await BuildEngineAsync();
        await using var provider = sp;
        // 只降级孤立修饰词，不删除病因或年龄证据。阶段词冲突必须单独提示。
        foreach (var (text, code, secondary) in new[]
        {
            ("后囊下型老年性白内障","H25.0","R54"), ("老年性成熟期白内障","H25.0","R54"),
            ("皮质型老年性白内障","H25.0","R54"), ("老年性未熟期白内障","H25.0","R54"),
            ("老年性白内障，其他的","H25.8","R54"), ("慢性虹膜睫状体炎性白内障","H26.2","H20.1")
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            result.CandidateGroups[0].SubcategoryCode.Should().Be(code, text);
            result.CandidateGroups.Should().Contain(g => g.SubcategoryCode == secondary &&
                g.DecisionStatus == CandidateDecisionStatus.PartialPathMatch);
            if (text.Contains('期'))
                result.CandidateGroups[0].ConditionWarnings.Should().Contain(s => s.Contains("阶段词"));
            result.RequiresManualReview.Should().BeTrue();
        }
        // 先后天、词形及简称只有在真实路径存在时才可召回。
        foreach (var (text, code) in new[]
        {
            ("先天性无耳","Q16.9"), ("先天缺牙","K00.0"), ("先天性平足","Q66.5"),
            ("先天性塌鼻","Q67.4"), ("被描述为心脏性猝死","I46.1"), ("唇疼","K13.0"),
            ("鞍鼻","M95.0"), ("副趾","Q69.2"), ("副(足母)趾","Q69.2"), ("鸡趾","M20.5")
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            result.CandidateGroups[0].SubcategoryCode.Should().Be(code, text);
            result.RequiresManualReview.Should().BeTrue();
        }
        foreach (var (text, expected) in new[]
        {
            ("神经根型腰椎病",new[]{"腰椎"}), ("角膜结膜化",new[]{"角膜"}),
            ("眼睑化学性灼伤",new[]{"眼睑"}), ("脊柱和脊髓的产伤",new[]{"脊柱","脊髓"}),
            ("肾盂输尿管连接部瓣膜",new[]{"肾盂输尿管连接部"})
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            result.ParsedDiagnosis.Entities.Where(e => e.Dimension == "AnatomicalSite")
                .Select(e => e.SurfaceText).Should().BeEquivalentTo(expected);
        }
    }

    [Fact]
    public async Task SiteMentions_ShouldPreserveRolesAndRequireCompletePaths()
    {
        var (sp, engine) = await BuildEngineAsync();
        await using var provider = sp;
        // 验证部位、完整路径及必要的人工复核。
        foreach (var (text, site, code) in new[]
        {
            ("盲，双眼","双眼","H54.0"), ("新生儿牙","牙","K00.6"), ("后牙开合","后牙","K07.2"),
            ("前牙反合","前牙","K07.2"), ("前牙开合","前牙","K07.2"), ("并趾和多趾","趾","Q70.4"),
            ("并趾","趾","Q70.9"), ("腹强直","腹","R19.3"), ("配戴眼镜","眼镜","Z97.3")
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            var role = site == "眼镜" ? "Device" : "AnatomicalSite";
            result.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == role && e.SurfaceText == site &&
                e.TextLength == site.Length && text.Substring(e.TextStart, e.TextLength) == site);
            result.CandidateGroups[0].SubcategoryCode.Should().Be(code, text);
            result.RequiresManualReview.Should().BeTrue();
        }
        // 无操作证据时不推定手术，明确术后保留操作。
        foreach (var (text, role) in new[] { ("婴儿、幼年和老年前期白内障", "DiseaseMention"),
                     ("白内障术后(大泡性无晶状体的)角膜病变", "Procedure") })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            result.ParsedDiagnosis.Entities.Should().Contain(e => e.SurfaceText == "白内障" && e.Dimension == role);
        }
        foreach (var text in new[] { "义眼座外露", "先天性无胆囊", "配戴眼镜" })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            result.ParsedDiagnosis.Entities.Should().NotContain(e => e.Dimension == "AnatomicalSite");
        }
        var unknown = await engine.MatchAsync(new MatchRequestDto("后牙锁合"), CancellationToken.None);
        unknown.CandidateGroups.Should().BeEmpty();
    }

    [Fact]
    public async Task CoreAndNonAnatomicalTerms_ShouldKeepQualifiersAndReview()
    {
        var (sp, engine) = await BuildEngineAsync();
        await using var provider = sp;
        // 词尾只生成带复核标记的候选，原始名称仍可追溯。
        foreach (var (text, root, code) in new[]
        {
            ("异食症", "异食癖", "F50.8"), ("恋物症", "恋物癖", "F65.0"),
            ("露阴症", "露阴癖", "F65.2"), ("施虐症", "施虐癖", "F65.5"), ("疖肿病", "疖", "L02.9")
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            result.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "CoreDisease" &&
                e.SurfaceText == text && e.NormalizedValue == root);
            result.CandidateGroups[0].SubcategoryCode.Should().Be(code, text);
            result.CandidateGroups[0].ConditionWarnings.Should().Contain(w => w.Contains("词尾归一化"));
            result.RequiresManualReview.Should().BeTrue();
        }

        // 核对父链、并列条件、否定和目的，避免命中默认分支。
        foreach (var (text, code) in new[]
        {
            ("库欣病", "E24.9"), ("深覆合", "K07.2"), ("覆咬合", "K07.2"),
            ("颌的炎性情况", "K10.2"), ("副肋", "Q76.6"), ("幻听", "R44.0"), ("幻嗅", "R44.2"),
            ("婴儿、幼年和老年前期白内障", "H26.0"), ("胎膜滞留不伴出血", "O73.1"),
            ("为抗其他特指的单一的传染病采取必要的免疫", "Z26.8"),
            ("为抗传染病采取必要的免疫", "Z26.9"), ("为抗其他多种传染病采取必要的联合免疫", "Z27.8"),
            ("为抗多种传染病采取必要的联合免疫", "Z27.9"), ("头位顺产", "O80.0"),
            ("单胎顺产，其他的", "O80.8"), ("单胎顺产", "O80.9"),
            ("多疑和明显逃避", "R46.5"), ("明显逃避和多疑", "R46.5")
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            result.CandidateGroups.Should().NotBeEmpty(text);
            result.CandidateGroups[0].SubcategoryCode.Should().Be(code, text);
            result.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.Count > 0);
            result.RequiresManualReview.Should().BeTrue(text);
        }

        // 含混目的、缺失表现、未知年龄和否定范围错误不能进入新回查路径。
        foreach (var text in new[] { "未知症", "未知肿病", "否认异食症", "多疑和未知表现",
            "婴儿、老年白内障", "婴儿、未知白内障", "胎膜滞留不伴发热", "否认胎膜滞留不伴出血",
            "为抗传染病采取必要的联合免疫", "为抗多种传染病采取必要的免疫", "颌下炎性包块" })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            result.CandidateGroups.Should().NotContain(g => g.ConditionWarnings.Any(w =>
                w.StartsWith("索引表述回查") || w.StartsWith("词尾归一化")), text);
        }
    }

    [Fact]
    public async Task TranslatedAliases_ShouldRequireSubtypeEvidenceAndPreserveGrades()
    {
        var (sp, engine) = await BuildEngineAsync();
        await using var provider = sp;
        // 双语对照只能提供词义，首选证据必须来自目标分支。
        foreach (var (text, code, leaf) in new[]
        {
            ("核型47\uE00FXYY", "Q98.5", 14447), ("核型47,XYY", "Q98.5", 14447),
            ("莫旺病[Morvan病]", "G60.8", 24416), ("IVIG无应答型川崎病", "M30.3", 5923),
            ("家族性颞叶癫痫", "G40.2", 7171), ("颞叶内侧癫痫", "G40.2", 7171),
            ("儿童失神癫痫", "G40.3", 7192), ("青少年失神癫痫", "G40.3", 7192)
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            result.ParsedDiagnosis.OriginalText.Should().Be(text);
            result.CandidateGroups.Should().NotBeEmpty(text);
            result.CandidateGroups[0].SubcategoryCode.Should().Be(code, text);
            result.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.Last() == leaf);
            result.RequiresManualReview.Should().BeTrue(text);
        }

        // 无证据的音译、未知型别、错误分隔符和不完整年龄描述不能套用根码。
        foreach (var text in new[] { "未知病[Morvan病]", "莫旺病[Unknown病]", "核型47\uE011XYY",
            "核型47\uE00FXYZ", "额叶癫痫", "儿童良性癫痫", "家族性局灶性癫痫", "新生儿癫痫",
            "难治性癫痫", "否认颞叶内侧癫痫", "A-V征", "R-R长间歇", "Brugada综合症" })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            result.CandidateGroups.Should().NotContain(g => g.ConditionWarnings.Any(w => w.StartsWith("索引表述回查")), text);
        }
        foreach (var (roman, wide) in new[] { ("I", "Ⅰ"), ("II", "Ⅱ"), ("III", "Ⅲ"), ("IV", "Ⅳ") })
        foreach (var name in new[] { "心功能", "Killip" })
        foreach (var number in new[] { roman, wide })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(name + number + "级"), CancellationToken.None);
            var entity = result.ParsedDiagnosis.Entities.Should().ContainSingle().Which;
            entity.CanonicalConceptId.Should().Be(name);
            entity.NormalizedValue.Should().Be(roman + "级");
            result.CandidateGroups.Should().BeEmpty();
            result.RequiresManualReview.Should().BeTrue();
            result.ManualReviewItems.Should().Contain(m => m.Contains(name));
        }
        foreach (var text in new[] { "心功能IIII级", "KillipIV级伴休克", "心功能Ⅱ级伴心力衰竭" })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            result.StrategyCode.Should().NotBe("CONTEXT_ONLY", text);
        }
    }

    [Fact]
    public async Task QualifiedTermsAndQuantities_ShouldPreserveEvidenceAndContext()
    {
        var (sp, engine) = await BuildEngineAsync();
        await using var provider = sp;
        // 验证术语、复合部位和操作。真实路径只供复核，不直接确认诊断。
        foreach (var (text, code) in new[]
        {
            ("眼睑疖肿", "H00.0"), ("胸膜情况", "J94.9"), ("心血管封堵器渗漏", "T82.5"),
            ("上肢残端修整", "Z42.3"), ("下肢残端修整", "Z42.4"),
            ("下肢残端成形", "Z42.4"), ("子宫内节育器拔除", "Z30.5")
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            result.CandidateGroups.Should().NotBeEmpty(text);
            result.CandidateGroups[0].SubcategoryCode.Should().Be(code, text);
            result.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.Count > 0);
            result.RequiresManualReview.Should().BeTrue(text);
        }
        foreach (var text in new[] { "气管套管拔除", "取除输尿管支架", "输尿管内支架", "子宫内节育器残留",
            "腓浅神经卡压", "视网膜穿通伤", "上肢修整", "未知装置渗漏", "否认上肢残端修整" })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            result.CandidateGroups.Should().NotContain(g => g.ConditionWarnings.Any(w => w.StartsWith("索引表述回查")), text);
        }

        // 逐条覆盖 40 个孕周、11 个孕次和 11 个产次，另测比较符及区间。
        var values = Enumerable.Range(5, 38).Select(n => ($"孕{n}周", "孕周", $"{n}周"))
            .Concat(Enumerable.Range(0, 11).Select(n => ($"孕{n}次", "孕次", $"{n}次")))
            .Concat(Enumerable.Range(0, 11).Select(n => ($"产{n}次", "产次", $"{n}次")))
            .Concat([("孕<5周", "孕周", "<5周"), ("孕>42周", "孕周", ">42周"),
                ("孕 12至14 周", "孕周", "12-14周"), ("产≥2次", "产次", ">=2次")]);
        foreach (var (text, label, amount) in values)
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            var entity = result.ParsedDiagnosis.Entities.Should().ContainSingle(text).Which;
            entity.CanonicalConceptId.Should().Be(label);
            entity.NormalizedValue.Should().Be(amount);
            result.StrategyCode.Should().Be("CONTEXT_ONLY");
            result.CandidateGroups.Should().BeEmpty();
            result.ManualReviewItems.Should().Contain(s => s.Contains(label));
            result.RequiresManualReview.Should().BeTrue();
        }
        foreach (var text in new[] { "产5周", "孕14-10周", "孕>12-15周", "孕12周伴出血", "孕2次产1次" })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            result.StrategyCode.Should().NotBe("CONTEXT_ONLY", text);
        }
    }

    [Fact]
    public async Task ContextPaths_ShouldRequireCompleteAndConsistentEvidence()
    {
        var (sp, engine) = await BuildEngineAsync();
        await using var provider = sp;
        // 验证括注、特指父链、共享系统后缀和操作枚举，结果必须保留人工复核。
        foreach (var (text, code) in new[]
        {
            ("非毒性甲状腺肿，其他特指的", "E04.8"), ("新生儿甲状腺肿，不可归类在他处者", "P72.0"),
            ("巨上颌", "K07.0"), ("小上颌", "K07.0"), ("先天性鳃裂瘘管", "Q18.0"),
            ("头皮产伤，其他的", "P12.8"), ("取除子宫内节育器", "Z30.5"),
            ("累及神经和肌肉骨骼系统其他和未特指的症状和体征", "R29.8"),
            ("累及消化系统和腹部其他特指的症状和体征", "R19.8"),
            ("累及认知功能和意识的其他和未特指的症状和体征", "R41.8"),
            ("累及泌尿系统其他和未特指的症状和体征", "R39.8")
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            result.CandidateGroups[0].SubcategoryCode.Should().Be(code, text);
            result.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.Count > 0);
            result.RequiresManualReview.Should().BeTrue(text);
        }

        // 部分命中、异码、否定、缺少操作或病因时，不能仅凭部位返回回查路径。
        var snapshot = sp.GetRequiredService<IKnowledgeSnapshotProvider>().Current;
        var parser = sp.GetRequiredService<IDiagnosisParserPipeline>();
        var matcher = sp.GetRequiredService<IIndexTreeMatcher>();
        foreach (var text in new[]
        {
            "累及消化系统和泌尿系统其他特指的症状和体征", "累及腹部和未知系统其他特指的症状和体征",
            "否认头皮产伤，其他的", "子宫内节育器残留", "取除输尿管支架", "骨盆倾斜",
            "长骨的产伤，其他的", "非年龄性上肢皮肤松驰"
        })
        {
            var parse = await parser.ParseAsync(text, null, snapshot, CancellationToken.None);
            matcher.SearchAndExpand([], parse, snapshot, new MatchingLimitsOptions())
                .Should().NotContain(p => p.ConditionWarnings.Any(w => w.StartsWith("索引表述回查")), text);
        }
    }

    [Fact]
    public async Task AnatomicalExpressions_ShouldRequireCompatibleSitesAndIndexEvidence()
    {
        var (sp, engine) = await BuildEngineAsync();
        await using var provider = sp;
        // 每种组合都必须通过真实索引，并保留原文和人工复核标志。
        foreach (var (text, code) in new[]
        {
            ("肝的产伤", "P15.0"), ("脊柱和脊髓的产伤", "P11.5"),
            ("颈椎后凸", "M40.2"), ("腰椎侧弯", "M41.9"), ("食管蹼", "Q39.4"),
            ("单侧腹腔型隐睾", "Q53.1"), ("双侧腹腔型隐睾", "Q53.2"),
            ("先天性耳前瘘管", "Q18.1"), ("腰部脂肪堆积", "E65"), ("甲纵嵴", "L60.8"),
            ("臂丛神经的产伤，其他的", "P14.3"), ("放射学检查，不可归类在他处者", "Z01.6")
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(text), CancellationToken.None);
            result.ParsedDiagnosis.OriginalText.Should().Be(text);
            result.CandidateGroups.Should().NotBeEmpty(text);
            result.CandidateGroups[0].SubcategoryCode.Should().Be(code, text);
            result.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.Count > 0);
            result.RequiresManualReview.Should().BeTrue(text);
        }

        // 直接验证新回查器：不同编码不得合并，部位、限定语或证据不足时拒绝推断。
        var snapshot = sp.GetRequiredService<IKnowledgeSnapshotProvider>().Current;
        var parser = sp.GetRequiredService<IDiagnosisParserPipeline>();
        var matcher = sp.GetRequiredService<IIndexTreeMatcher>();
        // 新回查器必须走到先天子项，不能停在后天默认码。
        var congenital = await parser.ParseAsync("先天性塌鼻", null, snapshot, CancellationToken.None);
        matcher.SearchAndExpand([], congenital, snapshot, new MatchingLimitsOptions())
            .Should().ContainSingle(p => p.PrimarySubcategoryCode == "Q67.4" &&
                p.Nodes.Select(n => n.CleanNameZh).SequenceEqual(new[] { "塌", "鼻", "先天性" }));
        foreach (var text in new[] { "肝和脾的产伤", "脂肪堆积", "否认颈椎后凸", "单侧未知型隐睾", "先天性驼峰鼻" })
        {
            var parse = await parser.ParseAsync(text, null, snapshot, CancellationToken.None);
            var paths = matcher.SearchAndExpand([], parse, snapshot, new MatchingLimitsOptions());
            paths.Should().NotContain(p => p.ConditionWarnings.Any(w => w.StartsWith("索引表述回查")), text);
        }
    }

    [Fact]
    public async Task NormalizedExpressions_ShouldUseIndexEvidenceAndPreserveRestrictions()
    {
        var (sp, engine) = await BuildEngineAsync();
        await using var provider = sp;
        // 同一词素跨多个部位复用，候选必须保留真实路径并要求人工复核。
        foreach (var (input, expected) in new[]
        {
            ("手足口病", "B08.4"), ("龋(牙)", "K02.9"), ("重度肥胖", "E66.9"),
            ("脑受压", "G93.5"), ("食管受压", "K22.2"), ("慢性驰缓性四肢瘫", "G82.3"),
            ("先天性副耳", "Q17.0"), ("颌面术后整形", "Z42.0"), ("上肢术后整形", "Z42.3")
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(input), CancellationToken.None);
            result.CandidateGroups.Should().NotBeEmpty(input);
            result.CandidateGroups[0].SubcategoryCode.Should().Be(expected, input);
            result.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.Count > 0);
            result.RequiresManualReview.Should().BeTrue(input);
            result.ParsedDiagnosis.OriginalText.Should().Be(input);
        }
        // 禁止以无依据的后天分支、美容目的、妊娠并发症补齐候选。
        var congenital = await engine.MatchAsync(new MatchRequestDto("先天性塌鼻"), CancellationToken.None);
        congenital.CandidateGroups.Should().NotContain(g => g.SubcategoryCode == "M95.0");
        congenital.CandidateGroups[0].SubcategoryCode.Should().Be("Q67.4");
        foreach (var input in new[] { "先天性驼峰鼻", "鼻整形", "孕10周" })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(input), CancellationToken.None);
            result.CandidateGroups.Should().BeEmpty(input);
        }
    }

    [Fact]
    public async Task EmptyLeadRecovery_ShouldRequireReviewAndKeepAmbiguityUnresolved()
    {
        var (sp, engine) = await BuildEngineAsync();
        await using var provider = sp;
        // 验证真实路径、人工复核和歧义保护，测试样本不参与线上检索。
        foreach (var (input, expected) in new[]
        {
            ("疣", "B07"), ("盗汗", "R61.9"), ("新生儿湿肺", "P22.1"),
            ("胃术后", "Z98.8"), ("供角膜者", "Z52.5"), ("为抗流感采取必要的免疫", "Z25.1")
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(input), CancellationToken.None);
            result.CandidateGroups.Should().NotBeEmpty(input);
            result.CandidateGroups[0].SubcategoryCode.Should().Be(expected, input);
            result.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.Count > 0);
            result.RequiresManualReview.Should().BeTrue(input);
        }
        foreach (var input in new[] { "鸡胸", "孕10周", "供卵者" })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(input), CancellationToken.None);
            result.CandidateGroups.Should().BeEmpty(input);
        }
    }

    [Fact]
    public async Task IndexRecovery_ShouldRestoreSpecificPathsAndPreserveQualifiedDiagnoses()
    {
        var (sp, engine) = await BuildEngineAsync();
        await using var provider = sp;
        var opts = new MatchOptionsDto(IncludeSuspectPaths: true, IncludeRejected: false);

        // 正例与反例共用快照，覆盖病原体切分、独立根词扫描、父链恢复及原有分型保护。
        foreach (var (input, expected) in new[]
        {
            ("溃疡腺型土拉菌病", "A21.0"), ("眼腺型土拉菌病", "A21.1"), ("胃肠土拉菌病", "A21.3"),
            ("白内障", "H26.9"), ("先天性白内障", "Q12.0"), ("外伤性白内障", "H26.1"),
            ("前极白内障", "H25.0"), ("双尿道", "Q64.7"), ("真菌性足菌肿", "B47.0"),
            ("直肠阴道瘘", "N82.3"), ("玻璃体疝", "H43.0")
        })
        {
            var result = await engine.MatchAsync(new MatchRequestDto(input, Options: opts), CancellationToken.None);
            result.CandidateGroups.Should().NotBeEmpty(input);
            result.CandidateGroups[0].SubcategoryCode.Should().Be(expected, input);
            if (input.EndsWith("土拉菌病", StringComparison.Ordinal))
                result.ParsedDiagnosis.Entities.Where(e => e.Dimension == "CoreDisease")
                    .Select(e => e.SurfaceText).Should().Equal("土拉菌病");
            if (input == "双尿道")
                result.ParsedDiagnosis.Entities.Should().Contain(e => e.Source == "index-ancestor");
        }
    }

    [Fact]
    public async Task SequelaeAndOldLesions_ShouldPrioritize14975AndProtectNativeOldNodes()
    {
        var (sp, engine) = await BuildEngineAsync();
        await using var _ = sp;
        var opts = new MatchOptionsDto(EnableClinicalV2DrillDown: true, IncludeAlternativePaths: true, IncludeSuspectPaths: true);

        // 1. 显式后遗症直出 Bucket 1，无多余人工复核，活动期原发病降级 Bucket 4
        var gu = await engine.MatchAsync(new MatchRequestDto("泌尿生殖系结核的后遗症", Options: opts), CancellationToken.None);
        gu.CandidateGroups.Should().NotBeEmpty();
        gu.CandidateGroups[0].BucketRank.Should().Be(1);
        gu.CandidateGroups[0].SubcategoryCode.Should().Be("B90.1");
        gu.RequiresManualReview.Should().BeFalse();
        gu.CandidateGroups[0].PathEvidence.Should().Contain(p => p.SourceIds.Contains(14975) && p.SourceIds.Contains(15071));
        gu.CandidateGroups.Where(g => g.SubcategoryCode == "A18.1").Should().OnlyContain(g => g.BucketRank == 4);

        var cns = await engine.MatchAsync(new MatchRequestDto("中枢神经系统结核的后遗症", Options: opts), CancellationToken.None);
        cns.CandidateGroups[0].BucketRank.Should().Be(1);
        cns.CandidateGroups[0].SubcategoryCode.Should().Be("B90.0");

        var bone = await engine.MatchAsync(new MatchRequestDto("骨和关节结核的后遗症", Options: opts), CancellationToken.None);
        bone.CandidateGroups[0].BucketRank.Should().Be(1);
        bone.CandidateGroups[0].SubcategoryCode.Should().Be("B90.2");

        var tbMening = await engine.MatchAsync(new MatchRequestDto("结核性脑膜炎后遗症", Options: opts), CancellationToken.None);
        tbMening.CandidateGroups[0].BucketRank.Should().Be(1);
        tbMening.CandidateGroups[0].SubcategoryCode.Should().Be("B90.0");

        var brainInf = await engine.MatchAsync(new MatchRequestDto("脑梗死后遗症", Options: opts), CancellationToken.None);
        brainInf.CandidateGroups[0].BucketRank.Should().Be(1);
        brainInf.CandidateGroups[0].SubcategoryCode.Should().Be("I69.3");

        // 2. 陈旧性受控桥接（原病树无自带陈旧节点）
        var oldLungTb = await engine.MatchAsync(new MatchRequestDto("陈旧性肺结核", Options: opts), CancellationToken.None);
        oldLungTb.CandidateGroups[0].BucketRank.Should().Be(1);
        oldLungTb.CandidateGroups[0].SubcategoryCode.Should().Be("B90.9");
        oldLungTb.CandidateGroups.Where(g => g.SubcategoryCode == "A16.2").Should().OnlyContain(g => g.BucketRank == 4);

        var oldKidneyTb = await engine.MatchAsync(new MatchRequestDto("陈旧性肾结核", Options: opts), CancellationToken.None);
        oldKidneyTb.CandidateGroups[0].BucketRank.Should().Be(1);
        oldKidneyTb.CandidateGroups[0].SubcategoryCode.Should().Be("B90.1");

        // 3. 负向保护：原病树自带「陈旧性」节点（I25.2 / M23.2 / M86.6）与活动期原发病（A16.2）不受干扰
        var oldMi = await engine.MatchAsync(new MatchRequestDto("陈旧性心肌梗死", Options: opts), CancellationToken.None);
        oldMi.CandidateGroups[0].BucketRank.Should().Be(1);
        oldMi.CandidateGroups[0].SubcategoryCode.Should().Be("I25.2");

        var oldMeniscus = await engine.MatchAsync(new MatchRequestDto("陈旧性内侧半月板前角损伤", Options: opts), CancellationToken.None);
        oldMeniscus.CandidateGroups[0].SubcategoryCode.Should().Be("M23.2");

        var oldMeniscusTear = await engine.MatchAsync(new MatchRequestDto("陈旧性半月板撕裂", Options: opts), CancellationToken.None);
        oldMeniscusTear.CandidateGroups[0].BucketRank.Should().Be(1);
        oldMeniscusTear.CandidateGroups[0].SubcategoryCode.Should().Be("M23.2");

        var upperBurnSeq = await engine.MatchAsync(new MatchRequestDto("上肢烧伤后遗症", Options: opts), CancellationToken.None);
        upperBurnSeq.CandidateGroups[0].SubcategoryCode.Should().Be("T95.2");

        var headNeckBurnSeq = await engine.MatchAsync(new MatchRequestDto("头和颈烧伤后遗症", Options: opts), CancellationToken.None);
        headNeckBurnSeq.CandidateGroups[0].SubcategoryCode.Should().Be("T95.0");

        var ricketsLate = await engine.MatchAsync(new MatchRequestDto("佝偻病晚期效应", Options: opts), CancellationToken.None);
        ricketsLate.CandidateGroups[0].SubcategoryCode.Should().Be("E64.3");

        var activeTb = await engine.MatchAsync(new MatchRequestDto("肺结核", Options: opts), CancellationToken.None);
        activeTb.CandidateGroups[0].SubcategoryCode.Should().Be("A16.2");

        var pelvicOldTear = await engine.MatchAsync(new MatchRequestDto("盆底肌肉陈旧性裂伤", Options: opts), CancellationToken.None);
        pelvicOldTear.CandidateGroups[0].SubcategoryCode.Should().Be("N81.8");
    }

    [Fact]
    public async Task StrongQualifierCompositeLeaf_ShouldConvergeSingleBucket1WithoutNeedReview()
    {
        var (sp, engine) = await BuildEngineAsync();
        await using var _ = sp;
        var opts = new MatchOptionsDto(EnableClinicalV2DrillDown: true, IncludeAlternativePaths: true, IncludeSuspectPaths: true);

        // 先天性支气管狭窄：Bucket 1 仅留 Q32.3，RequiresManualReview = false，J98.0 (23114->23193) 降级至 Bucket 4
        var bronchus = await engine.MatchAsync(new MatchRequestDto("先天性支气管狭窄", Options: opts), CancellationToken.None);
        bronchus.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "Q32.3");
        bronchus.RequiresManualReview.Should().BeFalse();
        bronchus.RequestStatus.Should().Be(RequestMatchStatus.Success);
        bronchus.CandidateGroups.Where(g => g.SubcategoryCode == "J98.0").Should().OnlyContain(g => g.BucketRank == 4);

        var trachea = await engine.MatchAsync(new MatchRequestDto("先天性气管狭窄", Options: opts), CancellationToken.None);
        trachea.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "Q32.1");
        trachea.RequiresManualReview.Should().BeFalse();

        var larynx = await engine.MatchAsync(new MatchRequestDto("先天性喉狭窄", Options: opts), CancellationToken.None);
        larynx.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "Q31.8");

        var esoph = await engine.MatchAsync(new MatchRequestDto("先天性食管狭窄", Options: opts), CancellationToken.None);
        esoph.CandidateGroups.Where(g => g.BucketRank == 1).Should().ContainSingle(g => g.SubcategoryCode == "Q39.3");

        // 并列双诊断负向保护：先天性心脏病伴支气管狭窄保留双诊断
        var dual = await engine.MatchAsync(new MatchRequestDto("先天性心脏病伴支气管狭窄", Options: opts), CancellationToken.None);
        dual.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().Contain("J98.0");
    }

    [Fact]
    public async Task CompositeLeafLeftBoundary_ShouldProtectLongAnatomicalSitesFromSplitting()
    {
        var (sp, engine) = await BuildEngineAsync();
        await using var _ = sp;
        var opts = new MatchOptionsDto(EnableClinicalV2DrillDown: true, IncludeAlternativePaths: true, IncludeSuspectPaths: true);

        // 1. 长消化道部位不被 4991 肠狭窄(K56.6) 劈断
        var duo = await engine.MatchAsync(new MatchRequestDto("十二指肠狭窄", Options: opts), CancellationToken.None);
        duo.CandidateGroups[0].BucketRank.Should().Be(1);
        duo.CandidateGroups[0].SubcategoryCode.Should().Be("K31.5");
        duo.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().NotContain("K56.6");

        var rectum = await engine.MatchAsync(new MatchRequestDto("直肠狭窄", Options: opts), CancellationToken.None);
        rectum.CandidateGroups[0].BucketRank.Should().Be(1);
        rectum.CandidateGroups[0].SubcategoryCode.Should().Be("K62.4");

        var anorectum = await engine.MatchAsync(new MatchRequestDto("肛门和直肠狭窄", Options: opts), CancellationToken.None);
        anorectum.CandidateGroups[0].SubcategoryCode.Should().Be("K62.4");

        var congDuo = await engine.MatchAsync(new MatchRequestDto("先天性十二指肠狭窄", Options: opts), CancellationToken.None);
        congDuo.CandidateGroups[0].SubcategoryCode.Should().Be("Q41.0");

        var congJej = await engine.MatchAsync(new MatchRequestDto("先天性空肠狭窄", Options: opts), CancellationToken.None);
        congJej.CandidateGroups[0].SubcategoryCode.Should().Be("Q41.1");

        var congIleum = await engine.MatchAsync(new MatchRequestDto("先天性回肠狭窄", Options: opts), CancellationToken.None);
        congIleum.CandidateGroups[0].SubcategoryCode.Should().Be("Q41.2");

        var congColon = await engine.MatchAsync(new MatchRequestDto("先天性结肠狭窄", Options: opts), CancellationToken.None);
        congColon.ParsedDiagnosis.Entities.Should().Contain(e => e.Dimension == "AnatomicalSite" && e.NormalizedValue == "结肠");
        congColon.ParsedDiagnosis.Entities.Should().NotContain(e => e.NormalizedValue == "肠狭窄");
        congColon.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().Contain("Q41.9");
        congColon.ClinicalCrossCheckAlerts.Should().Contain(a => a.SuggestedClinicalCode == "Q42.800x003");

        // 2. 负向保护：独立复合叶根正常命中
        var intestine = await engine.MatchAsync(new MatchRequestDto("肠狭窄", Options: opts), CancellationToken.None);
        intestine.CandidateGroups[0].SubcategoryCode.Should().Be("K56.6");

        var trachea = await engine.MatchAsync(new MatchRequestDto("气管狭窄", Options: opts), CancellationToken.None);
        trachea.CandidateGroups[0].SubcategoryCode.Should().Be("J39.8");

        var bronchus = await engine.MatchAsync(new MatchRequestDto("支气管狭窄", Options: opts), CancellationToken.None);
        bronchus.CandidateGroups[0].SubcategoryCode.Should().Be("J98.0");
    }

    [Fact]
    public async Task PostproceduralObstetricAndGenitourinaryInfection_ShouldDrillDownAccurately()
    {
        var (sp, engine) = await BuildEngineAsync();
        await using var _ = sp;
        var opts = new MatchOptionsDto(EnableClinicalV2DrillDown: true, IncludeAlternativePaths: true, IncludeSuspectPaths: true);

        // 1. 术后/操作后呼吸系统并发症 J95.5 / J95.8，压制 T81.9 与常规非术后码
        var postopTrachea = await engine.MatchAsync(new MatchRequestDto("手术后气管狭窄", Options: opts), CancellationToken.None);
        postopTrachea.CandidateGroups[0].BucketRank.Should().Be(1);
        postopTrachea.CandidateGroups[0].SubcategoryCode.Should().Be("J95.8");
        postopTrachea.CandidateGroups.Where(g => g.SubcategoryCode is "T81.9" or "J39.8").Should().OnlyContain(g => g.BucketRank == 4);

        var postprocSubglottic = await engine.MatchAsync(new MatchRequestDto("操作后声门下狭窄", Options: opts), CancellationToken.None);
        postprocSubglottic.CandidateGroups[0].BucketRank.Should().Be(1);
        postprocSubglottic.CandidateGroups[0].SubcategoryCode.Should().Be("J95.5");

        var postopLarynx = await engine.MatchAsync(new MatchRequestDto("手术后喉狭窄", Options: opts), CancellationToken.None);
        postopLarynx.CandidateGroups[0].BucketRank.Should().Be(1);
        postopLarynx.CandidateGroups[0].SubcategoryCode.Should().StartWith("J95.");

        // 2. 妊娠合并系统疾病 O99.5 / O99.6 / O99.8，压制泛化 O26.9 与常规系统码
        var pregResp = await engine.MatchAsync(new MatchRequestDto("妊娠合并呼吸系统疾病", Options: opts), CancellationToken.None);
        pregResp.CandidateGroups[0].BucketRank.Should().Be(1);
        pregResp.CandidateGroups[0].SubcategoryCode.Should().Be("O99.5");
        pregResp.CandidateGroups.Where(g => g.SubcategoryCode is "O26.9" or "J98.9").Should().OnlyContain(g => g.BucketRank == 4);

        var pregDigest = await engine.MatchAsync(new MatchRequestDto("妊娠并发消化系统疾病", Options: opts), CancellationToken.None);
        pregDigest.CandidateGroups[0].BucketRank.Should().Be(1);
        pregDigest.CandidateGroups[0].SubcategoryCode.Should().Be("O99.6");

        // 3. 感染 11051 + 生殖器官/泌尿生殖道下钻与妊娠 vs 产褥隔离
        var pregGu = await engine.MatchAsync(new MatchRequestDto("妊娠期泌尿生殖道感染", Options: opts), CancellationToken.None);
        pregGu.CandidateGroups[0].BucketRank.Should().Be(1);
        pregGu.CandidateGroups[0].SubcategoryCode.Should().Be("O23.9");
        pregGu.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("O86.3");

        var pregUterine = await engine.MatchAsync(new MatchRequestDto("妊娠期宫腔感染", Options: opts), CancellationToken.None);
        pregUterine.CandidateGroups[0].BucketRank.Should().Be(1);
        pregUterine.CandidateGroups[0].SubcategoryCode.Should().Be("O23.5");

        var puerpGen = await engine.MatchAsync(new MatchRequestDto("产褥期生殖道感染", Options: opts), CancellationToken.None);
        puerpGen.CandidateGroups[0].BucketRank.Should().Be(1);
        puerpGen.CandidateGroups[0].SubcategoryCode.Should().Be("O86.1");
        puerpGen.CandidateGroups.Select(g => g.SubcategoryCode).Should().NotContain("O23.5");

        var maleGen = await engine.MatchAsync(new MatchRequestDto("男性生殖道感染", Options: opts), CancellationToken.None);
        maleGen.CandidateGroups[0].BucketRank.Should().Be(1);
        maleGen.CandidateGroups[0].SubcategoryCode.Should().Be("N49.9");

        var femaleGen = await engine.MatchAsync(new MatchRequestDto("女性生殖道感染", Options: opts), CancellationToken.None);
        femaleGen.CandidateGroups[0].BucketRank.Should().Be(1);
        femaleGen.CandidateGroups[0].SubcategoryCode.Should().Be("N73.9");
    }

    [Fact]
    public async Task Round5_MarginalsAndFungalActinoSpecifiedNec_ShouldMatchAccurately()
    {
        var (sp, engine) = await BuildEngineAsync();
        await using var _ = sp;
        var opts = new MatchOptionsDto(EnableClinicalV2DrillDown: true, IncludeAlternativePaths: true, IncludeSuspectPaths: true);

        // 1. 5 条历史边际项 + B37.6 + B48.0 + 行2121
        var acuteMen = await engine.MatchAsync(new MatchRequestDto("急性脑膜炎球菌血症", Options: opts), CancellationToken.None);
        acuteMen.CandidateGroups[0].SubcategoryCode.Should().Be("A39.2");

        var anaerobeSepsis = await engine.MatchAsync(new MatchRequestDto("厌氧菌性败血症", Options: opts), CancellationToken.None);
        anaerobeSepsis.CandidateGroups[0].SubcategoryCode.Should().Be("A41.4");

        var candidaEndo = await engine.MatchAsync(new MatchRequestDto("念珠菌性心内膜炎", Options: opts), CancellationToken.None);
        candidaEndo.CandidateGroups[0].SubcategoryCode.Should().Be("B37.6");
        candidaEndo.CandidateGroups[0].DecisionStatus.Should().NotBe(CandidateDecisionStatus.SemanticConflict);

        var keloidBlast = await engine.MatchAsync(new MatchRequestDto("瘢痕疙瘩性芽生菌病", Options: opts), CancellationToken.None);
        keloidBlast.CandidateGroups[0].SubcategoryCode.Should().Be("B48.0");

        var neoKleb = await engine.MatchAsync(new MatchRequestDto("新生儿肺炎克雷伯菌败血症", Options: opts), CancellationToken.None);
        neoKleb.CandidateGroups[0].SubcategoryCode.Should().Be("P36.8");

        var postKalaAzar = await engine.MatchAsync(new MatchRequestDto("黑热病后皮肤利什曼病", Options: opts), CancellationToken.None);
        postKalaAzar.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().Contain("B55.0");

        // 2. B44.8 / B37.8 / A42.8 真菌与放线菌特指部位/形式 NEC 闭环
        var sinusAsperg = await engine.MatchAsync(new MatchRequestDto("上颌窦曲霉菌病", Options: opts), CancellationToken.None);
        sinusAsperg.CandidateGroups[0].SubcategoryCode.Should().Be("B44.8");

        var otherAsperg = await engine.MatchAsync(new MatchRequestDto("曲霉病，其他形式的", Options: opts), CancellationToken.None);
        otherAsperg.CandidateGroups[0].SubcategoryCode.Should().Be("B44.8");

        var spineCandida = await engine.MatchAsync(new MatchRequestDto("腰椎念珠菌感染", Options: opts), CancellationToken.None);
        spineCandida.CandidateGroups[0].SubcategoryCode.Should().Be("B37.8");

        var tonsilCandida = await engine.MatchAsync(new MatchRequestDto("念珠菌性扁桃体炎", Options: opts), CancellationToken.None);
        tonsilCandida.CandidateGroups.Where(g => g.BucketRank == 1).Select(g => g.SubcategoryCode).Should().Contain("B37.8");

        var glandActino = await engine.MatchAsync(new MatchRequestDto("涎腺放线菌病", Options: opts), CancellationToken.None);
        glandActino.CandidateGroups[0].SubcategoryCode.Should().Be("A42.8");

        var otherActino = await engine.MatchAsync(new MatchRequestDto("放线菌病，其他形式的", Options: opts), CancellationToken.None);
        otherActino.CandidateGroups[0].SubcategoryCode.Should().Be("A42.8");

        // 3. 防回归守护（H/J/M/T/HIV/放线菌皮肤感染不因新词典或策略快剪退化）
        var otitisMedia = await engine.MatchAsync(new MatchRequestDto("中耳炎", Options: opts), CancellationToken.None);
        otitisMedia.CandidateGroups[0].SubcategoryCode.Should().Be("H66.9");

        var sinusitis = await engine.MatchAsync(new MatchRequestDto("慢性上颌窦炎", Options: opts), CancellationToken.None);
        sinusitis.CandidateGroups[0].SubcategoryCode.Should().Be("J32.0");

        var discHern = await engine.MatchAsync(new MatchRequestDto("腰椎间盘突出", Options: opts), CancellationToken.None);
        discHern.CandidateGroups[0].SubcategoryCode.Should().Be("M51.2");

        var skinActino = await engine.MatchAsync(new MatchRequestDto("放线菌皮肤感染", Options: opts), CancellationToken.None);
        skinActino.CandidateGroups[0].SubcategoryCode.Should().Be("A42.8");

        var hivCandida = await engine.MatchAsync(new MatchRequestDto("人类免疫缺陷病毒[HIV]病造成的念珠菌病", Options: opts), CancellationToken.None);
        hivCandida.CandidateGroups[0].SubcategoryCode.Should().Be("B20.4");

        var antidepPoison = await engine.MatchAsync(new MatchRequestDto("抗抑郁药中毒", Options: opts), CancellationToken.None);
        antidepPoison.CandidateGroups[0].SubcategoryCode.Should().Be("T43.2");
    }
}
