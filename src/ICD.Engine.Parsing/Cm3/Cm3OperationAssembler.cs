using System.Text.RegularExpressions;

namespace ICD.Engine.Parsing.Cm3;

public sealed record Cm3OperationAssembly(
    Cm3OperationHypothesis[] Operations, string Status, int UnlinkedPotentialCount, int AuxiliaryCount, int ContextCount);

public sealed record Cm3OperationHypothesis(string Status, string[] MatchTexts, Cm3OperationEvidence[] Evidence,
    string[] Actions, string[] Targets, string[] Approaches, string[] Lateralities, string[] Extents);

public sealed record Cm3OperationEvidence(int Start, int Length, string Source, string State, string Role);

/// <summary>Groups original local evidence into review hypotheses. Neither a hypothesis nor an evidence state is a confirmed operation or code.</summary>
public static class Cm3OperationAssembler
{
    private const string Title = "Title";
    private const string Body = "Body";
    private const string TitleOnly = "TitleEvidenceOnly";
    private const string Performed = "PerformedEvidence";
    private const string Uncertain = "Uncertain";
    private const string Potential = "PotentialProcedure";
    private const string Negated = "Negated";
    private const string Conflict = "ConflictReview";
    private const string Review = "NeedsReview";

    // Deliberately a small literal grammar, not a synonym table or a catalogue of operations.
    private static readonly Regex Action = Rule(
        "切除|切开|切断|切取|探查|活检|清创|清扫|修补|修复|重建|引流|吻合|缝合|置换|移植|松解|离断|固定|取出|摘除|取石|分离|成形|造口|造瘘|栓塞|结扎|减压|灌洗|复位|植入|剥脱|清除");
    private static readonly Regex Approach = Rule(
        @"\A(?:腹腔镜下|胸腔镜下|关节镜下|宫腔镜下|椎间孔镜下|内镜下|经腹腔镜|经胸腔镜|经关节镜|经宫腔镜|腹腔镜|胸腔镜|关节镜|宫腔镜|经皮|经鼻|经口|经阴道|经会阴|开腹|开胸|开放式|机器人辅助)");
    private static readonly Regex ExtentStart = Rule(@"\A(?:部分|全层|全段|全长|全部|大部|次全|亚全|近全|局部|节段性|楔形|广泛|根治性)");
    private static readonly Regex ExtentEnd = Rule(@"(?:部分|全层|全段|全长|全部|大部|次全|亚全|近全|局部|节段性|楔形|广泛|根治性)\z");
    private static readonly Regex Side = Rule(@"\A(?:双侧|两侧|左侧|右侧|左|右|双)");
    private static readonly Regex BodyCue = Rule(@"\A(?:实际(?:上)?|随后|然后|另行|再行|再次|予以|遂|已|行|实施)");
    private static readonly Regex Denial = Rule(@"\A(?:(?:仍|但|亦)[ \t\u3000]*)?(?:未予|未能|未行|未实施|没有|不予|无法|不能|未)");
    private static readonly Regex NonAtomic = Rule(
        "原拟|拟行|计划|拟予|未予|未能|未行|未实施|未切|未修|未清|没有|无法|不能|考虑|改行|改为|中转|转为|转行|转换|准备|拒绝|可能|是否|未见|可见|发现|提示|观察|后(?:送|将|予|见|又|再|则|行|常规|仔细)|然后|随后|继续|同时|分别|另行|再次|再行|予以|已经|[或并与和及等]");
    // A suffix action must not turn a discourse marker into a purported anatomical noun.
    private static readonly Regex SubjectDiscourse = Rule(@"\A(?:因[ \t\u3000]*(?:既往|此前|曾)|鉴于|拟|未(?:对|将|给)|计划|建议|考虑|既往|曾(?:行|做)|取消|拒绝)");
    private static readonly Regex AnatomicalEnd = Rule(
        @"\A[\u3400-\u9fff]{0,24}(?:病灶|病变|病损|肿块|肿物|肿瘤|囊肿|结石|瘢痕|组织|缺损|骨折|骨块|创面|脓腔|气道|壁|关节|吻合口|切口|螺钉|钢板|血肿|韧带|血管|动脉|静脉|神经|淋巴结|阑尾|胆囊|输卵管|卵巢|子宫|膀胱|声带|声门|乳房|皮肤|骨|肌|膜|腱|管|瓣|索|叶|段|腺|腔|脾|肺|肾|肝|胃|肠)\z");

