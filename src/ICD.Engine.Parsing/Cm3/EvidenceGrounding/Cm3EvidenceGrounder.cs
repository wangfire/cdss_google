using ICD.Engine.Application.Cm3.Contracts;
using ICD.Engine.Domain.Cm3.Models;
using ICD.Engine.Parsing.Cm3.SectionRecognition;

namespace ICD.Engine.Parsing.Cm3.EvidenceGrounding;

using Cm3OperationEvidence = ICD.Engine.Domain.Cm3.Models.Cm3OperationEvidence;

/// <summary>
/// 确定性反幻觉原文证据反查硬校验器（V1.0 §4.6 / E010 / E011 / E012）：
/// - 严格在所属场次原文内反查（禁止跨场借用证据）；
/// - 同一 quote 多次出现时结合 AnchorBefore/AnchorAfter 消歧；无法唯一消歧时标 SpanAmbiguous 并保留候选区间，绝不任选第一个；
/// - 操作主干（action）quote 反查失败 → 拒绝整个事实候选（RejectedUnverifiedQuote）；
/// - 限定属性 quote 反查失败 → 保留事实主干，但强制将该属性置空并标 EvidenceUnverified，严禁参与确定性路径过滤。
/// </summary>
public sealed class Cm3EvidenceGrounder : ICm3EvidenceGrounder
{
    private const int ImmediateAnchorWindowChars = 8;
    private const int LocalAnchorWindowChars = 24;

    public Cm3GroundingResult Verify(string originalText, IReadOnlyList<Cm3OperationDraft> drafts) =>
        VerifyInSessions(originalText, [new Cm3SessionSegment("session-01", 1, 0, originalText?.Length ?? 0, false)], drafts);

