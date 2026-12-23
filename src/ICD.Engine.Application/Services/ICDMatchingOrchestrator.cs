using System.Diagnostics;
using ICD.Engine.Application.DTOs;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Application.Services;

/// <summary>
/// 主流程编排服务（V2.1 第 3.3 节）。
/// </summary>
public sealed class ICDMatchingOrchestrator : IICDMatchingOrchestrator
{
    private readonly IKnowledgeSnapshotProvider _snapshotProvider;
    private readonly IDiagnosisParserPipeline _parser;
    private readonly IStrategyRouter _strategyRouter;
    private readonly IMatchAuditRepository? _auditRepo;
    private readonly IClassificationRuleValidator? _ruleValidator;

    public ICDMatchingOrchestrator(
        IKnowledgeSnapshotProvider snapshotProvider,
        IDiagnosisParserPipeline parser,
        IStrategyRouter strategyRouter,
        IMatchAuditRepository? auditRepo = null)
        : this(snapshotProvider, parser, strategyRouter, auditRepo, ruleValidator: null)
    {
    }

    public ICDMatchingOrchestrator(
        IKnowledgeSnapshotProvider snapshotProvider,
        IDiagnosisParserPipeline parser,
        IStrategyRouter strategyRouter,
        IMatchAuditRepository? auditRepo,
        IClassificationRuleValidator? ruleValidator)
    {
        _snapshotProvider = snapshotProvider;
        _parser = parser;
        _strategyRouter = strategyRouter;
        _auditRepo = auditRepo;
        _ruleValidator = ruleValidator;
    }

    public async Task<DiagnosisParseResult> ParseOnlyAsync(string diagnosisText, PatientContextDto? context, CancellationToken ct)
    {
        if (!_snapshotProvider.IsLoaded)
            await _snapshotProvider.ReloadAsync(ct);
        return _parser.EnrichMentions(await _parser.ParseAsync(diagnosisText, context, _snapshotProvider.Current, ct));
    }

    public Task<MatchResponseDto?> GetMatchByIdAsync(Guid matchId, CancellationToken ct)
        => _auditRepo is null ? Task.FromResult<MatchResponseDto?>(null) : _auditRepo.GetAuditByIdAsync(matchId, ct);

    public async Task<BatchMatchResponseDto> MatchBatchAsync(BatchMatchRequestDto request, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var items = request.Items ?? Array.Empty<MatchRequestDto>();
        if (items.Count == 0)
            return new BatchMatchResponseDto(Array.Empty<MatchResponseDto>(), 0);

        if (!_snapshotProvider.IsLoaded)
            await _snapshotProvider.ReloadAsync(ct);

        using var throttle = new SemaphoreSlim(Math.Min(Environment.ProcessorCount * 2, 16));
        var tasks = items.Select(async item =>
        {
            await throttle.WaitAsync(ct);
            try
            {
                return await MatchAsync(item, ct);
            }
            finally
            {
                throttle.Release();
            }
        });

        var results = await Task.WhenAll(tasks);
        sw.Stop();
        return new BatchMatchResponseDto(results, sw.ElapsedMilliseconds);
    }