    // A bounded, unparsed title can only be compared to one literal full index heading.
    // This permits names without decomposing compound predicates or inferring an organ/extent.
    private static readonly Regex WholeTitleLexeme = Rule(@"\A[\u3400-\u9fff]{3,36}\z");
    private static readonly Regex WholeTitleCaution = Rule("既往|术前|术后|疑似|可疑|原拟|曾行|术中改|后改|中止|终止|暂缓|待核");
    private static readonly Regex NamedInspection = Rule(@"\A(?:行|经)?(?<mode>腹腔镜|胸腔镜|关节镜|宫腔镜|膀胱镜|胃镜|肠镜)(?:下)?检查(?:术)?\z");
    private static readonly Regex NamedCompound = Rule(
        @"\A(?<subject>[\u3400-\u9fff]+?)(?<tail>改良根治术|根治术|保乳术|(?:切开|闭合)?复位内固定(?:装置植入)?术|清除引流术)\z");
    private static readonly Regex NamedObjectHint = Rule(
        @"\A(?:鼻|眼|耳|牙|咽|喉|舌|颌|额|颞|颈|肩|胸|乳|肘|腕|手|指|足|趾|髋|膝|腹|肝|肺|胃|肠|脾|胰|肾|胆|膀胱|尿道|甲状腺|子宫|盆|踝|椎|骨)[\u3400-\u9fff]{1,12}\z");

    private static readonly Regex CurrentSelfReport = Rule(
        @"\A(?:(?:本次|本台|此次)(?:确已|已经|实际(?:上)?|已|实施|施行|完成|予行)|现已(?:经)?)[ \t\u3000]*(?:实施|施行|行|完成)?[ \t\u3000]*");
    private static readonly Regex ContextCaution = Rule(
        "既往|前次|上次|过去|先前|术前|术后|原手术|临时|暂时|暂缓|拟|计划|准备|考虑|建议|条件允许|可能|可疑|疑似|未|不详|不明|不确定|不能|无法|否认|拒绝|取消|中止|终止|待核|原先|择期|不予|无须|无需|且|另有|之后|复查|本次|本台|此次|现已");
    private static readonly Regex ExplicitInspection = Rule(
        @"\A(?:实际(?:施行|实施|行)|本次(?:施行|实施|行)|已(?:施行|实施|行)|另行)[ \t\u3000]*");
    private static readonly Regex InspectionClause = Rule(
        @"\A(?<approach>(?:经)?(?<mode>宫腔镜|膀胱镜|腹腔镜|结肠镜|肠镜)(?:下)?)(?<action>检查)(?<target>宫腔|子宫腔|子宫底|子宫角|膀胱腔|腹腔|肠腔)\z");
    private static readonly Regex BracketedDrain = Rule(
        @"\A(?:血肿|积液|脓腔|脓肿)清除引流术\z");
    private static readonly Regex NamedLimbRegion = Rule(@"\A(?:小腿|大腿|前臂|上臂)\z");
    private static readonly Regex WholeDenialCue = Rule(@"\A(?:施行|实施|进行|行|做)");
    private static readonly HashSet<string> GenericObjects = new(StringComparer.Ordinal)
    {
        "局部", "病灶", "病变", "病损", "肿物", "肿块", "肿瘤", "囊肿", "组织", "缺损", "病变组织", "患处", "部位"
    };

    private sealed record Subject(string Target, string? Laterality, string? Extent);
    private sealed record Scope(string Action, string? Approach, Subject[] Subjects)
    {
        public string? Key => Subjects.Length == 0 ? null : Action + "\u001f" + ApproachKey(Approach) + "\u001f" +
            string.Join("\u001e", Subjects.Select(s => s.Target + "\u001f" + SideKey(s.Laterality) + "\u001f" + s.Extent));
    }

