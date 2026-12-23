using Dapper;
using FluentAssertions;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Infrastructure;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace ICD.Engine.IntegrationTests;

public sealed class StructuredKnowledgeDatabaseTests
{
    private static ServiceProvider BuildProvider()
    {
        var devConfigPath = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../../src/ICD.Engine.Api/appsettings.Development.json"));
        var cfgBuilder = new ConfigurationBuilder().AddEnvironmentVariables();
        if (File.Exists(devConfigPath))
            cfgBuilder.AddJsonFile(devConfigPath, optional: true);

        var config = cfgBuilder.Build();
        var connStr = config.GetConnectionString("IcdEngineDb") ?? Environment.GetEnvironmentVariable("ICD_ENGINE_DB_CONNECTION");
        if (string.IsNullOrWhiteSpace(connStr))
            throw new InvalidOperationException("Connection string IcdEngineDb / ICD_ENGINE_DB_CONNECTION must be configured for integration tests.");

        var services = new ServiceCollection();
        services.AddSingleton<IConfiguration>(config);
        services.AddIcdInfrastructure(config);
        return services.BuildServiceProvider();
    }

    [Fact]
    public async Task ActiveDatasets_ShouldContainFullExactCounts_AndVerifyCaseFixtures()
    {
        await using var sp = BuildProvider();
        var config = sp.GetRequiredService<IConfiguration>();
        var connStr = config.GetConnectionString("IcdEngineDb") ?? Environment.GetEnvironmentVariable("ICD_ENGINE_DB_CONNECTION")!;
        var query = sp.GetRequiredService<IDatasetQueryService>();

        var status = await query.GetActiveStatusAsync(CancellationToken.None);
        status.CommonIndexNodeCount.Should().Be(51268);
        status.ClinicalV2CodeCount.Should().Be(35867);
        status.CommonIndexVersionId.Should().NotBeNull();
        status.ClinicalV2VersionId.Should().NotBeNull();

        await using var conn = new SqlConnection(connStr);
        var verId = status.CommonIndexVersionId!.Value;

        // 1. 验证 SourceId=7933 的 69 字符多组剑星编码无截断、无乱码 '?'
        var rawCode7933 = await conn.ExecuteScalarAsync<string?>(
            "SELECT RawCode FROM dbo.IcdIndexNode WHERE DatasetVersionId = @VerId AND SourceId = 7933;",
            new { VerId = verId });
        rawCode7933.Should().NotBeNull();
        rawCode7933!.Length.Should().Be(69);
        rawCode7933.Should().Contain("†").And.NotContain("?");

        var splitCount7933 = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.IcdIndexNodeCode WHERE DatasetVersionId = @VerId AND SourceId = 7933;",
            new { VerId = verId });
        splitCount7933.Should().Be(5);

        // 2. 验证 TC-STD-014 “药物过量引起的局部过敏” 真实链路、转引图谱与语义标签
        var path60 = await query.GetNodePathAsync(60, verId, CancellationToken.None);
        path60.Should().NotBeNull();
        path60!.ChainFromRoot.Select(x => x.SourceId).Should().Equal(58, 59, 60);
        path60.ChainFromRoot[0].BracketSynonymsJson.Should().Contain("局部过敏");
        path60.SemanticTags.Should().Contain(t => t.SourceId == 59 && t.TagCategory == "RelationConnector" && t.TagValue == "CausedBy");
        path60.SemanticTags.Should().Contain(t => t.SourceId == 60 && t.TagCategory == "ExposureMode" && t.TagValue == "OverdoseOrWrong");

        var path14314 = await query.GetNodePathAsync(14314, verId, CancellationToken.None);
        path14314.Should().NotBeNull();
        path14314!.RedirectEdges.Should().Contain(e => e.SourceId == 14314 && e.TargetKind == "InternalNode" && e.TargetSourceId != null);

        var path61 = await query.GetNodePathAsync(61, verId, CancellationToken.None);
        path61.Should().NotBeNull();
        path61!.RedirectEdges.Should().Contain(e => e.SourceId == 61 && e.TargetExternalTable == "DRUG_TABLE");

        // 3. 验证 TC-STD-004 42744 -> 42745 跨属疑似错挂已被离线质检捕获
        var suspectStatus = await conn.ExecuteScalarAsync<string>(
            "SELECT DataQualityStatus FROM dbo.IcdIndexNode WHERE DatasetVersionId = @VerId AND SourceId = 42745;",
            new { VerId = verId });
        suspectStatus.Should().Be("Suspect");

        // 4. 验证国家临床版 2.0 按亚目查询
        var clinT509 = await query.GetClinicalBySubcategoryAsync("T50.9", status.ClinicalV2VersionId, CancellationToken.None);
        clinT509.Should().Contain(c => c.FullDiagnosisCode == "T50.900x001");
    }
}
