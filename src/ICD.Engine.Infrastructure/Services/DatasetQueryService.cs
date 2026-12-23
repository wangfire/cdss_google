using Dapper;
using ICD.Engine.Application.DTOs;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Domain.Enums;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace ICD.Engine.Infrastructure.Services;

public sealed class DatasetQueryService : IDatasetQueryService
{
    private readonly string _connectionString;

    public DatasetQueryService(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("IcdEngineDb")
            ?? Environment.GetEnvironmentVariable("ICD_ENGINE_DB_CONNECTION")
            ?? throw new InvalidOperationException("Database connection string 'IcdEngineDb' is not configured.");
    }

    public async Task<ActiveDatasetsStatusDto> GetActiveStatusAsync(CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        var activeVersions = (await conn.QueryAsync<(long Id, string DatasetType, string VersionCode, int RecordCount)>(
            "SELECT Id, DatasetType, VersionCode, RecordCount FROM dbo.IcdDatasetVersion WHERE IsActive = 1;")).ToList();

        var common = activeVersions.FirstOrDefault(x => x.DatasetType == "COMMON_INDEX");
        var clin = activeVersions.FirstOrDefault(x => x.DatasetType == "CLINICAL_V2");

        return new ActiveDatasetsStatusDto(
            common.Id == 0 ? null : common.VersionCode,
            common.Id == 0 ? null : common.Id,
            common.RecordCount,
            clin.Id == 0 ? null : clin.VersionCode,
            clin.Id == 0 ? null : clin.Id,
            clin.RecordCount,
            "2.1.0");
    }