    public async Task<MatchResponseDto> MatchAsync(MatchRequestDto request, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        var options = request.Options ?? new MatchOptionsDto();

        if (string.IsNullOrWhiteSpace(request.DiagnosisText))
        {
            var emptyParse = new DiagnosisParseResult(string.Empty, string.Empty, Array.Empty<ParsedEntity>(), Array.Empty<ParsedTestEvidence>(), Array.Empty<ParsedRelation>(), new Dictionary<string, ClinicalAssertionStatus>(), Array.Empty<string>(), Array.Empty<string>(), new[] { "诊断文本不能为空" }, "Invalid", 0m);
            return new MatchResponseDto(Guid.NewGuid(), RequestMatchStatus.InvalidInput, string.Empty, string.Empty, "NONE", true, emptyParse, Array.Empty<CandidateGroupDto>(), Array.Empty<ClinicalCrossCheckAlertDto>(), Array.Empty<string>(), Array.Empty<string>(), new[] { "请输入有效诊断文本" }, new VersionTupleDto("NONE", "NONE", "NONE", "NONE", "2.1.0"), 0);
        }

        if (!_snapshotProvider.IsLoaded)
            await _snapshotProvider.ReloadAsync(ct);

        var snapshot = _snapshotProvider.Current;

        // 1. 结构化解析 (P1~P6)
        var parseResult = await _parser.ParseAsync(request.DiagnosisText, request.Context, snapshot, ct);

        var execResult = await ExecuteStrategiesAsync(parseResult, snapshot, options, ct);
        var retryAllowsTabularReview = true;
        if (execResult.CandidateGroups.Count == 0 &&
            string.Equals(execResult.StrategyCode, "COMMON_ICD", StringComparison.OrdinalIgnoreCase) &&
            TryGetContextProblemCore(parseResult.NormalizedText, out var core))
        {
            retryAllowsTabularReview = false;
            var coreParse = await _parser.ParseAsync(core, request.Context, snapshot, ct);
            if (!coreParse.Entities.Any(e => e.Status == ClinicalAssertionStatus.PresentNegative))
            {
                var retry = await ExecuteStrategiesAsync(coreParse, snapshot, options, ct);
                // Keep the original input and its parse; rerun only to obtain indexed candidates.
                // Accept or discard the entire retry so no candidate is promoted by filtering.
                if (string.Equals(retry.StrategyCode, "COMMON_ICD", StringComparison.OrdinalIgnoreCase) &&
                    retry.CandidateGroups.Any(g => g.DecisionStatus is not
                        (CandidateDecisionStatus.RejectedByRule or CandidateDecisionStatus.SemanticConflict)) &&
                    retry.CandidateGroups.All(g => IsContextProblemCategory(g.Category3Prefix)) &&
                    HasContextProblemLeafEvidence(core, retry.CandidateGroups[0]))
                    execResult = retry;
                else
                    retryAllowsTabularReview = VolumeOneTabularReview.IsWeakDiscardedRetry(retry, coreParse, snapshot);
            }
        }

        // 各专用策略共用范围占位复核，避免外因策略绕过普通策略提示。
        if (execResult.CandidateGroups.FirstOrDefault() is { IsIncomplete: true } range &&
            range.ClinicalV2Candidates.FirstOrDefault() is { MatchType: "ExactClinicalMatch" } clinical &&
            clinical.ClinicalCode.StartsWith(range.Category3Prefix + ".x", StringComparison.OrdinalIgnoreCase))
            execResult = execResult with { ManualReviewItems = [..execResult.ManualReviewItems,
                "国临全名含占位字符 x，未提供数字亚目，请核实外因所需补充信息。"] };
        if (execResult.CandidateGroups.FirstOrDefault() is { } topForQualifier &&
            parseResult.Entities.FirstOrDefault(e => e.Status == ClinicalAssertionStatus.PresentPositive &&
                ((e.Dimension == "IndexModifier" && e.NormalizedValue is "家族性" or "遗传性") ||
                 (e.Dimension == "FallbackModifier" && e.NormalizedValue is "内侧" or "外侧"))) is { } qualEnt &&
            !topForQualifier.ValidatedPaths.Any(vp =>
                vp.Path.ConsumedTokens.Contains(qualEnt.NormalizedValue, StringComparer.Ordinal) ||
                vp.Path.Nodes.Any(n => (n.OriginalDisplayNameZh ?? n.CleanNameZh).Contains(qualEnt.NormalizedValue[..2], StringComparison.Ordinal))))
            execResult = execResult with { ManualReviewItems = [..execResult.ManualReviewItems,
                $"诊断含限定词[{qualEnt.NormalizedValue}]，但当前首选索引路径未体现该限定，请人工核验是否需切换至更具体分支。"] };

        // This documentary review cannot compete with the normal strategies or run clinical drill-down.
        execResult = VolumeOneTabularReview.AddEvidenceIfEligible(execResult, parseResult, retryAllowsTabularReview,
            snapshot, _ruleValidator);

        // 3. 构造输出候选 DTO
        var rank = 1;
        var candidateDtos = execResult.CandidateGroups.Select(g =>
        {
            var hasDaggerStarPair = g.IsDaggerStar && !string.IsNullOrWhiteSpace(g.SecondaryCode);
            var cleanSecondary = g.SecondaryCode?.Trim().TrimEnd('*');
            var codeMatchKind = hasDaggerStarPair ? "DaggerStarPair" : "SingleCode";
            var daggerStarPair = hasDaggerStarPair
                ? new DaggerStarCodePairDto(
                    $"{g.SubcategoryCode}†",
                    $"{cleanSecondary}*",
                    $"{g.SubcategoryCode}† {cleanSecondary}*")
                : null;

            return new CandidateGroupDto(
                rank++,
                g.BucketRank,
                g.DecisionStatus,
                g.SubcategoryCode,
                g.SecondaryCode,
                g.IsDaggerStar,
                g.IsIncomplete,
                g.SupportingPathCount,
                g.ConditionWarnings,
                g.ExternalTableHints,
                g.ValidatedPaths.Select(vp => new PathEvidenceDto(
                    vp.Path.PathId,
                    vp.Path.LeadTerm,
                    vp.Path.Nodes.Select(n => n.SourceId).ToList(),
                    vp.Path.Nodes.Select(n => n.CleanNameZh).ToList(),
                    vp.SemanticStatus,
                    vp.Path.RedirectChain,
                    vp.Path.ConsumedTokens,
                    vp.Messages,
                    vp.Path.Nodes.Select(n => n.OriginalDisplayNameZh ?? n.CleanNameZh).ToList(),
                    vp.Path.PathChannel)).ToList(),
                g.RuleValidation,
                g.SpecificityReview,
                g.ClinicalV2Candidates,
                new ConfidenceVectorDto(
                    parseResult.ParseConfidence,
                    g.ValidatedPaths.Any(v => v.Path.PathChannel != VolumeOneTabularReview.Channel) ? 0.95m : 0m,
                    g.PathMatchConfidence,
                    g.ClinicalDrillDownConfidence),
                g.PrimaryComponentRole.ToString(),
                codeMatchKind,
                daggerStarPair,
                g.SuggestedRangeSubcategory);
        }).ToList();

        var reqStatus = DetermineRequestStatus(candidateDtos, execResult.CrossCheckAlerts, execResult.RedirectSemanticConflicts);
        // 待核实分支不参与排序，禁止把条件性星号编码当作已确认结果。
        var review = VolumeOneInfectionReview.Find(parseResult, request.Context, snapshot);
        if (review != null)
        {
            reqStatus = RequestMatchStatus.NeedReview;
            execResult = execResult with { ManualReviewItems = [..execResult.ManualReviewItems,
                $"第一卷 {review.PrimaryCode}「{review.Heading}」。第三卷 {string.Join("→", review.PathNames)} 尚需核实{string.Join("、", review.MissingConditions)}，暂不确认星号编码。"] };
        }
        var requiresReview = reqStatus != RequestMatchStatus.Success || execResult.ManualReviewItems.Count > 0;

        sw.Stop();
        var response = new MatchResponseDto(
            Guid.NewGuid(),
            reqStatus,
            parseResult.OriginalText,
            parseResult.NormalizedText,
            execResult.StrategyCode,
            requiresReview,
            _parser.EnrichMentions(parseResult),
            candidateDtos,
            execResult.CrossCheckAlerts,
            execResult.UnmappedModifiersInIndex,
            execResult.UnmappedModifiersFinal,
            execResult.ManualReviewItems,
            new VersionTupleDto(
                snapshot.CommonIndexVersionCode,
                snapshot.ClinicalV2VersionCode,
                snapshot.TermDictVersionCode,
                snapshot.RuleSetVersionCode,
                "2.1.0"),
            sw.ElapsedMilliseconds,
            execResult.RedirectSemanticConflicts, review);

        if (_auditRepo is not null)
        {
            await _auditRepo.SaveAuditAsync(response, ct);
        }

        return response;
    }