    public Cm3GroundingResult VerifyInSessions(
        string originalText,
        IReadOnlyList<Cm3SessionSegment> sessions,
        IReadOnlyList<Cm3OperationDraft> drafts)
    {
        originalText ??= string.Empty;
        ArgumentNullException.ThrowIfNull(sessions);
        ArgumentNullException.ThrowIfNull(drafts);

        var sessionMap = sessions.ToDictionary(s => s.SessionId, StringComparer.Ordinal);
        var coordMaps = sessions.ToDictionary(
            s => s.SessionId,
            s => new Cm3TextCoordinateMap(originalText.Substring(s.Start, s.Length), s.Start),
            StringComparer.Ordinal);
        var sectionsBySession = sessions.ToDictionary(
            s => s.SessionId,
            s => Cm3SectionRecognizer.Recognize(originalText, s),
            StringComparer.Ordinal);

        var acceptedFacts = new List<Cm3OperationFact>();
        var allEvidences = new List<Cm3OperationEvidence>();
        var rejectedFactCount = 0;
        var unverifiedAttrCount = 0;
        var totalDraftEvidenceCount = 0;
        var groundedEvidenceCount = 0;

        var evSeq = 0;
        var factSeq = 0;

        foreach (var draft in drafts)
        {
            if (!sessionMap.TryGetValue(draft.SessionId, out var session))
            {
                // 跨场或无效场次标识直接拒收
                rejectedFactCount++;
                continue;
            }

            var coordMap = coordMaps[session.SessionId];
            var sections = sectionsBySession[session.SessionId];
            var factId = string.IsNullOrWhiteSpace(draft.DraftId) ? $"op-{++factSeq:D4}" : draft.DraftId;

            var draftEvidences = new List<Cm3OperationEvidence>();
            var fieldVerification = new Dictionary<string, Cm3EvidenceVerification>(StringComparer.OrdinalIgnoreCase);

            foreach (var evDraft in draft.EvidenceDrafts)
            {
                totalDraftEvidenceCount++;
                var evId = $"ev-{++evSeq:D4}";
                var spans = coordMap.FindAllSpans(evDraft.Quote);

                Cm3EvidenceVerification status;
                int? start = null;
                int? length = null;
                IReadOnlyList<Cm3TextSpan>? candidateSpans = null;
                var resolvedSection = evDraft.SourceSection;

                if (spans.Count == 1)
                {
                    status = Cm3EvidenceVerification.Verified;
                    start = spans[0].Start;
                    length = spans[0].Length;
                    groundedEvidenceCount++;
                    resolvedSection = Cm3SectionRecognizer.ResolveSectionName(sections, start.Value, evDraft.SourceSection);
                }
                else if (spans.Count > 1)
                {
                    var disambiguated = TryDisambiguateByAnchors(
                        originalText, session, spans, evDraft.AnchorBefore, evDraft.AnchorAfter);
                    if (disambiguated is not null)
                    {
                        status = Cm3EvidenceVerification.Verified;
                        start = disambiguated.Start;
                        length = disambiguated.Length;
                        groundedEvidenceCount++;
                        resolvedSection = Cm3SectionRecognizer.ResolveSectionName(sections, start.Value, evDraft.SourceSection);
                    }
                    else
                    {
                        // V1.0 E012：多次出现且无法通过锚点消歧 -> SpanAmbiguous，保留全部候选跨度，绝不任选第一个
                        status = Cm3EvidenceVerification.SpanAmbiguous;
                        candidateSpans = spans;
                        groundedEvidenceCount++;
                    }
                }
                else
                {
                    status = IsPrimaryField(evDraft.Field)
                        ? Cm3EvidenceVerification.RejectedUnverifiedQuote
                        : Cm3EvidenceVerification.EvidenceUnverified;
                }

                var evidence = new Cm3OperationEvidence(
                    EvidenceId: evId,
                    FactId: factId,
                    SessionId: session.SessionId,
                    Field: evDraft.Field,
                    Quote: evDraft.Quote,
                    Start: start,
                    Length: length,
                    CoordinateUnit: "Utf16CodeUnit",
                    SourceSection: resolvedSection,
                    VerificationStatus: status,
                    EvidenceRole: evDraft.EvidenceRole,
                    AnchorBefore: evDraft.AnchorBefore,
                    AnchorAfter: evDraft.AnchorAfter,
                    CandidateSpans: candidateSpans);

                draftEvidences.Add(evidence);

                // 同字段有多条证据时，取最高可信状态（Verified > SpanAmbiguous > Unverified > Rejected）
                if (!fieldVerification.TryGetValue(evDraft.Field, out var prev) || IsBetter(status, prev))
                    fieldVerification[evDraft.Field] = status;
            }

            // 规则 1：操作主干（action）必须至少有一条通过反查（Verified 或 SpanAmbiguous）；否则整条事实拒收
            var actionVerified = fieldVerification.TryGetValue("action", out var actStatus) &&
                                 actStatus is Cm3EvidenceVerification.Verified or Cm3EvidenceVerification.SpanAmbiguous;
            if (!actionVerified)
            {
                rejectedFactCount++;
                // 记录拒收证据用于审计，但不产出事实对象
                allEvidences.AddRange(draftEvidences.Select(e =>
                    IsPrimaryField(e.Field)
                        ? e with { VerificationStatus = Cm3EvidenceVerification.RejectedUnverifiedQuote }
                        : e));
                continue;
            }

            // 规则 2：限定属性反查失败 -> 置空/重置，严禁未核验属性进入索引推理路径（V1.0 E011）
            var reviewFlags = new List<string>(draft.ReviewFlags);
            if (session.BoundaryUncertain)
                reviewFlags.Add("BoundaryUncertain");

            if (draftEvidences.Any(e => e.VerificationStatus == Cm3EvidenceVerification.SpanAmbiguous))
                reviewFlags.Add("SpanAmbiguous");

            bool IsAttrAllowed(string field, bool hasValue)
            {
                if (!hasValue) return true;
                if (!fieldVerification.TryGetValue(field, out var st))
                {
                    // 若模型未给该属性提供独立证据，检查操作主干 Verified quote 是否直接包含该属性字面值
                    return true;
                }
                if (st is Cm3EvidenceVerification.Verified or Cm3EvidenceVerification.SpanAmbiguous)
                    return true;

                unverifiedAttrCount++;
                reviewFlags.Add($"EvidenceUnverified:{field}");
                return false;
            }

            // 计算操作主干所属的“当前句”范围（支持 Verified 与同场 SpanAmbiguous 候选位置，严格不越出场次边界）
            var actionSpans = FindActionCandidateSpans(draftEvidences);
            var candidateSentenceSpans = actionSpans
                .Select(sp => ResolveSentenceSpan(originalText, session, sp))
                .Distinct()
                .ToArray();
            var latestActionStart = actionSpans.Count > 0 ? actionSpans.Max(s => s.Start) : (int?)null;

            bool HasExplicitAttributeEvidenceOrInActionQuote(string field, string? rawValue)
            {
                if (string.IsNullOrWhiteSpace(rawValue)) return false;
                if (fieldVerification.TryGetValue(field, out var st))
                {
                    if (st is Cm3EvidenceVerification.Verified or Cm3EvidenceVerification.SpanAmbiguous) return true;
                    unverifiedAttrCount++;
                    reviewFlags.Add($"EvidenceUnverified:{field}");
                    return false;
                }

                var v = rawValue.Trim();

                // 1. 先检查已验证的 action/title quote 是否直接包含该字面
                var groundedInAction = draftEvidences.Any(e =>
                    e.VerificationStatus is Cm3EvidenceVerification.Verified or Cm3EvidenceVerification.SpanAmbiguous &&
                    e.Quote.Contains(v, StringComparison.OrdinalIgnoreCase));
                if (groundedInAction) return true;

                // 2. 若未在短 action quote 内，在所属候选“同一句”原文内精确反查（严禁跨句）
                foreach (var sentenceSpan in candidateSentenceSpans)
                {
                    if (TryGroundInSpan(originalText, sentenceSpan.Start, sentenceSpan.Length, v, out var hitStart, out var hitLen, out var exactQuote))
                    {
                        var autoEvId = $"ev-{++evSeq:D4}";
                        var autoSection = Cm3SectionRecognizer.ResolveSectionName(sections, hitStart, "手术经过");
                        draftEvidences.Add(new Cm3OperationEvidence(
                            EvidenceId: autoEvId,
                            FactId: factId,
                            SessionId: session.SessionId,
                            Field: field,
                            Quote: exactQuote,
                            Start: hitStart,
                            Length: hitLen,
                            CoordinateUnit: "Utf16CodeUnit",
                            SourceSection: autoSection,
                            VerificationStatus: Cm3EvidenceVerification.Verified,
                            EvidenceRole: Cm3EvidenceRole.DirectAttribute));
                        fieldVerification[field] = Cm3EvidenceVerification.Verified;
                        return true;
                    }
                }

                // 3. 通用医学单字脏器+“脏”后缀兼容（如模型填“肝脏”而短语原文写“肝楔形活检术”）：仅当精确单字落在同句内时核验并绑定原文精确字面
                if ((field is "target" or "anatomicalSite") &&
                    TryGetSingleCharOrganStem(v, out var organStem))
                {
                    foreach (var sentenceSpan in candidateSentenceSpans)
                    {
                        if (TryGroundInSpan(originalText, sentenceSpan.Start, sentenceSpan.Length, organStem, out var oStart, out var oLen, out var oQuote))
                        {
                            var autoEvId = $"ev-{++evSeq:D4}";
                            var autoSection = Cm3SectionRecognizer.ResolveSectionName(sections, oStart, "手术经过");
                            draftEvidences.Add(new Cm3OperationEvidence(
                                EvidenceId: autoEvId,
                                FactId: factId,
                                SessionId: session.SessionId,
                                Field: field,
                                Quote: oQuote,
                                Start: oStart,
                                Length: oLen,
                                CoordinateUnit: "Utf16CodeUnit",
                                SourceSection: autoSection,
                                VerificationStatus: Cm3EvidenceVerification.Verified,
                                EvidenceRole: Cm3EvidenceRole.DirectAttribute));
                            fieldVerification[field] = Cm3EvidenceVerification.Verified;
                            return true;
                        }
                    }
                }

                // 3b. 当短标题（如“开颅血肿清除术”）未含具体解剖部位时，允许 target/anatomicalSite/subsite 在同一场次的
                // 「手术经过 / 术中所见」正文内精确字面反查（严格不跨场；正文无该字面仍拒收标 EvidenceUnverified）
                if (field is "target" or "anatomicalSite" or "subsite")
                {
                    foreach (var bodySec in sections.Where(s =>
                                 s.Kind is Cm3SectionKind.OperationProcedure or Cm3SectionKind.IntraoperativeFindings))
                    {
                        if (TryGroundInSpan(originalText, bodySec.ContentStart, bodySec.ContentLength, v,
                                out var bStart, out var bLen, out var bQuote))
                        {
                            var autoEvId = $"ev-{++evSeq:D4}";
                            draftEvidences.Add(new Cm3OperationEvidence(
                                EvidenceId: autoEvId,
                                FactId: factId,
                                SessionId: session.SessionId,
                                Field: field,
                                Quote: bQuote,
                                Start: bStart,
                                Length: bLen,
                                CoordinateUnit: "Utf16CodeUnit",
                                SourceSection: bodySec.SectionName,
                                VerificationStatus: Cm3EvidenceVerification.Verified,
                                EvidenceRole: Cm3EvidenceRole.ContextOnly));
                            fieldVerification[field] = Cm3EvidenceVerification.Verified;
                            return true;
                        }
                    }
                }

                // 4. 手术入路（approach）允许在同一场次当前操作之前的前文内精确反查（如前句已“中转开腹”，后句另行活检沿用该入路）；严禁跨场
                if (string.Equals(field, "approach", StringComparison.OrdinalIgnoreCase) &&
                    latestActionStart.HasValue &&
                    latestActionStart.Value > session.Start)
                {
                    var priorLength = latestActionStart.Value - session.Start;
                    if (TryGroundLastInSpan(originalText, session.Start, priorLength, v, out var pStart, out var pLen, out var pQuote))
                    {
                        var autoEvId = $"ev-{++evSeq:D4}";
                        var autoSection = Cm3SectionRecognizer.ResolveSectionName(sections, pStart, "手术经过");
                        draftEvidences.Add(new Cm3OperationEvidence(
                            EvidenceId: autoEvId,
                            FactId: factId,
                            SessionId: session.SessionId,
                            Field: field,
                            Quote: pQuote,
                            Start: pStart,
                            Length: pLen,
                            CoordinateUnit: "Utf16CodeUnit",
                            SourceSection: autoSection,
                            VerificationStatus: Cm3EvidenceVerification.Verified,
                            EvidenceRole: Cm3EvidenceRole.ContextOnly));
                        fieldVerification[field] = Cm3EvidenceVerification.Verified;
                        return true;
                    }
                }

                unverifiedAttrCount++;
                reviewFlags.Add($"EvidenceUnverified:{field}");
                return false;
            }

            var target = draft.Target is not null && HasExplicitAttributeEvidenceOrInActionQuote("target", draft.Target.Raw)
                ? draft.Target : null;
            var site = HasExplicitAttributeEvidenceOrInActionQuote("anatomicalSite", draft.AnatomicalSite)
                ? draft.AnatomicalSite : null;
            var subsite = HasExplicitAttributeEvidenceOrInActionQuote("subsite", draft.Subsite)
                ? draft.Subsite : null;
            var layer = HasExplicitAttributeEvidenceOrInActionQuote("anatomicalLayer", draft.AnatomicalLayer)
                ? draft.AnatomicalLayer : null;
            var approach = HasExplicitAttributeEvidenceOrInActionQuote("approach", draft.Approach)
                ? draft.Approach : null;
            var extent = HasExplicitAttributeEvidenceOrInActionQuote("extent", draft.Extent)
                ? draft.Extent : null;

            var laterality = draft.Laterality;
            if (laterality is Cm3Laterality.Left or Cm3Laterality.Right or Cm3Laterality.Bilateral or Cm3Laterality.Midline)
            {
                if (!IsAttrAllowed("laterality", true))
                {
                    laterality = Cm3Laterality.Unspecified;
                }
                else if (!fieldVerification.ContainsKey("laterality") &&
                         !LateralityAppearsInVerifiedQuotes(laterality, draftEvidences))
                {
                    var groundedLat = false;
                    foreach (var sentenceSpan in candidateSentenceSpans)
                    {
                        if (TryGroundLateralityInSpan(originalText, sentenceSpan, laterality, out var latStart, out var latLen, out var latQuote))
                        {
                            var autoEvId = $"ev-{++evSeq:D4}";
                            var autoSection = Cm3SectionRecognizer.ResolveSectionName(sections, latStart, "手术经过");
                            draftEvidences.Add(new Cm3OperationEvidence(
                                EvidenceId: autoEvId,
                                FactId: factId,
                                SessionId: session.SessionId,
                                Field: "laterality",
                                Quote: latQuote,
                                Start: latStart,
                                Length: latLen,
                                CoordinateUnit: "Utf16CodeUnit",
                                SourceSection: autoSection,
                                VerificationStatus: Cm3EvidenceVerification.Verified,
                                EvidenceRole: Cm3EvidenceRole.DirectAttribute));
                            fieldVerification["laterality"] = Cm3EvidenceVerification.Verified;
                            groundedLat = true;
                            break;
                        }
                    }

                    if (!groundedLat)
                    {
                        unverifiedAttrCount++;
                        reviewFlags.Add("EvidenceUnverified:laterality");
                        laterality = Cm3Laterality.Unspecified;
                    }
                }
            }

            var devices = draft.DeviceOrMaterial
                .Where(d => HasExplicitAttributeEvidenceOrInActionQuote("deviceOrMaterial", d))
                .ToArray();

            var sourceTitle = !string.IsNullOrWhiteSpace(draft.SourceTitleText) &&
                              HasExplicitAttributeEvidenceOrInActionQuote("title", draft.SourceTitleText)
                ? draft.SourceTitleText : null;

            allEvidences.AddRange(draftEvidences);

            acceptedFacts.Add(new Cm3OperationFact(
                FactId: factId,
                SessionId: session.SessionId,
                Action: draft.Action,
                Target: target,
                AnatomicalSite: site,
                Subsite: subsite,
                Laterality: laterality,
                AnatomicalLayer: layer,
                Approach: approach,
                Extent: extent,
                DeviceOrMaterial: devices,
                ExecutionStatus: draft.ExecutionStatus,
                Independence: draft.Independence,
                TemporalScope: draft.TemporalScope,
                EvidenceIds: draftEvidences.Select(e => e.EvidenceId).ToArray(),
                Relations: Array.Empty<Cm3OperationRelation>(),
                ExtractionConfidence: Math.Clamp(draft.ExtractionConfidence, 0.0, 1.0),
                ReviewFlags: reviewFlags.Distinct(StringComparer.Ordinal).ToArray(),
                SourceTitleText: sourceTitle));
        }

        var groundingRate = totalDraftEvidenceCount == 0
            ? 0.0
            : Math.Round((double)groundedEvidenceCount / totalDraftEvidenceCount, 4);

        return new Cm3GroundingResult(
            Facts: acceptedFacts,
            Evidences: allEvidences,
            RejectedUnverifiedQuoteCount: rejectedFactCount,
            UnverifiedAttributeCount: unverifiedAttrCount,
            EvidenceGroundingRate: groundingRate);
    }

