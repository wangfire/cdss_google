using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace ICD.Engine.Infrastructure.Cm3;

/// <summary>Read-only evidence for one verified source See and its target anchor, distinct from the final candidate chain.</summary>
public sealed record Cm3DirectiveReferral(string Kind, int[] SourceIds, int[] SourceExcelRows, string SourceRawCodeE,
    string SourceOriginalPath, string DirectiveColumn, string DirectiveRawText, int[] TargetAnchorIds,
    int[] TargetAnchorExcelRows, string TargetAnchorOriginalPath);

internal sealed record Cm3SeeResolution(int TargetId, Cm3DirectiveReferral Referral, bool SideUnspecified, bool SubsiteUnspecified);

/// <summary>One narrow, bilingual fracture-reduction referral. No general See parsing or recursive traversal.</summary>
internal static class Cm3SeeReferralResolver
{
    private const string OtherReference = "―另见 切除术,按部位";
    private const string OtherReferenceEn = "-see also Excision, by site";
    private const string Fracture = "骨折（骨） （伴石膏管型） （伴夹板） （伴牵引装置）（闭合的）";
    private const string FractureEn = "fracture(bone)(with cast)(with splint)(withtraction device)(closed)";
    private const string AnkleSee = "踝―见 复位,骨折,腿";
    private const string AnkleSeeEn = "ankle-see Reduction, fracture, leg";
    private const string Leg = "腿（闭合的） NEC";
    private const string LegEn = "leg(closed) NEC";
    private const string Open = "开放性";
    private const string InternalFixation = "伴内固定";

    // Exactly one ankle-fracture operation with both operative conditions in that same text.
    // 内/外 is a retained subsite qualifier only; it is not an inferred tibial/fibular code.
    private static readonly Regex WholeOperation = new(
        @"\A(?:施行|予行|行)?(?<side>左侧|右侧|左|右)?(?<subsite>内|外)?踝骨折(?:切开|开放(?:性)?)复位(?:伴)?内固定(?:装置植入)?术?\z",
        RegexOptions.CultureInvariant);
    private static readonly char[] NameBoundary = ['（', '(', '―', '–', '—', '-', ' ', '\t'];
    private static readonly ConditionalWeakTable<Cm3IndexSnapshot, PlanSlot> Plans = new();

    private sealed record Plan(Cm3IndexNode Source, Cm3IndexNode Anchor, Cm3IndexNode Leaf);
    private sealed record PlanSlot(Plan? Value);

    internal static Cm3SeeResolution? Resolve(Cm3IndexSnapshot snapshot, string[] originalClips)
    {
        if (originalClips.Length == 0) return null;
        var first = WholeOperation.Match(originalClips[0]);
        if (!first.Success) return null;
        string side = first.Groups["side"].Value, subsite = first.Groups["subsite"].Value;
        foreach (var clip in originalClips.Skip(1))
        {
            var other = WholeOperation.Match(clip);
            if (!other.Success || other.Groups["side"].Value != side || other.Groups["subsite"].Value != subsite)
                return null;
        }
        var plan = Plans.GetValue(snapshot, source => new(BuildPlan(source))).Value;
        return plan is null ? null : new(plan.Leaf.NodeId, Referral(snapshot, plan), side.Length > 0, subsite.Length > 0);
    }

