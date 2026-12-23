using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Matching;

internal static class SpecializedStrategyHelper
{
    public sealed record SpecializedMatchHit(
        string SubcategoryCode,
        string LeadTerm,
        List<PathNodeStep> Nodes,
        List<string> ConsumedTokens,
        List<string> ExternalHints,
        string PathChannel,
        decimal Confidence,
        CandidateDecisionStatus DecisionStatus,
        bool IsSpecialized = true);

    public static (string Cat3, string Subcategory, bool IsIncomplete) ParseCodePrefixes(string rawCode)
    {
        var clean = (rawCode ?? string.Empty).Trim().Replace(".-", "", StringComparison.Ordinal).TrimEnd('-', '.', ' ', '†', '*');
        if (clean.Length < 3)
            return (clean, clean, true);

        var cat3 = clean[..3].ToUpperInvariant();
        var dotIdx = clean.IndexOf('.');
        if (dotIdx == 3 && clean.Length >= 5)
        {
            return (cat3, $"{cat3}.{clean[4]}", false);
        }
        return (cat3, cat3, true);
    }

    public static StrategyExecutionResult FinalizeCandidates(
        string strategyCode,
        IReadOnlyList<SpecializedMatchHit> hits,
        DiagnosisParseResult parseResult,
        IcdKnowledgeSnapshot snapshot,
        MatchOptionsDto options,
        IClassificationRuleValidator ruleValidator,
        IClinicalCodeDrillDownService clinicalDrillDown,
        ICandidateRanker ranker)
    {
        if (hits.Count == 0)
        {
            return new StrategyExecutionResult(
                strategyCode,
                Array.Empty<SubcategoryCandidateGroup>(),
                Array.Empty<ClinicalCrossCheckAlertDto>(),
                parseResult.UnmappedModifiers,
                parseResult.UnmappedModifiers,
                Array.Empty<string>());
        }

        var groups = new List<SubcategoryCandidateGroup>();
        foreach (var grp in hits.GroupBy(h => h.SubcategoryCode, StringComparer.OrdinalIgnoreCase))
        {
            var list = grp.ToList();
            var best = list.OrderByDescending(x => x.Confidence).First();
            var (cat3, subcat, isIncomplete) = ParseCodePrefixes(best.SubcategoryCode);
            var validatedPaths = list.Select((h, idx) =>
            {
                var p = new IndexMatchPath(
                    $"{strategyCode}-{subcat}-{idx + 1}",
                    h.LeadTerm,
                    h.Nodes,
                    Array.Empty<RedirectStepDto>(),
                    h.ExternalHints,
                    subcat,
                    null,
                    false,
                    isIncomplete,
                    cat3,
                    h.ConsumedTokens,
                    Array.Empty<string>(),
                    h.IsSpecialized,
                    h.DecisionStatus == CandidateDecisionStatus.ConditionalCandidate
                        ? PathSemanticStatus.Conditional
                        : PathSemanticStatus.Valid,
                    h.PathChannel);

                return new PathSemanticValidation(
                    p,
                    p.InitialSemanticStatus,
                    h.ExternalHints,
                    null,
                    Math.Max(1, h.ConsumedTokens.Count),
                    true);
            }).ToList();

            var extHints = list.SelectMany(x => x.ExternalHints).Distinct(StringComparer.Ordinal).ToList();
            var decision = list.Count > 1 && best.DecisionStatus == CandidateDecisionStatus.ExactPathMatch
                ? CandidateDecisionStatus.MultiPathSameCode
                : best.DecisionStatus;

            groups.Add(new SubcategoryCandidateGroup(
                subcat,
                null,
                false,
                isIncomplete,
                cat3,
                decision,
                validatedPaths,
                Array.Empty<string>(),
                extHints,
                new RuleValidationResultDto(RuleValidationStatus.Passed, Array.Empty<string>(), Array.Empty<string>()),
                new SpecificityReviewDto(false, "NOT_REQUIRED", null, null),
                Array.Empty<ClinicalV2CandidateDto>(),
                0,
                best.IsSpecialized,
                Math.Max(1, best.ConsumedTokens.Count),
                list.Count,
                best.Confidence,
                0m,
                DiagnosisComponentRole.PrimaryDisease));
        }

        var ruled = ruleValidator.ValidateAndEnrich(groups, parseResult, snapshot, options.RequireRuleValidation);
        var (drilled, alerts, finalUnmapped) = clinicalDrillDown.DrillDown(
            ruled, parseResult, snapshot, options.EnableClinicalV2DrillDown, options.EnableClinicalCrossCheckAlert);
        var ranked = ranker.Rank(drilled, options.IncludeRejected);

        var consumed = ranked
            .SelectMany(g => g.ValidatedPaths)
            .SelectMany(v => v.Path.ConsumedTokens)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

        var unmappedFinal = finalUnmapped.Where(u => !consumed.Contains(u)).ToList();
        var reviewItems = new List<string>();
        foreach (var g in ranked)
        {
            foreach (var h in g.ExternalTableHints)
                reviewItems.Add($"[{g.SubcategoryCode}] {h}");
        }

        return new StrategyExecutionResult(
            strategyCode,
            ranked,
            alerts,
            parseResult.UnmappedModifiers.Where(u => !consumed.Contains(u)).ToList(),
            unmappedFinal,
            reviewItems.Distinct(StringComparer.Ordinal).ToList());
    }

    public static List<string> ExtractHanBigrams(string text)
    {
        var list = new List<string>();
        var prev = '\0';
        foreach (var ch in text)
        {
            if (ch >= '\u4e00' && ch <= '\u9fff')
            {
                if (prev != '\0')
                {
                    var bg = new string(new[] { prev, ch });
                    if (!list.Contains(bg, StringComparer.Ordinal))
                        list.Add(bg);
                }
                prev = ch;
            }
            else if (ch is '-' or '－' or '·')
            {
            }
            else
            {
                prev = '\0';
            }
        }
        return list;
    }

    public static HashSet<char> ExtractHanChars(string text)
    {
        var set = new HashSet<char>();
        foreach (var ch in text)
        {
            if (ch >= '\u4e00' && ch <= '\u9fff')
                set.Add(ch);
        }
        return set;
    }
}