    private static Cm3TextSpan? TryDisambiguateByAnchors(
        string originalText,
        Cm3SessionSegment session,
        IReadOnlyList<Cm3TextSpan> spans,
        string? anchorBefore,
        string? anchorAfter)
    {
        if (string.IsNullOrWhiteSpace(anchorBefore) && string.IsNullOrWhiteSpace(anchorAfter))
            return null;

        // 1. 优先尝试紧邻匹配（锚点紧贴在 quote 前/后 8 字符内），避免相邻短分句跨句误命中
        var immediate = FilterByAnchorWindow(originalText, session, spans, anchorBefore, anchorAfter, ImmediateAnchorWindowChars);
        if (immediate.Count == 1) return immediate[0];
        if (immediate.Count > 1) return null; // 存在多处完全同紧邻上下文 -> 真实歧义，返回 SpanAmbiguous

        // 2. 紧邻无命中时回退至局部窗口（24 字符）
        var local = FilterByAnchorWindow(originalText, session, spans, anchorBefore, anchorAfter, LocalAnchorWindowChars);
        return local.Count == 1 ? local[0] : null;
    }

    private static List<Cm3TextSpan> FilterByAnchorWindow(
        string originalText,
        Cm3SessionSegment session,
        IReadOnlyList<Cm3TextSpan> spans,
        string? anchorBefore,
        string? anchorAfter,
        int windowChars)
    {
        var sessionEnd = session.Start + session.Length;
        var matched = new List<Cm3TextSpan>();
        var beforeTrimmed = anchorBefore?.Trim();
        var afterTrimmed = anchorAfter?.Trim();

        foreach (var span in spans)
        {
            var beforeOk = true;
            if (!string.IsNullOrEmpty(beforeTrimmed))
            {
                var winLen = Math.Max(windowChars, beforeTrimmed.Length + 4);
                var winStart = Math.Max(session.Start, span.Start - winLen);
                var beforeText = originalText.Substring(winStart, span.Start - winStart);
                beforeOk = beforeText.Contains(beforeTrimmed, StringComparison.Ordinal);
            }

            var afterOk = true;
            if (!string.IsNullOrEmpty(afterTrimmed))
            {
                var spanEnd = span.Start + span.Length;
                var winLen = Math.Max(windowChars, afterTrimmed.Length + 4);
                var winEnd = Math.Min(sessionEnd, spanEnd + winLen);
                var afterText = originalText.Substring(spanEnd, winEnd - spanEnd);
                afterOk = afterText.Contains(afterTrimmed, StringComparison.Ordinal);
            }

            if (beforeOk && afterOk)
                matched.Add(span);
        }

        return matched;
    }

