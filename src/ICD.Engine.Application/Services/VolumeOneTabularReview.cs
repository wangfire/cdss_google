using System.Collections.Frozen;
using System.Globalization;
using System.Text;
using System.Text.Json;
using ICD.Engine.Application.Interfaces;
using ICD.Engine.Application.Models;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Application.Services;

/// <summary>Independent first-volume evidence for the exact approved context-title pilot.</summary>
public static class VolumeOneTabularReview
{
    public const string Channel = "VolumeOneTabularReview";
    private const string ResourceName = "VolumeOneTabularTitles.tsv";
    private const string Schema = "ICD-10 Volume I tabular titles v1";
    // The reviewed export has an explicit workbook version, independent of benchmark labels.
    private const string ApprovedSource = "ICD第一卷标准诊断 (stuz刘审).xlsx";
    private const string ApprovedSha256 = "e45f8f80260cc6ee58668f6b96d4cf5d845e798c8366f31da7eab0763922caec";
    private const int ApprovedHeadingCount = 65;
    private const string Tail = "具有潜在健康问题";
    private const string ReviewWarning = "仅第一卷分类表标题证据，需人工核验规则及国临细分；未匹配第三卷索引路径。";

    internal sealed record Heading(string Code, string Title, int Row, string Source, string Sha256);
    private static readonly Lazy<FrozenDictionary<string, Heading>> Headings = new(LoadEmbeddedHeadings);

    internal static StrategyExecutionResult AddEvidenceIfEligible(
        StrategyExecutionResult result, DiagnosisParseResult parsed, bool retryAllowsTabularReview,
        IcdKnowledgeSnapshot snapshot, IClassificationRuleValidator? ruleValidator)
    {
        if (ruleValidator == null || !retryAllowsTabularReview || result.StrategyCode != "COMMON_ICD" ||
            result.CandidateGroups.Count != 0 || result.ManualReviewItems.Count != 0 ||
            HasBlockingEvidence(result) || parsed.ParseWarnings.Count != 0 || parsed.Ambiguities.Count != 0 ||
            parsed.Entities.Any(entity => entity.Status != ClinicalAssertionStatus.PresentPositive))
            return result;

        // Compare the original literal heading, not parser segmentation or the abbreviated column C.
        // Only the single comma immediately before the known national edition trailer may vary.
        var text = parsed.OriginalText;
        if (!text.EndsWith(Tail, StringComparison.Ordinal) || text.Length <= Tail.Length + 1 ||
            text[^(Tail.Length + 1)] is not ('，' or ',') ||
            !Headings.Value.TryGetValue(text[..^(Tail.Length + 1)], out var heading))
            return result;

        var source = $"第一卷分类表《{heading.Source}》 ZZZ!B{heading.Row} / A{heading.Row}，SHA-256 {heading.Sha256}";
        var path = new IndexMatchPath($"V1-title-{heading.Row}", heading.Title, [], [], [],
            heading.Code, null, false, false, heading.Code[..3], [], [ReviewWarning], false,
            PathSemanticStatus.Conditional, Channel);
        var group = new SubcategoryCandidateGroup(heading.Code, null, false, false, heading.Code[..3],
            CandidateDecisionStatus.ConditionalCandidate,
            [new PathSemanticValidation(path, PathSemanticStatus.Conditional, [source, ReviewWarning])],
            [ReviewWarning], [], new(RuleValidationStatus.ManualReviewRequired, [], [ReviewWarning]),
            new(false, "NONE", null, null), [], 3, false, 0, 0, 0m, 0m);
        if (!CanOfferForReview(ruleValidator, group, parsed, snapshot))
            return result;

        return result with
        {
            CandidateGroups = [group],
            ManualReviewItems = [$"{source}：{ReviewWarning}"]
        };
    }

    private static bool CanOfferForReview(IClassificationRuleValidator ruleValidator,
        SubcategoryCandidateGroup group, DiagnosisParseResult parsed, IcdKnowledgeSnapshot snapshot)
    {
        try
        {
            // Evaluate only this new code, with original evidence. The rules may stop this review,
            // but their output is never promoted, used for recoding, or sent to clinical drill-down.
            var reviewed = ruleValidator.ValidateAndEnrich([group], parsed, snapshot, requireRuleValidation: true);
            return reviewed.Count == 1 && reviewed[0] is { SecondaryCode: null, IsDaggerStar: false, IsIncomplete: false } checkedGroup &&
                checkedGroup.SubcategoryCode == group.SubcategoryCode && !HasRuleVeto(checkedGroup);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            // A malformed or unavailable applicable rule does not authorize emitting the new candidate.
            return false;
        }
    }

    internal static bool HasBlockingEvidence(StrategyExecutionResult result) =>
        result.HasIndexedReviewBlocker || result.CrossCheckAlerts.Count != 0 ||
        result.RedirectSemanticConflicts is { Count: > 0 } ||
        result.CandidateGroups.Any(group => HasRuleVeto(group) ||
            group.RuleValidation.Status == RuleValidationStatus.ManualReviewRequired);