    private sealed record Literal(Cm3OperationEvidence Evidence, string Text, Scope? Scope);

    private sealed class Group(Scope? scope)
    {
        public Scope? Scope { get; } = scope;
        public bool ExplicitSeparate { get; init; }
        public bool ScopeConflict { get; set; }
        public bool WholeTitleSearch { get; init; }
        public List<Literal> Citations { get; } = [];
        public void Add(Literal literal)
        {
            if (!Citations.Any(x => x.Evidence.Start == literal.Evidence.Start && x.Evidence.Length == literal.Evidence.Length))
                Citations.Add(literal);
        }
    }

    public static Cm3OperationAssembly Assemble(string text, Cm3TitleExtraction title, Cm3BodyExtraction body)
    {
        ArgumentNullException.ThrowIfNull(text);
        ArgumentNullException.ThrowIfNull(title);
        ArgumentNullException.ThrowIfNull(body);
        var groups = new List<Group>();
        var byIdentity = new Dictionary<string, Group>(StringComparer.Ordinal);
        var byUnparsedTitle = new Dictionary<string, Group>(StringComparer.Ordinal);
        var auxiliary = 0;
        var context = 0;
        var unlinked = 0;
        var contradictoryMetadata = false;
        var noUsableTitle = title.Status == Review && title.Items.Length == 0;
        var blocked = title.Status == "ConflictingTitles" || noUsableTitle;
        if (!blocked)
        {
            foreach (var item in title.Items)
            {
                if (item.Status != TitleOnly || !SameSlice(text, item.Start, item.Length, item.Text)) continue;
                var scope = ReadScope(item.Text, TitleOnly);
                var key = scope?.Key;
                var bucket = key is null ? byUnparsedTitle : byIdentity;
                if (!bucket.TryGetValue(key ?? item.Text, out var group))
                {
                    group = new Group(scope) { WholeTitleSearch = scope is null && CanReviewWholeTitle(item.Text) };
                    groups.Add(group);
                    bucket.Add(key ?? item.Text, group);
                }

                foreach (var occurrence in item.Occurrences.Append(new(item.Start, item.Length)))
                    if (SameSlice(text, occurrence.Start, occurrence.Length, item.Text))
                        group.Add(new(new(occurrence.Start, occurrence.Length, Title, TitleOnly, Title), item.Text, scope));
            }
        }

        var pendingContext = new List<(Cm3BodyEvidence Evidence, Scope Scope)>();
        Cm3BodyEvidence? previousBody = null;
        var denial = new List<Cm3BodyEvidence>();
        foreach (var bucket in body.Items.Where(item => SameSlice(text, item.Start, item.Length, item.Text))
                     .GroupBy(item => (item.Start, item.Length)).OrderBy(g => g.Key.Start))
        {
            var distinct = bucket.Distinct().ToArray();
            if (distinct.Length != 1)
            {
                previousBody = null;
                if (distinct.Any(i => i.Role == Potential))
                {
                    unlinked++;
                    contradictoryMetadata = true;
                }
                continue;
            }

            var previous = previousBody;
            var item = distinct[0];
            previousBody = item;
            if (item.Role == "AuxiliaryStep") { auxiliary++; continue; }
            if (item.Role == "Context") { context++; continue; }
            if (item.Role != Potential) continue;
            if (blocked || item.State is not (Performed or Negated))
            {
                if (!blocked && item.State == Uncertain && previous is { State: Uncertain } &&
                    ImmediatelyAfterComma(text, previous, item) && ReadContextScope(item.Text) is { } note)
                    pendingContext.Add((item, note));
                unlinked++;
                continue;
            }
            if (item.State == Negated)
            {
                denial.Add(item);
                continue;
            }

            var scope = ReadScope(item.Text, Performed);
            var child = scope?.Key is null ? ReadPerformedInspection(item) : null;
            scope = child?.Scope ?? scope;
            var identity = scope?.Key;
            if (identity is null || scope is null)
            {
                unlinked++;
                continue;
            }
            if (child is not null && (InspectionTitles(byUnparsedTitle, InspectionMode(scope.Approach)).Any() ||
                !byIdentity.ContainsKey(identity) && groups.Any(g => g.Scope?.Action == "检查" &&
                    SameInspectionClass(g.Scope.Approach, scope.Approach))))
            {
                // A second look at a subregion or evidence belonging to an existing whole-title
                // inspection is not a newly independent procedure.
                unlinked++;
                continue;
            }
            var separatelyDescribed = BodyCue.Match(item.Text).Value is "另行" or "再行" or "再次";
            if (byIdentity.TryGetValue(identity, out var group))
            {
                // Do not account for a separately described repeat as corroboration of an earlier slot.
                if (separatelyDescribed)
                {
                    unlinked++;
                    continue;
                }
            }
            else
            {
                if (groups.Any(g => g.Scope is not null && UnresolvedOverlap(g.Scope, scope)))
                {
                    unlinked++;
                    continue;
                }
                group = new Group(scope) { ExplicitSeparate = separatelyDescribed };
                if (!separatelyDescribed)
                    foreach (var prior in groups)
                        if (!prior.ExplicitSeparate && prior.Scope is { } known && ConflictingScope(known, scope))
                            prior.ScopeConflict = group.ScopeConflict = true;
                groups.Add(group);
                byIdentity.Add(identity, group);
            }
            group.Add(child ?? BodyLiteral(item, scope));
        }

        var denialScopes = new List<Scope>();
        foreach (var item in denial)
        {
            var scope = ReadScope(item.Text, Negated) ?? ReadDeniedInspection(item.Text);
            if (scope?.Key is not null) denialScopes.Add(scope);
            if (scope?.Key is { } key && byIdentity.TryGetValue(key, out var group))
                group.Add(BodyLiteral(item, scope));
            else if (DeniedWholeTitle(item.Text, byUnparsedTitle) is { } exact)
                exact.Add(BodyLiteral(item, null));
            else if (scope?.Action == "检查" &&
                InspectionTitles(byUnparsedTitle, InspectionMode(scope.Approach)).Take(2).ToArray() is [var inspectionTitle])
                inspectionTitle.Add(BodyLiteral(item, null));
            else
                unlinked++;
        }

        var operations = groups.Select(ToHypothesis).ToList();
        if (!contradictoryMetadata && pendingContext.Count != 0)
        {
            // Preserve every existing operation and query in its original order. Notes remain
            // isolated, never corroborate a title/body path, and have no matching text.
            var alreadyRepresented = groups.Select(g => g.Scope).OfType<Scope>().Concat(denialScopes).ToList();
            foreach (var (evidence, scope) in pendingContext)
            {
                if (alreadyRepresented.Any(known => ContextScopeOverlaps(known, scope))) continue;
                alreadyRepresented.Add(scope);
                operations.Add(ToContextReview(evidence, scope));
                unlinked--;
            }
        }
        var conflict = title.Status == "ConflictingTitles" || noUsableTitle && title.FieldCount > 1 ||
            contradictoryMetadata || operations.Any(i => i.Status == Conflict);
        var status = conflict ? Conflict : operations.Count != 0 || unlinked != 0 || noUsableTitle || body.Status == "ReviewRequired"
            ? Review : "NoOperations";
        return new(operations.ToArray(), status, unlinked, auxiliary, context);
    }