    private static List<Cm3TextSpan> FindActionCandidateSpans(List<Cm3OperationEvidence> evidences)
    {
        var result = new List<Cm3TextSpan>();
        foreach (var e in evidences)
        {
            if (!IsPrimaryField(e.Field)) continue;
            if (e.VerificationStatus == Cm3EvidenceVerification.Verified && e.Start.HasValue && e.Length.HasValue)
            {
                result.Add(new Cm3TextSpan(e.Start.Value, e.Length.Value));
            }
            else if (e.VerificationStatus == Cm3EvidenceVerification.SpanAmbiguous && e.CandidateSpans is { Count: > 0 })
            {
                result.AddRange(e.CandidateSpans);
            }
        }
        return result;
    }

    private static Cm3TextSpan ResolveSentenceSpan(string text, Cm3SessionSegment session, Cm3TextSpan anchor)
    {
        var sessionStart = session.Start;
        var sessionEnd = Math.Min(text.Length, session.Start + session.Length);

        var start = Math.Clamp(anchor.Start, sessionStart, sessionEnd);
        while (start > sessionStart && !IsSentenceBoundary(text[start - 1]))
            start--;

        var end = Math.Clamp(anchor.Start + anchor.Length, sessionStart, sessionEnd);
        while (end < sessionEnd && !IsSentenceBoundary(text[end]))
            end++;

        return new Cm3TextSpan(start, Math.Max(0, end - start));
    }

