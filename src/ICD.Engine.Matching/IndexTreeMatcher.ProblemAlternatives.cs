using System.Text.RegularExpressions;
using ICD.Engine.Application.Models;
using ICD.Engine.Domain.Enums;

namespace ICD.Engine.Matching;

public sealed partial class IndexTreeMatcher
{
    private const string ProblemAlternativeScope = "ProblemAlternativeScope:";
    private const string ProblemClauseStart =
        @"(?:\A|(?<=[,;、。+\r\n]))[ \t]*(?:(?:另有|还有|并有|同时有)[ \t]*)?";
    private const string ProblemClauseEnd = @"(?=[ \t]*(?:\z|[,;、。+.\r\n]))";
    private const string ChoiceTopic = @"(?:(?!问题)[^,;、。+或和及与\r\n]){1,64}";

    [GeneratedRegex(ProblemClauseStart + "(?<left>" + ChoiceTopic + @")问题[ \t]*或(?:者)?[ \t]*(?<right>" +
        ChoiceTopic + ")问题" + ProblemClauseEnd)]
    private static partial Regex CompleteProblemChoiceRegex();

    [GeneratedRegex(ProblemClauseStart + @"(?<topic>(?:(?!问题)[^,;、。+或和及\r\n]){1,64})问题" + ProblemClauseEnd)]
    private static partial Regex CompleteProblemAffirmationRegex();

    [GeneratedRegex(ProblemClauseStart +
        @"(?:否认|不涉及|不是)[ \t]*(?<topic>(?:(?!问题)[^,;、。+或和及\r\n]){1,64})问题" + ProblemClauseEnd)]
    private static partial Regex CompleteProblemDenialRegex();

    private readonly record struct ProblemChoiceArm(int Start, string Topic, bool Other);
    private static readonly string[] ProblemChoiceOtherMarkers = ["其他特指的", "其他特指", "其他的", "其他"];

    private static ProblemChoiceArm? ReadProblemChoiceArm(Group group)
    {
        var term = group.Value.Trim();
        if (term.StartsWith("不是", StringComparison.Ordinal) ||
            term.StartsWith("否认", StringComparison.Ordinal) ||
            term.StartsWith("不涉及", StringComparison.Ordinal))
            return null;

        var other = false;
        foreach (var marker in ProblemChoiceOtherMarkers)
        {
            if (term.StartsWith(marker, StringComparison.Ordinal))
            {
                term = term[marker.Length..].Trim();
                other = true;
                break;
            }
            if (term.EndsWith(marker, StringComparison.Ordinal))
            {
                term = term[..^marker.Length].Trim();
                other = true;
                break;
            }
        }
        if (term.StartsWith('与') && term.EndsWith("有关的", StringComparison.Ordinal) && term.Length > 4)
            term = term[1..^3].Trim();
        return term.Length == 0 ? null : new ProblemChoiceArm(group.Index, term, other);
    }

    private static bool HasNegationInProblemSpan(DiagnosisParseResult parse, Match span) =>
        parse.Entities.Any(e => e.Status == ClinicalAssertionStatus.PresentNegative && e.TextLength > 0 &&
            e.TextStart < span.Index + span.Length && e.TextStart + e.TextLength > span.Index);

    private static IEnumerable<ProblemChoiceArm> ProblemChoiceArms(DiagnosisParseResult parse, IcdKnowledgeSnapshot snapshot)
    {
        var text = parse.NormalizedText;
        if (!text.Contains('或') || snapshot.ExactExpressionNodes.ContainsKey(text) ||
            snapshot.VerifiedExpressionNodes.ContainsKey(text) ||
            (snapshot.RootNodesByTerm.TryGetValue(text, out var exactRoots) &&
             exactRoots.Any(root => root.CleanNameZh == text && !root.Codes.IsDefaultOrEmpty)))
            yield break;

        foreach (Match choice in CompleteProblemChoiceRegex().Matches(text))
        {
            if (!HasNegationInProblemSpan(parse, choice) &&
                ReadProblemChoiceArm(choice.Groups["left"]) is { } left &&
                ReadProblemChoiceArm(choice.Groups["right"]) is { } right &&
                (left.Topic != right.Topic || left.Other != right.Other))
            {
                yield return left;
                yield return right;
            }
        }
    }

    private static bool AlternativeTopicMatchesPath(
        string topic, IReadOnlyList<PathNodeStep> path, int lastExclusive, IcdKnowledgeSnapshot snapshot)
    {
        var used = 0;
        for (var i = 1; i < lastExclusive; i++)
        {
            var step = path[i];
            if (step.NodeType == IndexNodeType.RelationConnector) continue;
            IEnumerable<string> forms = step.ConsumedTokens.Prepend(step.CleanNameZh);
            if (snapshot.NodesBySourceId.TryGetValue(step.SourceId, out var runtime) &&
                !runtime.BracketSynonyms.IsDefaultOrEmpty)
                forms = forms.Concat(runtime.BracketSynonyms);
            var form = forms.Where(s => s.Length > 0 &&
                    topic.AsSpan(used).StartsWith(s, StringComparison.Ordinal)).MaxBy(s => s.Length);
            if (form is null) return false;
            used += form.Length;
        }
        return used > 0 && used == topic.Length;
    }