    private static bool HasRuleVeto(SubcategoryCandidateGroup group) =>
        group.DecisionStatus is CandidateDecisionStatus.RejectedByRule
            or CandidateDecisionStatus.SemanticConflict or CandidateDecisionStatus.RulePending ||
        group.RuleValidation.Status is RuleValidationStatus.Failed or RuleValidationStatus.RulePending;

    internal static bool IsWeakDiscardedRetry(StrategyExecutionResult retry, DiagnosisParseResult core,
        IcdKnowledgeSnapshot snapshot) =>
        retry.StrategyCode == "COMMON_ICD" && !HasBlockingEvidence(retry) &&
        core.Ambiguities.Count == 0 && core.ParseWarnings.Count == 0 &&
        core.Entities.All(entity => entity.Status == ClinicalAssertionStatus.PresentPositive) &&
        (retry.CandidateGroups.Count != 0 || retry.ManualReviewItems.Count == 0) &&
        retry.CandidateGroups.All(group => group.DecisionStatus == CandidateDecisionStatus.ConditionalCandidate &&
            group.ValidatedPaths.Count != 0 && group.ValidatedPaths.All(validation =>
                validation.SemanticStatus == PathSemanticStatus.Conditional &&
                validation.Path.PathChannel == "InvertedFallback" &&
                !validation.Path.HasFullRelationEvidence &&
                validation.Path.RedirectChain.Count == 0 &&
                !HasSpecificLeafEvidence(validation.Path, core.OriginalText, snapshot)));

    private static bool HasSpecificLeafEvidence(IndexMatchPath path, string text, IcdKnowledgeSnapshot snapshot)
    {
        if (path.Nodes.LastOrDefault() is not { } leaf ||
            !snapshot.NodesBySourceId.TryGetValue(leaf.SourceId, out var node))
            return true; // No reliable information about the leaf means the retry is not safe to bypass.

        bool IsEvidence(string word) => word.Length >= 2 &&
            word is not ("其他" or "其它" or "其他的" or "特指" or "特指的" or "未特指" or "未特指的" or "事件" or "问题") &&
            (text.Contains(word, StringComparison.Ordinal) ||
                path.ConsumedTokens.Contains(word, StringComparer.Ordinal) ||
                leaf.ConsumedTokens.Contains(word, StringComparer.Ordinal));
        return IsEvidence(node.CleanNameZh) ||
            (!node.ExpandedVariants.IsDefaultOrEmpty && node.ExpandedVariants.Any(IsEvidence)) ||
            (!node.BracketSynonyms.IsDefaultOrEmpty && node.BracketSynonyms.Any(IsEvidence));
    }

    private static FrozenDictionary<string, Heading> LoadEmbeddedHeadings()
    {
        try
        {
            using var stream = typeof(VolumeOneTabularReview).Assembly.GetManifestResourceStream(ResourceName);
            using var reader = stream == null ? null : new StreamReader(stream, new UTF8Encoding(false, true));
            return ReadHeadings(reader);
        }
        catch (IOException) { return FrozenDictionary<string, Heading>.Empty; }
        catch (DecoderFallbackException) { return FrozenDictionary<string, Heading>.Empty; }
    }

    internal static FrozenDictionary<string, Heading> ReadHeadings(TextReader? reader)
    {
        var empty = FrozenDictionary<string, Heading>.Empty;
        if (reader == null || reader.ReadLine() != Schema)
            return empty;

        var source = ReadValue(reader, "Source");
        var hash = ReadValue(reader, "SHA256");
        if (source != ApprovedSource || hash != ApprovedSha256 || ReadValue(reader, "Sheet") != "ZZZ" ||
            !int.TryParse(ReadValue(reader, "Count"), NumberStyles.None, CultureInfo.InvariantCulture, out var count) ||
            count != ApprovedHeadingCount)
            return empty;

        var titles = new Dictionary<string, Heading>(StringComparer.Ordinal);
        var codes = new HashSet<string>(StringComparer.Ordinal);
        var lastRow = 0;
        while (reader.ReadLine() is { } line)
        {
            var fields = line.Split('\t');
            if (fields.Length != 3 ||
                !int.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var row) ||
                row <= lastRow || !IsPilotSubcategory(fields[1]) || !codes.Add(fields[1]) ||
                string.IsNullOrWhiteSpace(fields[2]) || fields[2] != fields[2].Trim() ||
                fields[2].Any(char.IsControl) ||
                !titles.TryAdd(fields[2], new Heading(fields[1], fields[2], row, source, hash)))
                return empty;

            lastRow = row;
        }

        return titles.Count == count && codes.Select(code => code[..3]).Distinct().Count() == 7
            ? titles.ToFrozenDictionary(StringComparer.Ordinal)
            : empty;
    }

    private static string? ReadValue(TextReader reader, string key)
    {
        var prefix = key + "\t";
        var line = reader.ReadLine();
        return line != null && line.StartsWith(prefix, StringComparison.Ordinal) ? line[prefix.Length..] : null;
    }

    private static bool IsPilotSubcategory(string code) =>
        code is ['Z', >= '0' and <= '9', >= '0' and <= '9', '.', >= '0' and <= '9'] &&
        ((code[1] - '0') * 10 + code[2] - '0') is >= 56 and <= 62;
}
