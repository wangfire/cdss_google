using System.Text.Encodings.Web;
using System.Text.Json;
using Dapper;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Configuration;

namespace ICD.Engine.Infrastructure.Services;

public sealed class SqlMatchAuditRepository : IMatchAuditRepository
{
    private static readonly JsonSerializerOptions JsonOpts = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private readonly string _connectionString;

    public SqlMatchAuditRepository(IConfiguration configuration)
    {
        _connectionString = configuration.GetConnectionString("IcdEngineDb")
            ?? Environment.GetEnvironmentVariable("ICD_ENGINE_DB_CONNECTION")
            ?? throw new InvalidOperationException("Database connection string 'IcdEngineDb' is not configured.");
    }

    public async Task SaveAuditAsync(MatchResponseDto response, CancellationToken ct)
    {
        var primary = response.CandidateGroups.FirstOrDefault();
        var primaryClin = primary?.ClinicalV2Candidates.FirstOrDefault()?.ClinicalCode;

        await using var conn = new SqlConnection(_connectionString);
        await conn.ExecuteAsync(new CommandDefinition(@"
            INSERT INTO dbo.MatchAuditRecord (
                Id, RequestTraceId, OriginalDiagnosis, NormalizedDiagnosis, StrategyCode, RequestStatus,
                IndexDatasetVersion, ClinicalDatasetVersion, TermDictVersion, RuleSetVersion, EngineVersion,
                ParsedDiagnosisJson, CandidatePathsJson, RuleEvaluationJson, FinalResponseJson,
                PrimarySelectedSubcat, PrimarySelectedClinical, RequiresManualReview, DurationMs
            ) VALUES (
                @Id, @TraceId, @Original, @Normalized, @Strategy, @Status,
                @IdxVer, @ClinVer, @TermVer, @RuleVer, @EngineVer,
                @ParsedJson, @PathsJson, @RuleJson, @RespJson,
                @Subcat, @ClinCode, @ManualReview, @DurationMs
            );",
            new
            {
                Id = response.MatchId,
                TraceId = response.MatchId.ToString("N"),
                Original = response.Input,
                Normalized = response.NormalizedInput,
                Strategy = response.StrategyCode,
                Status = response.RequestStatus.ToString(),
                IdxVer = response.Versions.IndexDataset,
                ClinVer = response.Versions.ClinicalV2Dataset,
                TermVer = response.Versions.TermDict,
                RuleVer = response.Versions.RuleSet,
                EngineVer = response.Versions.Engine,
                ParsedJson = JsonSerializer.Serialize(response.ParsedDiagnosis, JsonOpts),
                PathsJson = JsonSerializer.Serialize(response.CandidateGroups.Select(g => g.PathEvidence), JsonOpts),
                RuleJson = JsonSerializer.Serialize(response.CandidateGroups.Select(g => g.RuleValidation), JsonOpts),
                RespJson = JsonSerializer.Serialize(response, JsonOpts),
                Subcat = primary?.SubcategoryCode,
                ClinCode = primaryClin,
                ManualReview = response.RequiresManualReview,
                DurationMs = (int)response.DurationMs
            }, cancellationToken: ct));
    }

    public async Task<MatchResponseDto?> GetAuditByIdAsync(Guid matchId, CancellationToken ct)
    {
        await using var conn = new SqlConnection(_connectionString);
        var json = await conn.ExecuteScalarAsync<string?>(
            new CommandDefinition("SELECT FinalResponseJson FROM dbo.MatchAuditRecord WHERE Id = @Id;", new { Id = matchId }, cancellationToken: ct));
        if (string.IsNullOrWhiteSpace(json)) return null;
        return JsonSerializer.Deserialize<MatchResponseDto>(json, JsonOpts);
    }
}