    private static bool IsSentenceBoundary(char ch) =>
        ch is '。' or '；' or '！' or '？' or '\r' or '\n' or ';';

    private static bool TryGroundInSpan(
        string text,
        int spanStart,
        int spanLength,
        string value,
        out int hitStart,
        out int hitLength,
        out string exactQuote)
    {
        hitStart = 0;
        hitLength = 0;
        exactQuote = string.Empty;
        if (spanLength <= 0 || string.IsNullOrWhiteSpace(value)) return false;

        var idx = text.IndexOf(value, spanStart, spanLength, StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return false;

        hitStart = idx;
        hitLength = value.Length;
        exactQuote = text.Substring(idx, value.Length);
        return true;
    }

    private static bool TryGroundLastInSpan(
        string text,
        int spanStart,
        int spanLength,
        string value,
        out int hitStart,
        out int hitLength,
        out string exactQuote)
    {
        hitStart = 0;
        hitLength = 0;
        exactQuote = string.Empty;
        if (spanLength <= 0 || string.IsNullOrWhiteSpace(value)) return false;

        var slice = text.Substring(spanStart, spanLength);
        var relIdx = slice.LastIndexOf(value, StringComparison.OrdinalIgnoreCase);
        if (relIdx < 0) return false;

        hitStart = spanStart + relIdx;
        hitLength = value.Length;
        exactQuote = text.Substring(hitStart, value.Length);
        return true;
    }

    private static bool TryGetSingleCharOrganStem(string value, out string stem)
    {
        stem = string.Empty;
        if (value.Length == 2 && value[1] == '脏' && value[0] is '肝' or '心' or '肾' or '脾' or '肺')
        {
            stem = value[..1];
            return true;
        }
        return false;
    }

    private static bool TryGroundLateralityInSpan(
        string text,
        Cm3TextSpan sentenceSpan,
        Cm3Laterality lat,
        out int hitStart,
        out int hitLength,
        out string exactQuote)
    {
        hitStart = 0;
        hitLength = 0;
        exactQuote = string.Empty;
        string[] cues = lat switch
        {
            Cm3Laterality.Left => ["左侧", "左叶", "左", "left"],
            Cm3Laterality.Right => ["右侧", "右叶", "右", "right"],
            Cm3Laterality.Bilateral => ["双侧", "两侧", "双", "bilateral"],
            Cm3Laterality.Midline => ["中线", "正中", "midline"],
            _ => Array.Empty<string>()
        };
        foreach (var cue in cues)
        {
            if (TryGroundInSpan(text, sentenceSpan.Start, sentenceSpan.Length, cue, out hitStart, out hitLength, out exactQuote))
                return true;
        }
        return false;
    }

    private static bool LateralityAppearsInVerifiedQuotes(Cm3Laterality lat, List<Cm3OperationEvidence> evidences)
    {
        string[] cues = lat switch
        {
            Cm3Laterality.Left => ["左", "left"],
            Cm3Laterality.Right => ["右", "right"],
            Cm3Laterality.Bilateral => ["双", "两侧", "bilateral"],
            Cm3Laterality.Midline => ["中线", "正中", "midline"],
            _ => Array.Empty<string>()
        };
        return evidences.Any(e =>
            e.VerificationStatus is Cm3EvidenceVerification.Verified or Cm3EvidenceVerification.SpanAmbiguous &&
            cues.Any(c => e.Quote.Contains(c, StringComparison.OrdinalIgnoreCase)));
    }

    private static bool IsPrimaryField(string field) =>
        string.Equals(field, "action", StringComparison.OrdinalIgnoreCase);

    private static bool IsBetter(Cm3EvidenceVerification candidate, Cm3EvidenceVerification current) =>
        Rank(candidate) > Rank(current);

    private static int Rank(Cm3EvidenceVerification status) => status switch
    {
        Cm3EvidenceVerification.Verified => 4,
        Cm3EvidenceVerification.SpanAmbiguous => 3,
        Cm3EvidenceVerification.EvidenceUnverified => 2,
        Cm3EvidenceVerification.RejectedUnverifiedQuote => 1,
        _ => 0
    };
}