    private static Literal BodyLiteral(Cm3BodyEvidence item, Scope? scope)
        => new(new(item.Start, item.Length, Body, item.State, item.Role), item.Text, scope);




    private static bool ImmediatelyAfterComma(string text, Cm3BodyEvidence previous, Cm3BodyEvidence current)
    {
        var after = previous.Start + previous.Length;
        if (after >= current.Start) return false;
        var comma = false;
        foreach (var c in text.AsSpan(after, current.Start - after))
        {
            if (c is ' ' or '\t' or '\u3000') continue;
            if (!comma && c is (',' or '，')) comma = true;
            else return false; // No other words, second delimiter, line or sentence boundary.
        }
        return comma;
    }

    private static Scope? ReadContextScope(string raw)
    {
        if (raw.Length > 96 || TakeStart(ref raw, CurrentSelfReport) is null || ContextCaution.IsMatch(raw)) return null;
        // Accept only the single explicitly stated atom. Do not reinterpret previous topics,
        // compound actions, a bare verb, temporary fixation, general inspection or routine closure.
        var scope = ReadScope(raw, TitleOnly);
        return scope?.Subjects.Length == 1 &&
            scope.Action is ("切除" or "切取" or "剥脱" or "活检" or "清创" or "清除" or "松解" or "修补")
            ? scope : null;
    }

