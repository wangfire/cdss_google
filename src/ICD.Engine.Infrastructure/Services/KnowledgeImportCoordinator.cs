using Dapper;
using ICD.Engine.Application.DTOs;
using ICD.Engine.Application.Interfaces;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace ICD.Engine.Infrastructure.Services;

public sealed class KnowledgeImportCoordinator : IKnowledgeImportCoordinator
{
    private readonly ICommonIndexImporter _commonImporter;
    private readonly IClinicalV2Importer _clinicalImporter;
    private readonly string _connectionString;

    public KnowledgeImportCoordinator(
        ICommonIndexImporter commonImporter,
        IClinicalV2Importer clinicalImporter,
        IConfiguration configuration)
    {
        _commonImporter = commonImporter;
        _clinicalImporter = clinicalImporter;
        _connectionString = configuration.GetConnectionString("IcdEngineDb")
            ?? Environment.GetEnvironmentVariable("ICD_ENGINE_DB_CONNECTION")
            ?? throw new InvalidOperationException("Database connection string 'IcdEngineDb' is not configured.");
    }

    public Task<ImportSummaryDto> ImportCommonIndexAsync(
        string excelFilePath, string versionCode, string importedBy, string? coldStartDraftOutputPath, CancellationToken ct)
        => _commonImporter.ImportAsync(excelFilePath, versionCode, importedBy, coldStartDraftOutputPath, ct);

    public Task<ImportSummaryDto> ImportClinicalV2Async(
        string excelFilePath, string versionCode, string importedBy, CancellationToken ct)
        => _clinicalImporter.ImportAsync(excelFilePath, versionCode, importedBy, ct);

    public async Task ActivateDatasetAsync(long datasetVersionId, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);
        await using var tx = (SqlTransaction)await conn.BeginTransactionAsync(ct);

        try
        {
            var meta = await conn.QuerySingleOrDefaultAsync<(string DatasetType, string ImportStatus)?>(
                "SELECT DatasetType, ImportStatus FROM dbo.IcdDatasetVersion WHERE Id = @Id;",
                new { Id = datasetVersionId }, tx);

            if (meta is null)
                throw new KeyNotFoundException($"DatasetVersionId={datasetVersionId} not found.");
            if (meta.Value.ImportStatus == "Failed")
                throw new InvalidOperationException($"DatasetVersionId={datasetVersionId} failed quality checks and cannot be activated.");

            await conn.ExecuteAsync(
                "UPDATE dbo.IcdDatasetVersion SET IsActive = 0, ImportStatus = CASE WHEN ImportStatus='Active' THEN 'Archived' ELSE ImportStatus END WHERE DatasetType = @Type AND IsActive = 1;",
                new { Type = meta.Value.DatasetType }, tx);

            await conn.ExecuteAsync(
                "UPDATE dbo.IcdDatasetVersion SET IsActive = 1, ImportStatus = 'Active', ActivatedAt = SYSUTCDATETIME() WHERE Id = @Id;",
                new { Id = datasetVersionId }, tx);

            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(ct);
            throw;
        }
    }
}