    internal static bool Verify(Cm3IndexSnapshot snapshot, Cm3PathCandidate item)
    {
        if (item.DirectiveReferral is not { } observed || item.Status != "UnresolvedIndexEvidence" ||
            item.MatchedNodeIds is not { Length: 0 } || item.QualityFlags is null ||
            !item.QualityFlags.Contains("SourceSeeReferralEvidence", StringComparer.Ordinal) ||
            !item.QualityFlags.Contains("SurfaceFormUnverified", StringComparer.Ordinal) ||
            !item.QualityFlags.Contains("MissingPathEvidence", StringComparer.Ordinal) ||
            !item.QualityFlags.Contains("Directive:See", StringComparer.Ordinal) ||
            !item.QualityFlags.Contains("IndexDirective", StringComparer.Ordinal) ||
            item.QualityFlags.Contains("SourceBilingualExtentEvidence", StringComparer.Ordinal) ||
            item.QualityFlags.Contains("SourceTerminologyAliasEvidence", StringComparer.Ordinal))
            return false;
        var plan = Plans.GetValue(snapshot, source => new(BuildPlan(source))).Value;
        if (plan is null) return false;
        var expected = Referral(snapshot, plan);
        var destination = snapshot.AncestorPathsByNode[plan.Leaf.NodeId].ToArray();
        var hasTargetSeeAlso = destination.Take(destination.Length - 1).Any(id =>
            snapshot.NodesById[id].Directives.Any(directive => directive.Kind == Cm3DirectiveKind.SeeAlso));
        if (item.QualityFlags.Contains("Directive:SeeAlso", StringComparer.Ordinal) != hasTargetSeeAlso ||
            item.QualityFlags.Contains("IndexDirectiveUnconsumed", StringComparer.Ordinal) != hasTargetSeeAlso)
            return false;
        return Same(item.SourceIds, destination) && Same(item.ExcelRows, Rows(snapshot, destination)) &&
            Same(item.MissingNodeIds, destination) && item.RawCodeE == plan.Leaf.CodeText &&
            item.OriginalPath == plan.Leaf.OriginalPath &&
            observed.Kind == expected.Kind && Same(observed.SourceIds, expected.SourceIds) &&
            Same(observed.SourceExcelRows, expected.SourceExcelRows) && observed.SourceRawCodeE == expected.SourceRawCodeE &&
            observed.SourceOriginalPath == expected.SourceOriginalPath && observed.DirectiveColumn == expected.DirectiveColumn &&
            observed.DirectiveRawText == expected.DirectiveRawText && Same(observed.TargetAnchorIds, expected.TargetAnchorIds) &&
            Same(observed.TargetAnchorExcelRows, expected.TargetAnchorExcelRows) &&
            observed.TargetAnchorOriginalPath == expected.TargetAnchorOriginalPath;
    }

    private static Plan? BuildPlan(Cm3IndexSnapshot snapshot)
    {
        // Reduction alone is not unique. Reposition is not Reduction, and another Reduction
        // vocabulary root is admissible only if it actually has fracture -> leg. Count before
        // validation so a competing second anchor cannot silently disappear.
        var anchors = (from rootId in snapshot.RootIds
                       let root = snapshot.NodesById[rootId]
                       where IsReductionRoot(root)
                       from fracture in Children(snapshot, root)
                       where Lead(fracture.PathSegment) == "骨折"
                       from leg in Children(snapshot, fracture)
                       where Lead(leg.PathSegment) == "腿"
                       select (Root: root, Fracture: fracture, Leg: leg)).Take(2).ToArray();
        if (anchors.Length != 1) return null;
        var chain = anchors[0];
        var rootName = chain.Root.PathSegment.Trim();
        var rootHasOtherReference = rootName.EndsWith(OtherReference, StringComparison.Ordinal);
        if (!Row(snapshot, chain.Root, rootName, "Reduction" + (rootHasOtherReference ? OtherReferenceEn : ""),
                coded: false, directive: rootHasOtherReference ? Cm3DirectiveKind.SeeAlso : null) ||
            !Row(snapshot, chain.Fracture, Fracture, FractureEn, coded: true) ||
            !Row(snapshot, chain.Leg, Leg, LegEn, coded: true))
            return null;

        // Source and target must share the actual fracture parent, not only its display label.
        var source = Unique(Children(snapshot, chain.Fracture), node => Lead(node.PathSegment) == "踝");
        if (source is null || !Row(snapshot, source, AnkleSee, AnkleSeeEn, coded: false, directive: Cm3DirectiveKind.See))
            return null;

        // The displayed closed ancestors are index defaults with an explicit open child. Do not
        // consume those labels or choose the fixation sibling under the closed default.
        var open = Unique(Children(snapshot, chain.Leg), node => Lead(node.PathSegment) is "开放性" or "开放" or "开放的");
        if (open is null || !Row(snapshot, open, Open, "open", coded: true)) return null;
        var fixation = Unique(Children(snapshot, open), node => Lead(node.PathSegment) is "伴内固定" or "内固定" or "伴内部固定");
        if (fixation is null || !Row(snapshot, fixation, InternalFixation, "with internal fixation", coded: true)) return null;
        return new(source, chain.Leg, fixation);
    }