    private static bool ContextScopeOverlaps(Scope first, Scope second)
        => string.Equals(first.Action, second.Action, StringComparison.Ordinal) &&
            first.Subjects.Select(x => x.Target).Intersect(second.Subjects.Select(x => x.Target), StringComparer.Ordinal).Any();

    private static Cm3OperationHypothesis ToContextReview(Cm3BodyEvidence original, Scope scope)
    {
        var subject = scope.Subjects[0];
        return new("BodyContextReview", [], [new(original.Start, original.Length, Body, original.State, original.Role)],
            [scope.Action], [subject.Target], Words([scope.Approach]), Words([subject.Laterality]), Words([subject.Extent]));
    }
    private static Literal? ReadPerformedInspection(Cm3BodyEvidence parent)
    {
        if (parent.State != Performed || parent.Role != Potential) return null;
        var cue = ExplicitInspection.Match(parent.Text);
        if (!cue.Success) return null;
        var literal = parent.Text[cue.Length..];
        var scope = InspectionScope(literal);
        if (scope is null) return null;
        // The parent was already validated against the document. Trim only its bounded action cue;
        // indexes and lengths remain UTF-16 and the child keeps the original state and role.
        return new(new(parent.Start + cue.Length, literal.Length, Body, parent.State, parent.Role), literal, scope);
    }

    private static Scope? ReadDeniedInspection(string literal)
    {
        if (TakeStart(ref literal, Denial) is null) return null;
        TakeStart(ref literal, WholeDenialCue);
        return InspectionScope(literal);
    }

    private static Scope? InspectionScope(string literal)
    {
        var found = InspectionClause.Match(literal);
        if (!found.Success) return null;
        var mode = found.Groups["mode"].Value;
        var target = found.Groups["target"].Value;
        var coherent = mode switch
        {
            "宫腔镜" => target is "宫腔" or "子宫腔" or "子宫底" or "子宫角",
            "膀胱镜" => target == "膀胱腔",
            "腹腔镜" => target == "腹腔",
            "肠镜" or "结肠镜" => target == "肠腔",
            _ => false
        };
        return coherent ? new(found.Groups["action"].Value, found.Groups["approach"].Value, [new(target, null, null)]) : null;
    }

    private static IEnumerable<Group> InspectionTitles(Dictionary<string, Group> titles, string? mode)
        => titles.Where(x => x.Value.WholeTitleSearch && NamedInspection.Match(x.Key).Groups["mode"].Value == mode)
            .Select(x => x.Value);

    private static string? InspectionMode(string? approach)
    {
        if (approach is null) return null;
        if (approach.StartsWith('经')) approach = approach[1..];
        return approach.EndsWith('下') ? approach[..^1] : approach;
    }

