using Dapper;
using ICD.Engine.Application.DTOs;
using ICD.Engine.Application.Interfaces;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace ICD.Engine.Infrastructure.Services;

public sealed class ManualReviewService : IManualReviewService
{
    private readonly string _connectionString;

    public ManualReviewService(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("IcdEngineDb")
            ?? Environment.GetEnvironmentVariable("ICD_ENGINE_DB_CONNECTION")
            ?? throw new InvalidOperationException("Database connection string 'IcdEngineDb' is not configured.");
    }

    public async Task<ManualReviewResultDto> SubmitReviewAsync(ManualReviewRequestDto request, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(request.ReviewAction))
            throw new ArgumentException("ReviewAction is required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.ReviewerName))
            throw new ArgumentException("ReviewerName is required.", nameof(request));
        if (string.IsNullOrWhiteSpace(request.Rationale))
            throw new ArgumentException("Rationale is required.", nameof(request));

        await using var conn = new SqlConnection(_connectionString);
        await conn.OpenAsync(ct);

        var auditExists = await conn.ExecuteScalarAsync<int>(
            new CommandDefinition("SELECT COUNT(1) FROM dbo.MatchAuditRecord WHERE Id = @Id;", new { Id = request.MatchAuditId }, cancellationToken: ct));

        if (auditExists == 0)
            throw new KeyNotFoundException($"MatchAuditRecord Id={request.MatchAuditId} not found.");

        var inserted = await conn.QuerySingleAsync<ManualReviewResultDto>(new CommandDefinition(@"
            INSERT INTO dbo.ManualReviewRecord (
                MatchAuditId, ReviewAction, BeforeSubcatCode, AfterSubcatCode,
                BeforeClinicalCode, AfterClinicalCode, AffectedSourceIds,
                ReviewerName, Rationale, UsedForCorpusExport
            )
            OUTPUT INSERTED.Id, INSERTED.MatchAuditId, INSERTED.ReviewAction,
                   INSERTED.BeforeSubcatCode, INSERTED.AfterSubcatCode,
                   INSERTED.BeforeClinicalCode, INSERTED.AfterClinicalCode,
                   INSERTED.AffectedSourceIds, INSERTED.ReviewerName,
                   INSERTED.Rationale, INSERTED.ReviewedAt, INSERTED.UsedForCorpusExport
            VALUES (
                @MatchAuditId, @ReviewAction, @BeforeSubcatCode, @AfterSubcatCode,
                @BeforeClinicalCode, @AfterClinicalCode, @AffectedSourceIds,
                @ReviewerName, @Rationale, @UsedForCorpusExport
            );",
            new
            {
                request.MatchAuditId,
                request.ReviewAction,
                request.BeforeSubcatCode,
                request.AfterSubcatCode,
                request.BeforeClinicalCode,
                request.AfterClinicalCode,
                request.AffectedSourceIds,
                request.ReviewerName,
                request.Rationale,
                request.UsedForCorpusExport
            }, cancellationToken: ct));

        return inserted;
    }

    public async Task<IReadOnlyList<ManualReviewResultDto>> GetReviewsByAuditIdAsync(Guid matchAuditId, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        var list = await conn.QueryAsync<ManualReviewResultDto>(new CommandDefinition(@"
            SELECT Id, MatchAuditId, ReviewAction, BeforeSubcatCode, AfterSubcatCode,
                   BeforeClinicalCode, AfterClinicalCode, AffectedSourceIds,
                   ReviewerName, Rationale, ReviewedAt, UsedForCorpusExport
            FROM dbo.ManualReviewRecord
            WHERE MatchAuditId = @MatchAuditId
            ORDER BY ReviewedAt DESC, Id DESC;",
            new { MatchAuditId = matchAuditId }, cancellationToken: ct));
        return list.ToList();
    }
}
