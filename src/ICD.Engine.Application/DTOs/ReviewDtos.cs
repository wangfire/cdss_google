using ICD.Engine.Application.Models;

namespace ICD.Engine.Application.DTOs;

public sealed record ManualReviewRequestDto(
    Guid MatchAuditId,
    string ReviewAction,
    string? BeforeSubcatCode,
    string? AfterSubcatCode,
    string? BeforeClinicalCode,
    string? AfterClinicalCode,
    string? AffectedSourceIds,
    string ReviewerName,
    string Rationale,
    bool UsedForCorpusExport = false);

public sealed record ManualReviewResultDto
{
    public long Id { get; init; }
    public Guid MatchAuditId { get; init; }
    public string ReviewAction { get; init; } = string.Empty;
    public string? BeforeSubcatCode { get; init; }
    public string? AfterSubcatCode { get; init; }
    public string? BeforeClinicalCode { get; init; }
    public string? AfterClinicalCode { get; init; }
    public string? AffectedSourceIds { get; init; }
    public string ReviewerName { get; init; } = string.Empty;
    public string Rationale { get; init; } = string.Empty;
    public DateTime ReviewedAt { get; init; }
    public bool UsedForCorpusExport { get; init; }
}

public sealed record BatchMatchRequestDto(IReadOnlyList<MatchRequestDto> Items);

public sealed record BatchMatchResponseDto(
    IReadOnlyList<MatchResponseDto> Results,
    long TotalDurationMs);
