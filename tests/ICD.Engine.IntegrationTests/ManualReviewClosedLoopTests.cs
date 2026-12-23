using Dapper;
using FluentAssertions;
using ICD.Engine.Application.DTOs;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Application.Options;
using ICD.Engine.Application.Services;
using ICD.Engine.Infrastructure;
using ICD.Engine.Matching;
using ICD.Engine.Parsing;
using ICD.Engine.Rules;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ICD.Engine.IntegrationTests;

public sealed class ManualReviewClosedLoopTests
{
    private static async Task<ServiceProvider> BuildProviderAsync()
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
        services.AddSingleton<IStrategyRouter, StrategyRouter>();
        services.AddScoped<IICDMatchingOrchestrator, ICDMatchingOrchestrator>();

        var sp = services.BuildServiceProvider();
        await sp.GetRequiredService<IKnowledgeSnapshotProvider>().ReloadAsync(CancellationToken.None);
        return sp;
    }

    [Fact]
    public async Task MatchAudit_AndManualReview_ClosedLoop_ShouldPersistAndPreserveOriginalAudit()
    {
        await using var sp = await BuildProviderAsync();
        var orchestrator = sp.GetRequiredService<IICDMatchingOrchestrator>();
        var reviewService = sp.GetRequiredService<IManualReviewService>();
        var config = sp.GetRequiredService<IConfiguration>();
        var connStr = config.GetConnectionString("IcdEngineDb") ?? Environment.GetEnvironmentVariable("ICD_ENGINE_DB_CONNECTION")!;

        // 1. 执行匹配并自动写入 dbo.MatchAuditRecord
        var matchResp = await orchestrator.MatchAsync(new MatchRequestDto("药物过量引起的局部过敏"), CancellationToken.None);
        matchResp.CandidateGroups[0].SubcategoryCode.Should().Be("T50.9");

        // 2. 通过 MatchId 回查审计记录
        var reloaded = await orchestrator.GetMatchByIdAsync(matchResp.MatchId, CancellationToken.None);
        reloaded.Should().NotBeNull();
        reloaded!.MatchId.Should().Be(matchResp.MatchId);
        reloaded.CandidateGroups[0].SubcategoryCode.Should().Be("T50.9");

        // 3. 提交人工复核记录写入 dbo.ManualReviewRecord
        var reviewReq = new ManualReviewRequestDto(
            matchResp.MatchId,
            "ConfirmCode",
            "T50.9",
            "T50.9",
            "T50.900",
            "T50.900x001",
            "58,59,60",
            "Coder_Tester",
            "病历核实未写明具体过量药物名称与意图，人工确认T50.9/T50.900x001并标记外因待补充。",
            UsedForCorpusExport: true);

        var createdReview = await reviewService.SubmitReviewAsync(reviewReq, CancellationToken.None);
        createdReview.Id.Should().BeGreaterThan(0);
        createdReview.MatchAuditId.Should().Be(matchResp.MatchId);
        createdReview.AfterClinicalCode.Should().Be("T50.900x001");
        createdReview.UsedForCorpusExport.Should().BeTrue();

        // 4. 读回人工复核列表并确认原始审计记录未被覆盖修改
        var reviews = await reviewService.GetReviewsByAuditIdAsync(matchResp.MatchId, CancellationToken.None);
        reviews.Should().ContainSingle(r => r.Id == createdReview.Id && r.ReviewerName == "Coder_Tester");

        await using var conn = new SqlConnection(connStr);
        var auditDiag = await conn.ExecuteScalarAsync<string>(
            "SELECT OriginalDiagnosis FROM dbo.MatchAuditRecord WHERE Id = @Id;",
            new { Id = matchResp.MatchId });
        auditDiag.Should().Be("药物过量引起的局部过敏");

        // 5. 测试批量匹配 API 能力
        var batch = await orchestrator.MatchBatchAsync(new BatchMatchRequestDto(new[]
        {
            new MatchRequestDto("猪霍乱沙门菌肠炎"),
            new MatchRequestDto("白内障术后玻璃体综合征")
        }), CancellationToken.None);
        batch.Results.Should().HaveCount(2);
        batch.Results[0].CandidateGroups[0].SubcategoryCode.Should().Be("A02.0");
        batch.Results[1].CandidateGroups[0].SubcategoryCode.Should().Be("H59.0");
    }

    [Fact]
    public async Task SubmitReview_WithNonExistentAuditId_ShouldThrowKeyNotFound()
    {
        await using var sp = await BuildProviderAsync();
        var reviewService = sp.GetRequiredService<IManualReviewService>();

        var act = async () => await reviewService.SubmitReviewAsync(new ManualReviewRequestDto(
            Guid.NewGuid(),
            "ConfirmCode",
            null, "A02.0", null, null, null,
            "Coder_Tester",
            "Invalid audit id test"), CancellationToken.None);

        await act.Should().ThrowAsync<KeyNotFoundException>();
    }
}
