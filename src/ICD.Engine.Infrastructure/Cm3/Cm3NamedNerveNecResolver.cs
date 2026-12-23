using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace ICD.Engine.Infrastructure.Cm3;

/// <summary>
/// A version-local review hint for one explicitly named exploration, not a vocabulary alias
/// and not a resolution of the target branch's NEC applicability.
/// </summary>
internal static class Cm3NamedNerveNecResolver
{
    internal const string EvidenceFlag = "SourceNamedNerveNecEvidence";
    internal const string SpecificNerveUnverified = "SpecificNerveUnverified";
    internal const string NecApplicabilityUnverified = "NecApplicabilityUnverified";

    private const string Exploration = "探查术―另见 切开术";
    private const string ExplorationEn = "Exploration-see also Incision";
    private const string Nerves = "神经（颅的）（周围的） NEC";
    private const string NervesEn = "nerve(cranial)(peripheral) NEC";
    private const string Division = "切断（分开）";
    private const string Named = "喉的神经（外）（复发性）（上）";
    private const string NamedEn = "laryngeal nerve(external)(recurrent)(superior)";
    private const string Grouped = "喉的（外的） （复发性） （复发性） （上）";
    private const string GroupedEn = "laryngeal(external)(recurrent)(superior)";

    private static readonly Regex WholeExploration = new(
        @"\A(?:施行|予行|行)?(?:(?<side>[左右]侧?)?喉返神经探查|探查(?<side>[左右]侧?)?喉返神经)术?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex SingleCode = new(
        @"\A[0-9]{2}\.[0-9]{1,2}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly string[] MandatoryFlags =
    [
        "Directive:SeeAlso", "IndexDirective", "IndexDirectiveUnconsumed", "MissingPathEvidence",
        NecApplicabilityUnverified, EvidenceFlag, SpecificNerveUnverified, "SurfaceFormUnverified"
    ];

    private static readonly ConditionalWeakTable<Cm3IndexSnapshot, SourcePlan> Plans = new();

    internal readonly record struct Resolution(int TargetId, bool SourceSideUnspecified);
    private sealed record SourcePlan(Cm3IndexNode? Target);

    internal static Resolution? Resolve(Cm3IndexSnapshot snapshot, string[]? rawClips)
    {
        if (snapshot is null || !TryCoherentOperation(rawClips, out var sourceSideUnspecified))
            return null;
        var target = Plans.GetValue(snapshot, source => new(BuildSourcePlan(source))).Target;
        return target is null ? null : new(target.NodeId, sourceSideUnspecified);
    }

    internal static bool Verify(Cm3IndexSnapshot snapshot, Cm3PathCandidate candidate, string[] matchTexts)
    {
        if (candidate is null || candidate.DirectiveReferral is not null ||
            candidate.Status != "UnresolvedIndexEvidence" || candidate.MatchedNodeIds is not { Length: 0 } ||
            candidate.QualityFlags is null || Resolve(snapshot, matchTexts) is not { } resolved)
            return false;

        IEnumerable<string> expectedFlags = resolved.SourceSideUnspecified
            ? MandatoryFlags.Append("SourceLateralityUnspecified").Order(StringComparer.Ordinal)
            : MandatoryFlags;
        if (!candidate.QualityFlags.SequenceEqual(expectedFlags, StringComparer.Ordinal)) return false;

        var target = snapshot.NodesById[resolved.TargetId];
        var ids = snapshot.AncestorPathsByNode[target.NodeId];
        return candidate.SourceIds is not null && candidate.SourceIds.SequenceEqual(ids) &&
            candidate.MissingNodeIds is not null && candidate.MissingNodeIds.SequenceEqual(ids) &&
            candidate.ExcelRows is not null && candidate.ExcelRows.SequenceEqual(ids.Select(id => snapshot.NodesById[id].ExcelRow)) &&
            candidate.RawCodeE == target.CodeText && candidate.OriginalPath == target.OriginalPath;
    }

    private static bool TryCoherentOperation(string[]? clips, out bool sourceSideUnspecified)
    {
        sourceSideUnspecified = false;
        if (clips is not { Length: > 0 and <= 32 }) return false;

        // Each original clip must independently bind the same exact object to the same
        // performed-action vocabulary. An empty side is different from either named side.
        char? expectedSide = null;
        foreach (var clip in clips)
        {
            if (clip is not { Length: > 0 and <= 64 }) return false;
            var m = WholeExploration.Match(clip.Trim());
            if (!m.Success) return false;
            var side = m.Groups["side"].Success ? m.Groups["side"].Value[0] : '\0';
            if (expectedSide is not null && expectedSide != side) return false;
            expectedSide = side;
        }

        sourceSideUnspecified = expectedSide is not null and not '\0';
        return true;
    }

    private static Cm3IndexNode? BuildSourcePlan(Cm3IndexSnapshot snapshot)
    {
        var roots = snapshot.RootIds.Select(id => snapshot.NodesById[id]);
        var targets = (from root in roots
                       where Possibly(root, "探查术", "Exploration")
                       from generic in Children(snapshot, root)
                       where Possibly(generic, Nerves, NervesEn)
                       select (root, generic)).Take(2).ToArray();

        if (targets.Length != 1) return null;
        var (exploration, nerve) = targets[0];
        if (!ExactRow(snapshot, exploration, Exploration, ExplorationEn, false, seeAlso: true) ||
            !ExactRow(snapshot, nerve, Nerves, NervesEn, true, false, false, exploration) ||
            !OnlyKnownDistinctExplorationBranches(snapshot, exploration, nerve))
            return null;

        // A specific exploration anywhere in this snapshot blocks a residual suggestion.
        // Looking for additional names here is a veto only, not an expansion of the one
        // allowed input name. The exploration target and the historical named witnesses
        // must never trade their actions, scopes or codes.
        if (snapshot.NodesById.Values.Any(node => CouldNameTheAnatomy(node) &&
            snapshot.AncestorPathsByNode[node.NodeId].Any(id => MentionsExploration(snapshot.NodesById[id]))))
            return null;

        var witnesses = (from root in roots
                         where Possibly(root, Division, "Division")
                         from named in Children(snapshot, root)
                         where Possibly(named, Named, NamedEn)
                         from parent in Children(snapshot, root)
                         where Possibly(parent, Nerves, NervesEn)
                         from grouped in Children(snapshot, parent)
                         where Possibly(grouped, Grouped, GroupedEn)
                         select (root, named, parent, grouped)).Take(2).ToArray();
        if (witnesses.Length != 1) return null;
        var (division, namedNerve, parentNerve, groupedNerve) = witnesses[0];

        // The two shapes share one Division root. The English named group and the actual
        // nerve-family ancestry are anatomy evidence only. The grouped B/D source has
        // repeated Chinese qualifiers and joined B/E spelling; preserve it exactly rather
        // than treating the translated qualifiers as validated input synonyms.
        return ExactRow(snapshot, division, Division, "Division", false) &&
            ExactRow(snapshot, namedNerve, Named, NamedEn, true, false, false, division) &&
            ExactRow(snapshot, parentNerve, Nerves, NervesEn, true, false, false, division) &&
            ExactRow(snapshot, groupedNerve, Grouped, GroupedEn, true, false, true, division, parentNerve)
            ? nerve : null;
    }

    private static bool OnlyKnownDistinctExplorationBranches(Cm3IndexSnapshot snapshot,
        Cm3IndexNode exploration, Cm3IndexNode nerve)
    {
        // A structurally valid truncated tree cannot make a residual path look eligible.
        var spinalRootNeighbour = false;
        foreach (var sibling in Children(snapshot, exploration))
        {
            if (sibling.NodeId == nerve.NodeId || !NerveWords(sibling)) continue;
            if (spinalRootNeighbour || !ExactRow(snapshot, sibling, "脊髓的（管）（神经根）", "spinal(canal)(nerve root)", true, false, false, exploration))
                return false;
            spinalRootNeighbour = true;
        }

        if (!spinalRootNeighbour) return false;

        var distinct = new HashSet<string>(StringComparer.Ordinal);
        foreach (var branch in Children(snapshot, nerve))
        {
            if (Children(snapshot, branch).Any() || !distinct.Add(branch.PathSegment)) return false;
            if (!ExactRow(snapshot, branch, "耳的", "auditory", true, false, false, exploration, nerve) &&
                !ExactRow(snapshot, branch, "根（脊髓的）", "root(spinal)", true, false, false, exploration, nerve))
                return false;
        }
        return distinct.Count == 2;
    }

    private static IEnumerable<Cm3IndexNode> Children(Cm3IndexSnapshot snapshot, Cm3IndexNode node) =>
        snapshot.ChildrenByParentId.TryGetValue(node.NodeId, out var ids)
            ? ids.Select(id => snapshot.NodesById[id]) : [];

    private static bool Has(string value, string word) => value.Contains(word, StringComparison.OrdinalIgnoreCase);

    private static bool NerveWords(Cm3IndexNode node) => Has(node.IndexName, "神经") ||
        Has(node.RawChinese, "神经") || Has(node.RawEnglish, "nerve");

    private static bool CouldNameTheAnatomy(Cm3IndexNode node) =>
        Has(node.IndexName, "喉返") || Has(node.RawChinese, "喉返") ||
        Has(node.IndexName, "返喉") || Has(node.RawChinese, "返喉") ||
        Has(node.IndexName, "喉的神经") || Has(node.RawChinese, "喉的神经") ||
        Has(node.IndexName, "喉神经") || Has(node.RawChinese, "喉神经") ||
        Has(node.IndexName, "迷走") || Has(node.RawChinese, "迷走") ||
        Has(node.RawEnglish, "laryngeal") || Has(node.RawEnglish, "vagus") || Has(node.RawEnglish, "vagal");

    private static bool MentionsExploration(Cm3IndexNode node) =>
        Has(node.IndexName, "探查") || Has(node.RawChinese, "探查") || Has(node.RawEnglish, "explorat");

    // Padding and raw code tails increase the count of potentially competing rows only.
    // The exact B/C/D/E/F/G/H checks below never approve a normalized row.
    private static bool Possibly(Cm3IndexNode node, string chinese, string english) =>
        StartsTerm(node.PathSegment, chinese) || StartsTerm(node.RawChinese, chinese) || StartsTerm(node.RawEnglish, english);

    private static bool StartsTerm(string raw, string term)
    {
        var value = raw.Trim().TrimStart('―', '–', ' ').TrimStart();
        return value.StartsWith(term, StringComparison.OrdinalIgnoreCase) &&
            (value.Length == term.Length || char.IsWhiteSpace(value[term.Length]) ||
                char.IsAsciiDigit(value[term.Length]) || value[term.Length] is '―' or '–' or '-' or '（' or '(');
    }

    private static bool ExactRow(Cm3IndexSnapshot snapshot, Cm3IndexNode node, string chinese, string english,
        bool coded, bool seeAlso = false, bool joinedChineseE = false, params Cm3IndexNode[] parents)
    {
        var depth = parents.Length;
        var chineseTail = coded ? (joinedChineseE ? "" : " ") + node.CodeText : "";
        var englishTail = coded ? " " + node.CodeText : "";
        if (node.Level != depth || node.ParentId != (depth == 0 ? 0 : parents[^1].NodeId) ||
            node.PathSegment != chinese || node.IndexName != new string('―', depth) + chinese ||
            node.RawChinese != node.IndexName + chineseTail ||
            node.RawEnglish != new string('–', depth) + (depth > 0 ? " " : "") + english + englishTail ||
            node.OriginalPath != (depth == 0 ? chinese : parents[^1].OriginalPath + "$" + chinese) ||
            !snapshot.AncestorPathsByNode[node.NodeId].SequenceEqual(parents.Select(parent => parent.NodeId).Append(node.NodeId)))
            return false;

        var reviewed = snapshot.ReviewIssuesByNode.TryGetValue(node.NodeId, out var issues);
        if (seeAlso)
        {
            if (!reviewed || issues.IsEmpty || issues.Any(issue => issue.Kind != Cm3IssueKind.IndexDirective) ||
                node.Directives.Length != 3 || !SeeAlso(node, "B", node.RawChinese) ||
                !SeeAlso(node, "C", node.RawEnglish) || !SeeAlso(node, "D", node.IndexName))
                return false;
        }
        else if (reviewed || !node.Directives.IsEmpty) return false;

        return coded
            ? SingleCode.IsMatch(node.CodeText) && LexicalCode(node.Code.Column, node.CodeText) &&
              LexicalCode(node.Code.Chinese, node.CodeText) && LexicalCode(node.Code.English, node.CodeText)
            : node.CodeText.Length == 0 && node.Code.Column.Form == Cm3CodeForm.Empty &&
              node.Code.Chinese.Form == Cm3CodeForm.Empty && node.Code.English.Form == Cm3CodeForm.Empty;
    }

    private static bool LexicalCode(Cm3CodeLiteral literal, string raw) =>
        literal.Form == Cm3CodeForm.Single && literal.Expression == raw &&
        literal.Tokens.Length == 1 && literal.Tokens[0] == raw;

    private static bool SeeAlso(Cm3IndexNode node, string column, string raw) =>
        node.Directives.Count(item => item.Kind == Cm3DirectiveKind.SeeAlso && item.Column == column && item.RawText == raw) == 1;
}
