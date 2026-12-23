using ICD.Engine.Application.DTOs;
using ICD.Engine.Application.Models;
using ICD.Engine.Application.Options;

namespace ICD.Engine.Application.Interfaces;

public interface IKnowledgeSnapshotProvider
{
    IcdKnowledgeSnapshot Current { get; }
    bool IsLoaded { get; }
    Task ReloadAsync(CancellationToken ct);
}

public interface IDiagnosisParserPipeline
{
    // 补充供复核的原文提及，不能单独用作排序、关系和诊断定性的证据。
    DiagnosisParseResult EnrichMentions(DiagnosisParseResult result) => result;

    Task<DiagnosisParseResult> ParseAsync(
        string diagnosisText,
        PatientContextDto? context,
        IcdKnowledgeSnapshot snapshot,
        CancellationToken ct);
}

public interface IStrategyRouter
{
    IMatchingStrategy Route(DiagnosisParseResult parseResult, MatchOptionsDto options);

    IReadOnlyList<IMatchingStrategy> ResolveOrderedStrategies(
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        MatchOptionsDto options)
        => new[] { Route(parseResult, options) };
}

public interface IStrategyFallbackLookup
{
    bool TryGetStrategy(string strategyCode, out IMatchingStrategy? strategy);
}

public interface IMatchingStrategy
{
    string StrategyCode { get; }
    Task<StrategyExecutionResult> ExecuteAsync(
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        MatchOptionsDto options,
        CancellationToken ct);
}

public interface ILeadTermGenerator
{
    IReadOnlyList<LeadTermCandidate> Generate(
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        int maxCandidates);
}

public interface IIndexTreeMatcher
{
    IReadOnlyList<IndexMatchPath> SearchAndExpand(
        IReadOnlyList<LeadTermCandidate> leadTerms,
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        MatchingLimitsOptions limits);
}

public interface IPathSemanticValidator
{
    IReadOnlyList<PathSemanticValidation> ValidateAll(
        IReadOnlyList<IndexMatchPath> paths,
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot);
}

public interface IClassificationRuleValidator
{
    IReadOnlyList<SubcategoryCandidateGroup> ValidateAndEnrich(
        IReadOnlyList<SubcategoryCandidateGroup> groups,
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        bool requireRuleValidation);
}

public interface IClinicalCodeDrillDownService
{
    (IReadOnlyList<SubcategoryCandidateGroup> EnrichedGroups,
     IReadOnlyList<ClinicalCrossCheckAlertDto> CrossCheckAlerts,
     IReadOnlyList<string> FinalUnmappedModifiers) DrillDown(
        IReadOnlyList<SubcategoryCandidateGroup> validatedGroups,
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        bool enableDrillDown,
        bool enableCrossCheckAlert);
}

public interface ICandidateRanker
{
    IReadOnlyList<SubcategoryCandidateGroup> Rank(IReadOnlyList<SubcategoryCandidateGroup> groups, bool includeRejected);
}

public interface IMatchAuditRepository
{
    Task SaveAuditAsync(MatchResponseDto response, CancellationToken ct);
    Task<MatchResponseDto?> GetAuditByIdAsync(Guid matchId, CancellationToken ct);
}

public interface IManualReviewService
{
    Task<ManualReviewResultDto> SubmitReviewAsync(ManualReviewRequestDto request, CancellationToken ct);
    Task<IReadOnlyList<ManualReviewResultDto>> GetReviewsByAuditIdAsync(Guid matchAuditId, CancellationToken ct);
}

public interface IICDMatchingOrchestrator
{
    Task<MatchResponseDto> MatchAsync(MatchRequestDto request, CancellationToken ct);
    Task<BatchMatchResponseDto> MatchBatchAsync(BatchMatchRequestDto request, CancellationToken ct);
    Task<DiagnosisParseResult> ParseOnlyAsync(string diagnosisText, PatientContextDto? context, CancellationToken ct);
    Task<MatchResponseDto?> GetMatchByIdAsync(Guid matchId, CancellationToken ct);
}