    private async Task<StrategyExecutionResult> ExecuteStrategiesAsync(
        DiagnosisParseResult parseResult, IcdKnowledgeSnapshot snapshot, MatchOptionsDto options, CancellationToken ct)
    {
        var strategies = _strategyRouter.ResolveOrderedStrategies(parseResult, snapshot, options);
        var hasIndexedReviewBlocker = false;
        // 仅有背景量值时保留解析和复核提示，跳过疾病检索以及外因兜底。
        StrategyExecutionResult? execResult = parseResult.DiseaseCategoryHint == "ContextOnly"
            ? new StrategyExecutionResult("CONTEXT_ONLY", [], [], [], [], parseResult.ParseWarnings)
            : null;
        foreach (var strategy in strategies)
        {
            if (execResult?.StrategyCode == "CONTEXT_ONLY") break;
            var candidateExec = await strategy.ExecuteAsync(parseResult, snapshot, options, ct);
            execResult = candidateExec;
            hasIndexedReviewBlocker |= VolumeOneTabularReview.HasBlockingEvidence(candidateExec);
            var hasUsableGroup = candidateExec.CandidateGroups.Any(g =>
                g.DecisionStatus is not (CandidateDecisionStatus.RejectedByRule or CandidateDecisionStatus.SemanticConflict));
            if (hasUsableGroup)
                break;
        }

        if (execResult is null)
        {
            var fallback = _strategyRouter.Route(parseResult, options);
            execResult = await fallback.ExecuteAsync(parseResult, snapshot, options, ct);
            hasIndexedReviewBlocker |= VolumeOneTabularReview.HasBlockingEvidence(execResult);
        }

        // 若 COMMON_ICD 完全无候选，且外因树可用，尝试外因策略高置信兜底（绝不影响已有结果的普通疾病）
        if (execResult.CandidateGroups.Count == 0 &&
            string.Equals(execResult.StrategyCode, "COMMON_ICD", StringComparison.OrdinalIgnoreCase) &&
            snapshot.ExternalCauseSnapshot is not null &&
            _strategyRouter is IStrategyFallbackLookup fallbackLookup &&
            fallbackLookup.TryGetStrategy("EXTERNAL_CAUSE", out var extFallback) &&
            extFallback is not null)
        {
            var extRes = await extFallback.ExecuteAsync(parseResult, snapshot, options, ct);
            hasIndexedReviewBlocker |= VolumeOneTabularReview.HasBlockingEvidence(extRes);
            if (extRes.CandidateGroups.Any(g => g.BucketRank == 1 && g.PathMatchConfidence >= 0.78m))
            {
                execResult = extRes;
            }
        }

        return hasIndexedReviewBlocker && !execResult.HasIndexedReviewBlocker
            ? execResult with { HasIndexedReviewBlocker = true }
            : execResult;
    }

