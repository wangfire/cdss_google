using System.Text.RegularExpressions;

namespace ICD.Engine.Parsing.Cm3;

public sealed record Cm3ManualReviewCue(string Reason, string EvidenceScope, string[] RequiredChecks);

/// <summary>
/// Describes an unresolved review question for an existing hypothesis. This component
/// never creates a hypothesis or matching text and does not determine a path or code.
/// </summary>
public static class Cm3OperationManualReview
{
    private const string Title = "Title";
    private const string TitleEvidenceOnly = "TitleEvidenceOnly";
    private const string TitleOnlyScope = "TitleOnlyNoBoundBodyEvidence";
    private const string Side = @"(?:[左右]侧?)?";
    private const string Conservation = "保乳术|保乳手术|保留乳房手术";
    private const string BreastTarget = @"(?:乳腺癌|乳癌|乳房|乳腺|乳头|乳晕)";
    private const string Lesion = @"(?:病灶|病变|病损|肿物|肿块|(?:恶性)?肿瘤)?";
    private const string Extent = @"(?:部分|局部|次全|大部|全部|全|广泛|扩大|节段(?:性)?|区段|楔形|象限)?";
    private static readonly Regex ConservingTitle = new(
        $@"\A{Side}(?:乳腺癌)?(?:{Conservation})\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex CraniotomyHematomaTitle = new(
        @"\A(?<compoundTarget>开颅(?:颅内)?血肿)清除术\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private const string SidedLimbSegment = @"[左右]侧?(?:上臂|前臂|大腿|小腿)";
    private static readonly Regex LimbHematomaTitle = new(
        $@"\A(?:\({SidedLimbSegment}\)|（{SidedLimbSegment}）)血肿清除引流术\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private const string ThyroidCancerTitleName = "甲状腺癌";
    private const string ThyroidOperationTarget = @"甲状腺(?:癌|恶性肿瘤)?";
    private const string ThyroidPart = @"(?:(?:[左右]侧?)?(?:腺叶|叶)|峡部|残留(?:叶|组织)|病灶|病变|肿物|肿瘤|结节)?";
    private const string ThyroidExtent = @"(?:偏侧|单侧|双侧|全部|完全|部分|局部|次全|近全|大部|全)?";
    private static readonly Regex RadicalThyroidTitle = new(
        $@"\A{Side}{ThyroidCancerTitleName}根治术\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // Restrict this veto to differently titled thyroid resections/radical operations,
    // or a bare removal title with no target. Node dissection, biopsy and other named
    // operations do not lend scope to the thyroid title simply by being nearby.
    private static readonly Regex CompetingThyroidTitle = new(
        $@"{ThyroidOperationTarget}{ThyroidExtent}{ThyroidPart}{ThyroidExtent}" +
        $@"(?:切除|摘除|全切|(?:改良)?根治(?:手术|术)|根治性{ThyroidExtent}切除)|" +
        $@"\A(?:切除|摘除){Side}{ThyroidExtent}{ThyroidOperationTarget}{ThyroidPart}术?\z|" +
        $@"\A{Side}{ThyroidExtent}(?:峡部|腺叶|叶)?(?:切除|摘除|(?:改良)?根治)术?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private const string CommonCarotidWall = "颈总动脉外膜";
    private const string OuterWallAction = "剥脱";
    private const string CapturedVesselSide = @"(?<side>[左右]侧?|单侧|双侧|两侧|双)";
    private const string PossibleVesselSide = @"(?:" + CapturedVesselSide + @"|\(" + CapturedVesselSide + @"\)|（" + CapturedVesselSide + @"）)?";
    private const string WallTreatmentExtent = @"(?:部分|全部|局部|全层|广泛)?";
    private const string CompetingCarotid = @"颈(?:总)?动脉";
    private const string WallLayer = @"(?:外膜|外壁|内膜|中膜|动脉壁|血管壁)";
    private const string WallTreatment = @"(?:剥脱|剥离|剥除|切除|切开|摘除|分离|游离)";
    private static readonly Regex CarotidOuterWallTitle = new(
        $@"\A(?<side>[左右]侧?){CommonCarotidWall}{OuterWallAction}术\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // These additional words recognize possible competition for this cue only.
    // None is a synonym or a code credit; a different named vessel or known
    // opposite side cannot provide evidence for this procedure.
    private static readonly Regex CarotidWallCompetition = new(
        $@"\A(?:{PossibleVesselSide}{CompetingCarotid}(?:{WallLayer}{WallTreatmentExtent}{WallTreatment}|剥脱)|" +
        $@"{WallTreatment}{PossibleVesselSide}{CompetingCarotid}{WallLayer}{WallTreatmentExtent}|" +
        $@"{PossibleVesselSide}(?:{WallLayer})?{WallTreatmentExtent}剥脱)术?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private const string UpperLimbNeurovascularTarget = "上肢神经血管";
    private const string ExplorationAction = "探查";
    private const string BroadUpperLimbTarget = @"上肢(?:神经血管束|血管神经束|周围神经|周围血管|神经血管|血管神经|神经|血管|动脉|静脉)";
    private const string CompetingExplorationAction = @"(?:探查|切开|松解|解除)";
    private const string ExplorationExtent = @"(?:部分|全部|局部|广泛)?";
    private static readonly Regex UpperLimbNeurovascularTitle = new(
        $@"\A(?<side>[左右]侧?){UpperLimbNeurovascularTarget}{ExplorationAction}术\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // The broader words may block an ambiguous annotation, but never license one
    // or turn the two anatomical words into two procedure hypotheses.
    private static readonly Regex UpperLimbNeurovascularCompetition = new(
        $@"\A(?:{PossibleVesselSide}{BroadUpperLimbTarget}{ExplorationExtent}{CompetingExplorationAction}|" +
        $@"{CompetingExplorationAction}{PossibleVesselSide}{BroadUpperLimbTarget}{ExplorationExtent}|" +
        $@"{PossibleVesselSide}(?:神经血管|血管神经|神经|血管)?{ExplorationExtent}{CompetingExplorationAction})术?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    // This veto is limited to adjacent words for breast resection, another conservation
    // title, or an unresolved targetless operation. A breast disease qualifier on a
    // lymph-node procedure or 乳头肌 (papillary muscle) does not itself make it a competitor.
    private static readonly Regex CompetingTitle = new(
        $@"{BreastTarget}{Lesion}{Extent}(?:切除|(?:改良)?根治)|" +
        $@"\A(?:切除|摘除){Side}{Extent}{BreastTarget}{Lesion}术?\z|" +
        $@"\A{Side}{Extent}(?:切除|(?:改良)?根治)术?\z|(?:{Conservation})\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    /// <summary>
    /// Returns a fixed cue for an exact verified title. Callers decide if the final
    /// path-review outcome is eligible for this independent, non-candidate annotation.
    /// </summary>
    public static Cm3ManualReviewCue? Evaluate(string sourceText, Cm3OperationHypothesis operation)
    {
        if (string.IsNullOrEmpty(sourceText) || operation is null || operation.Status != "TitleOnlyReview" ||
            operation.MatchTexts is not { Length: <= 1 } || operation.Evidence is not { Length: > 0 and <= 16 } ||
            operation.Approaches is not { Length: 0 } || operation.Extents is not { Length: 0 })
            return null;

        // Retain only a single closed title. Side characters can occur in that title but
        // are neither transferred to operation metadata nor returned as values in the cue.
        string? literal = null;
        var seen = new HashSet<(int Start, int Length)>();
        foreach (var claim in operation.Evidence)
        {
            if (claim is not { Source: Title, State: TitleEvidenceOnly, Role: Title, Length: >= 3 and <= 16 } ||
                claim.Start < 0 || claim.Start > sourceText.Length - claim.Length ||
                seen.Any(e => e.Start < claim.Start + claim.Length && claim.Start < e.Start + e.Length) ||
                !seen.Add((claim.Start, claim.Length)))
                return null;

            var original = sourceText.AsSpan(claim.Start, claim.Length);
            if (literal is null)
                literal = original.ToString();
            else if (!original.SequenceEqual(literal.AsSpan()))
                return null;
        }

        if (literal is null ||
            operation.MatchTexts is [var query] && !string.Equals(query, literal, StringComparison.Ordinal))
            return null;

        var noStructuredSide = operation.Lateralities is { Length: 0 };
        var unstructuredTitle = noStructuredSide && operation.Actions is { Length: 0 } && operation.Targets is { Length: 0 };
        var conserving = unstructuredTitle && ConservingTitle.IsMatch(literal);
        var cranial = noStructuredSide && IsStructuredCranialClearance(operation, literal);
        // A compound whole-title query is not evidence of two independently performed procedures.
        var limb = unstructuredTitle && operation.MatchTexts.Length == 1 && LimbHematomaTitle.IsMatch(literal);
        var thyroid = unstructuredTitle && operation.MatchTexts.Length == 1 && RadicalThyroidTitle.IsMatch(literal);
        var carotid = TryReadStructuredCarotidTitle(operation, literal, out var vesselSide);
        var neurovascular = TryReadStructuredNeurovascularTitle(operation, literal, out var limbSide);
        if (!conserving && !cranial && !limb && !thyroid && !carotid && !neurovascular) return null;

        // Authenticate the reported UTF-16 coordinates against the unmodified title
        // extractor. A matching substring of the body, a competing title field, or words
        // without an existing title item cannot supply the cue.
        var extracted = Cm3TitleEvidenceExtractor.Extract(sourceText);
        var competingTitle = thyroid ? CompetingThyroidTitle : CompetingTitle;
        if (extracted.Status != TitleEvidenceOnly || extracted.Items.Any(item =>
            item.Text != literal && (cranial || limb ||
                (carotid ? HasCarotidWallCompetition(item.Text, vesselSide) :
                    neurovascular ? HasUpperLimbNeurovascularCompetition(item.Text, limbSide) :
                    competingTitle.IsMatch(item.Text)))))
            return null;

        var allowed = extracted.Items.Where(item => item.Status == TitleEvidenceOnly && item.Text == literal)
            .SelectMany(item => item.Occurrences.Append(new(item.Start, item.Length)))
            .Select(span => (span.Start, span.Length));
        if (!seen.SetEquals(allowed)) return null;

        if (neurovascular)
            return new("UpperLimbNeurovascularExplorationUnresolved", TitleOnlyScope,
                ["PerformedProcedure", "NeurovascularTargetAndLaterality", "ExplorationScopeAndAction",
                    "SeparateProcedureDocumentation"]);

        if (carotid)
            return new("CarotidOuterWallProcedureUnresolved", TitleOnlyScope,
                ["PerformedProcedure", "VesselIdentityAndLaterality", "VesselWallLayer", "VascularTreatmentAction"]);

        if (thyroid)
            return new("ThyroidCancerRadicalExtentUnresolved", TitleOnlyScope,
                ["PerformedProcedure", "ThyroidResectionExtent", "PathologyBasis", "LymphNodeDissectionDocumentation"]);

        if (limb)
            return new("LimbHematomaClearanceDrainageUnresolved", TitleOnlyScope,
                ["PerformedProcedure", "HematomaCompartment", "HematomaTreatmentAction", "SeparateProcedureDocumentation"]);

        return cranial
            ? new("CraniotomyHematomaCompartmentUnresolved", TitleOnlyScope,
                ["PerformedProcedure", "HematomaCompartment", "HematomaTreatmentAction"])
            : new("BreastConservingExtentUnresolved", TitleOnlyScope, ["PerformedProcedure", "ResectionExtent"]);
    }

    private static bool TryReadStructuredCarotidTitle(Cm3OperationHypothesis operation, string literal, out char side)
    {
        side = '\0';
        if (operation.MatchTexts is not { Length: 1 } || operation.Actions is not [OuterWallAction] ||
            operation.Targets is not [CommonCarotidWall] || operation.Lateralities is not [var observedSide])
            return false;

        var match = CarotidOuterWallTitle.Match(literal);
        if (!match.Success || !string.Equals(observedSide, match.Groups["side"].Value, StringComparison.Ordinal))
            return false;
        side = match.Groups["side"].Value[0];
        return true;
    }

    private static bool HasCarotidWallCompetition(string title, char side)
    {
        var match = CarotidWallCompetition.Match(title);
        if (!match.Success) return false;
        var otherSide = match.Groups["side"].Value;
        return otherSide.Length == 0 || otherSide[0] is not ('左' or '右') || otherSide[0] == side;
    }

    private static bool TryReadStructuredNeurovascularTitle(Cm3OperationHypothesis operation, string literal, out char side)
    {
        side = '\0';
        if (operation.MatchTexts is not { Length: 1 } || operation.Actions is not [ExplorationAction] ||
            operation.Targets is not [UpperLimbNeurovascularTarget] || operation.Lateralities is not [var observedSide])
            return false;

        var match = UpperLimbNeurovascularTitle.Match(literal);
        if (!match.Success || !string.Equals(observedSide, match.Groups["side"].Value, StringComparison.Ordinal))
            return false;
        side = match.Groups["side"].Value[0];
        return true;
    }

    private static bool HasUpperLimbNeurovascularCompetition(string title, char side)
    {
        var match = UpperLimbNeurovascularCompetition.Match(title);
        if (!match.Success) return false;
        var otherSide = match.Groups["side"].Value;
        return otherSide.Length == 0 || otherSide[0] is not ('左' or '右') || otherSide[0] == side;
    }

    // The current parser preserves a composite target slice. Recognizing it here does not
    // promote a route in the structured hypothesis or independently locate the collection.
    private static bool IsStructuredCranialClearance(Cm3OperationHypothesis operation, string literal) =>
        operation.MatchTexts is { Length: 1 } && operation.Actions is ["清除"] &&
        operation.Targets is [var target] && CraniotomyHematomaTitle.Match(literal) is { Success: true } match &&
        string.Equals(target, match.Groups["compoundTarget"].Value, StringComparison.Ordinal);
}