    private static bool SameInspectionClass(string? first, string? second)
    {
        var a = InspectionMode(first);
        var b = InspectionMode(second);
        return a == b || (a is "肠镜" or "结肠镜") && (b is "肠镜" or "结肠镜");
    }
    private static Group? DeniedWholeTitle(string literal, Dictionary<string, Group> titles)
    {
        if (TakeStart(ref literal, Denial) is null) return null;
        var group = Find(literal);
        if (group is not null || TakeStart(ref literal, WholeDenialCue) is null) return group;
        return Find(literal);

        Group? Find(string name)
        {
            if (name.Length == 0) return null;
            if (titles.TryGetValue(name, out var exact) && exact.WholeTitleSearch) return exact;
            var alternate = name.EndsWith('术') ? name[..^1] : name + "术";
            return titles.TryGetValue(alternate, out exact) && exact.WholeTitleSearch ? exact : null;
        }
    }
    private static Cm3OperationHypothesis ToHypothesis(Group group)
    {
        var ordered = group.Citations.OrderBy(x => x.Evidence.Start).ThenBy(x => x.Evidence.Length).ToArray();
        var haveTitle = ordered.Any(x => x.Evidence.Source == Title);
        var haveBody = ordered.Any(x => x.Evidence.State == Performed);
        var denied = ordered.Any(x => x.Evidence.State == Negated);
        var positive = ordered.Where(x => x.Evidence.State != Negated).ToArray();
        var scopes = positive.Select(x => x.Scope).OfType<Scope>().ToArray();
        var status = denied || group.ScopeConflict ? Conflict : haveTitle && haveBody ? "BodySupportedReview" :
            haveTitle ? "TitleOnlyReview" : "BodyOnlyReview";
        // Contradictory evidence remains inspectable, but the module never emits a query for it.
        var matchTexts = status == Conflict ? [] : positive
            .Where(x => group.WholeTitleSearch ? x.Evidence.Source == Title : x.Scope?.Key is not null)
            .Select(x => x.Text).Distinct(StringComparer.Ordinal).ToArray();
        return new(status, matchTexts, ordered.Select(x => x.Evidence).ToArray(),
            Words(scopes.Select(s => s.Action)),
            Words(scopes.SelectMany(s => s.Subjects).Select(s => s.Target)),
            Words(scopes.Select(s => s.Approach)),
            Words(scopes.Select(s => Shared(s.Subjects.Select(x => x.Laterality), SideKey))),
            Words(scopes.Select(s => Shared(s.Subjects.Select(x => x.Extent), value => value))));
    }

    private static Scope? ReadScope(string raw, string state)
    {
        if (raw.Length is < 2 or > 96) return null;
        var text = raw;
        if (state == Negated)
        {
            if (TakeStart(ref text, Denial) is null) return null;
        }
        else if (state == Performed)
            TakeStart(ref text, BodyCue);
        var bracketSide = TakeBracketedSide(ref text);
        var approach = TakeStart(ref text, Approach);
        if (approach is not null && text.StartsWith('行')) text = text[1..].TrimStart();
        if (text.EndsWith('术')) text = text[..^1].TrimEnd();
        if (NonAtomic.IsMatch(text)) return null;

        var actions = Action.Matches(text);
        if (actions.Count != 1) return null;
        var action = actions[0];
        var after = action.Index + action.Length;
        if (action.Index == 0 && after == text.Length) return bracketSide is null ? new(action.Value, approach, []) : null;
        if (action.Index != 0 && after != text.Length) return null;

        var sides = (action.Index == 0 ? text[after..] : text[..action.Index]).Split('、');
        if (sides.Length > 4) return null;
        var subjects = new List<Subject>(sides.Length);
        foreach (var side in sides)
        {
            var subject = ReadSubject(side.Trim());
            if (subject is null) return null;
            subjects.Add(subject);
        }
        if (bracketSide is not null)
        {
            if (subjects.Count != 1 || DistinctKnown(SideKey(bracketSide), SideKey(subjects[0].Laterality))) return null;
            if (subjects[0].Laterality is null) subjects[0] = subjects[0] with { Laterality = bracketSide };
        }
        return new(action.Value, approach, subjects.ToArray());
    }

