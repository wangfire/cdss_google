using System.Collections.Frozen;
using System.Collections.Immutable;
using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;

namespace ICD.Engine.Infrastructure.Cm3;

public sealed record Cm3OperationPathReview(Cm3PathCandidate[] Candidates, string Status, int TotalCandidateCount);

public sealed record Cm3PathCandidate(int[] SourceIds, int[] ExcelRows, string RawCodeE, string OriginalPath,
    string Status, int[] MatchedNodeIds, int[] MissingNodeIds, string[] QualityFlags)
{
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public Cm3DirectiveReferral? DirectiveReferral { get; init; }
}

/// <summary>Audits literal evidence for one operation against a validated, read-only CM3 snapshot. No code or path is confirmed.</summary>
public static class Cm3OperationPathReviewer
{
    private const int CandidateLimit = 64;
    private const int InputLimit = 32;
    private const int ClipLimit = 512;
    private const int TotalLengthLimit = 4096;
    private const int DenseLengthLimit = 128;
    private const int AllocationLimit = 20_000;
    private const int AllocationDepthLimit = 64;

    private static readonly ConditionalWeakTable<Cm3IndexSnapshot, FrozenDictionary<string, Term[]>> Vocabulary = new();
    private static readonly ConditionalWeakTable<Cm3IndexSnapshot, FrozenDictionary<SurfaceKey, SurfaceTerm[]>> SurfaceVocabulary = new();
    private static readonly FrozenSet<string> WeakTerms = new[]
    {
        "切除", "切除术", "切开", "切开术", "清除", "清除术", "去除", "置换", "置换术", "置入", "置入术",
        "植入", "植入术", "固定", "固定术", "修补", "修补术", "修复", "修复术", "重建", "重建术",
        "复位", "复位术", "松解", "松解术", "分离", "缝合", "缝合术", "吻合", "吻合术", "清创", "清创术",
        "活检", "活组织检查", "移植", "移植术", "引流", "引流术", "扩张", "扩张术", "矫正术", "切断术",
        "开放式", "腹腔镜", "腹腔镜下", "内镜下", "关节镜下", "经皮", "经皮的", "子宫镜", "其他的",
        "附带的", "其他", "未指明", "未特指", "伴引流", "附加的", "待明确", "不伴", "a", "NEC", "NOS"
    }.ToFrozenSet(StringComparer.Ordinal);
    private static readonly string[] InvocationPrefixes = ["术中施行", "术中实施", "术中行", "施行", "实施", "予行", "行"];
    private static readonly string[] DenseConnectors = ["", "下行", "下施行", "下", "行"];
    private static readonly Regex DirectiveTail = new(
        @"(?:[―–—−-]\s*|[（(]\s*|\s+)(?:另见|参见|见|省略编码|不予编码|另编码|另加编码)",
        RegexOptions.CultureInvariant);
    private static readonly Regex ProcedureName = new(
        @"切除|切开|切断|清除|清扫|修补|修复|复位|固定|重建|引流|吻合|移植|置入|植入|置换|取出|拔除|去除|造瘘|扩张|穿刺|活检|松解|缝合|检查|成[形型]|术(?:\z|[（(、,，\s])",
        RegexOptions.CultureInvariant);

    private const string CodeToken = @"[0-9]{2}\.[0-9]{1,2}";
    private static readonly Regex CodeTail = new(
        $@"(?<![0-9.])(?<token>{CodeToken})(?:\s*[-―–—−－~～至](?:\s*{CodeToken})?|(?:\s*\[\s*{CodeToken}\s*\]|\s*[+＋]\s*{CodeToken})+)?\s*\z",
        RegexOptions.CultureInvariant);

    [Flags]
    private enum Alias { None = 0, Parentheses = 1, Directive = 2, CodeAnnotation = 4, Surface = 8, BilingualExtent = 16, UnspecifiedSourceSide = 32, Terminology = 64 }

    private readonly record struct Term(int Id, Alias Alias);
    private readonly record struct Evidence(int Clip, int Start, int End, Alias Alias, bool Anchor)
    {
        public bool Overlaps(Evidence other) => Clip == other.Clip && Start < other.End && other.Start < End;
    }

    public static Cm3OperationPathReview Review(Cm3IndexSnapshot snapshot, string[] matchTexts) =>
        ReviewCore(snapshot, matchTexts, exactTitleOnly: false);

    /// <summary>Review one complete, unclassified title against literal D only, without any partial lookup.</summary>
    public static Cm3OperationPathReview ReviewExactTitle(Cm3IndexSnapshot snapshot, string[] matchTexts) =>
        ReviewCore(snapshot, matchTexts, exactTitleOnly: true);

    /// <summary>Independently checks a projected direct See edge against the same authoritative snapshot.</summary>
    public static bool VerifyDirectSeeReferral(Cm3IndexSnapshot snapshot, Cm3PathCandidate candidate) =>
        Cm3SeeReferralResolver.Verify(snapshot, candidate);

    /// <summary>Checks the review-only region candidate against both independent branches of this snapshot.</summary>
    public static bool VerifyBilingualPelvicRegion(Cm3IndexSnapshot snapshot, Cm3PathCandidate candidate) =>
        Cm3BilingualPelvicRegionResolver.Verify(snapshot, candidate);

    /// <summary>Checks the local residual path and the unjoined, coherent exploration evidence.</summary>
    public static bool VerifyNamedNerveNec(Cm3IndexSnapshot snapshot, Cm3PathCandidate candidate, string[] matchTexts) =>
        Cm3NamedNerveNecResolver.Verify(snapshot, candidate, matchTexts);

