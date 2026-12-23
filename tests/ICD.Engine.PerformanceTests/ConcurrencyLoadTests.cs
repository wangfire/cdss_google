using System.Collections.Concurrent;
using System.Diagnostics;
using FluentAssertions;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Application.Options;
using ICD.Engine.Application.Services;
using ICD.Engine.Infrastructure.Snapshots;
using ICD.Engine.Matching;
using ICD.Engine.Parsing;
using ICD.Engine.Rules;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Options;

namespace ICD.Engine.PerformanceTests;

public sealed class ConcurrencyLoadTests
{
    private static readonly string[] SampleDiagnoses =
    [
        "伤寒并发支气管炎",
        "猪霍乱沙门菌肠炎",
        "慢性隐匿型菌痢",
        "新生儿肠致病性大肠杆菌肠炎",
        "肠道厌氧菌感染",
        "葡萄球菌食物中毒",
        "肺结核（显微镜检证实）",
        "继发性肺结核（复治，单耐药）涂阴培阳",
        "肺干酪性结核，痰镜检(+)",
        "增殖型肺结核，痰培养(+)",
        "白内障术后玻璃体综合征",
        "操作后疱疹感染；感染部位未说明；疱疹类型未特指",
        "操作后疱疹感染；感染部位为手术切口或手术伤口；疱疹类型未特指",
        "手术后视网膜瘢痕",
        "药物过量引起的局部过敏"
    ];

    private static async Task<(IKnowledgeSnapshotProvider Provider, IICDMatchingOrchestrator Engine)> BuildInMemoryEngineAsync()
    {
        var devConfigPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/ICD.Engine.Api/appsettings.Development.json"));
        var cfgBuilder = new ConfigurationBuilder().AddEnvironmentVariables();
        if (File.Exists(devConfigPath))
            cfgBuilder.AddJsonFile(devConfigPath, optional: true);

        var config = cfgBuilder.Build();
        var provider = new KnowledgeSnapshotProvider(config);
        await provider.ReloadAsync(CancellationToken.None);

        var parser = new RuleAndDictionaryDiagnosisParser();
        var strategy = new CommonIcdStrategy(
            new LeadTermGenerator(),
            new IndexTreeMatcher(),
            new PathSemanticValidator(),
            new ClassificationRuleValidator(),
            new ClinicalCodeDrillDownService(),
            new CandidateRanker(),
            Options.Create(new MatchingLimitsOptions()));
        var router = new StrategyRouter(new[] { strategy });
        // 传入 null auditRepo，纯测核心内存引擎 100 并发吞吐与 P95/P99
        var engine = new ICDMatchingOrchestrator(provider, parser, router, auditRepo: null);

        // 预热一次
        await engine.MatchAsync(new MatchRequestDto(SampleDiagnoses[0]), CancellationToken.None);
        return (provider, engine);
    }

    [Fact]
    public async Task HundredConcurrentRequests_200Total_ShouldAchieveZeroErrorsAndMeetLatencyTargets()
    {
        var (_, engine) = await BuildInMemoryEngineAsync();

        const int concurrency = 100;
        const int totalRequests = 200;
        var latencies = new ConcurrentBag<long>();
        var outputs = new ConcurrentBag<MatchResponseDto>();
        using var gate = new SemaphoreSlim(concurrency, concurrency);

        var tasks = Enumerable.Range(0, totalRequests).Select(async idx =>
        {
            await gate.WaitAsync();
            try
            {
                var diag = SampleDiagnoses[idx % SampleDiagnoses.Length];
                var sw = Stopwatch.StartNew();
                var res = await engine.MatchAsync(new MatchRequestDto(diag), CancellationToken.None);
                sw.Stop();
                latencies.Add(sw.ElapsedMilliseconds);
                outputs.Add(res);
            }
            finally
            {
                gate.Release();
            }
        });

        await Task.WhenAll(tasks);

        outputs.Should().HaveCount(totalRequests);
        outputs.Should().AllSatisfy(r => r.CandidateGroups.Should().NotBeEmpty());

        var sorted = latencies.OrderBy(x => x).ToList();
        var p95 = sorted[(int)Math.Ceiling(sorted.Count * 0.95) - 1];
        var p99 = sorted[(int)Math.Ceiling(sorted.Count * 0.99) - 1];

        p95.Should().BeLessThanOrEqualTo(100);
        p99.Should().BeLessThanOrEqualTo(200);
    }

    [Fact]
    public async Task ConcurrentReads_DuringAtomicSnapshotReload_ShouldHaveZeroLockConflictsOrErrors()
    {
        var (provider, engine) = await BuildInMemoryEngineAsync();

        var readTasks = Enumerable.Range(0, 50).Select(async idx =>
        {
            for (var round = 0; round < 3; round++)
            {
                var res = await engine.MatchAsync(new MatchRequestDto(SampleDiagnoses[(idx + round) % SampleDiagnoses.Length]), CancellationToken.None);
                res.CandidateGroups.Should().NotBeEmpty();
            }
        }).ToList();

        var reloadTask = provider.ReloadAsync(CancellationToken.None);

        await Task.WhenAll(readTasks.Append(reloadTask));
        provider.IsLoaded.Should().BeTrue();
    }
}