    private static Subject? ReadSubject(string text, bool allowWholeName = false)
    {
        var extent = TakeStart(ref text, ExtentStart);
        var side = TakeStart(ref text, Side);
        if (side is not null && Side.IsMatch(text)) return null; // 左右..., without separate complete objects
        var afterSide = TakeStart(ref text, ExtentStart);
        var end = ExtentEnd.Match(text);
        if (end.Success) text = text[..end.Index].TrimEnd();
        if ((extent is not null ? 1 : 0) + (afterSide is not null ? 1 : 0) + (end.Success ? 1 : 0) > 1)
            return null;
        extent ??= afterSide ?? (end.Success ? end.Value : null);
        return !SubjectDiscourse.IsMatch(text) && (SpecificObject(text) ||
            allowWholeName && NamedObjectHint.IsMatch(text) && !GenericObjects.Contains(text)) ? new(text, side, extent) : null;
    }


    private static bool CanReviewWholeTitle(string raw)
    {
        if (raw.Length > 96 || WholeTitleCaution.IsMatch(raw) || NonAtomic.IsMatch(raw)) return false;
        if (FullyLocalizedDrain(raw)) return true;
        var name = raw;
        var bracketSide = TakeBracketedSide(ref name);
        if (!WholeTitleLexeme.IsMatch(name) || SubjectDiscourse.IsMatch(name)) return false;
        if (bracketSide is null && NamedInspection.IsMatch(name)) return true;

        if (TakeStart(ref name, Approach) is not null && name.StartsWith('行')) name = name[1..];
        var compound = NamedCompound.Match(name);
        string noun;
        if (compound.Success)
            noun = compound.Groups["subject"].Value;
        else
        {
            var actions = Action.Matches(name);
            if (actions.Count != 1 || !name.EndsWith('术') || actions[0].Index + actions[0].Length != name.Length - 1)
                return false;
            noun = name[..actions[0].Index];
        }
        if (Action.IsMatch(noun)) return false;
        var subject = ReadSubject(noun, allowWholeName: true);
        if (subject is null || DistinctKnown(SideKey(bracketSide), SideKey(subject.Laterality))) return false;
        if (!compound.Success) return true;

        var tail = compound.Groups["tail"].Value;
        if (tail.Contains("复位内固定", StringComparison.Ordinal))
            return subject.Target.EndsWith('骨') || subject.Target.EndsWith("骨折", StringComparison.Ordinal);
        if (tail == "清除引流术")
            return !(bracketSide is not null && BracketedDrain.IsMatch(name)) &&
                (subject.Target.EndsWith("血肿", StringComparison.Ordinal) || subject.Target.EndsWith("脓腔", StringComparison.Ordinal) ||
                subject.Target.EndsWith("脓肿", StringComparison.Ordinal) || subject.Target.EndsWith("积液", StringComparison.Ordinal));
        return tail != "保乳术" || subject.Target.StartsWith('乳');
    }


    private static bool FullyLocalizedDrain(string name)
    {
        if (name.Length < 5) return false;
        var close = name[0] switch { '(' => ')', '（' => '）', _ => '\0' };
        if (close == '\0') return false;
        var end = name.IndexOf(close);
        if (end < 3 || !BracketedDrain.IsMatch(name[(end + 1)..].TrimStart())) return false;
        var place = name[1..end].Trim();
        // A complete single site must be explicitly in the bracket. The shared object that follows
        // cannot assert a second site, make the site clearer, or be broken into separate operations.
        return TakeStart(ref place, Side) is not null && place.Length >= 2 && !Side.IsMatch(place) &&
            place[0] is not ('无' or '未' or '不') && !SubjectDiscourse.IsMatch(place) && !Action.IsMatch(place) &&
            (SpecificObject(place) || NamedLimbRegion.IsMatch(place));
    }
    private static string? TakeBracketedSide(ref string text)
    {
        if (text.Length < 3) return null;
        var close = text[0] switch { '(' => ')', '（' => '）', _ => '\0' };
        if (close == '\0') return null;
        var end = text.IndexOf(close);
        if (end < 2) return null;
        var value = text[1..end].Trim();
        var match = Side.Match(value);
        if (!match.Success || match.Length != value.Length) return null;
        text = text[(end + 1)..].TrimStart();
        return value;
    }
    private static bool UnresolvedOverlap(Scope first, Scope second)
    {
        if (!string.Equals(first.Action, second.Action, StringComparison.Ordinal)) return false;
        if (!first.Subjects.Select(x => x.Target).SequenceEqual(second.Subjects.Select(x => x.Target), StringComparer.Ordinal))
            return (first.Subjects.Length > 1 || second.Subjects.Length > 1) &&
                first.Subjects.Select(x => x.Target).Intersect(second.Subjects.Select(x => x.Target), StringComparer.Ordinal).Any();

        // Equality was handled first. Missing specificity cannot prove linkage or a new independent
        // procedure. An explicit different side/scope is retained independently, never borrowed.
        return !DistinctKnown(ApproachKey(first.Approach), ApproachKey(second.Approach)) && first.Subjects.Zip(second.Subjects).All(x =>
            !DistinctKnown(SideKey(x.First.Laterality), SideKey(x.Second.Laterality)) &&
            !DistinctKnown(x.First.Extent, x.Second.Extent));
    }

