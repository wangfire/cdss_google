using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace ICD.Engine.Infrastructure.Cm3;

/// <summary>
/// Reviews the region word only in a complete pelvic-adhesiolysis expression.
/// The matching evidence is the two independent bilingual branches in this snapshot;
/// this never equates pelvic bones with the pelvic cavity or resolves any approach.
/// </summary>
internal static class Cm3BilingualPelvicRegionResolver
{
    internal const string EvidenceFlag = "SourceBilingualPelvicRegionEvidence";

    private const string Lysis = "松解术";
    private const string Adhesions = "粘连";
    private const string TargetRegion = "骨盆";
    private const string Obliteration = "闭塞术";
    private const string WitnessRegion = "盆腔";
    private const string SharedEnglishRegion = "pelvic";

    private static readonly Regex WholeOperation = new(
        @"\A(?:施行|予行|行)?(?:盆腔粘连松解|松解盆腔粘连)术?\z",
        RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly Regex SingleCode = new(
        @"\A[0-9]{2}\.[0-9]{1,2}\z", RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);
    private static readonly ConditionalWeakTable<Cm3IndexSnapshot, SourcePlan> Plans = new();

    private sealed record SourcePlan(Cm3IndexNode? Target);

    internal static int? Resolve(Cm3IndexSnapshot snapshot, string[] originalClips)
    {
        // Do not join fragments, delete modifiers or borrow a separate observation, even
        // when a reduced ordinary view contains a shorter piece inside a longer piece.
        if (originalClips.Length == 0 || originalClips.Any(clip => !WholeOperation.IsMatch(clip)))
            return null;
        return SourceTarget(snapshot)?.NodeId;
    }

    internal static bool Verify(Cm3IndexSnapshot snapshot, Cm3PathCandidate candidate)
    {
        if (snapshot is null || candidate is null || candidate.DirectiveReferral is not null ||
            candidate.Status != "MissingPathEvidence" || candidate.MatchedNodeIds is not { Length: 0 } ||
            candidate.QualityFlags is null || !candidate.QualityFlags.SequenceEqual(
                ["MissingPathEvidence", EvidenceFlag, "SurfaceFormUnverified"], StringComparer.Ordinal) ||
            SourceTarget(snapshot) is not { } target)
            return false;

        var ids = snapshot.AncestorPathsByNode[target.NodeId];
        return candidate.SourceIds is not null && candidate.SourceIds.SequenceEqual(ids) &&
            candidate.MissingNodeIds is not null && candidate.MissingNodeIds.SequenceEqual(ids) &&
            candidate.ExcelRows is not null && candidate.ExcelRows.SequenceEqual(ids.Select(id => snapshot.NodesById[id].ExcelRow)) &&
            candidate.RawCodeE == target.CodeText && candidate.OriginalPath == target.OriginalPath;
    }

    private static Cm3IndexNode? SourceTarget(Cm3IndexSnapshot snapshot) =>
        Plans.GetValue(snapshot, source => new(BuildSourcePlan(source))).Target;

    private static Cm3IndexNode? BuildSourcePlan(Cm3IndexSnapshot snapshot)
    {
        var roots = snapshot.RootIds.Select(id => snapshot.NodesById[id]);
        // Count all competing full branches before checking fields. A conflicting parallel
        // row must not silently make the one well-formed row look like the unique source.
        var targets = (from root in roots
                       where Possibly(root, Lysis, "Lysis")
                       from adhesion in Children(snapshot, root)
                       where Possibly(adhesion, Adhesions, "adhesions")
                       from site in Children(snapshot, adhesion)
                       where Possibly(site, TargetRegion, SharedEnglishRegion) ||
                             Possibly(site, WitnessRegion, SharedEnglishRegion)
                       select (root, adhesion, site)).Take(2).ToArray();
        if (targets.Length != 1) return null;
        var (targetRoot, targetParent, targetSite) = targets[0];
        if (!ExactRow(snapshot, targetRoot, Lysis, "Lysis", false) ||
            !ExactRow(snapshot, targetParent, Adhesions, "adhesions", false, targetRoot) ||
            !ExactRow(snapshot, targetSite, TargetRegion, SharedEnglishRegion, true, targetRoot, targetParent))
            return null;

        var witnesses = (from root in roots
                         where Possibly(root, Obliteration, "Obliteration")
                         from region in Children(snapshot, root)
                         where Possibly(region, WitnessRegion, SharedEnglishRegion)
                         select (root, region)).Take(2).ToArray();
        if (witnesses.Length != 1) return null;
        var (witnessRoot, witnessSite) = witnesses[0];
        // The other root establishes only that this source uses the same unqualified
        // English region word alongside 盆腔; neither its operation nor its E is reusable.
        return witnessRoot.NodeId != targetRoot.NodeId &&
            ExactRow(snapshot, witnessRoot, Obliteration, "Obliteration", false) &&
            ExactRow(snapshot, witnessSite, WitnessRegion, SharedEnglishRegion, true, witnessRoot)
            ? targetSite : null;
    }

    private static IEnumerable<Cm3IndexNode> Children(Cm3IndexSnapshot snapshot, Cm3IndexNode parent) =>
        snapshot.ChildrenByParentId.TryGetValue(parent.NodeId, out var ids)
            ? ids.Select(id => snapshot.NodesById[id]) : [];

    // Edge padding exposes competing rows for rejection only. ExactRow still requires original letters and spaces.
    private static bool Possibly(Cm3IndexNode node, string chinese, string english) =>
        node.PathSegment.Trim() == chinese || LabelOrCode(node.RawChinese, chinese) || LabelOrCode(node.RawEnglish, english);

    private static bool LabelOrCode(string raw, string word)
    {
        var value = raw.Trim().TrimStart('―', '–', ' ');
        return value == word || value.Length > word.Length + 1 && value.StartsWith(word, StringComparison.Ordinal) &&
            value[word.Length] == ' ' && SingleCode.IsMatch(value[(word.Length + 1)..]);
    }

    private static bool ExactRow(Cm3IndexSnapshot snapshot, Cm3IndexNode node, string chinese, string english,
        bool coded, params Cm3IndexNode[] parents)
    {
        var depth = parents.Length;
        var expectedPath = depth == 0 ? chinese : parents[^1].OriginalPath + "$" + chinese;
        var suffix = coded ? " " + node.CodeText : "";
        if (node.Level != depth || node.ParentId != (depth == 0 ? 0 : parents[^1].NodeId) ||
            node.IndexName != new string('―', depth) + chinese || node.PathSegment != chinese ||
            node.RawChinese != node.IndexName + suffix ||
            node.RawEnglish != new string('–', depth) + (depth > 0 ? " " : "") + english + suffix ||
            node.OriginalPath != expectedPath || !node.Directives.IsEmpty ||
            snapshot.ReviewIssuesByNode.ContainsKey(node.NodeId) ||
            !snapshot.AncestorPathsByNode[node.NodeId].SequenceEqual(parents.Select(parent => parent.NodeId).Append(node.NodeId)))
            return false;

        return coded
            ? SingleCode.IsMatch(node.CodeText) && SameCode(node.Code.Column, node.CodeText) &&
              SameCode(node.Code.Chinese, node.CodeText) && SameCode(node.Code.English, node.CodeText)
            : node.CodeText.Length == 0 && node.Code.Column.Form == Cm3CodeForm.Empty &&
              node.Code.Chinese.Form == Cm3CodeForm.Empty && node.Code.English.Form == Cm3CodeForm.Empty;
    }

    private static bool SameCode(Cm3CodeLiteral literal, string raw) =>
        literal.Form == Cm3CodeForm.Single && literal.Expression == raw &&
        literal.Tokens.Length == 1 && literal.Tokens[0] == raw;
}