    private static Cm3OperationPathReview ReviewCore(Cm3IndexSnapshot snapshot, string[] matchTexts, bool exactTitleOnly, Cm3TerminologyAliasRegistry? registryOverride = null)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (matchTexts is null || matchTexts.Length == 0)
            return new([], "NoUsableEvidence", 0);
        if (matchTexts.Length > InputLimit || matchTexts.Any(text => text is { Length: > ClipLimit }) ||
            matchTexts.Sum(text => (long)(text?.Length ?? 0)) > TotalLengthLimit)
            return new([], "EvidenceLimitExceeded", 0); // not searched

        var distinct = matchTexts.Where(text => !string.IsNullOrWhiteSpace(text))
            .Select(text => text.Trim()).Distinct(StringComparer.Ordinal).ToArray();
        // These strings do not carry document coordinates. An identical or contained repeat isn't proof
        // of a second observation. A physically repeated term inside one string retains two ranges.
        var clips = distinct.Where(piece => !distinct.Any(other =>
            other.Length > piece.Length && other.Contains(piece, StringComparison.Ordinal))).ToArray();
        if (clips.Length == 0)
            return new([], "NoUsableEvidence", 0);

        var terms = Vocabulary.GetValue(snapshot, BuildVocabulary);
        var found = new Dictionary<int, HashSet<Evidence>>();
        if (exactTitleOnly)
        {
            if (distinct.Length != 1) return new([], "NoCandidates", 0);
            if (ProcedureName.IsMatch(clips[0]) && IsAnchor(clips[0]) && terms.TryGetValue(clips[0], out var wholeTitle))
                foreach (var term in wholeTitle.Where(term => term.Alias == Alias.None))
                    found[term.Id] = [new(0, 0, clips[0].Length, Alias.None, true)];
        }
        else
        {
            for (int i = 0; i < clips.Length; i++)
                ReadClip(snapshot, terms, clips[i], i, found);
        }

        var candidateIds = EligibleIds(snapshot, found);
        if (candidateIds.Length == 0 && !exactTitleOnly)
        {
            // Do not change any 3B candidate set. Surface-only retrieval never supplies a counted leaf.
            found = ReadSurfaceForms(snapshot, distinct);
            candidateIds = EligibleIds(snapshot, found)
                .Where(id => found[id].Any(use => (use.Alias & Alias.Surface) != 0)).ToArray();
        }
        if (candidateIds.Length == 0 && !exactTitleOnly)
        {
            found = ReadBilingualExtentForms(snapshot, distinct);
            candidateIds = EligibleIds(snapshot, found);
        }

        if (candidateIds.Length == 0 && !exactTitleOnly)
        {
            var registry = registryOverride ?? Cm3TerminologyAliasRegistry.Embedded;
            found = ReadTerminologyAliasForms(snapshot, distinct, registry.ActiveRule);
            candidateIds = EligibleIds(snapshot, found);
        }

        if (candidateIds.Length == 0 && Cm3SeeReferralResolver.Resolve(snapshot, distinct) is { } referred)
        {
            var item = BuildCandidate(snapshot, referred.TargetId, []);
            var flags = new SortedSet<string>(item.QualityFlags, StringComparer.Ordinal)
                { "SourceSeeReferralEvidence", "SurfaceFormUnverified", "IndexDirective", "Directive:See" };
            if (flags.Contains("Directive:SeeAlso")) flags.Add("IndexDirectiveUnconsumed");
            if (referred.SideUnspecified) flags.Add("SourceLateralityUnspecified");
            if (referred.SubsiteUnspecified) flags.Add("SourceSubsiteUnspecified");
            return new([item with { Status = "UnresolvedIndexEvidence", DirectiveReferral = referred.Referral,
                QualityFlags = flags.ToArray() }], "ReviewOnly", 1);
        }

        if (candidateIds.Length == 0 && !exactTitleOnly &&
            Cm3BilingualPelvicRegionResolver.Resolve(snapshot, distinct) is int regionId)
        {
            var item = BuildCandidate(snapshot, regionId, []);
            var flags = new SortedSet<string>(item.QualityFlags, StringComparer.Ordinal)
                { Cm3BilingualPelvicRegionResolver.EvidenceFlag, "SurfaceFormUnverified" };
            return new([item with { QualityFlags = flags.ToArray() }], "ReviewOnly", 1);
        }

        if (candidateIds.Length == 0 && !exactTitleOnly &&
            Cm3NamedNerveNecResolver.Resolve(snapshot, matchTexts) is { } nerve)
        {
            var item = BuildCandidate(snapshot, nerve.TargetId, []);
            var flags = new SortedSet<string>(item.QualityFlags, StringComparer.Ordinal)
            {
                Cm3NamedNerveNecResolver.EvidenceFlag, Cm3NamedNerveNecResolver.SpecificNerveUnverified,
                Cm3NamedNerveNecResolver.NecApplicabilityUnverified, "SurfaceFormUnverified", "IndexDirectiveUnconsumed"
            };
            if (nerve.SourceSideUnspecified) flags.Add("SourceLateralityUnspecified");
            return new([item with { QualityFlags = flags.ToArray() }], "ReviewOnly", 1);
        }

        if (candidateIds.Length == 0)
            return new([], "NoCandidates", 0);