    private static bool TryGetContextProblemCore(string text, out string core)
    {
        const string shortSuffix = "有关的问题";
        const string longSuffix = "有关,具有潜在健康问题";
        core = string.Empty;
        if (!text.StartsWith('与'))
            return false;

        var suffix = text.EndsWith(longSuffix, StringComparison.Ordinal) ? longSuffix :
            text.EndsWith(shortSuffix, StringComparison.Ordinal) ? shortSuffix : null;
        if (suffix is null || text.Length <= 1 + suffix.Length)
            return false;

        var value = text[1..^suffix.Length].Trim();
        if (value.Length == 0 || value.IndexOfAny([',', ';', '、', '。', '+', '\r', '\n']) >= 0 ||
            value.Contains(shortSuffix, StringComparison.Ordinal) ||
            value[^1] is '不' or '没' or '未' or '无' or '非')
            return false;

        core = value;
        return true;
    }


    // A shared ancestor found by inverted lookup does not establish a specific event.
    // This guard applies only to newly recovered, conditional "other" cases.
    private static bool HasContextProblemLeafEvidence(string core, SubcategoryCandidateGroup top)
    {
        if (top.DecisionStatus != CandidateDecisionStatus.ConditionalCandidate ||
            !core.Contains("其他", StringComparison.Ordinal))
            return true;

        return top.ValidatedPaths.Any(path =>
            path.SemanticStatus is PathSemanticStatus.Valid or PathSemanticStatus.Conditional &&
            (!string.Equals(path.Path.PathChannel, "InvertedFallback", StringComparison.Ordinal) ||
             (path.Path.Nodes.LastOrDefault()?.CleanNameZh.Trim() is { Length: >= 2 } leaf &&
              leaf is not ("其他" or "其它" or "特指" or "未特指" or "事件" or "问题") &&
              core.Contains(leaf, StringComparison.Ordinal))));
    }

    // Scope guard only: the existing index still supplies the actual ICD code.
    private static bool IsContextProblemCategory(string category) =>
        category is ['Z', >= '0' and <= '9', >= '0' and <= '9'] &&
        ((category[1] - '0') * 10 + category[2] - '0') is >= 56 and <= 62;


    private static RequestMatchStatus DetermineRequestStatus(
        IReadOnlyList<CandidateGroupDto> candidates,
        IReadOnlyList<ClinicalCrossCheckAlertDto> alerts,
        IReadOnlyList<RedirectSemanticConflictDto>? redirectConflicts)
    {
        var active = candidates.Where(c => c.DecisionStatus != CandidateDecisionStatus.RejectedByRule).ToList();
        if (active.Count == 0) return RequestMatchStatus.NoMatch;

        var top = active[0];
        if (top.DecisionStatus == CandidateDecisionStatus.RulePending)
            return RequestMatchStatus.RulePending;

        if (top.DecisionStatus is CandidateDecisionStatus.ConditionalCandidate
            or CandidateDecisionStatus.SemanticConflict
            or CandidateDecisionStatus.UnmappedModifierPending
            || top.RuleValidation.Status == RuleValidationStatus.ManualReviewRequired
            || alerts.Count > 0
            || (redirectConflicts is { Count: > 0 }))
        {
            return RequestMatchStatus.NeedReview;
        }

        if (top.DecisionStatus == CandidateDecisionStatus.MultipleCodeCandidates ||
            active.Count(c => c.BucketRank == 1) > 1)
        {
            return RequestMatchStatus.Ambiguous;
        }

        if (top.DecisionStatus == CandidateDecisionStatus.PartialPathMatch)
            return RequestMatchStatus.Partial;

        return RequestMatchStatus.Success;
    }
}
