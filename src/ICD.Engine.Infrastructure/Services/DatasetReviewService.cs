using Dapper;
using ICD.Engine.Application.DTOs;
using ICD.Engine.Application.Interfaces;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace ICD.Engine.Infrastructure.Services;

public sealed class DatasetReviewService : IDatasetReviewService
{
    private readonly string _connectionString;

    public DatasetReviewService(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("IcdEngineDb")
            ?? Environment.GetEnvironmentVariable("ICD_ENGINE_DB_CONNECTION")
            ?? throw new InvalidOperationException("Database connection string 'IcdEngineDb' is not configured.");
    }

    public async Task<RedirectEdgeDto> ReviewRedirectEdgeAsync(long edgeId, RedirectEdgeReviewRequest request, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        var updated = await conn.QuerySingleOrDefaultAsync<RedirectEdgeDto>(@"
            UPDATE dbo.IcdIndexRedirectEdge
            SET TargetSourceId = COALESCE(@TargetSourceId, TargetSourceId),
                ResolutionStatus = CASE WHEN @TargetSourceId IS NOT NULL THEN 'Resolved' ELSE ResolutionStatus END,
                ReviewStatus = @ReviewStatus,
                ReviewedBy = @ReviewerName,
                ReviewedAt = SYSUTCDATETIME(),
                Notes = @Notes
            OUTPUT INSERTED.Id, INSERTED.SourceId, INSERTED.EdgeSeq, INSERTED.RedirectType, INSERTED.RawTargetText,
                   INSERTED.TargetKind, INSERTED.TargetSourceId, INSERTED.TargetExternalTable,
                   INSERTED.ResolutionStatus, INSERTED.CandidateTargetIdsJson, INSERTED.ReviewStatus
            WHERE Id = @EdgeId;",
            new { EdgeId = edgeId, request.TargetSourceId, request.ReviewStatus, request.ReviewerName, request.Notes });

        return updated ?? throw new KeyNotFoundException($"RedirectEdge Id={edgeId} not found.");
    }

    public async Task<SemanticTagDto> ReviewSemanticTagAsync(long datasetVersionId, SemanticTagReviewRequest request, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        var tag = await conn.QuerySingleAsync<SemanticTagDto>(@"
            MERGE dbo.IcdIndexNodeSemanticTag AS target
            USING (SELECT @VerId AS DatasetVersionId, @SourceId AS SourceId, @TagCategory AS TagCategory, @TagValue AS TagValue) AS src
            ON target.DatasetVersionId = src.DatasetVersionId
               AND target.SourceId = src.SourceId
               AND target.TagCategory = src.TagCategory
               AND target.TagValue = src.TagValue
            WHEN MATCHED THEN
                UPDATE SET ReviewStatus = @ReviewStatus,
                           ReviewedBy = @ReviewerName,
                           ReviewedAt = SYSUTCDATETIME(),
                           EvidenceText = COALESCE(@EvidenceText, target.EvidenceText)
            WHEN NOT MATCHED THEN
                INSERT (DatasetVersionId, SourceId, TagCategory, TagValue, TriggerSource, EvidenceText, Confidence, ReviewStatus, ReviewedBy, ReviewedAt)
                VALUES (@VerId, @SourceId, @TagCategory, @TagValue, 'ManualReview', COALESCE(@EvidenceText, N'人工审核新增'), 1.000, @ReviewStatus, @ReviewerName, SYSUTCDATETIME())
            OUTPUT INSERTED.Id, INSERTED.SourceId, INSERTED.TagCategory, INSERTED.TagValue,
                   INSERTED.TriggerSource, INSERTED.EvidenceText, INSERTED.Confidence, INSERTED.ReviewStatus;",
            new
            {
                VerId = datasetVersionId,
                request.SourceId,
                request.TagCategory,
                request.TagValue,
                request.ReviewStatus,
                request.ReviewerName,
                request.EvidenceText
            });

        return tag;
    }
}