        return new(candidateIds.Take(CandidateLimit).Select(id => BuildCandidate(snapshot, id, found)).ToArray(),
            candidateIds.Length > CandidateLimit ? "CandidateLimitExceeded" : "ReviewOnly", candidateIds.Length);
    }

    private static int[] EligibleIds(Cm3IndexSnapshot snapshot, Dictionary<int, HashSet<Evidence>> found) =>
        found.Keys.Where(id => HasTerminalEvidence(snapshot.NodesById[id]) &&
                HasGroundedAnchor(snapshot.AncestorPathsByNode[id], found) && AllowsActionGroundedPath(snapshot, id, found))
            .OrderBy(id => snapshot.NodesById[id].ExcelRow).ThenBy(id => id).ToArray();

    // This is an exact-word grammar, not a synonym map. The same surface key must be supported
    // by the original D labels on one path, with no dropped extent or opposite-signed side.
    private static readonly Regex SurfaceAction = new(
        "切除|切开|切断|切取|探查|活检|清创|清扫|修补|修复|重建|引流|吻合|缝合|置换|移植|松解|离断|固定|取出|摘除|取石|分离|成形|成型|造口|造瘘|栓塞|结扎|减压|灌洗|复位|植入|清除",
        RegexOptions.CultureInvariant);
    private static readonly Regex SurfaceObject = new(
        @"\A[\u3400-\u9fff]{0,18}(?:甲|盂|腺|腔|部|叶|骨|膜|根|段|腱|韧带|动脉|静脉|神经|筋膜|阑尾|胆囊|胃|肠|肾|肺|肝|脾|膀胱|血肿|粘连|卵巢|子宫)\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex DisallowedSurface = new(
        @"[及与和并或等]|(?:未行|未予|不予|未能|不能|无法|否认|拟行|计划|建议|考虑|随后|同时|术前|术后|然后|残留|多处|其他|未特指|入路)",
        RegexOptions.CultureInvariant);
    private static readonly Regex SurfaceSide = new(@"\A(?:两侧|双侧|左侧|右侧|左|右|双)", RegexOptions.CultureInvariant);
    private const string ExtentWords = "部分|全层|全段|全长|全部|大部|次全|亚全|近全|局部|节段性|楔形|广泛|根治性|完全";
    private static readonly Regex SurfaceExtentStart = new(@"\A(?:" + ExtentWords + ")", RegexOptions.CultureInvariant);
    private static readonly Regex SurfaceExtentEnd = new("(?:" + ExtentWords + @")\z", RegexOptions.CultureInvariant);

    private readonly record struct SurfaceKey(string Object, string Action, string Extent);
    private readonly record struct SurfaceQuery(SurfaceKey Key, string Side, int ActionStart, int ActionEnd);
    private readonly record struct SurfaceTerm(int Id, int ActionParent, string RequiredSide, Alias Alias);
    private readonly record struct SurfaceSubject(string Object, string Side, string Extent);

    private static Dictionary<int, HashSet<Evidence>> ReadSurfaceForms(Cm3IndexSnapshot snapshot, string[] clips)
    {
        var found = new Dictionary<int, HashSet<Evidence>>();
        var queries = clips.Select(clip => ParseSurface(clip, stripInvocation: true)).ToArray();
        if (queries.Length == 0 || queries.Any(query => !query.HasValue)) return found;
        var typed = queries.Select(query => query!.Value).ToArray();
        if (typed.Any(query => query.Key != typed[0].Key || query.Side != typed[0].Side))
            return found;

        var vocabulary = SurfaceVocabulary.GetValue(snapshot, BuildSurfaceVocabulary);
        if (!vocabulary.TryGetValue(typed[0].Key, out var entries)) return found;
        for (int i = 0; i < typed.Length; i++)
        {
            var query = typed[i];
            var clip = clips[i];
            foreach (var entry in entries)
            {
                if (entry.RequiredSide != query.Side) continue;
                Add(entry.Id, new(i, 0, clip.Length, entry.Alias | Alias.Surface, true));
                if (entry.ActionParent == 0) continue;
                var wholeParentName = snapshot.NodesById[entry.ActionParent].PathSegment.Trim();
                if (clip.AsSpan(query.ActionStart, query.ActionEnd - query.ActionStart).SequenceEqual(wholeParentName))
                    Add(entry.ActionParent, new(i, query.ActionStart, query.ActionEnd, Alias.None, false));
            }
        }
        return found;

        void Add(int nodeId, Evidence use)
        {
            if (!found.TryGetValue(nodeId, out var uses)) found.Add(nodeId, uses = []);
            uses.Add(use);
        }
    }

    private static FrozenDictionary<SurfaceKey, SurfaceTerm[]> BuildSurfaceVocabulary(Cm3IndexSnapshot snapshot)
    {
        var result = new Dictionary<SurfaceKey, HashSet<SurfaceTerm>>();
        foreach (var node in snapshot.NodesById.Values.Where(HasTerminalEvidence))
        {
            var name = SurfaceName(node, out var flags);
            if (node.ParentId == 0)
            {
                var normal = ParseSurface(name, stripInvocation: false);
                if (normal is { } direct)
                    Add(direct.Key, new(node.NodeId, 0, direct.Side, flags));
                else
                {
                    // ICD source shape: a named anatomical subpart + action, then its explicit organ.
                    // No joining of multiple procedures, unknown subparts, or referral target text.
                    var comma = name.IndexOfAny([',', '，']);
                    if (comma <= 0) continue;
                    var subpart = ParseSurface(name[..comma], stripInvocation: false);
                    var organ = ParseSubject(name[(comma + 1)..].Trim());
                    if (subpart is { } left && organ is { } right &&
                        left.Side.Length == 0 && left.Key.Extent.Length == 0 &&
                        right.Side.Length == 0 && right.Extent.Length == 0 && left.Key.Object.EndsWith('部'))
                        Add(left.Key with { Object = right.Object + left.Key.Object }, new(node.NodeId, 0, "", flags));
                }
                continue;
            }

            var parent = snapshot.NodesById[node.ParentId];
            if (parent.ParentId != 0 || ParseSubject(name) is not { } subject) continue;
            var actionName = SurfaceName(parent, out _);
            var action = SurfaceAction.Match(actionName);
            if (action.Success && action.Index == 0 &&
                (actionName == action.Value || actionName == action.Value + "术"))
                Add(new(subject.Object, action.Value, subject.Extent), new(node.NodeId, parent.NodeId, subject.Side, flags));
        }

        return result.ToFrozenDictionary(pair => pair.Key, pair => pair.Value.OrderBy(entry => entry.Id).ToArray());

        void Add(SurfaceKey key, SurfaceTerm entry)
        {
            if (!result.TryGetValue(key, out var entries)) result.Add(key, entries = []);
            entries.Add(entry);
        }
    }

    private static string SurfaceName(Cm3IndexNode node, out Alias flags)
    {
        var name = node.PathSegment.Trim();
        flags = Alias.None;
        if (node.Directives.IsEmpty) return name;
        var cutoff = DirectiveTail.Match(name);
        if (!cutoff.Success || cutoff.Index == 0) return name;
        flags = Alias.Directive;
        return name[..cutoff.Index].TrimEnd();
    }

    private static SurfaceQuery? ParseSurface(string text, bool stripInvocation)
    {
        int start = 0, end = text.Length;
        Trim(text, ref start, ref end);
        if (stripInvocation)
        {
            foreach (var prefix in InvocationPrefixes)
            {
                if (end - start <= prefix.Length || !text.AsSpan(start, prefix.Length).SequenceEqual(prefix)) continue;
                start += prefix.Length;
                Trim(text, ref start, ref end);
                break;
            }
        }
        if (end - start is < 3 or > 30) return null;
        var clause = text[start..end];
        if (DisallowedSurface.IsMatch(clause)) return null;
        var hasSuffix = clause.EndsWith('术');
        var core = hasSuffix ? clause[..^1] : clause;
        var actions = SurfaceAction.Matches(core);
        if (actions.Count != 1) return null;
        var action = actions[0];
        var actionEnd = action.Index + action.Length;
        if (action.Index > 0 && actionEnd != core.Length) return null;
        var rawSubject = action.Index == 0 ? core[actionEnd..] : core[..action.Index];
        if (ParseSubject(rawSubject) is not { } subject) return null;
        return new(new(subject.Object, action.Value, subject.Extent), subject.Side,
            start + action.Index, start + actionEnd + (hasSuffix && actionEnd == core.Length ? 1 : 0));
    }

    private static SurfaceSubject? ParseSubject(string raw)
    {
        if (DisallowedSurface.IsMatch(raw)) return null;
        var objectText = raw;
        var extent = TakePrefix(ref objectText, SurfaceExtentStart);
        var side = TakePrefix(ref objectText, SurfaceSide);
        if (SurfaceSide.IsMatch(objectText)) return null;
        var middleExtent = TakePrefix(ref objectText, SurfaceExtentStart);
        var trailingExtent = SurfaceExtentEnd.Match(objectText);
        if ((extent.Length > 0 ? 1 : 0) + (middleExtent.Length > 0 ? 1 : 0) + (trailingExtent.Success ? 1 : 0) > 1)
            return null;
        if (trailingExtent.Success) objectText = objectText[..trailingExtent.Index];
        if (extent.Length == 0) extent = middleExtent.Length > 0 ? middleExtent : trailingExtent.Value;
        if (objectText.Length < 2 || !SurfaceObject.IsMatch(objectText) || objectText.StartsWith('术')) return null;
        return new(objectText, side, extent);
    }

    private static string TakePrefix(ref string text, Regex pattern)
    {
        var match = pattern.Match(text);
        if (!match.Success) return "";
        text = text[match.Length..];
        return match.Value;
    }

    private const string VerifiedChineseExtent = "次全";
    private const string VerifiedEnglishExtent = "subtotal";
    private static readonly ConditionalWeakTable<Cm3IndexSnapshot, FrozenDictionary<SurfaceKey, BilingualExtentTerm[]>>
        BilingualExtentVocabulary = new();
    private static readonly Regex ChineseSourceSide = new(@"左|右|双|两侧|单侧|同侧|对侧", RegexOptions.CultureInvariant);
    private static readonly Regex EnglishSourceSide = new(
        @"\b(?:left|right|bilateral|unilateral|both sides|one[- ]sided|ipsilateral|contralateral)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private readonly record struct BilingualExtentTerm(int Id, string Side);

    private static Dictionary<int, HashSet<Evidence>> ReadBilingualExtentForms(Cm3IndexSnapshot snapshot, string[] clips)
    {
        var found = new Dictionary<int, HashSet<Evidence>>();
        var parsed = clips.Select(clip => ParseSurface(clip, stripInvocation: true)).ToArray();
        if (parsed.Length == 0 || parsed.Any(part => !part.HasValue)) return found;
        var queries = parsed.Select(part => part!.Value).ToArray();
        var first = queries[0];
        if (first.Key.Extent != VerifiedChineseExtent ||
            queries.Any(query => query.Key != first.Key || query.Side != first.Side))
            return found;

        var vocabulary = BilingualExtentVocabulary.GetValue(snapshot, BuildBilingualExtentVocabulary);
        if (!vocabulary.TryGetValue(first.Key, out var terms)) return found;
        foreach (var term in terms)
        {
            if (term.Side.Length > 0 && term.Side != first.Side) continue;
            var flags = Alias.Surface | Alias.BilingualExtent;
            if (term.Side.Length == 0 && first.Side.Length > 0) flags |= Alias.UnspecifiedSourceSide;
            // The independent translations license retrieval only. Neither the action root with
            // its recorded qualifications nor the bilingual range label is consumed as literal D.
            found[term.Id] = [new(0, 0, clips[0].Length, flags, true)];
        }
        return found;
    }

    private static FrozenDictionary<SurfaceKey, BilingualExtentTerm[]> BuildBilingualExtentVocabulary(Cm3IndexSnapshot snapshot)
    {
        var result = new Dictionary<SurfaceKey, List<BilingualExtentTerm>>();
        var witnessRoots = snapshot.NodesById.Values.Where(node => node.ParentId != 0 &&
                (node.PathSegment.Trim() is VerifiedChineseExtent or "次全的") &&
                !snapshot.ReviewIssuesByNode.ContainsKey(node.NodeId) &&
                ReadBilingualFields(snapshot, node) is { En: VerifiedEnglishExtent })
            .Select(node => snapshot.AncestorPathsByNode[node.NodeId][0]).Distinct().Take(2).Count();
        if (witnessRoots < 2) return FrozenDictionary<SurfaceKey, BilingualExtentTerm[]>.Empty;

        foreach (var node in snapshot.NodesById.Values)
        {
            if (node.Level != 1 || node.ParentId == 0 ||
                node.PathSegment.Trim() is not ("部分或大部" or "部分或大部 NEC") ||
                ReadBilingualFields(snapshot, node) is not { } extent)
                continue;
            if (extent is not ("部分或大部", "partial or subtotal") and
                not ("部分或大部 NEC", "partial or subtotal NEC"))
                continue;

            var parent = snapshot.NodesById[node.ParentId];
            if (parent.ParentId != 0 || parent.Level != 0 ||
                ReadBilingualFields(snapshot, parent) is not { } source)
                continue;
            var hasNec = source.Zh.EndsWith(" NEC", StringComparison.Ordinal);
            if (hasNec != source.En.EndsWith(" NEC", StringComparison.Ordinal)) continue;
            var literal = hasNec ? source.Zh[..^4] : source.Zh;
            if (ParseSurface(literal, stripInvocation: false) is not { } operation ||
                operation.Key.Extent.Length > 0 || !HasConsistentBilingualSide(source.Zh, source.En, operation.Side))
                continue;

            var key = operation.Key with { Extent = VerifiedChineseExtent };
            if (!result.TryGetValue(key, out var terms)) result.Add(key, terms = []);
            terms.Add(new(node.NodeId, operation.Side));
        }
        return result.ToFrozenDictionary(pair => pair.Key, pair => pair.Value.OrderBy(term => term.Id).ToArray());
    }

    private static (string Zh, string En)? ReadBilingualFields(Cm3IndexSnapshot snapshot, Cm3IndexNode node)
    {
        var code = node.CodeText;
        if (!node.Directives.IsEmpty || node.Code.Column.Form != Cm3CodeForm.Single ||
            node.Code.Chinese.Form != Cm3CodeForm.Single || node.Code.English.Form != Cm3CodeForm.Single ||
            node.Code.Chinese.Expression != code || node.Code.English.Expression != code ||
            snapshot.ReviewIssuesByNode.TryGetValue(node.NodeId, out var issues) &&
                issues.Any(issue => issue.Kind == Cm3IssueKind.NumericCodeCell))
            return null;
        var zh = LiteralWithoutCode(node.RawChinese, code);
        var en = LiteralWithoutCode(node.RawEnglish, code);
        return zh is not null && en is not null && zh == node.PathSegment.Trim() ? (zh, en) : null;
    }

    private static string? LiteralWithoutCode(string value, string code)
    {
        var raw = value.Trim();
        var end = raw.Length - code.Length;
        if (end <= 0 || !raw.EndsWith(code, StringComparison.Ordinal) || !char.IsWhiteSpace(raw[end - 1]))
            return null;
        return raw[..end].TrimStart('―', '–', '—', '-', ' ', '\t').Trim();
    }

    private static bool HasConsistentBilingualSide(string chinese, string english, string indexedSide)
    {
        var cn = ChineseSourceSide.Matches(chinese);
        var en = EnglishSourceSide.Matches(english);
        if (indexedSide.Length == 0) return cn.Count == 0 && en.Count == 0;
        if (cn.Count != 1) return false;
        var required = indexedSide switch
        {
            "左" or "左侧" => "left",
            "右" or "右侧" => "right",
            "双" or "双侧" or "两侧" => "bilateral",
            _ => ""
        };
        return required.Length > 0 && en.All(term => string.Equals(term.Value, required, StringComparison.OrdinalIgnoreCase) ||
            required == "bilateral" && string.Equals(term.Value, "both sides", StringComparison.OrdinalIgnoreCase));
    }

    // CM3-TERM-BIOPSY v1 uses the single approved term rule in the fixed embedded registry.
    // LOINC LP20669-5 (zh-CN) and the evidence register under knowledge support the word pair only.
    private static readonly ConditionalWeakTable<Cm3IndexSnapshot, FrozenDictionary<string, TerminologyAliasTerm[]>>
        BiopsyVocabulary = new();
    private static readonly Regex BiopsyOrgan = new(
        @"\A[\u3400-\u9fff]{1,17}(?:腺|脏|肾|肺|肝|脾|胃|肠|胰|阑尾|胆囊|卵巢|子宫|膀胱|脑|骨)\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex BiopsyChineseRoute = new(
        "开放|闭合|经皮|经口|经鼻|经阴道|经尿道|腔镜|内镜|超声|引导|导引|针吸|抽吸|穿刺|钳取|切取|切开|切除|液体|细针|细胞学",
        RegexOptions.CultureInvariant);
    private static readonly Regex BiopsyNonProcedure = new(
        "报告|结果|既往|曾行|计划|建议|拟|未|不行|不做|取消|标本|病理提示",
        RegexOptions.CultureInvariant);
    private static readonly Regex BiopsyEnglishOrgan = new(
        @"\A[A-Za-z]+(?: [A-Za-z]+){0,5}\z",
        RegexOptions.CultureInvariant);
    private static readonly Regex BiopsyEnglishRoute = new(
        @"\b(?:open|closed|percutaneous|needle|core|surgical|aspirat\w*|incisional|excisional|liquid|guided|endoscop\w*|laparoscop\w*|thoracoscop\w*|via|through|forceps)\b",
        RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private readonly record struct TerminologyAliasTerm(int Id, string Side);

    private static Dictionary<int, HashSet<Evidence>> ReadTerminologyAliasForms(Cm3IndexSnapshot snapshot, string[] clips, Cm3TerminologyAliasRule? rule)
    {
        var found = new Dictionary<int, HashSet<Evidence>>();
        if (rule is not { RuleKind: Cm3TerminologyAliasRegistry.ApprovedRuleKind } approved ||
            clips.Length == 0 || clips.Any(text => BiopsyChineseRoute.IsMatch(text) || BiopsyNonProcedure.IsMatch(text)))
            return found;
        var parsed = clips.Select(clip => ParseSurface(clip, stripInvocation: true)).ToArray();
        if (parsed.Any(part => !part.HasValue)) return found;
        var queries = parsed.Select(part => part!.Value).ToArray();
        var first = queries[0];
        if (first.Key.Action != approved.Alias || first.Key.Extent.Length > 0 || !BiopsyOrgan.IsMatch(first.Key.Object) ||
            queries.Any(query => query.Key != first.Key || query.Side != first.Side))
            return found;

        var vocabulary = BiopsyVocabulary.GetValue(snapshot, book => BuildBiopsyVocabulary(book, approved));
        if (!vocabulary.TryGetValue(first.Key.Object, out var terms)) return found;
        foreach (var term in terms)
        {
            if (term.Side.Length > 0 && term.Side != first.Side) continue;
            var flags = Alias.Surface | Alias.Terminology;
            if (term.Side.Length == 0 && first.Side.Length > 0) flags |= Alias.UnspecifiedSourceSide;
            // The lexical short form does not consume the canonical parent or any target
            // qualifier, even when the target organ is letter-for-letter present in the input.
            found[term.Id] = [new(0, 0, clips[0].Length, flags, true)];
        }
        return found;
    }

    private static FrozenDictionary<string, TerminologyAliasTerm[]> BuildBiopsyVocabulary(Cm3IndexSnapshot snapshot, Cm3TerminologyAliasRule rule)
    {
        var result = new Dictionary<string, List<TerminologyAliasTerm>>(StringComparer.Ordinal);
        foreach (var node in snapshot.NodesById.Values)
        {
            if (node.Level != 1 || node.ParentId == 0 || ReadBilingualFields(snapshot, node) is not { } source)
                continue;
            var parent = snapshot.NodesById[node.ParentId];
            if (parent.Level != 0 || parent.ParentId != 0 || !parent.Directives.IsEmpty ||
                parent.PathSegment.Trim() != rule.Canonical || parent.RawChinese.Trim() != rule.Canonical ||
                parent.RawEnglish.Trim() != rule.English || !string.IsNullOrWhiteSpace(parent.CodeText) ||
                parent.Code.Column.Form != Cm3CodeForm.Empty || parent.Code.Chinese.Form != Cm3CodeForm.Empty ||
                parent.Code.English.Form != Cm3CodeForm.Empty)
                continue;

            // Only the exact organ at level one is eligible. A terminal NEC is an
            // unconsumed source qualifier, not an inferred route or a matched label.
            var hasNec = source.Zh.EndsWith(" NEC", StringComparison.Ordinal);
            if (hasNec != source.En.EndsWith(" NEC", StringComparison.Ordinal)) continue;
            var zhOrgan = hasNec ? source.Zh[..^4] : source.Zh;
            var enOrgan = hasNec ? source.En[..^4] : source.En;
            if (BiopsyChineseRoute.IsMatch(zhOrgan) || !BiopsyEnglishOrgan.IsMatch(enOrgan) ||
                BiopsyEnglishRoute.IsMatch(enOrgan) || ParseSubject(zhOrgan) is not { } target ||
                target.Extent.Length != 0 || !BiopsyOrgan.IsMatch(target.Object) ||
                !HasConsistentBilingualSide(source.Zh, source.En, target.Side))
                continue;

            if (!result.TryGetValue(target.Object, out var terms)) result.Add(target.Object, terms = []);
            terms.Add(new(node.NodeId, target.Side));
        }
        return result.ToFrozenDictionary(pair => pair.Key, pair => pair.Value.OrderBy(term => term.Id).ToArray(),
            StringComparer.Ordinal);
    }

    private static FrozenDictionary<string, Term[]> BuildVocabulary(Cm3IndexSnapshot snapshot)
    {
        var index = new Dictionary<string, HashSet<Term>>(StringComparer.Ordinal);
        foreach (var node in snapshot.NodesById.Values)
        {
            var name = node.PathSegment.Trim();
            Add(name, node.NodeId, Alias.None);
            var flags = Alias.None;
            if (!node.Directives.IsEmpty)
            {
                var marker = DirectiveTail.Match(name);
                if (marker.Success && marker.Index > 0)
                {
                    name = name[..marker.Index].TrimEnd();
                    flags |= Alias.Directive;
                    Add(name, node.NodeId, flags);
                }
            }

            var code = CodeTail.Match(name);
            if (code.Success && code.Index > 0 && IsSourceToken(node.Code, code.Groups["token"].Value))
            {
                name = name[..code.Index].TrimEnd();
                flags |= Alias.CodeAnnotation;
                Add(name, node.NodeId, flags);
            }

            var bare = WithoutTrailingParentheses(name);
            if (bare != name)
                Add(bare, node.NodeId, flags | Alias.Parentheses);
        }
        return index.ToFrozenDictionary(pair => pair.Key, pair => pair.Value.OrderBy(term => term.Id).ToArray(),
            StringComparer.Ordinal);

        void Add(string name, int id, Alias flags)
        {
            if (name.Length == 0 || !name.Any(char.IsLetter)) return; // never match an E/number by itself
            if (!index.TryGetValue(name, out var entries)) index.Add(name, entries = []);
            entries.Add(new(id, flags));
        }
    }

    private static bool IsSourceToken(Cm3CodeEvidence code, string token) =>
        code.Column.Tokens.Contains(token) || code.Chinese.Tokens.Contains(token) || code.English.Tokens.Contains(token);

    private static string WithoutTrailingParentheses(string name)
    {
        var end = name.Length;
        while (end > 0 && name[end - 1] is ('）' or ')'))
        {
            // Only balanced terminal groups are aliases. Never remove NEC/NOS or a qualifier elsewhere.
            char open = name[end - 1] == '）' ? '（' : '(';
            char close = name[end - 1];
            var depth = 1;
            var i = end - 2;
            for (; i >= 0; i--)
            {
                if (name[i] == close) depth++;
                if (name[i] == open && --depth == 0) break;
            }
            if (i <= 0) break;
            end = i;
            while (end > 0 && char.IsWhiteSpace(name[end - 1])) end--;
        }
        return name[..end];
    }

    private static void ReadClip(Cm3IndexSnapshot snapshot, FrozenDictionary<string, Term[]> terms, string text, int clip,
        Dictionary<int, HashSet<Evidence>> found)
    {
        ReadFragment(0, text.Length);
        var begin = 0;
        var depth = 0;
        for (int i = 0; i < text.Length; i++)
        {
            if (text[i] is '(' or '（' or '[' or '【') depth++;
            if (depth > 0 && text[i] is (')' or '）' or ']' or '】')) depth--;
            if (depth != 0 || text[i] is not ('，' or '、' or '；' or ';' or '。' or '\r' or '\n')) continue;
            ReadFragment(begin, i);
            begin = i + 1;
        }
        if (begin > 0) ReadFragment(begin, text.Length);

        void ReadFragment(int start, int end)
        {
            Trim(text, ref start, ref end);
            if (start >= end) return;
            ReadPart(start, end);
            foreach (var prefix in InvocationPrefixes)
            {
                if (end - start <= prefix.Length || !text.AsSpan(start, prefix.Length).SequenceEqual(prefix)) continue;
                int after = start + prefix.Length, finish = end;
                Trim(text, ref after, ref finish);
                ReadPart(after, finish);
            }
        }

        void ReadPart(int start, int end)
        {
            if (Find(start, end, out var whole, out var anchor))
                foreach (var term in whole) Add(term, start, end, anchor);

            // Apart from delimited atoms, allow only two whole adjacent index terms on the same true
            // path, with a small neutral connector. No general substring scan across body prose.
            if (end - start > DenseLengthLimit) return;
            for (int split = start + 1; split < end; split++)
            {
                int leftEnd = split, leftStart = start;
                Trim(text, ref leftStart, ref leftEnd);
                if (!Find(leftStart, leftEnd, out var left, out var leftAnchor)) continue;
                foreach (var join in DenseConnectors)
                {
                    int rightStart = split, rightEnd = end;
                    Trim(text, ref rightStart, ref rightEnd);
                    if (rightEnd - rightStart <= join.Length ||
                        !text.AsSpan(rightStart, join.Length).SequenceEqual(join)) continue;
                    rightStart += join.Length;
                    Trim(text, ref rightStart, ref rightEnd);
                    if (!Find(rightStart, rightEnd, out var right, out var rightAnchor) || !leftAnchor && !rightAnchor) continue;
                    var bareAction = IsSurfaceActionName(text[leftStart..leftEnd]) || IsSurfaceActionName(text[rightStart..rightEnd]);
                    foreach (var l in left)
                    foreach (var r in right)
                    {
                        if (l.Id == r.Id || !Related(snapshot, l.Id, r.Id) || (bareAction && snapshot.NodesById[l.Id].ParentId != r.Id && snapshot.NodesById[r.Id].ParentId != l.Id)) continue;
                        Add(l, leftStart, leftEnd, leftAnchor);
                        Add(r, rightStart, rightEnd, rightAnchor);
                    }
                }
            }
        }

        bool Find(int begin, int end, out Term[] result, out bool anchor)
        {
            if (begin < end)
            {
                var piece = text[begin..end];
                if (terms.TryGetValue(piece, out var hits))
                {
                    result = hits;
                    anchor = IsAnchor(piece);
                    return true;
                }
            }
            result = [];
            anchor = false;
            return false;
        }

        void Add(Term term, int start, int end, bool anchor)
        {
            if (!found.TryGetValue(term.Id, out var hits)) found.Add(term.Id, hits = []);
            hits.Add(new(clip, start, end, term.Alias, anchor));
        }
    }

    private static bool IsSurfaceActionName(string text)
    {
        var action = SurfaceAction.Match(text);
        return action.Success && action.Index == 0 && (text == action.Value || text == action.Value + "术");
    }

    private static bool Related(Cm3IndexSnapshot snapshot, int a, int b) =>
        snapshot.AncestorPathsByNode[a].Contains(b) || snapshot.AncestorPathsByNode[b].Contains(a);

    private static void Trim(string text, ref int start, ref int end)
    {
        while (start < end && char.IsWhiteSpace(text[start])) start++;
        while (end > start && char.IsWhiteSpace(text[end - 1])) end--;
    }

    private static bool IsAnchor(string text) =>
        text.Count(char.IsLetter) >= 4 && !WeakTerms.Contains(text) &&
        !text.EndsWith("入路", StringComparison.Ordinal) && !text.EndsWith("腹路", StringComparison.Ordinal) &&
        !text.StartsWith("其他", StringComparison.Ordinal) && !text.StartsWith("未特指", StringComparison.Ordinal) &&
        (!text.StartsWith('伴') || text.EndsWith('术'));

    private static bool AllowsActionGroundedPath(Cm3IndexSnapshot snapshot, int terminal,
        Dictionary<int, HashSet<Evidence>> found)
    {
        // An E cell and a string naming only an anatomic site must not look like a complete
        // procedure. Incomplete paths and genuinely unresolved source rows can still be audited.
        var path = snapshot.AncestorPathsByNode[terminal];
        if (path.Any(id => !found.TryGetValue(id, out var hits) || !hits.Any(hit => hit.Alias == Alias.None)))
            return true;
        if (string.IsNullOrWhiteSpace(snapshot.NodesById[terminal].CodeText)) return true;
        return path.Any(id => snapshot.ReviewIssuesByNode.ContainsKey(id) || !snapshot.NodesById[id].Directives.IsEmpty ||
            ProcedureName.IsMatch(snapshot.NodesById[id].PathSegment.Trim()));
    }

    private static bool HasTerminalEvidence(Cm3IndexNode node) => !string.IsNullOrWhiteSpace(node.CodeText) ||
        !node.Directives.IsEmpty || node.Code.Chinese.Form != Cm3CodeForm.Empty || node.Code.English.Form != Cm3CodeForm.Empty;

    private static bool HasGroundedAnchor(ImmutableArray<int> path, Dictionary<int, HashSet<Evidence>> found)
    {
        var terminal = found[path[^1]];
        if (terminal.Any(hit => hit.Anchor)) return true;
        foreach (var ancestor in path.Take(path.Length - 1))
        {
            if (found.TryGetValue(ancestor, out var parent) && parent.Any(hit => hit.Anchor &&
                    terminal.Any(leaf => !leaf.Overlaps(hit))))
                return true;
        }
        return false;
    }

    private static Cm3PathCandidate BuildCandidate(Cm3IndexSnapshot snapshot, int id,
        Dictionary<int, HashSet<Evidence>> found)
    {
        var node = snapshot.NodesById[id];
        var path = snapshot.AncestorPathsByNode[id];
        var matched = Allocate(path, found, out bool capped);
        var missing = path.Where(key => !matched.Contains(key)).ToArray();
        var flags = new SortedSet<string>(StringComparer.Ordinal);
        bool unresolved = false;
        foreach (var sourceId in path)
        {
            if (snapshot.ReviewIssuesByNode.TryGetValue(sourceId, out var issues))
            {
                unresolved = true;
                foreach (var issue in issues) flags.Add(issue.Kind.ToString());
            }
            foreach (var directive in snapshot.NodesById[sourceId].Directives)
            {
                unresolved = true;
                flags.Add("Directive:" + directive.Kind);
            }
        }
        foreach (var sourceId in missing)
        {
            if (!found.TryGetValue(sourceId, out var possibilities)) continue;
            foreach (var occurrence in possibilities)
            {
                if ((occurrence.Alias & Alias.Parentheses) != 0) flags.Add("ParentheticalQualifierUnverified");
                if ((occurrence.Alias & Alias.Directive) != 0) flags.Add("IndexDirectiveUnconsumed");
                if ((occurrence.Alias & Alias.CodeAnnotation) != 0) flags.Add("IndexCodeAnnotationUnconsumed");
                if ((occurrence.Alias & Alias.Surface) != 0) flags.Add("SurfaceFormUnverified");
                if ((occurrence.Alias & Alias.BilingualExtent) != 0) flags.Add("SourceBilingualExtentEvidence");
                if ((occurrence.Alias & Alias.Terminology) != 0) flags.Add("SourceTerminologyAliasEvidence");
                if ((occurrence.Alias & Alias.UnspecifiedSourceSide) != 0) flags.Add("SourceLateralityUnspecified");
            }
        }
        if (missing.Length > 0) flags.Add("MissingPathEvidence");
        if (capped) flags.Add("SpanAllocationLimitReached");
        if (string.IsNullOrWhiteSpace(node.CodeText))
        {
            flags.Add("NoCodeInColumn");
            unresolved = true;
        }

        return new(path.ToArray(), path.Select(key => snapshot.NodesById[key].ExcelRow).ToArray(),
            node.CodeText, node.OriginalPath,
            unresolved ? "UnresolvedIndexEvidence" : missing.Length > 0 ? "MissingPathEvidence" : "CompletePathReview",
            path.Where(matched.Contains).ToArray(), missing, flags.ToArray());
    }

    private static HashSet<int> Allocate(ImmutableArray<int> path, Dictionary<int, HashSet<Evidence>> found,
        out bool capped)
    {
        // Within a path no two nodes may spend the same characters. Prefer terminal evidence only as
        // a deterministic tie-break when allocating equal-length partial proofs, not to rank paths.
        var eligible = path.Reverse().Where(id => found.TryGetValue(id, out var list) && list.Any(hit => hit.Alias == Alias.None))
            .ToArray();
        var options = eligible.Take(AllocationDepthLimit).Select(id => (Id: id,
            Exact: found[id].Where(hit => hit.Alias == Alias.None)
                .OrderBy(hit => hit.Clip).ThenBy(hit => hit.Start).ThenBy(hit => hit.End).ToArray())).ToArray();
        var usingNow = new List<(int Id, Evidence Use)>();
        var best = new HashSet<int>();
        int budget = AllocationLimit;
        Search(0);
        capped = eligible.Length > options.Length || budget <= 0 && best.Count != options.Length;
        return best;

        void Search(int slot)
        {
            if (usingNow.Count > best.Count) best = usingNow.Select(pair => pair.Id).ToHashSet();
            if (usingNow.Count + options.Length - slot <= best.Count || budget-- <= 0) return;
            var current = options[slot];
            foreach (var evidence in current.Exact)
            {
                if (usingNow.Any(pair => pair.Use.Overlaps(evidence))) continue;
                usingNow.Add((current.Id, evidence));
                Search(slot + 1);
                usingNow.RemoveAt(usingNow.Count - 1);
                if (best.Count == options.Length || budget <= 0) return;
            }
            Search(slot + 1);
        }
    }
}