    public async Task<DatasetQualityReportDto?> GetQualityReportAsync(long datasetVersionId, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        var ver = await conn.QuerySingleOrDefaultAsync<(long Id, string DatasetType, string VersionCode, string ImportStatus, bool IsActive, int RecordCount)?>(
            "SELECT Id, DatasetType, VersionCode, ImportStatus, IsActive, RecordCount FROM dbo.IcdDatasetVersion WHERE Id = @Id;",
            new { Id = datasetVersionId });

        if (ver is null) return null;
        ValidateDatasetType(datasetVersionId, ver.Value.DatasetType, "COMMON_INDEX");

        var totalCodes = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.IcdIndexNodeCode WHERE DatasetVersionId = @Id;", new { Id = datasetVersionId });

        var redirStats = (await conn.QueryAsync<(string ResolutionStatus, int Cnt)>(
            "SELECT ResolutionStatus, COUNT(*) AS Cnt FROM dbo.IcdIndexRedirectEdge WHERE DatasetVersionId = @Id GROUP BY ResolutionStatus;",
            new { Id = datasetVersionId })).ToDictionary(x => x.ResolutionStatus, x => x.Cnt);

        var tagCount = await conn.ExecuteScalarAsync<int>(
            "SELECT COUNT(*) FROM dbo.IcdIndexNodeSemanticTag WHERE DatasetVersionId = @Id;", new { Id = datasetVersionId });

        var issueStats = (await conn.QueryAsync<(string IssueType, int Cnt)>(
            "SELECT IssueType, COUNT(*) AS Cnt FROM dbo.IndexDataQualityIssue WHERE DatasetVersionId = @Id GROUP BY IssueType;",
            new { Id = datasetVersionId })).ToDictionary(x => x.IssueType, x => x.Cnt);

        // 临床版 2.0 亚目覆盖率（与当前激活临床版比对）
        var coverageRate = await conn.ExecuteScalarAsync<decimal>(@"
            DECLARE @ClinVerId BIGINT = (SELECT TOP 1 Id FROM dbo.IcdDatasetVersion WHERE DatasetType = 'CLINICAL_V2' AND IsActive = 1 ORDER BY Id DESC);
            IF @ClinVerId IS NULL
                SELECT CAST(0 AS DECIMAL(5,2));
            ELSE
            BEGIN
                WITH IdxSub AS (
                    SELECT DISTINCT SubcategoryPrefix FROM dbo.IcdIndexNodeCode WHERE DatasetVersionId = @Id AND IsIncomplete = 0
                ),
                ClinSub AS (
                    SELECT DISTINCT SubcategoryPrefix FROM dbo.IcdClinicalCode WHERE DatasetVersionId = @ClinVerId AND IsCategoryHeader = 0
                )
                SELECT CASE WHEN (SELECT COUNT(*) FROM IdxSub) = 0 THEN CAST(0 AS DECIMAL(5,2))
                ELSE CAST(100.0 * (SELECT COUNT(*) FROM IdxSub i INNER JOIN ClinSub c ON i.SubcategoryPrefix = c.SubcategoryPrefix) / (SELECT COUNT(*) FROM IdxSub) AS DECIMAL(5,2))
                END;
            END;", new { Id = datasetVersionId });

        var topIssues = (await conn.QueryAsync<QualityIssueItemDto>(@"
            SELECT TOP 50 Id, SourceId, ParentSourceId, IssueType, Severity, Description, ResolutionStatus, CreatedAt
            FROM dbo.IndexDataQualityIssue
            WHERE DatasetVersionId = @Id
            ORDER BY CASE Severity WHEN 'Critical' THEN 1 WHEN 'Warning' THEN 2 ELSE 3 END, SourceId;",
            new { Id = datasetVersionId })).ToList();

        return new DatasetQualityReportDto(
            ver.Value.Id,
            ver.Value.VersionCode,
            ver.Value.ImportStatus,
            ver.Value.IsActive,
            ver.Value.RecordCount,
            totalCodes,
            redirStats.Values.Sum(),
            redirStats.GetValueOrDefault("Resolved"),
            redirStats.GetValueOrDefault("ExternalTable"),
            redirStats.GetValueOrDefault("Ambiguous"),
            redirStats.GetValueOrDefault("Unresolved"),
            tagCount,
            issueStats.GetValueOrDefault("SemanticTagConflict"),
            issueStats.GetValueOrDefault("EmptyLeaf"),
            issueStats.GetValueOrDefault("SuspectCrossTaxonParentChild"),
            issueStats.GetValueOrDefault("LevelJump"),
            issueStats.GetValueOrDefault("TreeCycleDetected") + issueStats.GetValueOrDefault("OrphanNode"),
            coverageRate,
            topIssues);
    }

    public async Task<IndexNodePathDto?> GetNodePathAsync(int sourceId, long? datasetVersionId, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        var verId = await ResolveCommonVersionIdAsync(conn, datasetVersionId);
        if (!verId.HasValue) return null;

        var chain = (await conn.QueryAsync<IndexNodeSummaryDto>(@"
            SELECT n.SourceId, n.ParentSourceId, n.[Level], n.OriginalNameZh, n.OriginalNameEn, n.CleanNameZh, n.CleanNameEn,
                   n.RawCode, n.NodeType, n.RedirectType, n.RedirectTargetText, n.NonEssentialModifiersJson,
                   n.BracketSynonymsJson, n.HasNec, n.HasNos, n.IsLeaf, n.DataQualityStatus
            FROM dbo.IcdIndexNodeClosure c
            INNER JOIN dbo.IcdIndexNode n ON n.DatasetVersionId = c.DatasetVersionId AND n.SourceId = c.AncestorSourceId
            WHERE c.DatasetVersionId = @VerId AND c.DescendantSourceId = @SourceId
            ORDER BY c.Depth DESC;",
            new { VerId = verId.Value, SourceId = sourceId })).ToList();

        if (chain.Count == 0) return null;

        var chainIds = chain.Select(x => x.SourceId).ToArray();
        var redirects = (await conn.QueryAsync<RedirectEdgeDto>(@"
            SELECT Id, SourceId, EdgeSeq, RedirectType, RawTargetText, TargetKind, TargetSourceId, TargetExternalTable,
                   ResolutionStatus, CandidateTargetIdsJson, ReviewStatus
            FROM dbo.IcdIndexRedirectEdge
            WHERE DatasetVersionId = @VerId AND SourceId IN @Ids;",
            new { VerId = verId.Value, Ids = chainIds })).ToList();

        var tags = (await conn.QueryAsync<SemanticTagDto>(@"
            SELECT Id, SourceId, TagCategory, TagValue, TriggerSource, EvidenceText, Confidence, ReviewStatus
            FROM dbo.IcdIndexNodeSemanticTag
            WHERE DatasetVersionId = @VerId AND SourceId IN @Ids;",
            new { VerId = verId.Value, Ids = chainIds })).ToList();

        return new IndexNodePathDto(sourceId, chain, redirects, tags);
    }

    public async Task<IReadOnlyList<IndexNodeSummaryDto>> GetChildrenAsync(int sourceId, long? datasetVersionId, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        var verId = await ResolveCommonVersionIdAsync(conn, datasetVersionId);
        if (!verId.HasValue) return Array.Empty<IndexNodeSummaryDto>();

        return (await conn.QueryAsync<IndexNodeSummaryDto>(@"
            SELECT SourceId, ParentSourceId, [Level], OriginalNameZh, OriginalNameEn, CleanNameZh, CleanNameEn,
                   RawCode, NodeType, RedirectType, RedirectTargetText, NonEssentialModifiersJson,
                   BracketSynonymsJson, HasNec, HasNos, IsLeaf, DataQualityStatus
            FROM dbo.IcdIndexNode
            WHERE DatasetVersionId = @VerId AND ParentSourceId = @SourceId
            ORDER BY SourceId;",
            new { VerId = verId.Value, SourceId = sourceId })).ToList();
    }

    public async Task<IReadOnlyList<IndexNodeSummaryDto>> SearchNodesAsync(string keyword, int limit, long? datasetVersionId, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        var verId = await ResolveCommonVersionIdAsync(conn, datasetVersionId);
        if (!verId.HasValue) return Array.Empty<IndexNodeSummaryDto>();

        return (await conn.QueryAsync<IndexNodeSummaryDto>(@"
            SELECT TOP (@Limit) SourceId, ParentSourceId, [Level], OriginalNameZh, OriginalNameEn, CleanNameZh, CleanNameEn,
                   RawCode, NodeType, RedirectType, RedirectTargetText, NonEssentialModifiersJson,
                   BracketSynonymsJson, HasNec, HasNos, IsLeaf, DataQualityStatus
            FROM dbo.IcdIndexNode
            WHERE DatasetVersionId = @VerId
              AND (CleanNameZh LIKE @Pattern OR BracketSynonymsJson LIKE @Pattern OR OriginalNameEn LIKE @Pattern)
            ORDER BY [Level], SourceId;",
            new { Limit = Math.Clamp(limit, 1, 100), VerId = verId.Value, Pattern = $"%{keyword.Trim()}%" })).ToList();
    }

    public async Task<IReadOnlyList<ClinicalCodeDto>> GetClinicalBySubcategoryAsync(string subcategoryPrefix, long? datasetVersionId, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        var verId = await ResolveClinicalVersionIdAsync(conn, datasetVersionId);
        if (!verId.HasValue) return Array.Empty<ClinicalCodeDto>();

        return (await conn.QueryAsync<ClinicalCodeDto>(@"
            SELECT FullDiagnosisCode, PrimaryCode, SecondaryCode, IsDaggerStar, Category3Prefix, SubcategoryPrefix,
                   DiseaseName, CleanDiseaseName, ChapterNo, ChapterName
            FROM dbo.IcdClinicalCode
            WHERE DatasetVersionId = @VerId AND SubcategoryPrefix = @Subcat AND IsCategoryHeader = 0
            ORDER BY FullDiagnosisCode;",
            new { VerId = verId.Value, Subcat = subcategoryPrefix.Trim() })).ToList();
    }

    /// <summary>
    /// V1.0 §9.4 / E020 诊断与 CM3 跨类型强隔离校验：显式传入非预期 DatasetType（如 CM3_INDEX）时必须明确拒绝。
    /// </summary>
    public static void ValidateDatasetType(long datasetVersionId, string? actualDatasetType, string expectedDatasetType)
    {
        if (actualDatasetType is null) return;
        if (!string.Equals(actualDatasetType.Trim(), expectedDatasetType, StringComparison.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"DatasetVersionId={datasetVersionId} belongs to dataset type '{actualDatasetType}', expected '{expectedDatasetType}'. Cross-dataset query is rejected.",
                nameof(datasetVersionId));
        }
    }

    private static async Task<long?> ResolveCommonVersionIdAsync(SqlConnection conn, long? datasetVersionId)
    {
        if (datasetVersionId.HasValue)
        {
            var actualType = await conn.ExecuteScalarAsync<string?>(
                "SELECT DatasetType FROM dbo.IcdDatasetVersion WHERE Id = @Id;",
                new { Id = datasetVersionId.Value });
            if (actualType is null) return null;
            ValidateDatasetType(datasetVersionId.Value, actualType, "COMMON_INDEX");
            return datasetVersionId.Value;
        }
        return await conn.ExecuteScalarAsync<long?>(
            "SELECT TOP 1 Id FROM dbo.IcdDatasetVersion WHERE DatasetType = 'COMMON_INDEX' AND IsActive = 1 ORDER BY Id DESC;");
    }

    private static async Task<long?> ResolveClinicalVersionIdAsync(SqlConnection conn, long? datasetVersionId)
    {
        if (datasetVersionId.HasValue)
        {
            var actualType = await conn.ExecuteScalarAsync<string?>(
                "SELECT DatasetType FROM dbo.IcdDatasetVersion WHERE Id = @Id;",
                new { Id = datasetVersionId.Value });
            if (actualType is null) return null;
            ValidateDatasetType(datasetVersionId.Value, actualType, "CLINICAL_V2");
            return datasetVersionId.Value;
        }
        return await conn.ExecuteScalarAsync<long?>(
            "SELECT TOP 1 Id FROM dbo.IcdDatasetVersion WHERE DatasetType = 'CLINICAL_V2' AND IsActive = 1 ORDER BY Id DESC;");
    }
}