    private static bool ConflictingScope(Scope first, Scope second)
        => string.Equals(first.Action, second.Action, StringComparison.Ordinal) &&
            first.Subjects.Select(x => x.Target).SequenceEqual(second.Subjects.Select(x => x.Target), StringComparer.Ordinal) &&
            (DistinctKnown(ApproachKey(first.Approach), ApproachKey(second.Approach)) ||
                first.Subjects.Zip(second.Subjects).Any(x =>
                    DistinctKnown(SideKey(x.First.Laterality), SideKey(x.Second.Laterality)) ||
                    DistinctKnown(x.First.Extent, x.Second.Extent)));

    private static bool SpecificObject(string text)
    {
        if (text.EndsWith("粘连", StringComparison.Ordinal) || text.EndsWith("黏连", StringComparison.Ordinal))
            text = text[..^2]; // Require a separately stated anatomical object, never bare 粘连.
        if (text.EndsWith("峡部", StringComparison.Ordinal) || text.EndsWith("外膜", StringComparison.Ordinal))
            text = text[..^2]; // The named parent anatomy must also be present.
        return AnatomicalEnd.IsMatch(text) && !GenericObjects.Contains(text);
    }

    private static string? ApproachKey(string? approach)
        => approach switch
        {
            "腹腔镜下" or "经腹腔镜" => "腹腔镜",
            "胸腔镜下" or "经胸腔镜" => "胸腔镜",
            "关节镜下" or "经关节镜" => "关节镜",
            "宫腔镜下" or "经宫腔镜" => "宫腔镜",
            "开放式" => "开放",
            _ => approach
        };

    private static bool DistinctKnown(string? first, string? second)
        => first is not null && second is not null && !string.Equals(first, second, StringComparison.Ordinal);

    private static string? Shared(IEnumerable<string?> values, Func<string?, string?> key)
    {
        var words = values.ToArray();
        return words.Length != 0 && words[0] is not null && words.All(x => key(x) == key(words[0])) ? words[0] : null;
    }

    private static string? SideKey(string? side) => side switch
    {
        "左侧" => "左",
        "右侧" => "右",
        "双侧" or "两侧" => "双",
        _ => side
    };

    private static string[] Words(IEnumerable<string?> words)
        => words.OfType<string>().Distinct(StringComparer.Ordinal).ToArray();

    private static string? TakeStart(ref string text, Regex rule)
    {
        var match = rule.Match(text);
        if (!match.Success) return null;
        text = text[match.Length..].TrimStart();
        return match.Value;
    }

    private static bool SameSlice(string text, int start, int length, string value)
        => start >= 0 && length > 0 && start <= text.Length && length <= text.Length - start &&
            !char.IsLowSurrogate(text[start]) && !char.IsHighSurrogate(text[start + length - 1]) &&
            text.AsSpan(start, length).SequenceEqual(value.AsSpan());

    private static Regex Rule(string expression) => new(expression, RegexOptions.CultureInvariant);
}