    private static bool IsReductionRoot(Cm3IndexNode root)
    {
        var name = root.PathSegment.Trim();
        if (name.EndsWith(OtherReference, StringComparison.Ordinal))
            name = name[..^OtherReference.Length];
        if (name is not ("复位" or "复位术" or "复位术,减缩术" or "减缩术,复位术")) return false;
        var english = root.RawEnglish.Trim();
        return english == "Reduction" || english == "Reduction" + OtherReferenceEn;
    }

    private static bool Row(Cm3IndexSnapshot snapshot, Cm3IndexNode node, string chinese, string english,
        bool coded, Cm3DirectiveKind? directive = null)
    {
        if (node.PathSegment.Trim() != chinese ||
            snapshot.ReviewIssuesByNode.TryGetValue(node.NodeId, out var issues) &&
                issues.Any(issue => issue.Kind != Cm3IssueKind.IndexDirective))
            return false;
        if (directive is { } kind)
        {
            if (node.Directives.Length != 3 || !ExactDirective(node, "B", node.RawChinese, kind) ||
                !ExactDirective(node, "C", node.RawEnglish, kind) || !ExactDirective(node, "D", node.IndexName, kind))
                return false;
        }
        else if (!node.Directives.IsEmpty) return false;

        var e = node.CodeText;
        if (coded)
        {
            if (node.Code.Column.Form != Cm3CodeForm.Single ||
                node.Code.Chinese.Form != Cm3CodeForm.Single || node.Code.English.Form != Cm3CodeForm.Single ||
                node.Code.Chinese.Expression != e || node.Code.English.Expression != e)
                return false;
            chinese += " " + e;
            english += " " + e;
        }
        else if (e.Length != 0 || node.Code.Column.Form != Cm3CodeForm.Empty ||
                 node.Code.Chinese.Form != Cm3CodeForm.Empty || node.Code.English.Form != Cm3CodeForm.Empty)
            return false;
        return StripHierarchy(node.RawChinese, node.Level) == chinese && StripHierarchy(node.RawEnglish, node.Level) == english;
    }

    private static bool ExactDirective(Cm3IndexNode node, string column, string raw, Cm3DirectiveKind kind) =>
        node.Directives.Count(d => d.Column == column && d.Kind == kind && d.RawText == raw) == 1;

    private static string? StripHierarchy(string text, int level)
    {
        var raw = text.Trim();
        if (raw.Length < level) return null;
        for (int i = 0; i < level; i++)
            if (raw[i] is not ('―' or '–' or '—' or '-')) return null;
        return raw[level..].Trim();
    }

    private static string Lead(string text)
    {
        var name = text.Trim();
        int stop = name.IndexOfAny(NameBoundary);
        return stop < 0 ? name : name[..stop];
    }

    private static IEnumerable<Cm3IndexNode> Children(Cm3IndexSnapshot snapshot, Cm3IndexNode node)
        => snapshot.ChildrenByParentId.TryGetValue(node.NodeId, out var children)
            ? children.Select(id => snapshot.NodesById[id]) : [];

    private static Cm3IndexNode? Unique(IEnumerable<Cm3IndexNode> nodes, Func<Cm3IndexNode, bool> test)
    {
        var matches = nodes.Where(test).Take(2).ToArray();
        return matches.Length == 1 ? matches[0] : null;
    }

    private static Cm3DirectiveReferral Referral(Cm3IndexSnapshot snapshot, Plan plan)
    {
        var source = snapshot.AncestorPathsByNode[plan.Source.NodeId].ToArray();
        var target = snapshot.AncestorPathsByNode[plan.Anchor.NodeId].ToArray();
        return new("See", source, Rows(snapshot, source), plan.Source.CodeText, plan.Source.OriginalPath,
            "D", plan.Source.IndexName, target, Rows(snapshot, target), plan.Anchor.OriginalPath);
    }

    private static int[] Rows(Cm3IndexSnapshot snapshot, int[] path) =>
        path.Select(id => snapshot.NodesById[id].ExcelRow).ToArray();

    private static bool Same(int[]? observed, int[] expected) => observed is not null && observed.SequenceEqual(expected);
}