    private static bool HasExplicitOtherChoiceArm(
        DiagnosisParseResult parse, IReadOnlyList<PathNodeStep> parentPath, int parentCount, IcdKnowledgeSnapshot snapshot) =>
        parentCount >= 2 && parentPath[0].CleanNameZh == "问题" &&
        ProblemChoiceArms(parse, snapshot).Any(arm => arm.Other &&
            AlternativeTopicMatchesPath(arm.Topic, parentPath, parentCount, snapshot));

    private static bool HasPlainProblemChoiceArm(
        DiagnosisParseResult parse, IndexNodeRuntime topic, IcdKnowledgeSnapshot snapshot) =>
        ProblemChoiceArms(parse, snapshot).Any(arm => !arm.Other &&
            (arm.Topic == topic.CleanNameZh ||
             !topic.BracketSynonyms.IsDefaultOrEmpty && topic.BracketSynonyms.Contains(arm.Topic, StringComparer.Ordinal)));

    private static bool HasIndependentProblemAffirmation(
        DiagnosisParseResult parse, IReadOnlyList<PathNodeStep> path, int topicCount, bool residual,
        IcdKnowledgeSnapshot snapshot) =>
        CompleteProblemAffirmationRegex().Matches(parse.NormalizedText).Any(affirmative =>
            !HasNegationInProblemSpan(parse, affirmative) &&
            ReadProblemChoiceArm(affirmative.Groups["topic"]) is { } stated &&
            (!residual || stated.Other) && AlternativeTopicMatchesPath(stated.Topic, path, topicCount, snapshot));

    private static bool IsOnlyDeniedProblemPathInChoice(
        DiagnosisParseResult parse, IReadOnlyList<PathNodeStep> path, IndexNodeRuntime tail, IcdKnowledgeSnapshot snapshot)
    {
        var text = parse.NormalizedText;
        if (path.Count < 2 || path[0].CleanNameZh != "问题" || !text.Contains('或') || !MayContainOtherProblemDenial(text))
            return false;

        var arms = ProblemChoiceArms(parse, snapshot).ToArray();
        if (arms.Length == 0) return false;
        var residual = IsProblemOtherNec(tail, path[0].CleanNameZh, snapshot);
        var count = residual ? path.Count - 1 : path.Count;
        if (arms.Any(arm => (!residual || arm.Other) && AlternativeTopicMatchesPath(arm.Topic, path, count, snapshot)))
            return false; // the choice itself remains evidence for a conditional path

        return CompleteProblemDenialRegex().Matches(text).Any(denial =>
                   ReadProblemChoiceArm(denial.Groups["topic"]) is { } stated &&
                   AlternativeTopicMatchesPath(stated.Topic, path, count, snapshot)) &&
               !HasIndependentProblemAffirmation(parse, path, count, residual, snapshot);
    }

    private static string? ProblemAlternativeReview(
        DiagnosisParseResult parse, IReadOnlyList<PathNodeStep> path, IndexNodeRuntime tail, IcdKnowledgeSnapshot snapshot)
    {
        var text = parse.NormalizedText;
        if (path.Count < 2 || path[0].CleanNameZh != "问题" || !text.Contains('或'))
            return null;

        var residual = IsProblemOtherNec(tail, path[0].CleanNameZh, snapshot);
        var count = residual ? path.Count - 1 : path.Count;
        foreach (var arm in ProblemChoiceArms(parse, snapshot))
        {
            if ((residual && !arm.Other) || !AlternativeTopicMatchesPath(arm.Topic, path, count, snapshot))
                continue;

            // A whole independent affirmation can confirm its own level of specificity, never more.
            if (HasIndependentProblemAffirmation(parse, path, count, residual, snapshot))
                return null;

            return $"{ProblemAlternativeScope}{arm.Start}: 原文以「或」并列完整问题表述，此路径仅供复核，未确认该选项。";
        }
        return null;
    }

    private static void RemoveCoveredProblemChoiceParents(List<IndexMatchPath> paths, IcdKnowledgeSnapshot snapshot)
    {
        static string? ChoiceArm(IndexMatchPath path) =>
            path.ConditionWarnings.FirstOrDefault(w => w.StartsWith(ProblemAlternativeScope, StringComparison.Ordinal));

        var residualChildren = paths.Where(path =>
            path.InitialSemanticStatus == PathSemanticStatus.Conditional && ChoiceArm(path) is not null &&
            snapshot.NodesBySourceId.TryGetValue(path.Nodes[^1].SourceId, out var tail) &&
            IsProblemOtherNec(tail, path.Nodes[0].CleanNameZh, snapshot)).ToArray();
        if (residualChildren.Length == 0) return;

        // The earlier precise NEC path still covers its own alternative's parent, not another
        // arm or independently affirmed parent. Scope and actual ancestry both have to agree.
        paths.RemoveAll(parent => ChoiceArm(parent) is { } scope && residualChildren.Any(child =>
            parent.Nodes.Count + 1 == child.Nodes.Count &&
            scope == ChoiceArm(child) && child.RedirectChain.SequenceEqual(parent.RedirectChain) &&
            child.Nodes.Take(parent.Nodes.Count).Select(n => n.SourceId)
                .SequenceEqual(parent.Nodes.Select(n => n.SourceId))));
    }
}